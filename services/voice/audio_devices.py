from __future__ import annotations

import json
import sys

import pyaudio


_LOOPBACK_NAMES = (
    "stereo mix",
    "stereo-mix",
    "what u hear",
    "loopback",
    "monitor of",
    "立体声混音",
    "立體聲混音",
    "回环",
    "回環",
)


def is_loopback(name: str) -> bool:
    normalized = name.casefold()
    return any(term in normalized for term in _LOOPBACK_NAMES)


def main() -> int:
    audio = pyaudio.PyAudio()
    try:
        inputs = []
        outputs = []
        for index in range(audio.get_device_count()):
            device = audio.get_device_info_by_index(index)
            name = str(device.get("name", ""))
            entry = {
                "index": index,
                "name": name,
                "host_api": str(audio.get_host_api_info_by_index(int(device["hostApi"])).get("name", "")),
            }
            if int(device.get("maxInputChannels", 0)) > 0 and not is_loopback(name):
                inputs.append(entry)
            if int(device.get("maxOutputChannels", 0)) > 0:
                outputs.append(entry)

        try:
            default_input = audio.get_default_input_device_info()
            default_input_loopback = is_loopback(str(default_input.get("name", "")))
        except (OSError, IOError):
            default_input_loopback = False
        json.dump(
            {"input": inputs, "output": outputs, "default_input_loopback": default_input_loopback},
            sys.stdout,
            ensure_ascii=False,
        )
        sys.stdout.write("\n")
        return 0
    finally:
        audio.terminate()


if __name__ == "__main__":
    raise SystemExit(main())
