# 墨影的第三方组件及来源

墨影主程序和配套服务的作者与分发约定见 [LICENSE](LICENSE)。以下组件遵循各自的许可。

| 组件 | 版本、来源与声明 |
| --- | --- |
| Rust 工具链和依赖 | 依赖版本由 Cargo.lock 固定。构建时收集上游许可至 `licenses/Rust.txt`，包含 windows-rs、图像编码、搜索和文本规则等组件。Rust 标准库采用 [MIT / Apache-2.0](https://github.com/rust-lang/rust/tree/master/LICENSES) |
| Bergamot 翻译库 | [原生接口与二进制来源 0.7.0](https://github.com/Freeesia/BergamotTranslatorSharp/tree/e084db279f0d4314b31c7730cfc61ab03f235604) 与 [Bergamot Translator 源码](https://github.com/browsermt/bergamot-translator/tree/9271618ebbdc5d21ac4dc4df9e72beb7ce644774)。仅随包使用原版 x64 原生引擎。MPL-2.0 见 `licenses/Bergamot-MPL-2.0.txt`，构建时请获取相同版本的子模块及其许可 |
| Tesseract OCR | [引擎源码 5.2.0](https://github.com/tesseract-ocr/tesseract/tree/5.2.0)，[原生组件来源](https://www.nuget.org/packages/Tesseract/5.2.0)，[英语和简体中文数据 4.1.0](https://github.com/tesseract-ocr/tessdata_fast/tree/4.1.0)。随附 `licenses/Tesseract-Apache-2.0.txt` |
| Leptonica | [1.82.0 源码及许可](https://github.com/DanBloomberg/leptonica/tree/1.82.0)，见 `licenses/Leptonica.txt` |
| Visual C++ x64 运行库 | OCR 组件使用应用本地的 Microsoft 可再发行文件，参见 [微软分发说明](https://learn.microsoft.com/visualstudio/releases/2022/redistribution) |
| NSIS | [源代码与许可](https://nsis.sourceforge.io/License)，见 `licenses/NSIS.txt` |

系统字体、图形、媒体和系统识别接口由 Windows 提供。FFmpeg 由使用者另行提供，仅在手动导出 GIF 时调用。离线翻译模型按用户请求从 Mozilla 分发端下载，模型清单随版本固定。

早期项目参考了 [acomma 的截图启动器 1.0.3](https://github.com/acomma/QQScreenShotLauncher/tree/1.0.3)，录制交互参考了 [Recordly](https://github.com/webadderallorg/Recordly)。当前版本独立构建与运行，未分发 QQ 软件、截图组件或通信库。
