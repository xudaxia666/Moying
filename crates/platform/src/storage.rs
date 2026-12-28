//! 同目录落盘，成功提交后才更新界面。保留备份时只备份原文件。
use crate::{last_error, wide};
use anyhow::{bail, ensure, Context, Result};
use sha2::{Digest, Sha256};
use std::{
    fs::{self, File, OpenOptions},
    io::{self, Read, Write},
    os::windows::fs::MetadataExt,
    path::{Path, PathBuf},
    ptr,
    sync::atomic::{AtomicU64, Ordering},
};
use windows_sys::Win32::Storage::FileSystem::*;

pub fn sha256(path: &Path) -> io::Result<[u8; 32]> {
    sha256_reader(File::open(path)?)
}
pub fn sha256_reader(mut reader: impl Read) -> io::Result<[u8; 32]> {
    let mut buf = vec![0; 131072];
    let mut hash = Sha256::new();
    loop {
        let n = reader.read(&mut buf)?;
        if n == 0 {
            break;
        }
        hash.update(&buf[..n]);
    }
    Ok(hash.finalize().into())
}
pub fn hex(bytes: &[u8]) -> String {
    use std::fmt::Write;
    let mut out = String::with_capacity(bytes.len() * 2);
    for v in bytes {
        let _ = write!(&mut out, "{v:02X}");
    }
    out
}
pub fn is_link(meta: &fs::Metadata) -> bool {
    meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
}

static SEQ: AtomicU64 = AtomicU64::new(0);
pub fn temporary(dir: &Path, extension: &str) -> PathBuf {
    dir.join(format!(
        ".moying-{}-{}-{}.{}",
        std::process::id(),
        unsafe { windows_sys::Win32::System::SystemInformation::GetTickCount64() },
        SEQ.fetch_add(1, Ordering::Relaxed),
        extension
    ))
}

pub struct Pending {
    path: PathBuf,
    committed: bool,
}
impl Drop for Pending {
    fn drop(&mut self) {
        if !self.committed {
            let _ = fs::remove_file(&self.path);
        }
    }
}

impl Pending {
    pub fn create(dir: &Path, write: impl FnOnce(&mut File) -> Result<()>) -> Result<Self> {
        let path = temporary(dir, "tmp");
        let mut f = OpenOptions::new()
            .create_new(true)
            .write(true)
            .open(&path)
            .context("无法在目标目录创建临时文件")?;
        let pending = Self { path, committed: false };
        let result = write(&mut f);
        let flush = if result.is_ok() { f.sync_all() } else { Ok(()) };
        drop(f);
        result?;
        flush?;
        Ok(pending)
    }
    pub fn path(&self) -> &Path {
        &self.path
    }
    /// MoveFile 不覆盖已有文件，同秒归档冲突时可重复提交该临时文件。
    pub fn commit_new(&mut self, path: &Path) -> io::Result<()> {
        if self.committed {
            return Err(io::Error::other("文件已完成写入"));
        }
        if unsafe { MoveFileExW(wide(&self.path).as_ptr(), wide(path).as_ptr(), MOVEFILE_WRITE_THROUGH) } == 0
        {
            return Err(last_error());
        }
        self.committed = true;
        Ok(())
    }
    pub fn replace(mut self, path: &Path, backup: bool) -> Result<()> {
        if !path.try_exists()? {
            self.commit_new(path)?;
            return Ok(());
        }
        ensure!(!is_link(&fs::symlink_metadata(path)?), "不允许替换链接文件");
        let mut bak = path.as_os_str().to_owned();
        bak.push(".bak");
        let b = wide(&bak);
        if backup && fs::symlink_metadata(&bak).is_ok_and(|m| is_link(&m)) {
            bail!("备份路径为链接，未保存")
        }
        if unsafe {
            ReplaceFileW(
                wide(path).as_ptr(),
                wide(&self.path).as_ptr(),
                if backup { b.as_ptr() } else { ptr::null() },
                0,
                ptr::null(),
                ptr::null(),
            )
        } == 0
        {
            return Err(last_error()).context("替换文件失败");
        }
        self.committed = true;
        Ok(())
    }
}
pub fn atomic_write(path: &Path, bytes: &[u8], backup: bool) -> Result<()> {
    let dir = path.parent().context("文件目录无效")?;
    fs::create_dir_all(dir)?;
    Pending::create(dir, |f| Ok(f.write_all(bytes)?))?.replace(path, backup)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn atomic_backup() {
        let dir = temporary(&std::env::temp_dir(), "test");
        fs::create_dir(&dir).unwrap();
        let path = dir.join("示例.ini");
        atomic_write(&path, b"1", true).unwrap();
        let mut tmp = Pending::create(&dir, |_| Ok(())).unwrap();
        assert_eq!(tmp.commit_new(&path).unwrap_err().kind(), io::ErrorKind::AlreadyExists);
        drop(tmp);
        atomic_write(&path, b"2", true).unwrap();
        assert_eq!(fs::read(&path).unwrap(), b"2");
        assert_eq!(fs::read(dir.join("示例.ini.bak")).unwrap(), b"1");
        fs::remove_dir_all(dir).unwrap();
    }
}
