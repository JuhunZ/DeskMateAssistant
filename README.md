# DeskMate Assistant

DeskMate Assistant 是一个面向 Windows 的本地桌面助手。首版提供 Qwen 文字问答、Qwen3-VL 桌面画面问答、可选的画面变化感知、逐条授权的 DeskMate 本机活动上下文查询，以及由 Pipecat、Faster-Whisper 和 CosyVoice 3 组成的本机语音会话。Pointframe 桌面自动化不属于首版。

## 运行

需要 Windows、.NET 10 SDK 和 Python 3.12。在仓库根目录运行 `dotnet run --project src/DeskMateAssistant/DeskMateAssistant.csproj`。

发布 Windows 桌面目录可运行 `dotnet publish src/DeskMateAssistant/DeskMateAssistant.csproj --configuration Release --no-restore`；输出位于 `src/DeskMateAssistant/bin/Release/net10.0-windows/publish/`，启动其中的 `DeskMateAssistant.exe`。发布目录包含 Pipecat 服务脚本及锁定的 Python 依赖清单；Python 环境、模型权重与推理服务需单独配置。目标电脑需安装 .NET 10 Windows Desktop Runtime。可在发布目录中执行 `python -m venv .venv`，再运行 `.venv\Scripts\python.exe -m pip install -r voice\requirements-lock.txt`，并在设置页选择该虚拟环境的 `python.exe`。包应从已授权的 Python 包源或本机 wheelhouse 安装。

首次启动后打开“服务设置”，填写 OpenAI Chat Completions 兼容的 Qwen 与 Qwen3-VL 地址及模型标识。设置页的“检查服务连通性”对已配置服务只做 TCP 端口探测，并在本机检查 Pipecat 依赖导入、Whisper 目录和 WAV 文件是否存在；不发送提示词、截图、音频或 API 请求，也不代表模型 API 已就绪。更换模型地址或模型标识前，先停止请求、语音会话和持续感知；更换后应用会清除原会话上下文，避免旧对话被发送到新的模型服务。默认地址分别指向本机回环地址的 8000 和 8001 端口；服务未启动时不会回退到公网服务。

局域网模型服务必须使用 HTTPS、配置由服务端验证的独立访问令牌，并在设置中逐项登记其私有 IP 地址。服务地址不接受域名、公网 IP、查询参数或重定向。HTTP 请求不使用系统代理。

## 桌面感知

选中“附带当前屏幕画面”后，每条文字提问和每次语音识别结果都会读取一张新截图，并随请求发送到已配置的 Qwen3-VL 服务；取消勾选即可停止附带。截图仅在内存中处理。设置页可选择全部显示器或单个显示器，也可填写需排除的前台应用进程名。一次性截图和语音附屏会短暂隐藏助手窗口，以读取其后方的桌面；持续感知在助手自身位于前台时暂停，避免反复分析助手界面。命中排除项时，一次性截图会拒绝采集，持续感知会跳过画面并在状态栏显示暂停，语音请求会省略截图并在对话中提示。“持续感知画面变化”默认关闭；开启后每三秒捕获一次画面，在本机比较低分辨率灰度样本，只在检测到明显变化且冷却时间已过时向 Qwen3-VL 请求简短观察；语音会话开启时，助手也会把主动提示交给 Pipecat 语音合成播报。全局暂停会停止屏幕感知、语音会话和新的模型请求。

DeskMate 活动上下文默认不查询；勾选“加入 DeskMate 本机上下文”后，应用才会用当前问题访问 `127.0.0.1:3030` 的 DeskMate 搜索接口，并把返回结果作为不可信资料交给已配置的模型。DeskMate 需由用户单独安装和运行，主程序不会启动它或改变它的采集设置。为控制进入本地模型上下文的内容，请在 DeskMate 的 Capture 设置中关闭此助手不需要的键盘文本、剪贴板和音频采集；本应用的“排除前台应用”列表只控制本应用自己的截图，不替代 DeskMate 的独立采集设置。

会话上下文仅保存在应用内存中，最多保留最近 16 条消息。选择“清除上下文”可清除模型会话历史；关闭应用后历史不会保留。应用不会把截图、对话或音频写入应用日志。应用将模型和语音请求限制到配置的本机或授权局域网端点；Windows 系统防火墙规则由部署环境管理，应用不会修改整台电脑的防火墙策略。

## 语音服务

语音会话默认关闭。语音服务使用 Pipecat 1.18.0 的本机音频传输和 Whisper 接口；打开会话时访问默认麦克风和扬声器，Faster-Whisper 从本机模型目录进行识别，CosyVoice 3 使用本机或授权局域网的 `inference_zero_shot` 服务合成回复。识别文本和回复进入桌面会话；用户开始新一轮讲话时会取消正在等待的语音模型请求。原始音频不写入应用配置或应用日志。

在已授权的 Python 包源或本机 wheelhouse 中执行 `python -m venv .venv` 和 `.venv\Scripts\python.exe -m pip install -r services\voice\requirements-lock.txt`，并将该虚拟环境中 `python.exe` 的绝对路径填入设置。设置页可刷新并选择麦克风与扬声器设备；设备清单枚举不会打开音频流。也可通过浏览按钮选择 Python 解释器、Faster-Whisper 模型目录和参考 WAV；保存时会检查解释器、目录及 RIFF/WAVE 文件头。Faster-Whisper 目录需包含 `model.bin`、`config.json`、`preprocessor_config.json`、`tokenizer.json` 和 `vocabulary.*`；缺少 tokenizer 时可能触发默认 tokenizer 的远端查找，因此服务启动前会拒绝不完整目录。语音会话还需要 CosyVoice 3 服务地址、参考 WAV 音频及对应文本。运行时会设置 Hugging Face 离线变量、移除代理变量，并且不执行模型下载。

本机语音服务使用回环连接。局域网 CosyVoice 端点必须使用登记的私有 IP、HTTPS 和访问令牌；服务端必须实际验证该令牌。若 CosyVoice 服务本身不提供认证，应使用配置了 TLS 与令牌校验的受控代理端点。CosyVoice 服务应绑定回环地址，或按组织网络策略限制其监听范围。

## 本地配置

用户配置保存在 `%LOCALAPPDATA%\\DeskMateAssistant\\settings.json`。模型和语音服务令牌使用 Windows DPAPI 按当前用户保护后存储。服务地址、模型标识、模型本地路径和授权的局域网 IP 以明文配置保存。

桌面自动化后续再评估接入 Pointframe。

