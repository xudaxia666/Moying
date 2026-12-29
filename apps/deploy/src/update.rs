//! 安装器已在自己的临时目录解包。先让仍在运行的旧版确认退出，再替换程序。
//! 免安装副本不创建卸载项、快捷方式或启动项。已安装副本只更新自己的版本登记。
use super::*;
use moying_update::{stage_name, verify_host, VERSION};
use std::{
    process::{Command, Stdio},
    thread,
    time::{Duration, Instant},
};

fn preflight(source: &Path, stage: &Path) -> Result<(PathBuf, bool)> {
    ensure!(stage.file_name().and_then(|s| s.to_str()).is_some_and(stage_name), "更新暂存目录无效。");
    ensure_dir(stage)?;
    let target = stage.parent().context("未找到更新目标")?;
    check_dirs(target)?;
    check_dirs(source)?;
    verify_host(target)?;
    verify_host(source)?;
    ensure!(target.join(MANIFEST).is_file(), "当前程序清单缺失。");
    let old = old_files(target)?;
    let installed = version(target).is_some();
    ensure!(
        installed == old.contains_key(UNINSTALL) && installed == target.join(UNINSTALL).try_exists()?,
        "安装登记与卸载程序不一致，请使用完整安装包修复。"
    );
    if installed {
        ensure!(source.join(UNINSTALL).is_file(), "未找到新版卸载程序。");
    }
    for (name, hash) in manifest(source)? {
        let file = source.join(&name);
        ensure!(!is_link(&file.symlink_metadata()?) && fingerprint(&file)? == hash, "更新来源不完整。");
        ensure!(!target.join(&name).try_exists()? || old.contains_key(&name), "存在未识别的同名文件。");
    }
    Ok((target.to_owned(), installed))
}

fn authorize(stage: &Path) -> Result<()> {
    let ready = stage.join("ready");
    let apply = stage.join("apply");
    ensure!(!apply.try_exists()?, "更新请求已经失效。");
    fs::File::create_new(&ready)?;
    let start = Instant::now();
    // 旧版只能通过原子改名同意安装。取消、退出和超时都不会把文件占用当作授权。
    while ready.try_exists()? {
        if start.elapsed() > Duration::from_secs(45) && fs::remove_file(&ready).is_ok() {
            bail!("等待更新授权超时。");
        }
        thread::sleep(Duration::from_millis(100));
    }
    fs::remove_file(apply).context("更新已取消。")?;
    Ok(())
}

fn wait_closed(target: &Path) -> Result<()> {
    let start = Instant::now();
    loop {
        // 等待主进程和同路径的 OCR、翻译进程释放映像，绝不强制终止它们。
        let result = fs::OpenOptions::new().write(true).share_mode(0).open(target.join(APP));
        if result.is_ok() || start.elapsed() >= Duration::from_secs(30) {
            result.context("旧程序仍在使用中，本次未更新。")?;
            return Ok(());
        }
        thread::sleep(Duration::from_millis(150));
    }
}

fn apply(source: &Path, target: &Path, installed: bool, start: impl FnOnce() -> Result<()>) -> Result<()> {
    wait_closed(target)?;
    ensure!(
        installed == target.join(UNINSTALL).try_exists()? && installed == version(target).is_some(),
        "正在更新的安装位置已变化。"
    );
    let backup = deploy_files(source, target, installed)?.context("缺少原程序备份。")?;
    let finish = || -> Result<()> {
        if installed {
            let reg = RegKey::predef(HKEY_CURRENT_USER)
                .open_subkey_with_flags(REGISTRY, KEY_READ | KEY_SET_VALUE)?;
            ensure!(Path::new(&reg.get_value::<String, _>("InstallLocation")?) == target, "安装位置已变化。");
            reg.set_value("DisplayVersion", &VERSION)?;
        }
        start()
    };
    if let Err(error) = finish() {
        restore(&backup, installed).context("更新未完成，请检查回退目录。")?;
        return Err(error).context("新版未能启动，已恢复原版本。");
    }
    Ok(())
}

pub(super) fn run(source: &Path, stage: &Path) -> Result<()> {
    let (target, installed) = preflight(source, stage)?;
    authorize(stage)?;
    let launch = || -> Result<()> {
        verify_host(&target)?;
        Command::new(target.join(APP))
            .current_dir(platform::child_dir(&target))
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .arg("--after-update")
            .arg(stage.file_name().unwrap())
            .spawn()?;
        Ok(())
    };
    if let Err(error) = apply(source, &target, installed, launch) {
        let _ = launch();
        platform::warn(null_mut(), "墨影 · 更新未完成", &format!("{error:#}"));
        return Err(error);
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn portable_update_keeps_user_files_and_rolls_back_launch_failure() {
        for failed in [false, true] {
            let root = platform::storage::temporary(&env::temp_dir(), "portable");
            let source = root.join("source");
            let target = root.join("免安装 测试");
            crate::tests::package(&source, b"new");
            fs::write(source.join(UNINSTALL), b"installer only").unwrap();
            crate::tests::package(&target, b"old");
            let items = [
                "config.ini",
                "config.ini.bak",
                "redaction-rules.json",
                "图片.png",
                "TranslationModels/model.bin",
            ];
            fs::create_dir(target.join("TranslationModels")).unwrap();
            for item in items {
                fs::write(target.join(item), item).unwrap();
            }
            let result = apply(&source, &target, false, || {
                assert_eq!(fs::read(target.join(APP)).unwrap(), b"new");
                ensure!(!failed, "模拟启动失败");
                Ok(())
            });
            assert_eq!(result.is_err(), failed);
            assert_eq!(fs::read(target.join(APP)).unwrap(), if failed { b"old" } else { b"new" });
            assert!(!target.join(UNINSTALL).exists());
            for item in items {
                assert_eq!(fs::read(target.join(item)).unwrap(), item.as_bytes());
            }
            fs::remove_dir_all(root).unwrap();
        }
    }
    #[test]
    fn installed_update_replaces_uninstaller_and_can_restore_it() {
        let root = platform::storage::temporary(&env::temp_dir(), "installed");
        let source = root.join("source");
        let target = root.join("安装 测试");
        for (dir, marker) in [(&source, "new"), (&target, "old")] {
            crate::tests::package(dir, marker.as_bytes());
            fs::write(dir.join(UNINSTALL), marker).unwrap();
        }
        let backup = deploy_files(&source, &target, true).unwrap().unwrap();
        assert_eq!(fs::read(target.join(UNINSTALL)).unwrap(), b"new");
        restore(&backup, false).unwrap();
        assert_eq!(fs::read(target.join(UNINSTALL)).unwrap(), b"old");
        fs::remove_dir_all(root).unwrap();
    }
    #[test]
    fn consent_must_be_explicit() {
        for commit in [false, true] {
            let dir = platform::storage::temporary(&env::temp_dir(), "update");
            fs::create_dir(&dir).unwrap();
            let path = dir.clone();
            let worker = thread::spawn(move || authorize(&path));
            let ready = dir.join("ready");
            for _ in 0..200 {
                if ready.is_file() {
                    break;
                }
                thread::sleep(Duration::from_millis(10));
            }
            if commit {
                fs::rename(ready, dir.join("apply")).unwrap();
            } else {
                fs::remove_file(ready).unwrap();
            }
            assert_eq!(worker.join().unwrap().is_ok(), commit);
            fs::remove_dir(dir).unwrap();
        }
    }
}
