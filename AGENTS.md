# 墨影 Windows 开发约定

## 模块与数据

[工作区清单](Cargo.toml) 定义版本、依赖和成员。默认成员是主程序，单独构建它不能覆盖其他进程。先从受影响的操作入口找负责模块。

| 变更 | 入口与联动检查 |
| --- | --- |
| 托盘、热键、编辑窗口 | `apps/moying/src/` 负责实例、窗口和操作编排。热键授权另看 `apps/hotkey/`。核对普通窗口与提权窗口的区别 |
| 截图、标注、长图 | `crates/capture/`、`crates/bitmap/`、`crates/document/` 和 `crates/ui/`。按[截图能力对照](docs/screenshot-parity.md)核对坐标、缩放、裁剪和实际输出 |
| 录屏 | `apps/recorder/` 与 `crates/recording/`。检查录制状态、停止、文件落盘和异常恢复 |
| 文件搜索 | `crates/search/` 管查询、索引与通信协议。`apps/index-service/` 是独立共享服务。协议改动核对新旧客户端与服务兼容 |
| 在线更新 | [主程序](apps/moying/src/update.rs)、[更新库](crates/update/src/lib.rs) 和[部署器](apps/deploy/src/update.rs) 共同负责发现、验证、替换及失败恢复 |

- 怀疑用户配置问题时先区分安装版、免安装版和 `--preview`。临时验收用独立可写目录，保留已有托盘、未保存编辑、正在录制的任务及长期热键授权。预览仍可能占用全局快捷键。
- 普通升级只处理已确认归属的程序文件。沿用安装器自身的检查与回退机制，不额外生成配置备份或旧版副本，不把共享索引服务的安装、修复、卸载并入客户端更新。服务变更要单独验证协议握手和失败恢复。详见[升级说明](docs/upgrade.md)。

## 按范围验证

1. 按 [README](README.md#构建与测试) 使用 Windows x64 MSVC 工具链和现有 `Cargo.lock`。原生组件由 `cargo xtask native` 按 [native-lock.txt](assets/native-lock.txt) 准备，不手改已生成文件。
2. 先检查受影响的 crate。跨进程改动按需运行 `cargo fmt --all --check`、`cargo test --locked --offline --workspace --features qa` 与 `cargo xtask verify`。涉及截图、录屏、热键或多屏时，分别说明自动检查和真实桌面上核验的场景。
3. 日常制品用 `cargo xtask package --dev --verify` 和 `cargo xtask audit --dev`。正式制品用 `cargo xtask package --verify` 和 `cargo xtask audit`，依赖已有发布身份，缺失时停止签名。打包、安装和公开发布是三个独立动作。
4. 更新验收核对同次构建的安装包、独立签名、免安装包及两个摘要与版本标签的对应关系。拒绝错误版本、损坏或缺签的包。只有实际走完旧版检查、下载、替换与重启后才能报告跨版本升级通过。
