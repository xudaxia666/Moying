//! 固定长度请求只携带盘符、卷标识和日志游标。客户端与服务端共用同一协议。
use crate::{cache, storage::Volume};
use anyhow::{ensure, Context, Result};
use platform::{pipe::Pipe, wide};
use std::{
    io::{self, BufReader, Read, Write},
    ptr::null,
    sync::{
        atomic::{AtomicBool, Ordering},
        Mutex,
    },
    time::{Duration, Instant},
};
use windows_sys::Win32::System::{Pipes::GetNamedPipeServerProcessId, Services::*};

pub const SERVICE: &str = "MoyingIndex";
pub const PIPE: &str = "Moying.Index.v1";
pub const MAGIC: u32 = 0x4D590101;
pub const MAX_FOLDERS: usize = 4_000_000;
#[derive(Copy, Clone, Default, PartialEq, Eq, Debug)]
pub struct Journal {
    pub id: u64,
    pub next: i64,
}
pub struct Update {
    pub full: bool,
    pub point: Journal,
    pub folders: Vec<String>,
}

pub fn guid_bytes(id: &str) -> Result<[u8; 16]> {
    ensure!(crate::storage::guid(id), "卷标识无效");
    let mut buf = [0u8; 16];
    for (i, b) in buf.iter_mut().enumerate() {
        *b = u8::from_str_radix(&id[i * 2..i * 2 + 2], 16)?
    }
    buf[..4].reverse();
    buf[4..6].reverse();
    buf[6..8].reverse();
    Ok(buf)
}
pub fn request(v: &Volume, previous: Journal) -> Result<[u8; 37]> {
    let mut buf = [0u8; 37];
    buf[..4].copy_from_slice(&MAGIC.to_le_bytes());
    buf[4] = *v.root.as_bytes().first().context("无效盘符")?;
    buf[5..21].copy_from_slice(&guid_bytes(&v.id)?);
    buf[21..29].copy_from_slice(&previous.id.to_le_bytes());
    buf[29..].copy_from_slice(&previous.next.to_le_bytes());
    Ok(buf)
}
pub fn request_info(buf: &[u8; 37]) -> Result<Option<(Volume, Journal)>> {
    ensure!(buf[..4] == MAGIC.to_le_bytes(), "协议版本不一致");
    if buf[4] == 0 {
        return Ok(None);
    }
    let volume = Volume::at(buf[4]).context("卷不可用")?;
    ensure!(!volume.portable && volume.ntfs && buf[5..21] == guid_bytes(&volume.id)?, "卷不匹配");
    let previous = Journal {
        id: u64::from_le_bytes(buf[21..29].try_into()?),
        next: i64::from_le_bytes(buf[29..].try_into()?),
    };
    ensure!(previous.next >= 0, "无效日志范围");
    Ok(Some((volume, previous)))
}
fn valid_path(p: &str, root: &str) -> bool {
    p.starts_with(root)
        && (p == root
            || p[root.len()..].split('\\').all(|name| {
                !name.is_empty() && name != "." && name != ".." && !name.contains(['/', ':', '\0'])
            }))
}
impl Update {
    pub fn write(&self, w: &mut impl Write) -> io::Result<()> {
        if self.folders.len() > MAX_FOLDERS {
            return Err(io::Error::from(io::ErrorKind::InvalidData));
        }
        w.write_all(&MAGIC.to_le_bytes())?;
        w.write_all(&[self.full as u8])?;
        w.write_all(&self.point.id.to_le_bytes())?;
        w.write_all(&self.point.next.to_le_bytes())?;
        w.write_all(&(self.folders.len() as u32).to_le_bytes())?;
        for path in &self.folders {
            cache::write_text(w, path)?
        }
        w.flush()
    }
    pub fn read(r: &mut impl Read, root: &str) -> Result<Self> {
        let mut header = [0u8; 25];
        r.read_exact(&mut header)?;
        ensure!(header[..4] == MAGIC.to_le_bytes() && header[4] <= 1, "快速索引服务版本不匹配");
        let full = header[4] != 0;
        let point = Journal {
            id: u64::from_le_bytes(header[5..13].try_into()?),
            next: i64::from_le_bytes(header[13..21].try_into()?),
        };
        let n = u32::from_le_bytes(header[21..25].try_into()?) as usize;
        ensure!(point.next >= 0 && n <= MAX_FOLDERS && (!full || n > 0), "无效目录清单");
        let mut folders = Vec::new();
        let mut buf = Vec::new();
        let mut size = 0;
        for _ in 0..n {
            let p = cache::text(r, &mut buf, 131072)?;
            size += p.len();
            ensure!(size <= 1024 * 1024 * 1024 && valid_path(p, root), "目录范围无效");
            folders.push(p.to_owned())
        }
        Ok(Self { full, point, folders })
    }
}
pub fn service_pid() -> u32 {
    unsafe {
        let scm = OpenSCManagerW(null(), null(), SC_MANAGER_CONNECT);
        if scm.is_null() {
            return 0;
        }
        let service = OpenServiceW(scm, wide(SERVICE).as_ptr(), SERVICE_QUERY_STATUS);
        CloseServiceHandle(scm);
        if service.is_null() {
            return 0;
        }
        let mut status = SERVICE_STATUS_PROCESS::default();
        let success = QueryServiceStatusEx(
            service,
            SC_STATUS_PROCESS_INFO,
            (&mut status as *mut SERVICE_STATUS_PROCESS).cast(),
            size_of_val(&status) as _,
            &mut 0,
        );
        CloseServiceHandle(service);
        if success != 0 && status.dwCurrentState == SERVICE_RUNNING {
            status.dwProcessId
        } else {
            0
        }
    }
}
pub fn fetch(volume: &Volume, previous: Journal, stop: &AtomicBool) -> Result<Update> {
    static BUSY: Mutex<()> = Mutex::new(());
    let _lock = loop {
        ensure!(!stop.load(Ordering::Relaxed), "已停止");
        if let Ok(lock) = BUSY.try_lock() {
            break lock;
        }
        std::thread::sleep(Duration::from_millis(50))
    };
    let pid = service_pid();
    ensure!(pid != 0, "服务未启动");
    let pipe = Pipe::client(PIPE, Instant::now() + Duration::from_secs(5), stop)?;
    let mut server = 0;
    ensure!(
        unsafe { GetNamedPipeServerProcessId(pipe.raw(), &mut server) } != 0
            && server == pid
            && pid == service_pid(),
        "快速索引服务身份不匹配"
    );
    let mut io = pipe.io(stop, Instant::now() + Duration::from_secs(180))?;
    io.write_all(&request(volume, previous)?)?;
    let response = Update::read(&mut BufReader::with_capacity(65536, &mut io), &volume.root)?;
    io.write_all(&[1])?;
    Ok(response)
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn compatible_guid_and_folders() {
        assert_eq!(
            guid_bytes("00112233445566778899aabbccddeeff").unwrap(),
            [0x33, 0x22, 0x11, 0, 0x55, 0x44, 0x77, 0x66, 0x88, 0x99, 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff]
        );
        let mut u = Update {
            full: true,
            point: Journal { id: 42, next: 450 },
            folders: vec!["Q:\\".to_owned(), "Q:\\归档".into()],
        };
        let mut v = vec![];
        u.write(&mut v).unwrap();
        let a = Update::read(&mut &v[..], "Q:\\").unwrap();
        assert_eq!(a.folders, u.folders);
        assert!(Update::read(&mut &v[..v.len() - 1], "Q:\\").is_err());
        for bad in ["Q:\\..\\a", "X:\\foo", "Q:\\foo:bar", "Q:\\a\\\\b"] {
            u.folders[1] = bad.into();
            v.clear();
            u.write(&mut v).unwrap();
            assert!(Update::read(&mut &v[..], "Q:\\").is_err())
        }
    }
}
