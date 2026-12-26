# 墨影第三方组件及来源

墨影的[项目许可](LICENSE)仅涵盖项目有权授权的内容。安装包在 `licenses` 目录附带相应许可及声明。

| 组件 | 许可及源代码 |
| --- | --- |
| ScreenRecorderLib 7.0.1 | [MIT，Sverre Skodje](https://github.com/sskodje/ScreenRecorderLib)，随附 `ScreenRecorderLib.txt` |
| BergamotTranslatorSharp 0.7.0 | [MPL-2.0，Freeesia](https://github.com/Freeesia/BergamotTranslatorSharp/tree/e084db279f0d4314b31c7730cfc61ab03f235604)，随附 `MPL-2.0.txt` |
| Bergamot Translator | [MPL-2.0，browsermt](https://github.com/browsermt/bergamot-translator/tree/9271618ebbdc5d21ac4dc4df9e72beb7ce644774)，随附 `MPL-2.0.txt` |
| .NET 10 及 Windows Desktop Runtime | [运行时](https://github.com/dotnet/runtime)、[Windows Forms](https://github.com/dotnet/winforms)、[WPF](https://github.com/dotnet/wpf)，随附 `DotNet.txt`、`WindowsDesktop.txt` 和 `DotNet-Notices.txt` |
| NSIS | [安装器及插件许可](https://nsis.sourceforge.io/License)，随附 `NSIS.txt` |
| System.ServiceProcess.ServiceController 10.0.10 及相关运行库 | [MIT，.NET Runtime](https://github.com/dotnet/runtime)，仅用于可选的 NTFS 索引服务，随附 .NET 许可和第三方声明 |
| hashbrown 0.16.1、memchr 2.8.4 | [hashbrown](https://github.com/rust-lang/hashbrown) 和 [memchr](https://github.com/BurntSushi/memchr)，原生搜索库随附 MIT 许可与声明 `Moying-Search.txt` |
| windows-sys 0.61.2、windows-link 0.2.1 | [windows-rs](https://github.com/microsoft/windows-rs)，独立截图快捷键助手随附 MIT 许可 `Moying-HotKey.txt` |
| Microsoft Visual C++ x64 运行库 | 免安装 ZIP 随附来自 Visual Studio 可再发行目录的应用本地 DLL，参见 [Microsoft 可再发行组件说明](https://learn.microsoft.com/visualstudio/releases/2022/redistribution)。安装版使用系统运行库。 |

本项目使用 NuGet 提供的原版翻译组件。上述链接指向对应源码，可免费获取。构建原生翻译库时须同时获取该版本引用的子模块，子模块保留各自的许可。

墨影的早期工作参考了 [QQScreenShotLauncher](https://github.com/acomma/QQScreenShotLauncher/tree/1.0.3)，录制交互参考了 [Recordly](https://github.com/webadderallorg/Recordly)。安装包不含 QQ、QQ 截图组件、FFmpeg 或离线翻译语言包。系统字体与 Windows 图标由本机提供。
