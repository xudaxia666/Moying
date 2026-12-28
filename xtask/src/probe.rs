//! 从新解压的独立目录实测托盘就绪、键位注册、内存及退出。只操作这里创建的进程。
use crate::hash;
use anyhow::{bail, ensure, Context, Result};
use std::{
    fs,
    os::windows::{io::AsRawHandle, process::CommandExt},
    path::Path,
    process::{Child, Command},
    ptr::null_mut,
    thread,
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Foundation::*,
    System::ProcessStatus::*,
    UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
};
fn utf16(s: &[u16]) -> String {
    String::from_utf16_lossy(s.split(|v| *v == 0).next().unwrap_or(&[]))
}
fn window(pid: u32) -> Option<(HWND, u32)> {
    struct Context {
        pid: u32,
        window: HWND,
        tid: u32,
    }
    unsafe extern "system" fn visit(h: HWND, ctx: isize) -> i32 {
        let ctx = &mut *(ctx as *mut Context);
        let mut id = 0;
        let tid = GetWindowThreadProcessId(h, &mut id);
        if id != ctx.pid {
            return 1;
        }
        let mut name = [0; 128];
        GetClassNameW(h, name.as_mut_ptr(), 128);
        if utf16(&name) == "Moying.Native.Window.2" {
            ctx.tid = tid;
            ctx.window = h;
            return 0;
        }
        1
    }
    let mut ctx = Context { pid, window: null_mut(), tid: 0 };
    unsafe {
        EnumWindows(Some(visit), (&mut ctx as *mut Context) as _);
    }
    (ctx.tid != 0).then_some((ctx.window, ctx.tid))
}
fn free_key() -> Result<bool> {
    unsafe {
        if RegisterHotKey(null_mut(), 0x3186, MOD_CONTROL | MOD_ALT | MOD_SHIFT | MOD_NOREPEAT, VK_F24 as _)
            == 0
        {
            ensure!(GetLastError() == ERROR_HOTKEY_ALREADY_REGISTERED, "无法验证测试键位。");
            return Ok(false);
        }
        ensure!(UnregisterHotKey(null_mut(), 0x3186) != 0, "无法释放测试键位。")
    }
    Ok(true)
}
/// 仅使用已由本次验收创建并持有的进程句柄。获取模块基本名以支持长安装路径。
fn read_modules(child: &Child) -> Result<Vec<String>> {
    let h = child.as_raw_handle();
    let mut modules = vec![null_mut(); 128];
    unsafe {
        loop {
            let mut required = 0u32;
            let size = std::mem::size_of_val(modules.as_slice()) as u32;
            if K32EnumProcessModules(h, modules.as_mut_ptr(), size, &mut required) == 0 {
                return Err(platform::last_error()).context("读取测试模块失败");
            }
            let count = required as usize / size_of::<HMODULE>();
            ensure!(count > 0 && count <= 16384, "模块数量异常");
            if count > modules.len() {
                modules.resize(count + 16, null_mut());
                continue;
            }
            let mut result = Vec::new();
            for &module in &modules[..count] {
                let mut name = [0u16; 1024];
                let n = K32GetModuleBaseNameW(h, module, name.as_mut_ptr(), name.len() as u32);
                ensure!(n > 0 && (n as usize) < name.len(), "未能核对测试进程模块名。");
                result.push(utf16(&name[..n as usize]).to_ascii_lowercase())
            }
            return Ok(result);
        }
    }
}
fn quit(child: &mut Child) -> Result<()> {
    if child.try_wait()?.is_none() {
        let (h, tid) = window(child.id()).context("没有找到隔离测试进程。")?;
        ensure!(unsafe { IsWindowVisible(h) } == 0, "测试实例已切至前台，未自动关闭。");
        ensure!(unsafe { PostThreadMessageW(tid, WM_QUIT, 0, 0) } != 0, "未能通知测试实例退出。");
        let time = Instant::now();
        while child.try_wait()?.is_none() {
            ensure!(time.elapsed() < Duration::from_secs(8), "测试实例未响应关闭请求");
            thread::sleep(Duration::from_millis(15));
        }
    }
    Ok(())
}
fn start(exe: &Path) -> Result<Child> {
    Ok(Command::new(exe)
        .args(["--preview", "--tray"])
        .current_dir(platform::child_dir(exe.parent().unwrap()))
        .creation_flags(0x08000000)
        .spawn()?)
}
fn once(exe: &Path, round: usize) -> Result<String> {
    ensure!(free_key()?, "隔离测试键 Ctrl+Alt+Shift+F24 正被其他程序使用。");
    let start_at = Instant::now();
    let mut p = start(exe)?;
    let result = (|| -> Result<String> {
        let handle = p.as_raw_handle();
        let h = loop {
            if let Some(code) = p.try_wait()? {
                bail!("测试实例意外退出，请确认未运行另一份预览。{code}")
            }
            if let Some((h, _)) = window(p.id()) {
                break h;
            }
            ensure!(start_at.elapsed() < Duration::from_secs(6), "托盘初始化超时");
            thread::sleep(Duration::from_millis(2))
        };
        ensure!(
            unsafe { SendMessageTimeoutW(h, WM_NULL, 0, 0, SMTO_ABORTIFHUNG, 6000, &mut 0) } != 0,
            "窗口未响应"
        );
        ensure!(unsafe { IsWindowVisible(h) } == 0, "托盘启动不应显示主窗口");
        ensure!(!free_key()?, "热键没有注册成功");
        let elapsed = start_at.elapsed().as_secs_f64() * 1000.;
        if round == 0 {
            let mut next = start(exe)?;
            let t = Instant::now();
            while next.try_wait()?.is_none() {
                ensure!(t.elapsed() < Duration::from_secs(5), "第二份托盘没有退出");
                thread::sleep(Duration::from_millis(20));
            }
            ensure!(p.try_wait()?.is_none() && unsafe { IsWindowVisible(h) } == 0, "托盘单实例行为异常");
        }
        thread::sleep(Duration::from_millis(450));
        let mut counters = PROCESS_MEMORY_COUNTERS_EX::default();
        let n = size_of_val(&counters);
        ensure!(
            unsafe {
                GetProcessMemoryInfo(
                    handle,
                    (&mut counters as *mut PROCESS_MEMORY_COUNTERS_EX).cast(),
                    n as u32,
                )
            } != 0,
            "读取测试实例内存失败。"
        );
        let modules = read_modules(&p)?;
        for m in &modules {
            ensure!(
                ![
                    "mscoree.dll",
                    "coreclr.dll",
                    "clrjit.dll",
                    "hostfxr.dll",
                    "hostpolicy.dll",
                    "webview2loader.dll"
                ]
                .contains(&m.as_str()),
                "加载了非预期运行时 {m}"
            )
        }
        ensure!(
            !modules.iter().any(|v| v == "bergamot.dll" || v == "tesseract50.dll"),
            "启动时不应加载大型模型。"
        );
        Ok(format!(
            "{round},{elapsed:.2},{:.2},{:.2},{}\n",
            counters.PrivateUsage as f64 / 1048576.,
            counters.WorkingSetSize as f64 / 1048576.,
            modules.len()
        ))
    })();
    quit(&mut p)?;
    ensure!(free_key()?, "隔离测试退出后未释放键位。");
    result
}
pub fn run(zip: &Path, models: Option<&Path>) -> Result<()> {
    let base = fs::canonicalize("artifacts")?.join("qa");
    fs::create_dir_all(&base)?;
    let temp = base.join(format!("smoke-{}", std::process::id()));
    fs::create_dir(&temp)?;
    let expected = fs::read_to_string(
        zip.with_file_name(format!("{}.sha256", zip.file_name().unwrap().to_string_lossy())),
    )?;
    ensure!(
        hash(zip)?.eq_ignore_ascii_case(expected.split_whitespace().next().unwrap_or("")),
        "发行物校验失败"
    );
    zip::ZipArchive::new(fs::File::open(zip)?)?.extract(&temp)?;
    let app = temp.join("Moying");
    let ini = app.join("PreviewData/config.ini");
    fs::create_dir(ini.parent().unwrap())?;
    fs::write(&ini,"[General]\r\nRunTip=false\r\nEnableHotKey=true\r\nHotKey=Ctrl+Alt+Shift+F24\r\n[Recording]\r\nHotKey=\r\nPauseHotKey=\r\n[FileSearch]\r\nEnabled=false\r\n")?;
    let mut text = "round,hotkey_ready_ms,private_mib,working_mib,modules\n".to_owned();
    for i in 0..7 {
        let line = once(&app.join("Moying.exe"), i)?;
        print!("{line}");
        text.push_str(&line);
        fs::write(base.join("tray.csv"), &text)?;
    }
    let result = (|| -> Result<String> {
        let mut report = String::new();
        for (name, copy) in [
            ("普通路径", app.clone()),
            ("中文和空格", temp.join("中文 程序目录").join("Moying")),
            ("长路径", temp.join("路径验证".repeat(32)).join("带空格 文件夹".repeat(19)).join("Moying")),
        ] {
            if copy != app {
                let parent = copy.parent().unwrap();
                ensure!(parent.starts_with(&temp) && !parent.exists(), "临时目录错误");
                zip::ZipArchive::new(fs::File::open(zip)?)?.extract(parent)?;
            }
            report.push_str(&format!("{name} · 路径长度 {}\n", platform::wide(&copy).len() - 1));
            let local = copy.join("TranslationModels");
            let root = match (name, models) {
                ("普通路径", dir) => dir,
                ("中文和空格" | "长路径", Some(m)) => {
                    // 只复制经清单检查的英中资源，测试结束回收临时副本，不修改用户已有模型。
                    fs::create_dir(&local)?;
                    let config: serde_json::Value =
                        serde_json::from_str(include_str!("../../assets/translation-models.json"))?;
                    for asset in config["en_zh-Hans"].as_array().context("模型清单无效")? {
                        let digest = asset["Sha256"].as_str().context("缺少模型摘要")?;
                        let ext = asset["File"].as_str().unwrap().rsplit_once('.').unwrap().1;
                        let file = format!("{digest}.{ext}");
                        let from = m.join(&file);
                        ensure!(hash(&from)?.eq_ignore_ascii_case(digest), "源模型校验失败");
                        fs::copy(from, local.join(file))?;
                    }
                    Some(local.as_path())
                }
                _ => None,
            };
            report.push_str(
                &exercise_workers(&copy.join("Moying.exe"), root)
                    .with_context(|| format!("{name} 引擎回归"))?,
            );
        }
        Ok(report)
    })();
    ensure!(
        temp.parent() == Some(&base) && !temp.is_symlink() && temp.canonicalize()? == temp,
        "临时目录已改变。"
    );
    fs::remove_dir_all(temp)?;
    let checks = result?;
    fs::write(base.join("engines.txt"), &checks)?;
    print!("{checks}");
    Ok(())
}

/// 由真实发行 ZIP 直接启动工作进程，通过与主程序相同的匿名管道交换合成样本。
fn exchange(exe: &Path, mode: &str, packet: &[u8]) -> Result<(Vec<u8>, Vec<String>)> {
    use std::{
        io::{Read, Write},
        process::Stdio,
    };
    let mut process = Command::new(exe)
        .arg(mode)
        .current_dir(platform::child_dir(exe.parent().unwrap()))
        .creation_flags(0x08000000)
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .spawn()?;
    let result = (|| -> Result<_> {
        let writer = process.stdin.as_mut().unwrap();
        writer.write_all(&(packet.len() as u32).to_le_bytes())?;
        writer.write_all(packet)?;
        writer.flush()?;
        let output = process.stdout.as_mut().unwrap();
        let mut len = [0; 4];
        output.read_exact(&mut len)?;
        let len = u32::from_le_bytes(len) as usize;
        ensure!((1..=4 * 1024 * 1024).contains(&len), "工作进程应答过大");
        let mut data = vec![0; len];
        output.read_exact(&mut data)?;
        ensure!(data[0] == 0, "本机引擎未完成处理 {mode}　{}", String::from_utf8_lossy(&data[1..]));
        let modules = read_modules(&process)?;
        ensure!(
            !modules.iter().any(|v| matches!(
                v.as_str(),
                "coreclr.dll" | "clr.dll" | "hostfxr.dll" | "hostpolicy.dll" | "webview2loader.dll"
            )),
            "工作进程出现非预期运行时"
        );
        Ok((data[1..].to_owned(), modules))
    })();
    drop(process.stdin.take());
    if result.is_err() {
        let _ = process.kill();
    }
    let status = process.wait()?;
    let value = result?;
    ensure!(status.success(), "工作进程退出异常");
    Ok(value)
}
fn exercise_workers(exe: &Path, models: Option<&Path>) -> Result<String> {
    use serde_json::{json, Value};
    let _com = platform::Apartment::mta()?;
    let image = platform::pixels::decode(include_bytes!("../../tests/fixtures/english-200.png"), 0)?;
    let mut report = String::new();
    for flags in [1, 5] {
        let mut packet = vec![flags];
        packet.extend(image.width().to_le_bytes());
        packet.extend(image.height().to_le_bytes());
        packet.extend_from_slice(image.bytes());
        let (data, modules) = exchange(exe, "--ocr-local", &packet)?;
        let ocr: Value = serde_json::from_slice(&data)?;
        let label = ocr["provider"].as_str().unwrap_or_default();
        let line = &ocr["lines"][0];
        ensure!(
            line["text"] == "The meeting starts at nine tomorrow."
                && line["words"].as_array().is_some_and(|v| !v.is_empty()),
            "识别未返回期望的文字和词框"
        );
        let tesseract = modules.iter().any(|s| s == "tesseract50.dll");
        ensure!(tesseract == (label == "Tesseract") && (flags != 5 || tesseract), "OCR 工作进程模块不符");
        ensure!(!modules.iter().any(|s| s == "bergamot.dll"), "OCR 不应装载翻译引擎");
        report.push_str(&format!("ZIP OCR · {label} · {} 个模块，未发现托管运行时。\n", modules.len()));
    }
    if let Some(root) = models {
        let root = std::path::absolute(root)?;
        let config: Value = serde_json::from_str(include_str!("../../assets/translation-models.json"))?;
        let mut pack = vec![];
        for asset in config["en_zh-Hans"].as_array().context("缺少英中清单")? {
            let expected = asset["Sha256"].as_str().context("模型清单指纹缺失")?;
            let ext = asset["File"].as_str().unwrap().rsplit_once('.').unwrap().1;
            let path = root.join(format!("{expected}.{ext}"));
            ensure!(hash(&path)?.eq_ignore_ascii_case(expected), "目标模型与清单不符");
            pack.push(json!([asset["Kind"], path]))
        }
        let packet = serde_json::to_vec(&json!([[pack], "The meeting starts at nine tomorrow."]))?;
        let (data, modules) = exchange(exe, "--translate-local", &packet)?;
        let value = String::from_utf8(data)?;
        ensure!(
            value.contains("会议")
                && value.contains("明天")
                && modules.iter().any(|s| s == "bergamot.dll")
                && !modules.iter().any(|s| s == "tesseract50.dll"),
            "离线翻译组件或返回值不符"
        );
        report.push_str(&format!("ZIP 离线翻译 · Bergamot · {} 个模块，未发现托管运行时。\n", modules.len()));
    }
    Ok(report)
}
