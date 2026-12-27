墨影 Windows x64 免安装版

1. 将整个 Moying 文件夹解压到当前用户可写的位置，运行 Moying.exe。不要在压缩包内直接启动。
2. 已含 .NET 10 桌面运行时及所需的 x64 VC++ 运行库。部分 Windows N / KN 系统录屏需要媒体功能包。
3. 同一登录会话只运行一份墨影。若安装版正在运行，请先从托盘退出，再打开免安装版。
4. config.ini 位于程序目录。升级请先退出，解压到空目录，按需迁移原 config.ini、TranslationModels 和自定义打码规则 redaction-rules.json。
5. 搜索索引位于 %LOCALAPPDATA%\Moying\Search，按程序路径隔离。关闭文件搜索可释放内存，开关在通用设置的启动与托盘分组。
6. 使用普通索引无需安装服务。只有主动开启 NTFS 加速并确认授权时才会安装索引服务。
7. 需要在管理员窗口截图时，在「通用设置 → 快捷键」开启自动启用并保存。旧版已开启的用户点「立即授权」。授权后日常启动不再询问，删除便携版前可在原位置撤销授权。请保留随包的 Moying.sig。

说明与更新 https://github.com/xudaxia666/Moying
