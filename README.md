# 墨影 · 截图、录屏与文件搜索

<img src="NTLauncher/Resources/NTLauncher.png" width="80" alt="朱红斗笠与取景框图标" align="right" />

墨影（Moying）是 Windows x64 独立桌面工具，支持截图、标注、滚动长截图、文字识别、翻译、录屏和本地文件搜索。构建与运行均无需安装 QQ 或携带 QQ 截图组件。录屏使用 ScreenRecorderLib 7.0.1 和 Windows Media Foundation 生成 H.264 MP4。[上游启动器](https://github.com/acomma/QQScreenShotLauncher/tree/1.0.3) · [录制交互参考](https://github.com/webadderallorg/Recordly/blob/main/README.zh-CN.md)

**[下载墨影 1.1.0 安装包](https://github.com/xudaxia666/Moying/releases/download/v1.1.0/Moying-1.1.0-win-x64-Setup.exe)** · [版本说明及 SHA-256](https://github.com/xudaxia666/Moying/releases/tag/v1.1.0) · [文件搜索验收](docs/search-acceptance.md) · [截图与识别性能](docs/performance-2026-12-17.md) · [界面署名许可](LICENSE)

<p>
  <img src="docs/images/launcher-home.png" width="43%" alt="墨影主窗口，屏幕截图、屏幕录制与录屏目录" />
  <img src="docs/images/launcher-settings.png" width="54%" alt="通用设置中展开的快捷键分组" />
</p>

## 安装与使用

安装包适用于 Windows 10 / 11 x64，已包含 .NET 10 桌面运行时。安装程序会检查 [Microsoft Visual C++ x64 运行库](https://aka.ms/vs/17/release/vc_redist.x64.exe)。Windows N/KN 版还需安装媒体功能包才能录屏。安装后从开始菜单打开「墨影」。

升级前从系统托盘退出旧版本，再安装到原目录。安装程序会保留已有配置和离线模型。卸载时会保留配置、备份、模型和录制文件。安装包未签名，可在 PowerShell 中用 `Get-FileHash .\Moying-1.1.0-win-x64-Setup.exe -Algorithm SHA256` 与发布页附带的校验文件核对。

双击 `Moying.exe` 或单击托盘图标打开墨影。同一 Windows 用户在同一登录会话中共享一个托盘实例。再次双击其他目录里的墨影会调出已运行的实例，重复以 `--tray` 启动会静默退出。通用设置中可以选择让托盘单击直接截图。

在「通用设置」顶部选择「界面字号」，可即时预览小号（13 px）、标准（14 px，默认）、大号（16 px）或特大（18 px）。点「保存设置」后，首页、托盘菜单和录屏工具条会同步更新，新打开的截图、长图编辑和文字识别窗口也会沿用所选字号。点「取消」或返回首页会放弃未保存的调整。界面字号不影响导出图片里的文字、序号和水印。

在「通用设置」左下角点击「关于墨影」可[查看版本和作者](docs/images/launcher-about.png)。点击作者名或项目仓库地址会用默认浏览器打开对应的 GitHub 页面。点击返回箭头或按 Esc 即可回到设置，之前展开的分组和未保存的修改都会保留。

### 开机启动和配置

墨影读取程序所在目录的 `config.ini`，默认安装在 `%LOCALAPPDATA%\Programs\Moying`。在「通用设置 → 启动与托盘」开启「开机时在托盘启动」并保存。Windows 启动项名为「墨影」，启动命令为 `"安装目录\Moying.exe" --tray`，实际路径取决于安装位置。

从 `NTLauncher.exe` 升级时，先从托盘退出旧版，保留原目录的 `config.ini`、`config.ini.bak` 和 `TranslationModels`。在新目录打开墨影，勾选并保存自启动设置后，墨影会接替旧版托盘启动项。保存失败会回滚登记。项目 `bin` 目录里的开发副本不能开启自启动。已配置的录屏保存目录优先，新配置默认使用系统视频目录下的「墨影录屏」。

首次安装时全局快捷键默认关闭。在「通用设置 → 快捷键」打开「启用全局快捷键」，点击键帽后可录入组合键，按 Backspace 或 Delete 清除。三个分组之间切换会保留未保存的修改，点「保存设置」一起生效，点「取消」放弃修改。

录入时会检查墨影内部重复和 Windows 全局快捷键占用。出现红色提示时，请换键或先在占用方解除绑定。保存时会再次检查，发生冲突时原快捷键和配置保持不变。此检查针对 Windows 注册的全局热键，无法判断其他应用仅在自身窗口内使用的局部按键。

| 默认快捷键 | 操作 |
| --- | --- |
| Ctrl+Alt+A | 打开截图工作区 |
| Ctrl+Alt+S | 选取录制范围，选好后再次按下开始，录制中按下停止并保存 |
| Ctrl+Alt+P | 暂停或继续当前录制 |
| Ctrl+Alt+F | 打开文件搜索（新安装预填，升级后可自行设置） |

上表是默认值，实际组合键以墨影「通用设置」为准。拖动可选区域，单击可选窗口，按 Enter 可选鼠标所在的整屏。顶部可以切换截图、录屏和长截图。「隐藏当前窗口」可临时最小化唤起时的外部前台窗口。录屏与长截图的每个区域位于单个显示器内。

### 文件搜索

右击托盘图标，选择「文件搜索」。也可以在「通用设置 → 快捷键」启用全局快捷键，为「文件搜索」录入组合键并保存。启用总开关时，其他已配置的全局键也会生效。升级时保留原配置，旧配置缺少搜索键时留空。

首次打开搜索才开始在本机建立索引。结果会随扫描进度增加。按 Esc 收起窗口后，墨影在托盘继续更新索引。下一次启动会加载已有数据并核对变动。搜索只使用名称、路径、类型和修改时间等文件信息，使用时无需安装 Everything。

- 输入 `合同`，先看到名称包含“合同”的文件和文件夹，再看到路径包含“合同”的其他条目。同一路径只显示一次。
- 输入 `合同 .pdf` 组合匹配多个词。输入 `*.pdf` 按后缀检索，也可直接输入目录路径。
- 上下键选择，Enter 或双击打开，Ctrl+Enter 在文件资源管理器中定位，Ctrl+Shift+C 复制完整路径。修改日期按本机时区显示到秒。
- 右键单击搜索结果可选择「打开所在位置」「复制文件地址」或「复制文件」。复制地址后可把完整路径粘贴到文本框。复制文件后可在资源管理器中按 Ctrl+V 粘贴副本。文件夹也支持这三种操作。
- 在「索引设置」中添加排除目录、选择移动设备，或重新建库。默认扫描当前用户能列出的本地固定磁盘，跳过网络共享和目录重解析点的子树。拔出设备后隐藏该盘结果。

**可选的 NTFS 服务。** 完整安装包内含独立组件。在「索引设置」勾选加速并保存后，按提示授权。普通用户可拒绝授权，继续使用目录扫描。快速模式读取 NTFS 文件记录和更改日志，按请求用户权限筛选目录，文件名和修改日期仍由当前用户进程读取。服务不可用时自动使用普通模式。

索引和范围设置位于 `%LOCALAPPDATA%\Moying\Search` 下，各安装目录分开保存。普通安装和升级不会自动安装系统服务。主程序卸载后保留本机个人设置和索引。停止使用后可退出墨影并移除对应的缓存。机器上的「墨影 NTFS 快速索引」由 Windows「已安装的应用」单独卸载，卸载会影响其他用户的加速功能。

### 在管理员 PowerShell 等窗口截图

如果切到以管理员身份运行的 PowerShell 等窗口后按 F1 等截图键没有反应，可以按需开启以下选项。请先启用截图和全局快捷键，并设置可用的截图键。

- **每次启动自动申请**　进入「通用设置 → 快捷键」，打开「自动启用管理员窗口截图快捷键」并保存。墨影在开启时和以后每次启动时向 Windows 申请授权，授权成功后继续使用原来的截图键。新安装默认关闭。
- **仅本次使用**　右键单击系统托盘中的墨影，选择「管理员窗口截图快捷键」。勾选表示本次已开启，再次点击即可关闭，已保存的启动偏好保持不变。

托盘启动时主窗口保持隐藏，只有注册截图键的后台辅助进程请求管理员权限。是否弹出 UAC 确认框取决于 [Windows 授权策略](https://learn.microsoft.com/zh-cn/windows/security/application-security/application-control/user-account-control/settings-and-configuration)。如果系统允许无提示提升，可通过托盘菜单的勾选状态确认是否已启用。

截图、录屏和翻译仍由原进程处理。取消授权后仍可在普通窗口使用快捷键，也可从托盘重试。开启自动申请后，更换截图键并保存会重新申请授权。禁用截图或退出墨影会结束辅助进程。此功能不适用于 Windows 安全桌面上的授权提示。

### 截图和标注

打开截图工作区即可取色。鼠标右侧的放大镜常驻显示选区尺寸、屏幕坐标、十六进制和 RGB 色值，靠近屏幕边缘时会自动换位。黑白框标出鼠标所指的原始像素。按 C 将该点的 `#RRGGBB` 和 `rgb(r, g, b)` 分两行复制，可以连续取色、继续拖框或按 Esc 退出。在「通用设置 → 快捷键 → 选区复制色值」中可更换按键。

截图选区有八个调整点，顶部可设置圆角和阴影。下方单击形状、箭头或画笔即可绘制；贴近当前工具的属性条可调粗细和颜色。序号右侧箭头切换「文本／序号」，马赛克右侧箭头切换「马赛克／高亮／水印」。左侧「截图选项」可识别敏感文字并预览遮盖范围。绿勾或 Enter 复制图片，Ctrl+S 保存 PNG，Esc 取消。转发菜单可复制图片，或将 PNG 保存为文件附件后复制。

选择「文本」后，在截图上单击即可输入。输入框背景透明，文字使用所选颜色和字号。按 Shift+Enter 换行，Enter 确认，Esc 取消当前文字。

选择「序号」后，在属性条点「123」或「ABC」切换样式。数字从 1 开始，字母从 A 开始，Z 之后是 AA、AB。两种序号分别计数，切换时保留已有标记。按 Ctrl+Z 撤销后可以接着编号。

矩形和椭圆框线默认 5 像素。复制或保存截图成功后，墨影会记住框线和画笔的粗细、标注颜色、字号、序号样式、圆角和阴影，下次开机也会沿用。取消截图会保留上次完成时的设置。

选择「马赛克」后，在属性条切换「笔刷」或「框选」。

- **笔刷**　单击打点，按住左键连续涂抹。滑杆可将直径调至 1–128 个原图像素，默认 24。滑杆获得焦点后可用左右方向键逐像素微调。画布上的圆圈预览笔刷范围。
- **框选**　从任意角拖出矩形，松开后遮盖整块区域。每笔、每个框都可以用 Ctrl+Z 单独撤销。复制或保存成功后记住模式和笔刷直径，不改变普通画笔粗细。

打码使用与原图无关的不透明格纹，导出的截图只包含合成后的像素。建议整行框住敏感字段并在四周留出余量，避免边缘、字符长度或上下文泄露信息。切换到长截图会重新采集屏幕，请在长图拼接完成后进入编辑器打码。

选择「水印」后，在属性条输入文字，选区同步预览。点输入框内的 × 清空水印，点右侧色块改色，按 Enter 结束文字编辑。普通截图和长截图都可以拖动下方四根滑杆调整水印。

- **字号**　默认按选区宽度自动计算，也可手动设为 12–96 个原图像素，独立于文本和序号的字号。
- **密度**　从左到右依次为稀疏、较疏、标准、较密、密集，默认标准。
- **方向**　可调范围为 −90° 到 90°。0° 为水平，负数向右上，正数向右下。选中滑杆后可用左右键微调 1°。
- **透明度**　默认 68%。向右拖动水印变淡，0% 为不透明，100% 时文字和阴影完全隐藏。左右键可微调 1%。

每次拖动可单独撤销。点「重置」恢复自动字号、标准密度、−23° 方向和 68% 透明度，保留文字与颜色。复制或保存成功后会记住这四项设置，水印文字不会写入配置。

- **长截图**：选区后可缓慢滚动页面，也可选「竖向／横向」后点蓝色「自动滚动」。每次保留部分相同内容，画面稳定且能对齐时拼接。滚动到页尾、目标被遮挡或页面无法可靠拼接时会给出提示。点击铅笔可编辑原分辨率长图，下载图标保存 PNG，绿勾复制整张长图。
- **提取文字**　点击四角框中的 A，左侧预览截图，右侧校对 Windows OCR 提取的文字。双击预览可在整图与实际像素间切换，长图默认适宽滚动。点「只看结果」展开文字，点「显示选区」恢复双栏。原文可以编辑、复制和导出 TXT。
- **截图翻译**　点击「中/A」，在同一窗口对照原文和译文。「只看译文」和「显示原文」切换阅读布局，保留手工校对的内容和当前翻译任务。可切回「提取文字」核对截图。修改原文后旧译文会清空，重新翻译后可单独复制或导出译文。

遇到疑似断开的英文单词或容易混淆的字母，墨影会根据字号和本机已有的 OCR 语言包尝试复核一次。复核在本机完成，不下载语言包。校对时请特别留意编号和数字。

### 选择翻译引擎

在「截图翻译」右下角点击「引擎」切换。这次启动期间新窗口会沿用上次选择。重新启动后默认使用本地离线翻译。点击原文、译文旁的语言名可手动更换语言，选中另一侧的语言会对调方向。

| 引擎 | 使用方法 |
| --- | --- |
| 本地离线 | 使用 Bergamot 和 Mozilla 翻译模型，无需账号或密钥。已有语言包会自动翻译。缺少时显示大小，点击「下载并翻译」才从 Mozilla 下载。之后可离线使用。 |
| 有道翻译 | 填写已绑定文本翻译服务的[有道智云应用](https://ai.youdao.com/DOCSIRMA/html/trans/api/wbfy/index.html)的应用 ID 和应用密钥。 |
| 百度翻译 | 填写[百度通用文本翻译](https://fanyi-api.baidu.com/product/113)的 APP ID 和密钥。 |
| 微软翻译 | 填写 [Azure Translator](https://learn.microsoft.com/azure/ai-services/translator/text-translation/how-to/use-rest-api) 资源的密钥。区域资源还需填写区域。 |
| Google 翻译 | 使用开通了 [Cloud Translation Basic v2](https://docs.cloud.google.com/translate/docs/reference/rest/v2/translate) 的 API 密钥。 |
| 自定义大模型 | 使用兼容 OpenAI Chat Completions 的服务。填写基础地址（如 `http://127.0.0.1:11434/v1`）或完整的 `/chat/completions` 地址、模型 ID，按需填写 Bearer 密钥。 |
| 自定义 LibreTranslate | 使用 [LibreTranslate](https://docs.libretranslate.com/api/operations/translate/) 兼容的传统翻译服务。填写基础地址或完整的 `/translate` 地址，按需填写 API 密钥。 |

点击「设置」可更改当前引擎的配置。自定义地址使用 HTTPS，本机回环地址也可用 HTTP。设置按引擎分开，使用当前 Windows 账户加密保存到 `%LOCALAPPDATA%\Moying\Translation`。切换引擎和保存设置都不会发送原文。点击「发送并翻译」才会把当前原文发给所选服务，不上传截图。服务可能计费，失败或超时不会自动重发或改用其他引擎。

本地翻译可选简体中文、繁体中文、英语、日语、韩语、法语、德语、俄语、西班牙语、意大利语和葡萄牙语。两个非英语语种间通过英语中转。语言包按方向下载至 `%LOCALAPPDATA%\Moying\TranslationModels`，也可将已下载的模型文件放到程序旁的 `TranslationModels` 目录。旧版 `%LOCALAPPDATA%\NTLauncher` 下的模型和加密引擎配置仍可读取，新数据只写入墨影目录。在线引擎可用语种和额度取决于对应服务。截图识别准确度取决于 Windows OCR 语言包及原图质量。

更多已适配项目、需 QQ 账号的功能和验证范围见[截图能力对照](docs/screenshot-parity.md)。

浮动工具条显示录制范围、系统声音和麦克风开关。更多设置中可选 15、30 或 60 帧、鼠标光标和点击高亮。工具条左侧的点阵可以拖动。录制时可暂停、继续和停止。区域和整屏录制可以使用画笔、箭头、矩形、撤销和清空。

「通用设置 → 录制默认值 → 窗口帧率模式」默认为「自动（有声优先同步）」。开启系统声音或麦克风时，窗口录制使用固定帧率。两者都关闭时，按画面实际更新的时间写入，所选帧率是采集目标。也可以为窗口指定固定或可变帧率。区域和整屏使用固定帧率。

在「通用设置 → 录制默认值」开启「录制完成后自动复制视频」并保存。停止录制并保存成功后，就可以到微信或 QQ 的聊天输入框按 Ctrl+V 粘贴本次 MP4 附件。还可以开启「复制成功后自动收起工具条」，自动复制和手动复制成功时都会收起。复制失败时，工具条会保留「复制视频」按钮，供你重试。

也可以在完成工具条点击「复制视频」，或在工具条有焦点时按 Ctrl+C。剪贴板暂时被占用时，已保存的 MP4 仍可手动复制。工具条还支持播放视频、打开保存目录，以及用本机 FFmpeg 导出 GIF。

如果 Windows 已占用某个组合键，或三个操作之间存在冲突，原有注册继续生效。工具条保存的录制偏好会在随后启动时读取。

## 构建

在 Windows x64 上使用支持 .NET 8 的 .NET SDK 构建。以下命令生成依赖 Windows 桌面运行时的版本。建议将发布结果放入空目录，再按需复制原来的配置与离线语言包。

~~~powershell
dotnet build .\NTLauncher\NTLauncher.csproj -c Release -p:Platform=x64 -r win-x64 --no-self-contained
dotnet publish .\NTLauncher\NTLauncher.csproj -c Release -p:Platform=x64 -r win-x64 --no-self-contained -o .\artifacts\Moying
~~~

构建输出在 `NTLauncher\bin\x64\Release\net8.0-windows\win-x64`。请保留发布目录中的 `ScreenRecorderLib.dll`、`BergamotTranslatorSharp.dll`、`bergamot.dll` 和运行时清单。构建不会下载语言包。

源码包中的 `config.ini` 是初始模板，构建和发布只在目标目录缺少配置时复制模板。升级前从托盘退出旧版，保留安装目录中的 `config.ini` 和 `TranslationModels`。旧版的组件路径和退出清理选项会被忽略。设置写入后 `config.ini.bak` 保留上一次内容。

应用图标使用[朱印取景框原图](NTLauncher/Resources/NTLauncher.png)。替换原图后运行 `pwsh -File .\scripts\Build-Icon.ps1`，用本机 FFmpeg 重新打包 16 至 256 像素的 Windows 图标，再构建程序。

在 Windows 上用 PowerShell 7.4 或更高版本运行配置回归检查。检查使用临时输出目录和独立的注册表测试项，不修改实际开机启动项。

~~~powershell
pwsh -File .\tests\Test-StartupSettings.ps1
~~~

### 构建独立安装包

使用 .NET 10 SDK、PowerShell 7.4 以上及 Unicode NSIS 3。脚本默认从 PATH 或 NSIS 安装目录查找 `makensis.exe`，也可用 `-MakeNsis` 指定路径。产物及 SHA-256 文件在 `artifacts` 目录。

~~~powershell
pwsh -File .\scripts\Build-Installer.ps1
~~~

在 Windows 桌面环境使用运行时不低于目标程序的 PowerShell 执行界面回归。下例使用 PowerShell 7.6 以上，测试会暂时进入截图和录屏选区并取消。只验证设置时可省略 `-CheckCapture`。

~~~powershell
pwsh -NoProfile -STA -File .\tests\Test-LauncherUI.ps1 -ProgramDirectory .\NTLauncher\bin\x64\Release\net10.0-windows\win-x64 -CheckCapture
~~~

截图快捷键回归使用两个普通权限进程临时注册 F20–F23，检查热键交接、断线恢复、改键和退出。加上 `-CheckCapture` 会在测试窗口发送 F23 并取消选区。此测试不弹出管理员授权提示，跨权限场景需另行在管理员窗口实测。

~~~powershell
pwsh -NoProfile -STA -File .\tests\Test-ScreenshotHotKey.ps1 -ProgramDirectory .\NTLauncher\bin\x64\Release\net10.0-windows\win-x64 -CheckCapture
~~~

英文识别回归默认使用固定词框。加上 `-CheckWindowsOcr` 会用合成图片调用本机 Windows OCR，检查高缩放英文、中英混排和隐私遮盖位置。实际识别结果受系统字体和 OCR 语言包影响，中文样例需要简体中文 OCR。

~~~powershell
pwsh -NoProfile -STA -File .\tests\Test-LocalOcr.ps1 -ProgramDirectory .\NTLauncher\bin\x64\Release\net10.0-windows\win-x64 -CheckWindowsOcr
~~~

## 许可与署名

墨影原作者为 [xudaxia666](https://github.com/xudaxia666)。项目自有内容采用[墨影界面署名许可 1.0](LICENSE)，允许免费使用、修改、商用与再分发。带图形界面的衍生版本须在主界面显著标明「基于墨影（Moying） · 原作者 xudaxia666」或等义声明。用户生成的图片和视频无需添加署名。

本项目采用自定义许可。第三方组件按[各自的许可](THIRD-PARTY-NOTICES.md)使用。
