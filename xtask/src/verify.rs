//! 只运行由当前工作树构建的验收程序。真实用户配置、真实剪贴板、桌面内容和声音设备均不参与。
use anyhow::{bail, ensure, Context, Result};
use std::{
    env, fs,
    os::windows::process::CommandExt,
    path::{Path, PathBuf},
    process::Command,
    time::{Instant, SystemTime, UNIX_EPOCH},
};

fn execute(name: &str, cmd: &mut Command) -> Result<()> {
    let start = Instant::now();
    let result = cmd.creation_flags(0x08000000).output()?;
    ensure!(
        result.status.success(),
        "{name} 未通过　{} {}",
        result.status,
        String::from_utf8_lossy(&result.stderr)
    );
    println!("通过 {name}，耗时 {:.2} 秒", start.elapsed().as_secs_f64());
    Ok(())
}
pub fn run(root: &Path, flags: &[String]) -> Result<()> {
    let mut models = None;
    let mut window = false;
    let mut system = false;
    let mut args = flags.iter();
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--models" => models = Some(std::path::absolute(args.next().context("需要已安装的模型目录")?)?),
            "--window" => window = true,
            "--system-ocr" => system = true,
            _ => bail!("未知验收参数 {arg}"),
        }
    }
    let folder = root.join("target/release");
    let dir = root.join("artifacts").join("qa").join(format!(
        "run-{}-{}",
        SystemTime::now().duration_since(UNIX_EPOCH)?.as_secs(),
        std::process::id()
    ));
    fs::create_dir_all(&dir)?;
    let status = Command::new(env::var_os("CARGO").unwrap_or_else(|| "cargo".into()))
        .args([
            "build",
            "--release",
            "--locked",
            "--offline",
            "--features",
            "qa",
            "-p",
            "moying",
            "-p",
            "moying-recorder",
        ])
        .status()?;
    ensure!(status.success(), "验收构建失败");
    crate::native::prepare(&folder)?;
    let suite = |name: &str, mode: &str, extra: Option<&Path>| -> Result<()> {
        let out = dir.join(name);
        let mut cmd = Command::new(folder.join("Moying.exe"));
        cmd.arg("--verify").arg(&out);
        if !mode.is_empty() {
            cmd.arg(mode);
        }
        if let Some(path) = extra {
            cmd.arg(path);
        }
        execute(name, &mut cmd)?;
        ensure!(fs::read_to_string(out.join("check.txt"))? == "Ok(())", "{name} 未产生验收记录");
        Ok(())
    };
    suite("screenshot", "", None)?;
    for action in [
        "windows",
        "scales",
        "updates",
        "annotation",
        "pin",
        "history",
        "history-scroll",
        "privacy",
        "ocr",
        "online",
        "words",
        "search",
        "long",
        "limits",
        "scroll",
    ] {
        suite(action, action, None)?;
    }
    if let Some(m) = &models {
        suite("translation", "translation", Some(m))?;
        suite("translated", "words", Some(m))?;
    }
    let record = |name: &str, real: bool| -> Result<PathBuf> {
        let out = dir.join(name);
        let mut cmd = Command::new(folder.join("moying-recorder.exe"));
        cmd.arg(&out).arg("--verify");
        if real {
            cmd.arg("window");
        }
        execute(name, &mut cmd)?;
        Ok(out)
    };
    let videos = record("recording", false)?;
    let list = fs::read_to_string(videos.join("output.txt"))?;
    ensure!(list.lines().count() == 3, "录屏帧率样本不完整");
    suite("bar", "bar", Some(&videos.join(list.lines().next().unwrap())))?;
    if window {
        record("window", true)?;
    }
    if system {
        suite("seams", "ocr-seam", None)?;
        suite("engines", "engines", None)?;
    }
    fs::write(
        dir.join("completed.txt"),
        format!("models={}\nwindow={window}\nsystem-ocr={system}\n", models.is_some()),
    )?;
    println!("验收目录 {}", dir.display());
    Ok(())
}
