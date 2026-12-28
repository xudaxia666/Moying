//! 目录内容与权限使用独立的变化通知，定时模式只推迟普通内容更新。
use platform::{last_error, security::owned, wide};
use std::{
    io,
    os::windows::io::AsRawHandle,
    path::{Path, PathBuf},
    ptr::{null, null_mut},
    sync::{
        atomic::{AtomicBool, Ordering},
        mpsc::{SyncSender, TrySendError},
        Arc,
    },
    thread::{self, JoinHandle},
};
use windows_sys::Win32::{
    Foundation::*,
    Storage::FileSystem::*,
    System::{Threading::CreateEventW, IO::*},
};

pub struct Event {
    pub paths: Vec<PathBuf>,
    pub security: bool,
}
fn invalid() -> io::Error {
    io::ErrorKind::InvalidData.into()
}
fn parse(root: &Path, buf: &[u8]) -> io::Result<Vec<PathBuf>> {
    let mut paths = vec![];
    let mut pos = 0;
    loop {
        let header = buf.get(pos..pos + 12).ok_or_else(invalid)?;
        let next = u32::from_le_bytes(header[0..4].try_into().unwrap()) as usize;
        let len = u32::from_le_bytes(header[8..12].try_into().unwrap()) as usize;
        if len == 0 || !len.is_multiple_of(2) || len > 65536 {
            return Err(invalid());
        }
        let raw = buf.get(pos + 12..pos + 12 + len).ok_or_else(invalid)?;
        let units =
            raw.as_chunks::<2>().0.iter().map(|b| u16::from_le_bytes([b[0], b[1]])).collect::<Vec<_>>();
        let name = String::from_utf16(&units).map_err(|_| invalid())?;
        if name.contains(['\0', ':', '/']) || name.split('\\').any(|s| s.is_empty() || s == "." || s == "..")
        {
            return Err(invalid());
        }
        paths.push(root.join(name));
        if next == 0 {
            break;
        }
        if next < len + 12 || !next.is_multiple_of(4) || next + pos >= buf.len() {
            return Err(invalid());
        }
        pos += next;
    }
    Ok(paths)
}
fn listen(
    root: &Path,
    security: bool,
    tx: &SyncSender<Event>,
    stop: &AtomicBool,
    overflow: &AtomicBool,
) -> io::Result<()> {
    unsafe {
        let dir = owned(CreateFileW(
            wide(root).as_ptr(),
            FILE_LIST_DIRECTORY,
            7,
            null(),
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OVERLAPPED | FILE_FLAG_OPEN_REPARSE_POINT,
            null_mut(),
        ))?;
        let (h, event) = (dir.as_raw_handle(), owned(CreateEventW(null(), 1, 0, null()))?);
        let filter = if security {
            FILE_NOTIFY_CHANGE_SECURITY
        } else {
            FILE_NOTIFY_CHANGE_FILE_NAME
                | FILE_NOTIFY_CHANGE_DIR_NAME
                | FILE_NOTIFY_CHANGE_ATTRIBUTES
                | FILE_NOTIFY_CHANGE_LAST_WRITE
                | FILE_NOTIFY_CHANGE_SIZE
        };
        let mut buf = vec![0u32; 16384];
        while !stop.load(Ordering::Acquire) {
            let mut ov = OVERLAPPED { hEvent: event.as_raw_handle(), ..Default::default() };
            let mut n = 0;
            if ReadDirectoryChangesW(h, buf.as_mut_ptr().cast(), 65536, 1, filter, null_mut(), &mut ov, None)
                == 0
            {
                return Err(last_error());
            }
            loop {
                if GetOverlappedResultEx(h, &ov, &mut n, 160, 0) != 0 {
                    break;
                }
                let err = GetLastError();
                if err != WAIT_TIMEOUT {
                    return Err(io::Error::from_raw_os_error(err as i32));
                }
                if stop.load(Ordering::Acquire) {
                    CancelIoEx(h, &ov);
                    GetOverlappedResult(h, &ov, &mut n, 1);
                    return Ok(());
                }
            }
            if n == 0 {
                overflow.store(true, Ordering::Release);
                continue;
            }
            let data = std::slice::from_raw_parts(buf.as_ptr().cast::<u8>(), n as usize);
            let paths = parse(root, data)?;
            match tx.try_send(Event { paths, security }) {
                Ok(()) => {}
                Err(TrySendError::Full(_)) => overflow.store(true, Ordering::Release),
                Err(TrySendError::Disconnected(_)) => return Ok(()),
            }
        }
    }
    Ok(())
}
pub struct Watch {
    cancel: Arc<AtomicBool>,
    pub overflow: Arc<AtomicBool>,
    pub failed: Arc<AtomicBool>,
    workers: Vec<JoinHandle<()>>,
}
impl Watch {
    pub fn start(root: &Path, tx: SyncSender<Event>) -> Self {
        let cancel = Arc::new(AtomicBool::new(false));
        let overflow = Arc::new(AtomicBool::new(false));
        let failed = Arc::new(AtomicBool::new(false));
        let mut workers = vec![];
        for security in [true, false] {
            let (root, tx, c, o, fail) =
                (root.to_owned(), tx.clone(), cancel.clone(), overflow.clone(), failed.clone());
            workers.push(thread::spawn(move || {
                if listen(&root, security, &tx, &c, &o).is_err() {
                    fail.store(true, Ordering::Release)
                }
            }));
        }
        Self { cancel, overflow, failed, workers }
    }
}
impl Drop for Watch {
    fn drop(&mut self) {
        self.cancel.store(true, Ordering::Release);
        for h in self.workers.drain(..) {
            let _ = h.join();
        }
    }
}
