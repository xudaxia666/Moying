use anyhow::{ensure, Context, Result};
use platform::storage::{hex, is_link, sha256};
use std::path::PathBuf;
use windows_sys::Win32::System::LibraryLoader::{
    LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR, LOAD_LIBRARY_SEARCH_SYSTEM32,
};
pub fn folder() -> PathBuf {
    platform::exe_dir().join("native")
}
pub fn verify(ocr: bool) -> Result<()> {
    let dir = folder();
    ensure!(!is_link(&dir.symlink_metadata()?), "本地引擎目录不可为链接。");
    for row in include_str!("../../../assets/native-lock.txt").lines() {
        let (digest, name) = row.split_once("  ").unwrap();
        if ocr == (name == "bergamot.dll") {
            continue;
        }
        let path = dir.join(name);
        ensure!(
            !is_link(&path.symlink_metadata()?) && hex(&sha256(&path)?) == digest,
            "本地引擎文件 {name} 与当前版本不匹配，请重新解压完整安装包。"
        );
    }
    Ok(())
}
pub fn load(name: &str) -> Result<libloading::Library> {
    unsafe {
        let lib = libloading::os::windows::Library::load_with_flags(
            folder().join(name),
            LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32,
        )
        .with_context(|| format!("无法加载本地引擎 {name}"))?;
        Ok(lib.into())
    }
}
