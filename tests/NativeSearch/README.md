# 墨影原生文件检索原型

保留 .NET 主程序。这个独立项目用 WinForms 测试窗口和 Rust 动态库验证查询、分页与更新的成本。它不会注册快捷键、安装服务，也没有加入墨影的打包流程。两次实测见[本机索引对照报告](../../docs/native-search-benchmark.md)。

## 运行

在 Windows x64 下使用 PowerShell 7.4 或更高版本、.NET 10 SDK、Rust stable MSVC 和 MSVC 链接器。在项目根目录以日常使用墨影的 Windows 用户运行。先用墨影的文件搜索完成一次索引。预留约 1 GiB 临时空间，规模随路径长度和条目数变化。

```powershell
.\tests\NativeSearch\Compare.ps1 -InstallDir "$env:LOCALAPPDATA\Programs\Moying" -EverythingZip "$env:USERPROFILE\Downloads\Everything-1.4.1.1032.x64.zip" -Rounds 20
```

对照脚本使用[官方便携版](https://www.voidtools.com/downloads/)，校验压缩包 SHA-256、程序签名和可执行文件 SHA-256。其他版本需要重新核对校验值及查询窗口契约。Rust 依赖锁定在 Cargo.lock。本地已缓存依赖时也可以单独执行离线测试。

```powershell
cargo test --manifest-path SearchEngine/Cargo.toml --release --locked --offline
cargo build --manifest-path SearchEngine/Cargo.toml --release --locked --offline
dotnet build tests/NativeSearch/NativeSearch.csproj -c Release
.\tests\NativeSearch\bin\Release\net10.0-windows\NativeSearch.exe selftest
```

## 数据与隔离

1. `Snapshot.cs` 通过安装路径定位现有的按用户隔离的缓存，复用主程序的卷识别、排除目录、快照反序列化和逐级列举权限检查。只测有已匹配缓存的本机固定卷，任一选定卷缺少有效数据会终止。快照保留已有文件名、路径、文件或目录标志和 UTC 修改时间，源文件正文不参与。
2. 从同一次读取生成临时二进制快照和 [Everything 离线文件清单](https://www.voidtools.com/support/everything/file_lists/)。两份文件仅在当前用户私有的临时目录里。对照使用[独立实例和配置](https://www.voidtools.com/support/everything/command_line_options/)，关闭启动更新检查、自动收录其他磁盘及历史记录。脚本退出时在 `finally` 中核对路径并清理。运行期间请勿将临时目录或清单发给其他人。
3. `verify` 将所有条目分页回传给 .NET，核对路径、大小写、名称、类型和修改时间。另对 19 组搜索逐行比较 C# 与 Rust 的命中顺序和两阶段计数。Everything 单独按命中数对照。统计输出中的 q0 至 q7 对应 `Program.Cases` 的固定查询词。
4. `native-ui` 和 `managed-ui` 各自启动独立的测试窗口。`everything` 使用独立便携进程。以查询框收到文本至结果列表达到目标行数并响应消息为计时边界。固定种子打乱顺序，预热 3 轮后正式采样。相邻查询命中数相同时，先执行一次不计时的过渡查询，避免把旧列表当成新结果。
5. `native` 和 `managed` 用无窗口进程测引擎、首 64 条及模拟更新。加载后统一做一次 GC，测量期间不主动回收。两端的更新都从已取得的目录内容开始，跳过文件系统枚举，按同样顺序修改副本中的时间戳，不改变本机文件。

## 调用与实现

Rust 代码已迁入仓库根目录的 [SearchEngine](../../SearchEngine)。下面说明独立对照程序使用的原型接口。正式窗口通过独立的卷存储与查询句柄工作，另有缓存、权限和开关回归。

- `Engines.cs` 的 `Native` 持有安全句柄，调用 `my_create / my_set / my_search / my_page / my_destroy`。`my_ids` 仅用于校验。一个句柄按序使用，搜索或成功替换块后旧结果失效。禁止对同一实例并发读取和写入。
- `src/index.rs` 按 512 个目录分块。名称和路径分别存成连续 UTF-8 数据，偏移量在块内计数。英文大小写由位标记复原，其他有变换的字符保留原文。类型和时间继续沿用墨影的 64 位字段。先完整校验新块再替换，失败时旧结果仍可使用。
- `src/query.rs` 最多使用 4 个线程，按原顺序合并结果。单词查询扫描连续字节，组合词通过位图求交。路径与名称命中分开计数，名称优先且不重复。空查询直接按目录和块长度分页。
- `src/bridge.rs` 通过 C ABI 提供调用，调用方负责缓冲区与句柄有效性，返回负值表示失败。只回传请求页的字符串，不在 .NET 同时保留全量 Rust 结果。

## 接入前的边界

当前版本验证了离线查询和已有目录块替换。正式接入仍需处理文件系统通知与 USN 游标、目录插入删除及跨块迁移、权限撤销、取消与并发读取、旧查询失效、DLL 加载失败时回退及长期运行占用。Unicode 大小写折叠只处理单字符映射，尚未证明覆盖 .NET 所有语言边界。生产入口仍应在打开或复制前重新校验用户权限和路径。
