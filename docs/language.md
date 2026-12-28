# 本机取字、打码与翻译

## 用户可见的行为

起初使用「自动」取字和「本地离线」翻译。取字和隐私检测都在设备上完成。提取文字窗口中，点击「重新识别」右侧小箭头，即可在自动、系统和随包引擎之间切换。选择只在本次运行中有效。

| 能力 | 2.0 的实现 | 能力不可用时 |
| --- | --- | --- |
| 取字、词框 | 自动模式优先 Windows OCR | 没有可用的系统引擎、出错、空结果或词框越界时，尝试随包的 Tesseract。手动指定引擎时沿用选择 |
| 隐私打码 | 本地词框与 Rust 规则匹配 | 不向网络发送图片。识别错误或过期结果不会写入新文档，手动画笔和框选始终可用 |
| 本地翻译 | Bergamot 原生引擎和 Mozilla 语言模型，可选 11 种语言 | 优先读取程序旁的模型，再读取用户目录。缺少语言包时显示大小，主动点「下载并翻译」后才会下载，先校验大小和 SHA-256 |
| 在线翻译 | 有道、百度、微软 Azure Translator、Google、自定义大模型和 LibreTranslate | 保存配置或切换引擎不提交文本。只有「发送并翻译」会发送当前原文。失败后原文保留，不自动重试或改投别的服务 |

系统接口与语言包能否使用取决于设备。微软只明确支持在具有包身份的桌面应用中使用 [Windows.Media.Ocr](https://learn.microsoft.com/en-us/uwp/api/windows.media.ocr?view=winrt-26100)。本机解压版调用成功，仍保留两种包都能使用的原生中英文识别引擎。随包的训练数据仅覆盖英语和简体中文，其他语言的识别取决于设备上的系统能力。OCR 可能漏字或估错边界。分享前请放大检查。

## 微软 Copilot 的适用范围

安装了个人版 Copilot，只说明可以使用对应客户端。目前没有找到让桌面程序直接调用该客户端、离线取得译文和逐词位置的公开接口。墨影不操作其他聊天窗口，不会把截图或原文自动交给 Copilot。

[Windows AI APIs](https://learn.microsoft.com/en-us/windows/ai/apis/) 的新一代文本识别需要受支持的 NPU。它与本版采用的 Windows OCR 是不同接口。系统能力清单没有列出可在所有目标设备上使用的通用离线文本翻译接口。微软另有 [Microsoft 365 Copilot Chat API 预览](https://learn.microsoft.com/en-us/microsoft-365/copilot/extensibility/api/ai-services/chat/overview)，需要相应账户、许可和在线访问。墨影 2.0 没有接入此服务。

## 适配器边界

- [bitmap](../crates/bitmap/src/lib.rs) 负责旋正后的预乘 BGRA 像素和物理像素坐标。输入经过界限检查，不依赖任何窗口、显卡或操作系统句柄。
- [language](../crates/language/src/lib.rs) 定义识别、翻译、可用状态和用户意图。适配器在编译时随受信宿主接入，运行时按设备和语言组合选择。没有从用户目录自动装载任意动态库的入口。
- [识别接口](../crates/language/src/ocr.rs) 返回行、逐词边界和服务名称，自动模式只接受本机引擎。长图分块保留上下文，由词框中心所在的分块决定归属，保留真实重复行。打码只接收原图像素坐标。
- [翻译接口](../crates/language/src/translation.rs) 绑定源语言和目标语言。先选本机已就绪的适配器，同等条件优先系统实现。在线发送、仅用现有本地资源和下载后翻译是三种独立的单次授权。翻译输入只有文本。
- [Windows 组装](../crates/text/src/lib.rs) 负责系统 OCR、随包 OCR、Bergamot 和在线适配器。识别和离线翻译分别在本地工作进程中运行。停止任务后通过取消标记和窗口状态屏蔽旧结果。进程空闲时释放，托盘不用常驻模型。
- 后续 macOS 客户端可以在相同接口下接入 [Vision 文字识别](https://developer.apple.com/documentation/vision/recognizing-text-in-images) 与 [TranslationSession](https://developer.apple.com/documentation/translation/translationsession)。已经有归一化左下角坐标到原图坐标的转换测试。当前交付仅包含 Windows 客户端，未在 macOS 编译或运行。

## 如何测量

用已准备好中英文系统识别语言的 Windows 机器运行 `cargo xtask verify --system-ocr`。比较同一张合成图的词框、三类局部遮盖、横竖接缝和引擎回收。性能记录分开列出首次调用和 12 次交替热调用。对照值只适用于这台机器与这张图，不能推断其他分辨率、语言和硬件上的准确度或延迟。
