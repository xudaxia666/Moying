//! 保留现有 .idx 二进制格式。只操作宿主已按用户权限打开的句柄，不单独打开任意路径。
use crate::{
    catalog::Catalog,
    index::{Block, GROUPS},
};
use std::os::windows::io::{BorrowedHandle, RawHandle};
use std::{
    fs::File,
    io::{self, BufReader, BufWriter, Read, Write},
    sync::Mutex,
};

const FORMAT: u32 = 0x4d590201;
fn invalid() -> io::Error {
    io::Error::from(io::ErrorKind::InvalidData)
}
fn number<R: Read, const N: usize>(r: &mut R) -> io::Result<[u8; N]> {
    let mut bytes = [0; N];
    r.read_exact(&mut bytes)?;
    Ok(bytes)
}
fn text<'a>(r: &mut impl Read, buf: &'a mut Vec<u8>, limit: usize) -> io::Result<&'a str> {
    let mut len = 0usize;
    for shift in [0, 7, 14, 21, 28] {
        let [b] = number(r)?;
        len |= ((b & 127) as usize) << shift;
        if b < 128 {
            if len > limit {
                return Err(invalid());
            }
            buf.resize(len, 0);
            r.read_exact(buf)?;
            let value = std::str::from_utf8(buf).map_err(|_| invalid())?;
            if value.contains('\0') {
                return Err(invalid());
            }
            return Ok(value);
        }
    }
    Err(invalid())
}
fn write_text(w: &mut impl Write, s: &str) -> io::Result<()> {
    let mut n = s.len();
    while n >= 128 {
        w.write_all(&[(n as u8) | 128])?;
        n >>= 7;
    }
    w.write_all(&[n as u8])?;
    w.write_all(s.as_bytes())
}

pub struct Meta<'a> {
    root: &'a str,
    id: &'a str,
    scope: &'a str,
}
impl<'a> Meta<'a> {
    pub fn parse(header: &'a str) -> Result<Self, ()> {
        let mut fields = header.splitn(3, '\0');
        let root = fields.next().ok_or(())?;
        let id = fields.next().ok_or(())?;
        let scope = fields.next().ok_or(())?;
        if root.is_empty() || id.is_empty() {
            return Err(());
        }
        Ok(Self { root, id, scope })
    }
}
pub type Allow = extern "C" fn(*const u8, i32) -> i32;
pub type Stopped = extern "C" fn() -> i32;
pub unsafe fn duplicate(handle: RawHandle) -> io::Result<File> {
    if handle.is_null() || handle as isize == -1 {
        return Err(invalid());
    }
    // .NET SafeFileHandle 在 P/Invoke 返回前保持有效。仅读写副本，由 Rust 关闭副本。
    Ok(BorrowedHandle::borrow_raw(handle)
        .try_clone_to_owned()?
        .into())
}

pub fn load(
    file: File,
    meta: Meta<'_>,
    catalog: &Mutex<Catalog>,
    allow: Allow,
    stopped: Stopped,
) -> io::Result<(u64, i64)> {
    let size = file.metadata()?.len();
    let mut r = BufReader::with_capacity(128 * 1024, file);
    let mut buf = Vec::new();
    if u32::from_le_bytes(number(&mut r)?) != FORMAT
        || text(&mut r, &mut buf, 65536)? != meta.id
        || text(&mut r, &mut buf, meta.scope.len())? != meta.scope
    {
        return Err(invalid());
    }
    let id = u64::from_le_bytes(number(&mut r)?);
    let next = i64::from_le_bytes(number(&mut r)?);
    let n = u32::from_le_bytes(number(&mut r)?);
    if u64::from(n) > size / 5 || n > i32::MAX as u32 || next < 0 {
        return Err(invalid());
    }
    let mut block = Block::default();
    let mut path = String::new();
    for _ in 0..n {
        if stopped() != 0 {
            return Err(invalid());
        }
        let rel = text(&mut r, &mut buf, 131072)?;
        path.clear();
        path.push_str(meta.root);
        if rel != "." {
            if rel.contains(['/', ':'])
                || rel
                    .split('\\')
                    .any(|s| s.is_empty() || s == "." || s == "..")
            {
                return Err(invalid());
            }
            if !path.ends_with('\\') {
                path.push('\\');
            }
            path.push_str(rel);
        }
        // 旧快照不能证明当前可见性。回调拒绝的目录仍要消费记录，但不得进入可搜索块。
        let allowed = match allow(path.as_ptr(), path.len() as i32) {
            1 => true,
            0 => false,
            _ => return Err(invalid()),
        };
        let count = u32::from_le_bytes(number(&mut r)?);
        if count > 16_000_000 || u64::from(count) > size / 10 {
            return Err(invalid());
        }
        if allowed {
            block.dirs.push(&path).map_err(|_| invalid())?;
            if block.starts.is_empty() {
                block.starts.push(0);
            }
        }
        for j in 0..count {
            if j % 4096 == 4095 && stopped() != 0 {
                return Err(invalid());
            }
            let name = text(&mut r, &mut buf, 131072)?;
            let data = i64::from_le_bytes(number(&mut r)?);
            if name.is_empty()
                || name == "."
                || name == ".."
                || name.contains(['\\', '/', ':'])
                || data & i64::MAX > crate::index::MAX_TICKS
            {
                return Err(invalid());
            }
            if allowed {
                block.names.push(name).map_err(|_| invalid())?;
                block.data.push(data);
            }
        }
        if allowed {
            block
                .starts
                .push(block.data.len().try_into().map_err(|_| invalid())?);
        }
        if block.len() == GROUPS {
            block.compact();
            catalog
                .lock()
                .map_err(|_| invalid())?
                .import(std::mem::take(&mut block))
                .map_err(|_| invalid())?;
        }
    }
    if u32::from_le_bytes(number(&mut r)?) != FORMAT || r.read(&mut [0])? != 0 {
        return Err(invalid());
    }
    if block.len() != 0 {
        block.compact();
        catalog
            .lock()
            .map_err(|_| invalid())?
            .import(block)
            .map_err(|_| invalid())?;
    }
    // 校验完尾标记后才允许用此游标继续读 USN。
    Ok((id, next))
}

pub fn save(
    file: File,
    meta: Meta<'_>,
    catalog: &Mutex<Catalog>,
    id: u64,
    next: i64,
    stopped: Stopped,
) -> io::Result<()> {
    let (blocks, n) = {
        let store = catalog.lock().map_err(|_| invalid())?;
        (store.blocks.clone(), store.len())
    };
    let mut w = BufWriter::with_capacity(128 * 1024, file);
    w.write_all(&FORMAT.to_le_bytes())?;
    write_text(&mut w, meta.id)?;
    write_text(&mut w, meta.scope)?;
    w.write_all(&id.to_le_bytes())?;
    w.write_all(&next.to_le_bytes())?;
    w.write_all(&i32::try_from(n).map_err(|_| invalid())?.to_le_bytes())?;
    let mut buf = Vec::new();
    for b in blocks {
        if stopped() != 0 {
            return Err(invalid());
        }
        for g in 0..b.len() {
            let path = b.dirs.read(g, &mut buf);
            let relative = path.strip_prefix(meta.root).ok_or_else(invalid)?;
            let relative = if relative.is_empty() {
                "."
            } else if meta.root.ends_with('\\') {
                relative
            } else {
                relative.strip_prefix('\\').ok_or_else(invalid)?
            };
            write_text(&mut w, relative)?;
            let range = b.range(g);
            w.write_all(&(range.len() as u32).to_le_bytes())?;
            for i in range {
                if i % 4096 == 4095 && stopped() != 0 {
                    return Err(invalid());
                }
                write_text(&mut w, b.names.read(i, &mut buf))?;
                w.write_all(&b.data[i].to_le_bytes())?;
            }
        }
    }
    w.write_all(&FORMAT.to_le_bytes())?;
    w.flush()
}
