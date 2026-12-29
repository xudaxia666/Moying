//! 安装器的文件事务。新版本从空目录校验，升级仅移走已核实归属的文件。
//! 不扫描个人模型、截图、视频或配置内容。回退时保留安装后的用户数据。
#![windows_subsystem = "windows"]
mod update;
use anyhow::{bail, ensure, Context, Result};
use platform::storage::{hex, is_link, sha256};
use serde::{Deserialize, Serialize};
use std::{
    collections::{BTreeMap, BTreeSet},
    env, fs, io,
    os::windows::fs::OpenOptionsExt,
    path::{Component, Path, PathBuf},
    ptr::null_mut,
};
use windows_sys::Win32::{Storage::FileSystem::*, UI::WindowsAndMessaging::*};
use winreg::{
    enums::{HKEY_CURRENT_USER, KEY_READ, KEY_SET_VALUE},
    RegKey,
};
const APP: &str = "Moying.exe";
const MANIFEST: &str = "Moying.files.json";
const UNINSTALL: &str = "Uninstall-Moying.exe";
const REGISTRY: &str = r"Software\Microsoft\Windows\CurrentVersion\Uninstall\Moying";
const OLD: &str = include_str!("../../../installer/upgrade.sha256");
type List = BTreeMap<String, String>;
#[derive(Serialize, Deserialize)]
struct Backup {
    folder: String,
    previous: List,
    installed: List,
    version: Option<String>,
}
fn safe(name: &str) -> bool {
    if name.contains(['/', ':', '\0']) || name.split('\\').any(|s| s.is_empty() || s.ends_with(['.', ' '])) {
        return false;
    }
    let parts: Vec<_> = Path::new(name).components().collect();
    if !parts.iter().all(|p| matches!(p, Component::Normal(_))) {
        return false;
    }
    match name.split_once('\\') {
        Some(("native", n)) => {
            !n.contains('\\')
                && include_str!("../../../assets/native-lock.txt")
                    .lines()
                    .any(|l| l.split_once("  ").is_some_and(|e| e.1 == n))
        }
        Some(("licenses" | "zh-Hans", n)) => {
            !n.contains('\\') && (n.ends_with(".txt") || n.ends_with(".dll"))
        }
        None => {
            matches!(
                name,
                APP | MANIFEST
                    | UNINSTALL
                    | "LICENSE"
                    | "THIRD-PARTY-NOTICES.md"
                    | "Moying.sig"
                    | "Moying.IndexSetup.exe"
                    | "Moying.Recorder.exe"
                    | "免安装版说明.txt"
            ) || OLD.lines().any(|l| l.rsplit_once(' ').is_some_and(|e| e.0 == name))
        }
        _ => false,
    }
}
fn fingerprint(path: &Path) -> Result<String> {
    Ok(hex(&sha256(path)?))
}
fn ensure_dir(dir: &Path) -> Result<()> {
    ensure!(
        dir.is_absolute() && dir.parent().is_some() && dir.file_name().is_some(),
        "请选择独立的程序目录。"
    );
    ensure!(
        !dir.components().any(|c| matches!(c, Component::CurDir | Component::ParentDir)),
        "安装路径不能包含相对路径。"
    );
    for ancestor in dir.ancestors() {
        if ancestor.try_exists()? {
            let meta = ancestor.symlink_metadata()?;
            ensure!(meta.is_dir() && !is_link(&meta), "安装路径包含链接或文件，未修改。");
        }
    }
    Ok(())
}
fn check_dirs(root: &Path) -> Result<()> {
    ensure_dir(root)?;
    for name in ["native", "licenses", "zh-Hans"] {
        let child = root.join(name);
        if child.try_exists()? {
            ensure_dir(&child)?
        }
    }
    Ok(())
}
fn closed(dir: &Path) -> Result<()> {
    for name in [APP, "Moying.Recorder.exe", "Moying.IndexSetup.exe"] {
        let path = dir.join(name);
        if path.try_exists()? {
            ensure!(!is_link(&path.symlink_metadata()?), "程序入口是链接，已停止。");
            fs::OpenOptions::new()
                .read(true)
                .share_mode(0)
                .open(path)
                .context("墨影正在运行或文件被占用，请先保存并从托盘退出。")?;
        }
    }
    Ok(())
}
fn old_files(dir: &Path) -> Result<List> {
    let mut names: BTreeMap<&str, BTreeSet<&str>> = BTreeMap::new();
    for line in OLD.lines() {
        let (name, hash) = line.rsplit_once(' ').context("旧版指纹无效")?;
        names.entry(name).or_default().insert(hash);
    }
    let mut files = List::new();
    let app = dir.join(APP);
    if !app.try_exists()? {
        return Ok(files);
    }
    if dir.join(MANIFEST).try_exists()? {
        let previous = manifest(dir)?;
        ensure!(
            previous.get(APP) == Some(&fingerprint(&app)?),
            "当前应用和安装清单不匹配，请解压到独立目录。"
        );
        for (name, hash) in previous {
            let p = dir.join(&name);
            if p.is_file() && !is_link(&p.symlink_metadata()?) && fingerprint(&p)? == hash {
                files.insert(name, hash);
            }
        }
        files.insert(MANIFEST.into(), fingerprint(&dir.join(MANIFEST))?);
    } else {
        ensure!(
            names.get(APP).is_some_and(|valid| fingerprint(&app).is_ok_and(|h| valid.contains(h.as_str()))),
            "现有程序无法核实版本，请改用空目录。"
        );
        for (name, known) in names {
            let path = dir.join(name);
            if !path.try_exists()? {
                continue;
            }
            let m = path.symlink_metadata()?;
            if !m.is_file() || is_link(&m) {
                continue;
            }
            let h = fingerprint(&path)?;
            if known.contains(h.as_str()) {
                files.insert(name.to_owned(), h);
            }
        }
    }
    let uninstall = dir.join(UNINSTALL);
    if uninstall.is_file() && !is_link(&uninstall.symlink_metadata()?) {
        files.insert(UNINSTALL.into(), fingerprint(&uninstall)?);
    }
    Ok(files)
}
fn manifest(dir: &Path) -> Result<List> {
    let index = dir.join(MANIFEST);
    ensure!(
        index.is_file() && !is_link(&index.symlink_metadata()?) && index.metadata()?.len() < 512 * 1024,
        "程序清单无效。"
    );
    let list: List = serde_json::from_slice(&fs::read(index)?)?;
    ensure!(
        list.keys().all(|p| safe(p) && p != MANIFEST && p != UNINSTALL) && list.contains_key(APP),
        "包内包含未声明的路径。"
    );
    Ok(list)
}
fn version(dir: &Path) -> Option<String> {
    let key = RegKey::predef(HKEY_CURRENT_USER).open_subkey(REGISTRY).ok()?;
    let location: String = key.get_value("InstallLocation").ok()?;
    if Path::new(&location) != dir {
        return None;
    }
    key.get_value("DisplayVersion").ok()
}
fn move_new(src: &Path, dest: &Path) -> Result<()> {
    fs::create_dir_all(dest.parent().context("无效的文件路径")?)?;
    ensure!(!dest.try_exists()?, "文件已存在，无法恢复。");
    if unsafe { MoveFileW(platform::wide(src).as_ptr(), platform::wide(dest).as_ptr()) } == 0 {
        return Err(platform::last_error().into());
    }
    Ok(())
}
fn copy_new(path: &Path, dest: &Path) -> Result<()> {
    let mut from = fs::File::open(path)?;
    fs::create_dir_all(dest.parent().context("目标目录不存在")?)?;
    let mut to = fs::OpenOptions::new().create_new(true).write(true).open(dest)?;
    if let Err(e) = io::copy(&mut from, &mut to).and_then(|_| to.sync_all()) {
        drop(to);
        let _ = fs::remove_file(dest);
        return Err(e.into());
    }
    Ok(())
}
fn empty_subdirs(dir: &Path) {
    for name in ["licenses", "native", "zh-Hans"] {
        let _ = fs::remove_dir(dir.join(name));
    }
}
fn new_backup(dir: &Path) -> Result<PathBuf> {
    let path =
        dir.parent().context("无效的安装位置")?.join(format!("墨影回退-{}-{}", std::process::id(), unsafe {
            windows_sys::Win32::System::SystemInformation::GetTickCount64()
        }));
    fs::create_dir(&path).context("无法创建独立回退目录，未更新程序。")?;
    Ok(path)
}

fn deploy(source: &Path, target: &Path) -> Result<Option<PathBuf>> {
    deploy_files(source, target, source.join(UNINSTALL).is_file())
}
fn deploy_files(source: &Path, target: &Path, installed: bool) -> Result<Option<PathBuf>> {
    check_dirs(target)?;
    check_dirs(source)?;
    ensure!(
        source != target && !target.starts_with(source) && !source.starts_with(target),
        "安装目标不能位于临时程序目录。"
    );
    let mut incoming = manifest(source)?;
    incoming.insert(MANIFEST.into(), fingerprint(&source.join(MANIFEST))?);
    if installed {
        incoming.insert(UNINSTALL.into(), fingerprint(&source.join(UNINSTALL))?);
    }
    closed(target)?;
    let previous = old_files(target)?;
    let folder =
        target.file_name().unwrap().to_str().context("安装目录不是有效的 Unicode 路径。")?.to_owned();
    for (name, checksum) in &incoming {
        let src = source.join(name);
        ensure!(
            !is_link(&src.symlink_metadata()?) && fingerprint(&src)? == *checksum,
            "发行文件校验失败　{name}"
        );
        ensure!(
            !target.join(name).try_exists()? || previous.contains_key(name),
            "目标存在同名文件，无法确认归属　{name}。请改用空目录。"
        );
    }
    fs::create_dir_all(target)?;
    let backup = if !previous.is_empty() {
        let dir = new_backup(target)?;
        let record = Backup {
            folder,
            previous: previous.clone(),
            installed: incoming.clone(),
            version: version(target),
        };
        fs::write(dir.join("rollback.json"), serde_json::to_vec_pretty(&record)?)?;
        copy_new(&env::current_exe()?, &dir.join("恢复上一版.exe"))?;
        Some(dir)
    } else {
        None
    };
    let mut moved = Vec::new();
    let mut created = Vec::new();
    let ini = target.join("config.ini");
    let mut created_config = None;
    let update = (|| -> Result<()> {
        if let Some(dir) = &backup {
            for (name, sha) in &previous {
                let old = target.join(name);
                ensure!(fingerprint(&old)? == *sha, "升级时文件发生变化。");
                move_new(&old, &dir.join("files").join(name))?;
                moved.push(name);
            }
        }
        // 主入口最后交付，避免新旧组件混用。任何现存用户配置都原样保留。
        if !ini.try_exists()? {
            let defaults = source.join("config.ini");
            ensure!(!is_link(&defaults.symlink_metadata()?), "默认配置不能是链接。");
            let hash = fingerprint(&defaults)?;
            copy_new(&defaults, &ini)?;
            created_config = Some(hash)
        }
        for (name, sha) in incoming
            .iter()
            .filter(|(k, _)| k.as_str() != APP)
            .chain(incoming.iter().filter(|(k, _)| k.as_str() == APP))
        {
            let dest = target.join(name);
            copy_new(&source.join(name), &dest)?;
            created.push(name);
            ensure!(fingerprint(&dest)? == *sha, "安装结果校验失败　{name}");
        }
        Ok(())
    })();
    if let Err(error) = update {
        if created_config.is_some_and(|hash| fingerprint(&ini).is_ok_and(|v| v == hash)) {
            fs::remove_file(&ini)?
        }
        for name in created.into_iter().rev() {
            let path = target.join(name);
            if fingerprint(&path).is_ok_and(|sum| sum == incoming[name]) {
                fs::remove_file(&path)?
            }
        }
        if let Some(dir) = &backup {
            for name in moved.into_iter().rev() {
                move_new(&dir.join("files").join(name), &target.join(name))?
            }
        }
        return Err(error);
    }
    empty_subdirs(target);
    Ok(backup)
}

fn restore(folder: &Path, registry: bool) -> Result<()> {
    ensure_dir(folder)?;
    let data = fs::read(folder.join("rollback.json"))?;
    ensure!(data.len() < 1024 * 1024, "回退清单过大。");
    let record: Backup = serde_json::from_slice(&data)?;
    ensure!(
        matches!(
            Path::new(&record.folder).components().collect::<Vec<_>>().as_slice(),
            [Component::Normal(_)]
        ) && !record.folder.contains(['\\', '/', ':']),
        "目标目录无效。"
    );
    let target = folder.parent().context("回退目录无效。")?.join(&record.folder);
    let saved = folder.join("files");
    check_dirs(&target)?;
    check_dirs(&saved)?;
    closed(&target)?;
    ensure!(
        target != folder && record.previous.contains_key(APP) && record.installed.contains_key(APP),
        "缺少回退程序。"
    );
    for (root, files) in [(&saved, &record.previous), (&target, &record.installed)] {
        for (name, sha) in files {
            ensure!(safe(name), "回退清单含非程序路径。");
            let path = root.join(name);
            ensure!(
                !is_link(&path.symlink_metadata()?) && fingerprint(&path)? == *sha,
                "版本或磁盘内容已变更，未自动回退。"
            );
        }
    }
    for name in record.previous.keys() {
        ensure!(
            record.installed.contains_key(name) || !target.join(name).try_exists()?,
            "旧版文件名已被占用。"
        );
    }
    let next = folder.join("replaced");
    fs::create_dir(&next)?;
    let mut saved_current = Vec::new();
    let mut restored = Vec::new();
    let apply = (|| -> Result<()> {
        for name in record.installed.keys() {
            move_new(&target.join(name), &next.join(name))?;
            saved_current.push(name)
        }
        for name in record.previous.keys() {
            move_new(&saved.join(name), &target.join(name))?;
            restored.push(name)
        }
        if registry {
            if let Some(old) = record.version {
                if let Ok(k) = RegKey::predef(HKEY_CURRENT_USER)
                    .open_subkey_with_flags(REGISTRY, KEY_READ | KEY_SET_VALUE)
                {
                    if k.get_value::<String, _>("InstallLocation").is_ok_and(|s| Path::new(&s) == target) {
                        k.set_value("DisplayVersion", &old)?
                    }
                }
            }
        }
        Ok(())
    })();
    if let Err(e) = apply {
        for name in restored.into_iter().rev() {
            move_new(&target.join(name), &saved.join(name))?
        }
        for name in saved_current.into_iter().rev() {
            move_new(&next.join(name), &target.join(name))?
        }
        empty_subdirs(&next);
        let _ = fs::remove_dir(&next);
        return Err(e);
    }
    empty_subdirs(&target);
    Ok(())
}
fn run() -> Result<()> {
    let dir = platform::exe_dir();
    let args: Vec<_> = env::args_os().skip(1).collect();
    match args.as_slice() {
        [arg, dest] if arg == "--install" => {
            let target = PathBuf::from(dest);
            if let Some(folder) = deploy(&dir.join("Moying"), &target)? {
                println!("{}", folder.display())
            }
        }
        [arg, stage] if arg == "--update" => update::run(&dir.join("Moying"), Path::new(stage))?,
        [] if dir.join("rollback.json").is_file() => {
            if platform::confirm(null_mut(),"墨影 · 恢复上一版","将恢复此备份对应的程序文件，当前设置、离线模型、截图及录屏都会保留。请确认已在托盘退出墨影。"){
                restore(&dir,true)?;
                platform::message(null_mut(),"墨影","已恢复上一版程序文件。",MB_OK);
            }
        }
        _ => bail!("请从墨影安装器或对应版本的回退目录启动。"),
    }
    Ok(())
}
fn main() {
    if let Err(e) = run() {
        if env::args_os().len() == 1 {
            platform::warn(null_mut(), "墨影 · 恢复上一版", &format!("{e:#}"))
        } else {
            eprintln!("{e:#}")
        }
        std::process::exit(1)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn guard() {
        for item in [
            "..\\app.exe",
            "root\\file",
            "config.ini",
            "redaction-rules.json",
            "TranslationModels\\data",
            "native\\..\\data",
            "X:\\bad",
            "//bad",
            "file:stream",
            "",
        ] {
            assert!(!safe(item))
        }
        for item in [APP, "Moying.Recorder.exe", "licenses\\Rust.txt", "native\\tesseract50.dll"] {
            assert!(safe(item))
        }
    }
    pub(super) fn package(source: &Path, which: &[u8]) {
        fs::create_dir_all(source).unwrap();
        fs::write(source.join(APP), which).unwrap();
        fs::write(source.join("config.ini"), b"template").unwrap();
        let list = List::from([(APP.to_owned(), fingerprint(&source.join(APP)).unwrap())]);
        fs::write(source.join(MANIFEST), serde_json::to_vec(&list).unwrap()).unwrap();
    }
    #[test]
    fn fresh_update_revert() {
        let root = platform::storage::temporary(&env::temp_dir(), "upgrade");
        let source = root.join("payload");
        let target = root.join("安装 目录");
        package(&source, b"prior");
        assert!(deploy(&source, &target).unwrap().is_none());
        fs::write(target.join("config.ini"), b"mine").unwrap();
        fs::write(target.join("keep.dll"), b"unknown").unwrap();
        package(&source, b"next");
        let backup = deploy(&source, &target).unwrap().unwrap();
        assert_eq!(fs::read(target.join(APP)).unwrap(), b"next");
        restore(&backup, false).unwrap();
        assert_eq!(fs::read(target.join(APP)).unwrap(), b"prior");
        assert_eq!(fs::read(target.join("config.ini")).unwrap(), b"mine");
        assert_eq!(fs::read(target.join("keep.dll")).unwrap(), b"unknown");
        fs::remove_dir_all(root).unwrap();
    }
    #[test]
    fn busy_unknown_and_corrupt_inputs_leave_the_previous_app_intact() {
        let root = platform::storage::temporary(&env::temp_dir(), "upgrade-guard");
        let source = root.join("payload");
        let target = root.join("copy");
        package(&source, b"prior");
        deploy(&source, &target).unwrap();
        let entry = target.join(APP);
        let open = fs::OpenOptions::new().read(true).share_mode(0).open(&entry).unwrap();
        package(&source, b"next");
        assert!(deploy(&source, &target).is_err());
        drop(open);
        fs::write(source.join(APP), b"corrupt").unwrap();
        assert!(deploy(&source, &target).is_err());
        assert_eq!(fs::read(&entry).unwrap(), b"prior");
        package(&source, b"valid");
        fs::write(&entry, b"unknown").unwrap();
        assert!(deploy(&source, &target).is_err());
        assert_eq!(fs::read(&entry).unwrap(), b"unknown");
        assert!(deploy(&source, &source.join("nested")).is_err());
        fs::remove_dir_all(root).unwrap();
    }
    #[test]
    #[ignore = "需要已验证的两个发行版目录副本"]
    fn upgrade_baseline_if_provided() {
        let baseline = env::var_os("MOYING_TEST_OLD_PAYLOAD").unwrap();
        let source = env::var_os("MOYING_TEST_NEW_PAYLOAD").unwrap();
        let root = platform::storage::temporary(&env::temp_dir(), "migration");
        let target = root.join("Moying");
        let old = PathBuf::from(baseline);
        ensure_dir(&old).unwrap();
        let mut files = vec![];
        for name in OLD.lines().filter_map(|l| l.rsplit_once(' ').map(|v| v.0)).collect::<BTreeSet<_>>() {
            let f = old.join(name);
            if f.is_file() {
                copy_new(&f, &target.join(name)).unwrap();
                files.push(name)
            }
        }
        assert!(files.len() > 180);
        fs::create_dir_all(target.join("TranslationModels")).unwrap();
        let user = [
            "config.ini",
            "config.ini.bak",
            "redaction-rules.json",
            "TranslationModels/fixture.bin",
            "个人.png",
            "自定义.dll",
        ];
        for name in user {
            fs::write(target.join(name), name).unwrap()
        }
        let backup = deploy(Path::new(&source), &target).unwrap().unwrap();
        for name in &files {
            if !Path::new(&source).join(name).exists() {
                assert!(!target.join(name).exists(), "{name}")
            }
        }
        for name in user {
            assert_eq!(fs::read_to_string(target.join(name)).unwrap(), name)
        }
        restore(&backup, false).unwrap();
        for name in files {
            assert_eq!(fingerprint(&target.join(name)).unwrap(), fingerprint(&old.join(name)).unwrap())
        }
        for name in user {
            assert_eq!(fs::read_to_string(target.join(name)).unwrap(), name)
        }
        fs::remove_dir_all(root).unwrap()
    }
}
