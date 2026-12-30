use crate::index::fold;
use anyhow::{ensure, Context, Result};
use platform::{
    security::owned,
    storage::{atomic_write, hex, is_link},
    string, wide,
};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::{
    collections::HashSet,
    fs::{self, OpenOptions},
    io::Write,
    os::windows::io::AsRawHandle,
    path::{Path, PathBuf},
    ptr::{null, null_mut},
    sync::Mutex,
};
use windows_sys::Win32::{Storage::FileSystem::*, System::IO::DeviceIoControl, UI::Shell::*};

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Volume {
    pub root: String,
    pub id: String,
    pub portable: bool,
    pub ntfs: bool,
}
pub fn guid(id: &str) -> bool {
    id.len() == 32 && id.bytes().all(|v| v.is_ascii_hexdigit())
}
impl Volume {
    pub fn connected() -> Vec<Self> {
        let letters = unsafe { GetLogicalDrives() };
        (b'A'..=b'Z').filter(|v| letters & (1 << (v - b'A')) != 0).filter_map(Self::at).collect()
    }
    pub fn at(letter: u8) -> Option<Self> {
        if !letter.is_ascii_uppercase() {
            return None;
        }
        let root = format!("{}:\\", letter as char);
        let r = wide(&root);
        unsafe {
            let kind = GetDriveTypeW(r.as_ptr());
            if !matches!(kind, 2 | 3) {
                return None;
            }
            let mut volume = [0; 64];
            if GetVolumeNameForVolumeMountPointW(r.as_ptr(), volume.as_mut_ptr(), 64) == 0 {
                return None;
            }
            let id = string(&volume).get(11..47)?.replace('-', "").to_ascii_lowercase();
            if !guid(&id) {
                return None;
            }
            let mut file_system = [0; 64];
            if GetVolumeInformationW(
                r.as_ptr(),
                null_mut(),
                0,
                null_mut(),
                null_mut(),
                null_mut(),
                file_system.as_mut_ptr(),
                64,
            ) == 0
            {
                return None;
            }
            let portable = kind == 2 || external(&root);
            Some(Self { root, id, portable, ntfs: string(&file_system).eq_ignore_ascii_case("NTFS") })
        }
    }
    pub(crate) fn header(&self, opt: &Options) -> String {
        format!("{}\0{}\0{}", self.root, self.id, opt.paths().join("|"))
    }
}
unsafe fn external(root: &str) -> bool {
    let Ok(dev) = owned(CreateFileW(
        wide(format!(r"\\.\{}", &root[..2])).as_ptr(),
        0,
        7,
        null(),
        OPEN_EXISTING,
        0,
        null_mut(),
    )) else {
        return false;
    };
    let mut data = [0u8; 1024];
    let mut n = 0;
    DeviceIoControl(
        dev.as_raw_handle(),
        0x2d1400,
        [0u8; 12].as_ptr().cast(),
        12,
        data.as_mut_ptr().cast(),
        1024,
        &mut n,
        null_mut(),
    ) != 0
        && n >= 32
        && (data[10] != 0 || matches!(u32::from_le_bytes(data[28..32].try_into().unwrap()), 7 | 12 | 13))
}

/// 先逐级验证 FILE_LIST_DIRECTORY，拒绝重解析点。仅遍历权限不足以显示索引。
pub fn can_list(dir: &Path, root: &Path, seen: &mut HashSet<PathBuf>) -> bool {
    if !dir.starts_with(root) || !dir.is_absolute() {
        return false;
    }
    let mut chain = Vec::new();
    for path in dir.ancestors() {
        if seen.contains(path) {
            break;
        }
        chain.push(path);
        if path == root {
            break;
        }
    }
    for path in chain.into_iter().rev() {
        let spelling = path.as_os_str().to_string_lossy();
        let spelling = if spelling.contains('/') {
            std::borrow::Cow::Owned(spelling.replace('/', "\\"))
        } else {
            spelling
        };
        if spelling.contains('\0') || spelling.split('\\').any(|s| s == ".." || s == ".") {
            return false;
        }
        let raw = wide(format!(r"\\?\{spelling}"));
        unsafe {
            let h = CreateFileW(
                raw.as_ptr(),
                FILE_LIST_DIRECTORY,
                7,
                null(),
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                null_mut(),
            );
            let Ok(handle) = owned(h) else { return false };
            let mut info = BY_HANDLE_FILE_INFORMATION::default();
            if GetFileInformationByHandle(handle.as_raw_handle(), &mut info) == 0
                || info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)
                    != FILE_ATTRIBUTE_DIRECTORY
            {
                return false;
            }
        }
        seen.insert(path.to_path_buf());
    }
    true
}

#[derive(Clone, Debug, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(default, rename_all = "PascalCase")]
pub struct Options {
    pub update_interval_seconds: i32,
    pub fast: bool,
    pub portable_ids: Vec<String>,
    pub excluded: Vec<String>,
    pub excluded_patterns: Vec<String>,
    pub exclusions_initialized: bool,
    #[serde(flatten)]
    pub extra: std::collections::BTreeMap<String, serde_json::Value>,
}
fn under(path: &str, root: &str) -> bool {
    path == root || path.strip_prefix(root).is_some_and(|s| root.ends_with('\\') || s.starts_with('\\'))
}
pub fn pattern(s: &str) -> bool {
    if let Some((root, name)) = s.split_once("**\\") {
        (root.is_empty() || root.ends_with('\\') && Path::new(root).is_absolute())
            && !matches!(name, "" | "." | "..")
            && !name.contains(['*', '?', '\\', '/', ':', '"', '<', '>', '|', '\0'])
            && !name.chars().any(char::is_control)
    } else {
        false
    }
}
impl Options {
    pub fn paths(&self) -> Vec<String> {
        self.excluded_patterns
            .iter()
            .filter(|p| p.starts_with("**"))
            .chain(&self.excluded)
            .chain(self.excluded_patterns.iter().filter(|p| !p.starts_with("**")))
            .cloned()
            .collect()
    }
    pub fn set_paths(&mut self, entries: &[String]) -> Result<()> {
        let mut seen = HashSet::new();
        let (mut paths, mut patterns) = (vec![], vec![]);
        for s in entries {
            if !seen.insert(fold(s)) {
                continue;
            }
            if pattern(s) {
                patterns.push(s.clone())
            } else {
                ensure!(Path::new(s).is_absolute() && !s.contains(['*', '?', '|', '\0']), "排除路径无效。");
                paths.push(s.clone())
            }
        }
        self.excluded = paths;
        self.excluded_patterns = patterns;
        self.exclusions_initialized = true;
        Ok(())
    }
    pub fn includes(&self, v: &Volume) -> bool {
        !v.portable || self.portable_ids.iter().any(|s| s.eq_ignore_ascii_case(&v.id))
    }
    pub fn same_scope(&self, o: &Self) -> bool {
        let set = |s: &[String]| s.iter().map(|s| fold(s)).collect::<HashSet<_>>();
        self.fast == o.fast
            && set(&self.portable_ids) == set(&o.portable_ids)
            && set(&self.paths()) == set(&o.paths())
    }
}
#[derive(Clone)]
pub struct Exclusions {
    subtrees: HashSet<String>,
    patterns: Vec<(String, String)>,
}
impl Exclusions {
    pub fn new(options: &Options, cache: &Path) -> Self {
        let mut subtrees = options
            .excluded
            .iter()
            .map(|s| fold(s.replace('/', "\\").trim_end_matches('\\')))
            .collect::<HashSet<_>>();
        subtrees.insert(fold(&cache.to_string_lossy().replace('/', "\\")));
        let mut patterns = vec![];
        for p in &options.excluded_patterns {
            if let Some((base, name)) = p.split_once("**\\") {
                patterns.push((fold(base), fold(name)))
            }
        }
        Self { subtrees, patterns }
    }
    pub fn matches(&self, path: &Path) -> bool {
        let mut p = fold(&path.to_string_lossy());
        if p.contains('/') {
            p = p.replace('/', "\\");
        }
        if self.subtrees.contains(p.trim_end_matches('\\')) {
            return true;
        }
        for (index, _) in p.match_indices('\\') {
            if self.subtrees.contains(&p[..index]) {
                return true;
            }
        }
        self.patterns
            .iter()
            .any(|(base, name)| p.strip_prefix(base).is_some_and(|s| s.split('\\').any(|part| part == name)))
    }
}
pub fn defaults(volumes: &[Volume]) -> Vec<String> {
    let roots = volumes.iter().filter(|v| !v.portable).map(|v| Path::new(&v.root)).collect::<Vec<_>>();
    let mut items = vec!["**\\node_modules".to_string()];
    let known = |g| platform::known_folder(g).unwrap_or_default();
    let local = known(&FOLDERID_LocalAppData);
    let user = known(&FOLDERID_Profile);
    let mut add = |p: PathBuf| {
        if !p.is_absolute() || !roots.iter().any(|r| p.starts_with(r) && p != *r) || !p.exists() {
            return;
        }
        let raw = p.to_string_lossy();
        if !items.iter().any(|s| !pattern(s) && under(&fold(&raw), &fold(s))) {
            items.push(raw.into_owned())
        }
    };
    for r in &roots {
        add(r.join("dev-cache"))
    }
    for id in [&FOLDERID_Windows, &FOLDERID_ProgramFiles, &FOLDERID_ProgramFilesX86] {
        add(known(id))
    }
    add(local.join("Programs"));
    add(local.join("Temp"));
    add(known(&FOLDERID_ProgramData).join("Package Cache"));
    for r in &roots {
        for item in [
            "Program Files",
            "Program Files (x86)",
            "WindowsApps",
            "WpSystem",
            "$Recycle.Bin",
            "System Volume Information",
            "Recovery",
            "$Windows.~WS",
            "$Windows.~BT",
            "Windows.old",
            "PerfLogs",
            "WUDownloadCache",
            "pagefile.sys",
            "swapfile.sys",
            "hiberfil.sys",
            "DumpStack.log",
            "DumpStack.log.tmp",
            "bootmgr",
            ".pnpm-store",
            "QQMusicCache",
        ] {
            add(r.join(item))
        }
    }
    for child in [".cache", "npm-cache", r".nuget\packages", r".gradle\caches", r".cargo\registry"] {
        add(user.join(child))
    }
    for child in ["npm-cache", "pnpm-cache", "go-build", "ms-playwright", r"uv\cache", "D3DSCache"] {
        add(local.join(child))
    }
    add(known(&FOLDERID_RoamingAppData).join("npm-cache"));
    let maven = user.join(r".m2\repository");
    add(maven.clone());
    if let Ok(link) = fs::read_link(&maven) {
        if link.join(r"org\apache\maven").is_dir() {
            add(link)
        }
    }
    for root in &roots {
        let software = root.join("soft");
        for name in ["dingdingcache", "JianyingPro Prerender"] {
            add(software.join(name))
        }
        for parent in [software.clone(), root.join("tools")] {
            for item in children(&parent) {
                if install_dir(&item) {
                    add(item)
                } else if parent == software {
                    for nested in children(&item) {
                        if install_dir(&nested) {
                            add(nested)
                        }
                    }
                }
            }
        }
    }
    if let Some(parent) = local.parent().filter(|p| p.ends_with("AppData")) {
        for child in [
            "Cache",
            "Caches",
            "Code Cache",
            "GPUCache",
            "CacheStorage",
            "CachedData",
            "DawnCache",
            "ShaderCache",
            "GrShaderCache",
            "cache2",
        ] {
            items.push(parent.join(format!(r"**\{child}")).to_string_lossy().into_owned());
        }
    }
    items
}
fn children(root: &Path) -> Vec<PathBuf> {
    if !fs::symlink_metadata(root).is_ok_and(|v| v.is_dir() && !is_link(&v)) {
        return vec![];
    }
    fs::read_dir(root)
        .into_iter()
        .flatten()
        .flatten()
        .filter(|f| f.metadata().is_ok_and(|m| m.is_dir() && !is_link(&m)))
        .map(|f| f.path())
        .collect()
}
fn install_dir(dir: &Path) -> bool {
    fs::read_dir(dir).into_iter().flatten().flatten().any(|e| {
        let name = e.file_name().to_string_lossy().to_ascii_lowercase();
        name.ends_with(".exe")
            && (name.starts_with("unins")
                || dir.file_name().is_some_and(|v| v.eq_ignore_ascii_case(&name[..name.len() - 4]))
                || matches!(name.as_str(), "wpsupdate.exe" | "wemeetapp.exe" | "photoshop.exe"))
    })
}

#[derive(Clone, Debug)]
pub struct Storage {
    pub path: PathBuf,
}
impl Storage {
    pub fn new(data: &Path, install: &Path) -> Self {
        let p = install.to_string_lossy().replace('/', "\\");
        let path = if p.len() > 3 { p.trim_end_matches('\\') } else { p.as_str() };
        // 版本号不参与目录标识。同一路径升级继续使用原卷快照，便携副本保持隔离。
        let key = hex(&Sha256::digest(path.to_uppercase().as_bytes()));
        Self { path: data.join("Search").join(&key[..16]) }
    }
    pub fn started(&self) -> bool {
        self.path.join("options.json").is_file()
    }
    pub fn load(&self) -> Result<Options> {
        if !self.started() {
            return Ok(Options::default());
        }
        let mut data: Options = serde_json::from_slice(&fs::read(self.path.join("options.json"))?)
            .context("搜索范围配置损坏，已停止扫描。")?;
        ensure!(
            data.excluded_patterns.iter().all(|s| pattern(s))
                && data.excluded.iter().all(|s| Path::new(s).is_absolute()),
            "搜索范围配置损坏，已停止扫描。"
        );
        if !(0..=86400).contains(&data.update_interval_seconds) {
            data.update_interval_seconds = 0
        }
        Ok(data)
    }
    pub fn save(&self, options: &Options) -> Result<()> {
        ensure!((0..=86400).contains(&options.update_interval_seconds), "更新周期不能超过 24 小时。");
        if self.path.exists() {
            ensure!(!is_link(&self.path.symlink_metadata()?), "索引目录不能是链接。")
        }
        atomic_write(&self.path.join("options.json"), &serde_json::to_vec(options)?, true)
    }
    pub fn cache(&self, v: &Volume) -> PathBuf {
        self.path.join(format!("{}.idx", v.id))
    }
    pub(crate) fn delta(&self, v: &Volume) -> PathBuf {
        self.path.join(format!("{}.idx.delta", v.id))
    }
    pub(crate) fn check_directory(&self) -> Result<()> {
        let parent = self.path.parent().context("索引目录无效")?;
        ensure!(
            !is_link(&self.path.symlink_metadata()?) && !is_link(&parent.symlink_metadata()?),
            "索引目录为链接，已跳过访问。"
        );
        Ok(())
    }
    pub fn cache_bytes(&self, remove: bool) -> Result<u64> {
        if !self.path.try_exists()? {
            return Ok(0);
        }
        self.check_directory()?;
        let mut bytes = 0;
        for item in fs::read_dir(&self.path)? {
            let entry = item?;
            let name = entry.file_name();
            let n = name.to_string_lossy();
            let parts = n.split('.').collect::<Vec<_>>();
            let ours = match parts.as_slice() {
                [id, "idx"] | [id, "idx", "delta"] => guid(id),
                [id, "idx", tmp, "tmp"] => guid(id) && guid(tmp),
                _ => false,
            };
            if !ours {
                continue;
            }
            let meta = entry.metadata()?;
            if !meta.is_file() || is_link(&meta) {
                continue;
            }
            if remove {
                fs::remove_file(entry.path())?
            }
            bytes += meta.len();
        }
        Ok(bytes)
    }
    pub(crate) fn log(&self, volume: &Volume, stage: &str, code: i32) {
        static LOCK: Mutex<()> = Mutex::new(());
        let _guard = LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let name = self.path.join("index.log");
        if let Ok(m) = name.symlink_metadata() {
            if is_link(&m) {
                return;
            }
            if m.len() >= 256 * 1024 {
                let _ = fs::rename(&name, self.path.join("index.log.1"));
            }
        }
        if let Ok(mut file) = OpenOptions::new().create(true).append(true).open(name) {
            // 日志限于时间、盘符、固定阶段与错误码，不写目录、关键词或来自管道的内容。
            let _ = writeln!(
                file,
                "{} {} {stage} {code}",
                chrono::Local::now().format("%F %T"),
                volume.root.chars().next().unwrap_or('?')
            );
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn cache_scope_and_cleanup() {
        let root = platform::storage::temporary(&std::env::temp_dir(), "scope");
        let store = Storage::new(&root, Path::new(r"Q:\Moying"));
        assert_eq!(store.path, Storage::new(&root, Path::new(r"q:\moying\")).path);
        assert_eq!(store.path, Storage::new(&root, Path::new("Q:/Moying/")).path);
        let mut options = Options::default();
        options
            .set_paths(&[r"**\node_modules".into(), r"Q:\tmp".into(), r"Q:\User\AppData\**\Cache".into()])
            .unwrap();
        store.save(&options).unwrap();
        assert_eq!(store.load().unwrap(), options);
        let rules = Exclusions::new(&options, &store.path);
        for path in [
            r"Q:\tmp",
            r"Q:\Tmp\a",
            "Q:/tmp/文件",
            r"Q:\a\node_Modules\f",
            r"Q:\user\AppData\Local\App\Cache\v",
        ] {
            assert!(rules.matches(Path::new(path)));
        }
        for path in [r"Q:\tmp1", r"Q:\a\node_modules-other", r"Q:\a\Cache\v"] {
            assert!(!rules.matches(Path::new(path)))
        }
        for name in [
            "00000000000000000000000000000000.idx",
            "00000000000000000000000000000000.idx.delta",
            "00000000000000000000000000000000.idx.delta.old",
            "other.idx.delta",
            "other.idx",
            "index.log",
            "keep.png",
        ] {
            fs::write(store.path.join(name), [1, 2, 3]).unwrap()
        }
        let other = Storage::new(&root, Path::new(r"Q:\Moying-2"));
        assert_ne!(other.path, store.path);
        assert_eq!(other.cache_bytes(false).unwrap(), 0);
        assert_eq!(store.cache_bytes(false).unwrap(), 6);
        assert_eq!(store.cache_bytes(true).unwrap(), 6);
        assert_eq!(store.cache_bytes(false).unwrap(), 0);
        assert!(store.path.join("other.idx.delta").is_file());
        assert!(store.path.join("00000000000000000000000000000000.idx.delta.old").is_file());
        assert!(
            store.started() && store.path.join("other.idx").exists() && store.path.join("keep.png").exists()
        );
        fs::remove_dir_all(root).unwrap();
    }
}
