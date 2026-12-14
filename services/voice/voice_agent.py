from __future__ import annotations

import asyncio
import ipaddress
import json
import os
import queue
import sys
import threading
from pathlib import Path
from urllib.parse import urlsplit


def emit(event: dict[str, str]) -> None:
    sys.stdout.write(json.dumps(event, ensure_ascii=False) + "\n")
    sys.stdout.flush()


def validate_tts_endpoint(endpoint: str, allowed_addresses: list[str], token: str) -> str:
    parsed = urlsplit(endpoint)
    if parsed.scheme not in {"http", "https"} or not parsed.hostname or parsed.username or parsed.password or parsed.query or parsed.fragment:
        raise ValueError("CosyVoice 地址必须是有效且不带凭据或查询参数的 HTTP(S) URL。")
    try:
        address = ipaddress.ip_address(parsed.hostname)
    except ValueError as error:
        raise ValueError("语音进程只允许访问回环地址或登记的局域网 IP。") from error
    if address.is_loopback:
        return endpoint
    octets = address.packed
    is_authorized_private = (
        (address.version == 4 and (
            octets[0] == 10
            or (octets[0] == 172 and 16 <= octets[1] <= 31)
            or (octets[0] == 192 and octets[1] == 168)
        ))
        or (address.version == 6 and octets[0] & 0xFE == 0xFC)
    )
    if not (is_authorized_private and str(address) in allowed_addresses and parsed.scheme == "https" and token):
        raise ValueError("局域网 CosyVoice 服务必须是已授权的 RFC1918/IPv6 ULA 地址，且使用 HTTPS 和访问令牌。")
    return endpoint


async def run(config: dict[str, str | list[str]]) -> None:
    for name in ("HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy"):
        os.environ.pop(name, None)
    os.environ["NO_PROXY"] = "*"
    os.environ["no_proxy"] = "*"
    os.environ["HF_HUB_OFFLINE"] = "1"
    os.environ["TRANSFORMERS_OFFLINE"] = "1"
    os.environ["HF_DATASETS_OFFLINE"] = "1"

    import aiohttp
    import pyaudio
    from pipecat.audio.vad.silero import SileroVADAnalyzer
    from pipecat.frames.frames import Frame, InterruptionFrame, TTSAudioRawFrame, TTSSpeakFrame, TranscriptionFrame, VADUserStartedSpeakingFrame
    from pipecat.pipeline.pipeline import Pipeline
    from pipecat.pipeline.worker import PipelineWorker, ProcessorUnusablePolicy
    from pipecat.processors.audio.vad_processor import VADProcessor
    from pipecat.processors.frame_processor import FrameDirection, FrameProcessor
    from pipecat.services.tts_service import TTSService, TextAggregationMode
    from pipecat.services.whisper.stt import WhisperSTTService
    from pipecat.transports.local.audio import LocalAudioTransport, LocalAudioTransportParams
    from pipecat.workers.runner import WorkerRunner

    def validate_audio_devices() -> None:
        loopback_markers = ("stereo mix", "stereo-mix", "what u hear", "loopback", "monitor of", "立体声混音", "立體聲混音", "回环", "回環")
        audio = pyaudio.PyAudio()
        try:
            input_index = config.get("audio_in_device_index")
            input_device = audio.get_default_input_device_info() if input_index is None else audio.get_device_info_by_index(int(input_index))
            input_name = str(input_device.get("name", ""))
            if int(input_device.get("maxInputChannels", 0)) < 1:
                raise ValueError("所选音频输入设备不支持麦克风输入。")
            if any(marker in input_name.casefold() for marker in loopback_markers):
                raise ValueError("系统回环音频不能作为麦克风输入；请选择真实麦克风。")

            output_index = config.get("audio_out_device_index")
            output_device = audio.get_default_output_device_info() if output_index is None else audio.get_device_info_by_index(int(output_index))
            if int(output_device.get("maxOutputChannels", 0)) < 1:
                raise ValueError("所选音频输出设备不支持扬声器播放。")
        except (OSError, IOError, IndexError) as error:
            raise ValueError("所选麦克风或扬声器当前不可用；请刷新设备列表并重新选择。") from error
        finally:
            audio.terminate()

    class CosyVoice3HttpTTS(TTSService):
        def __init__(self) -> None:
            super().__init__(sample_rate=24000, text_aggregation_mode=TextAggregationMode.SENTENCE)
            self._session: aiohttp.ClientSession | None = None
            self._endpoint = validate_tts_endpoint(
                str(config["tts_endpoint"]),
                list(config.get("authorized_lan_addresses", [])),
                str(config.get("tts_token", "")),
            )
            self._token = str(config.get("tts_token", ""))
            self._prompt_text = str(config["reference_transcript"])
            self._prompt_audio = Path(str(config["reference_audio_path"])).read_bytes()

        async def setup(self, setup) -> None:
            await super().setup(setup)
            timeout = aiohttp.ClientTimeout(total=120, connect=5)
            self._session = aiohttp.ClientSession(timeout=timeout, trust_env=False)

        async def cleanup(self) -> None:
            if self._session is not None:
                await self._session.close()
                self._session = None
            await super().cleanup()

        async def run_tts(self, text: str, context_id: str):
            if self._session is None:
                raise RuntimeError("CosyVoice 客户端尚未启动。")
            form = aiohttp.FormData()
            form.add_field("tts_text", text)
            form.add_field("prompt_text", self._prompt_text)
            form.add_field("prompt_wav", self._prompt_audio, filename="voice-reference.wav", content_type="audio/wav")
            headers = {"Authorization": f"Bearer {self._token}"} if self._token else {}
            async with self._session.post(self._endpoint, data=form, headers=headers, allow_redirects=False) as response:
                if response.status in {301, 302, 303, 307, 308}:
                    raise RuntimeError("CosyVoice 返回了重定向，已按安全策略拒绝。")
                if response.status < 200 or response.status >= 300:
                    raise RuntimeError(f"CosyVoice 请求失败（HTTP {response.status}）。")
                total = 0
                pending_byte = b""
                async for chunk in response.content.iter_chunked(8192):
                    total += len(chunk)
                    if total > 20 * 1024 * 1024:
                        raise RuntimeError("CosyVoice 音频响应超过 20 MB。")
                    audio = pending_byte + chunk
                    even_length = len(audio) & ~1
                    if even_length:
                        yield TTSAudioRawFrame(audio=audio[:even_length], sample_rate=24000, num_channels=1, context_id=context_id)
                    pending_byte = audio[even_length:]
                if total == 0 or pending_byte:
                    raise RuntimeError("CosyVoice 没有返回有效的 16 位 PCM 音频。")

    class ProactiveSpeechProcessor(FrameProcessor):
        def __init__(self, speech_queue: asyncio.Queue[str]) -> None:
            super().__init__()
            self._speech_queue = speech_queue
            self._consumer = None

        async def setup(self, setup) -> None:
            await super().setup(setup)
            self._consumer = self.create_task(self._consume(), name="proactive-speech")

        async def cleanup(self) -> None:
            if self._consumer is not None:
                await self.cancel_task(self._consumer)
                self._consumer = None
            await super().cleanup()

        async def _consume(self) -> None:
            while True:
                text = await self._speech_queue.get()
                await self.push_frame(TTSSpeakFrame(text), FrameDirection.DOWNSTREAM)

    class VoiceInterruptionProcessor(FrameProcessor):
        def __init__(self, reply_processor) -> None:
            super().__init__()
            self._reply_processor = reply_processor

        async def process_frame(self, frame: Frame, direction: FrameDirection) -> None:
            await super().process_frame(frame, direction)
            if direction == FrameDirection.DOWNSTREAM and isinstance(frame, VADUserStartedSpeakingFrame):
                await self._reply_processor.interrupt_pending_reply()
                await self.push_frame(InterruptionFrame(), direction)
            await self.push_frame(frame, direction)

    class DotNetReplyProcessor(FrameProcessor):
        def __init__(self) -> None:
            super().__init__()
            self._session: aiohttp.ClientSession | None = None
            self._bridge = str(config["bridge_url"]).rstrip("/") + "/complete"
            self._token = str(config["bridge_token"])
            self._response_task: asyncio.Task | None = None

        async def setup(self, setup) -> None:
            await super().setup(setup)
            self._session = aiohttp.ClientSession(
                timeout=aiohttp.ClientTimeout(total=150, connect=3),
                trust_env=False,
            )

        async def cleanup(self) -> None:
            if self._response_task is not None:
                await self.cancel_task(self._response_task)
                self._response_task = None
            if self._session is not None:
                await self._session.close()
                self._session = None
            await super().cleanup()

        async def process_frame(self, frame: Frame, direction: FrameDirection) -> None:
            await super().process_frame(frame, direction)
            if direction != FrameDirection.DOWNSTREAM:
                await self.push_frame(frame, direction)
                return
            if not isinstance(frame, TranscriptionFrame):
                await self.push_frame(frame, direction)
                return
            text = frame.text.strip()
            if not text:
                return
            if self._response_task is not None and not self._response_task.done():
                await self.cancel_task(self._response_task)
            self._response_task = self.create_task(self._request_and_speak(text), name="assistant-turn")

        async def interrupt_pending_reply(self) -> None:
            if self._response_task is not None and not self._response_task.done():
                await self.cancel_task(self._response_task)
            self._response_task = None

        async def _request_and_speak(self, text: str) -> None:
            emit({"type": "transcript", "text": text})
            try:
                if self._session is None:
                    raise RuntimeError("桌面端语音桥尚未启动。")
                async with self._session.post(
                    self._bridge,
                    json={"text": text},
                    headers={"Authorization": f"Bearer {self._token}"},
                    allow_redirects=False,
                ) as response:
                    if response.status < 200 or response.status >= 300:
                        raise RuntimeError(f"桌面端模型请求失败（HTTP {response.status}）。")
                    result = await response.json()
                if result.get("error"):
                    raise RuntimeError("桌面端未能完成语音请求。")
                if result.get("screen_skipped"):
                    emit({"type": "notice", "text": "当前前台应用在屏幕采集排除列表中，本次语音请求未附带画面。"})
                reply = str(result.get("reply", "")).strip()
                if reply:
                    emit({"type": "assistant", "text": reply})
                    await self.push_frame(TTSSpeakFrame(reply), FrameDirection.DOWNSTREAM)
            except asyncio.CancelledError:
                raise
            except Exception:
                emit({"type": "error", "message": "语音请求失败，请检查本机模型服务状态。"})

    if not str(config.get("whisper_model_path", "")).strip():
        raise ValueError("请配置 Faster-Whisper 本机模型目录。")
    whisper_path = Path(str(config["whisper_model_path"])).expanduser()
    if not whisper_path.is_dir():
        raise ValueError("Faster-Whisper 模型目录不存在；请在服务设置中选择已下载到本机的模型目录。")
    required_model_files = ("model.bin", "config.json", "preprocessor_config.json", "tokenizer.json")
    missing_model_files = [name for name in required_model_files if not (whisper_path / name).is_file()]
    if missing_model_files or not any(whisper_path.glob("vocabulary.*")):
        raise ValueError("Faster-Whisper 模型目录文件不完整；需要 CTranslate2 模型、配置、tokenizer 和 vocabulary 文件。")
    whisper_path = whisper_path.resolve(strict=True)
    if not str(config.get("reference_audio_path", "")).strip():
        raise ValueError("请配置 CosyVoice 参考音频文件。")
    reference_path = Path(str(config["reference_audio_path"])).expanduser()
    if not reference_path.is_file():
        raise ValueError("CosyVoice 参考 WAV 文件不存在；请在服务设置中选择本机音频文件。")
    if not str(config.get("reference_transcript", "")).strip():
        raise ValueError("请填写参考 WAV 对应的文本。")
    reference_path = reference_path.resolve(strict=True)
    tts_endpoint = validate_tts_endpoint(
        str(config["tts_endpoint"]),
        list(config.get("authorized_lan_addresses", [])),
        str(config.get("tts_token", "")),
    )
    if urlsplit(tts_endpoint).path.rstrip("/") != "/inference_zero_shot":
        raise ValueError("CosyVoice 服务地址必须指向 /inference_zero_shot。")

    validate_audio_devices()

    stt = WhisperSTTService(
        settings=WhisperSTTService.Settings(model=str(whisper_path), language=None),
        device="auto",
        compute_type="int8",
    )
    transport = LocalAudioTransport(LocalAudioTransportParams(
        audio_in_enabled=True,
        audio_out_enabled=True,
        audio_in_sample_rate=16000,
        audio_out_sample_rate=24000,
        input_device_index=config.get("audio_in_device_index"),
        output_device_index=config.get("audio_out_device_index"),
    ))
    speech_queue: asyncio.Queue[str] = asyncio.Queue(maxsize=4)
    reply_processor = DotNetReplyProcessor()
    pipeline = Pipeline([
        transport.input(),
        VADProcessor(vad_analyzer=SileroVADAnalyzer()),
        VoiceInterruptionProcessor(reply_processor),
        stt,
        reply_processor,
        ProactiveSpeechProcessor(speech_queue),
        CosyVoice3HttpTTS(),
        transport.output(),
    ])
    worker = PipelineWorker(pipeline, processor_unusable_policy=ProcessorUnusablePolicy.END)
    runner = WorkerRunner(handle_sigint=False)
    await runner.add_workers(worker)
    control_queue: queue.Queue[dict[str, str] | None] = queue.Queue()

    def read_control_messages() -> None:
        for line in sys.stdin:
            try:
                command = json.loads(line)
            except json.JSONDecodeError:
                continue
            if isinstance(command, dict):
                control_queue.put(command)
        control_queue.put(None)

    threading.Thread(target=read_control_messages, name="voice-control-input", daemon=True).start()
    ready_event = asyncio.Event()

    async def on_runner_ready(running_runner) -> None:
        emit({"type": "ready"})
        ready_event.set()

    runner.add_event_handler("on_ready", on_runner_ready)
    run_task = asyncio.create_task(runner.run())
    ready_task = asyncio.create_task(ready_event.wait())
    try:
        done, _ = await asyncio.wait({run_task, ready_task}, return_when=asyncio.FIRST_COMPLETED)
        if run_task in done:
            await run_task
            return
        while not run_task.done():
            try:
                command = control_queue.get_nowait()
            except queue.Empty:
                await asyncio.sleep(0.05)
                continue
            if command is None or command.get("type") == "stop":
                await runner.cancel()
                break
            if command.get("type") == "speak":
                text = str(command.get("text", "")).strip()
                if text and len(text) <= 1000 and not speech_queue.full():
                    speech_queue.put_nowait(text)
        await run_task
    finally:
        ready_task.cancel()
        if not run_task.done():
            await runner.cancel()
            await run_task



def main() -> int:
    raw_config = sys.stdin.readline()
    if not raw_config:
        return 2
    try:
        asyncio.run(run(json.loads(raw_config)))
    except Exception as error:
        emit({"type": "error", "message": str(error)})
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())







