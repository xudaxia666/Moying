//! 快照兼容原 .idx。合并时在原编码外加代次和摘要，增量只接在校验通过的版本之后。
mod delta;
use crate::{
    catalog::Catalog,
    index::{Block, GROUPS},
    protocol::Journal,
};
pub(crate) use delta::{encode, MAX_BYTES};
use sha2::{Digest, Sha256};
use std::{
    fs::File,
    io::{self, BufReader, BufWriter, Read, Seek, Write},
    sync::Mutex,
};
use windows_sys::Win32::Security::Cryptography::{BCryptGenRandom, BCRYPT_USE_SYSTEM_PREFERRED_RNG};

const FORMAT: u32 = 0x4d590201;
const CHECKED: u32 = 0x4d590202;
type Hash = [u8; 32];

#[derive(Clone, Copy, Debug, Default)]
pub(crate) struct Checkpoint {
    pub journal: Journal,
    pub tail: Hash,
    // 旧格式没有摘要尾标，仍以整文件摘要绑定首批增量。
    pub base_tail: Option<Hash>,
    pub base_bytes: u64,
    pub bytes: usize,
    pub changes: usize,
}

// 在缓冲层下面流式计算校验和，不复制整卷或额外读一遍磁盘。
struct Checked<T>(T, Sha256);
impl<T: Read> Read for Checked<T> {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        let n = self.0.read(buf)?;
        self.1.update(&buf[..n]);
        Ok(n)
    }
}
impl<T: Write> Write for Checked<T> {
    fn write(&mut self, buf: &[u8]) -> io::Result<usize> {
        let n = self.0.write(buf)?;
        self.1.update(&buf[..n]);
        Ok(n)
    }
    fn flush(&mut self) -> io::Result<()> {
        self.0.flush()
    }
}
fn invalid() -> io::Error {
    io::Error::from(io::ErrorKind::InvalidData)
}
fn number<R: Read, const N: usize>(r: &mut R) -> io::Result<[u8; N]> {
    let mut bytes = [0; N];
    r.read_exact(&mut bytes)?;
    Ok(bytes)
}
pub(crate) fn text<'a>(r: &mut impl Read, buf: &'a mut Vec<u8>, limit: usize) -> io::Result<&'a str> {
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
pub(crate) fn write_text(w: &mut impl Write, s: &str) -> io::Result<()> {
    let mut n = s.len();
    while n >= 128 {
        w.write_all(&[(n as u8) | 128])?;
        n >>= 7;
    }
    w.write_all(&[n as u8])?;
    w.write_all(s.as_bytes())
}

#[derive(Clone, Copy)]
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
impl Meta<'_> {
    fn path(&self, rel: &str) -> io::Result<String> {
        let mut path = self.root.to_owned();
        if rel != "." {
            if rel.contains(['/', ':']) || rel.split('\\').any(|s| s.is_empty() || s == "." || s == "..") {
                return Err(invalid());
            }
            if !path.ends_with('\\') {
                path.push('\\');
            }
            path.push_str(rel);
        }
        Ok(path)
    }
    fn relative<'a>(&self, path: &'a str) -> io::Result<&'a str> {
        let rel = path.strip_prefix(self.root).ok_or_else(invalid)?;
        if rel.is_empty() {
            Ok(".")
        } else if self.root.ends_with('\\') {
            Ok(rel)
        } else {
            rel.strip_prefix('\\').ok_or_else(invalid)
        }
    }
}

fn point(r: &mut impl Read) -> io::Result<Journal> {
    let id = u64::from_le_bytes(number(r)?);
    let next = i64::from_le_bytes(number(r)?);
    if next < 0 {
        return Err(invalid());
    }
    Ok(Journal { id, next })
}

// 快照和增量共用同一套名称、时间和数量校验。拒绝的目录仍须完整消费。
fn entries(
    r: &mut impl Read,
    size: u64,
    path: &str,
    mut target: Option<&mut Block>,
    buf: &mut Vec<u8>,
    stopped: &impl Fn() -> bool,
) -> io::Result<()> {
    let count = u32::from_le_bytes(number(r)?);
    if count > 16_000_000 || u64::from(count) > size / 10 {
        return Err(invalid());
    }
    if let Some(block) = &mut target {
        block.dirs.push(path).map_err(|_| invalid())?;
        if block.starts.is_empty() {
            block.starts.push(0);
        }
    }
    for j in 0..count {
        if j % 4096 == 4095 && stopped() {
            return Err(invalid());
        }
        let name = text(r, buf, 131072)?;
        let data = i64::from_le_bytes(number(r)?);
        if name.is_empty()
            || name == "."
            || name == ".."
            || name.contains(['\\', '/', ':'])
            || data & i64::MAX > crate::index::MAX_TICKS
        {
            return Err(invalid());
        }
        if let Some(block) = &mut target {
            block.names.push(name).map_err(|_| invalid())?;
            block.data.push(data);
        }
    }
    if let Some(block) = target {
        block.starts.push(block.data.len().try_into().map_err(|_| invalid())?);
    }
    Ok(())
}

fn import(catalog: &mut Catalog, block: &mut Block) -> io::Result<()> {
    block.compact();
    catalog.import(std::mem::take(block)).map_err(|_| invalid())
}

pub(crate) fn load(
    mut file: File,
    log: &[u8],
    meta: Meta<'_>,
    mut allow: impl FnMut(&str) -> bool,
    stopped: impl Fn() -> bool,
) -> io::Result<(Catalog, Checkpoint)> {
    let mut overlay = delta::decode(log, meta, &stopped)?;
    let size = file.metadata()?.len();
    let checked = u32::from_le_bytes(number(&mut file)?) == CHECKED;
    file.rewind()?;
    let body = if checked { size.checked_sub(32).ok_or_else(invalid)? } else { size };
    let mut r = BufReader::with_capacity(128 * 1024, Checked(file.take(body), Sha256::new()));
    if checked {
        number::<_, 20>(&mut r)?;
    }
    let mut buf = Vec::new();
    if u32::from_le_bytes(number(&mut r)?) != FORMAT
        || text(&mut r, &mut buf, 65536)? != meta.id
        || text(&mut r, &mut buf, meta.scope.len())? != meta.scope
    {
        return Err(invalid());
    }
    let journal = point(&mut r)?;
    let n = u32::from_le_bytes(number(&mut r)?);
    if u64::from(n) > size / 5 || n > i32::MAX as u32 {
        return Err(invalid());
    }
    let mut catalog = Catalog::default();
    catalog.saved();
    let mut block = Block::default();
    // 先覆盖再重验权限。用增量中的最终目录替换原位置，避免每条更新都重排 512 个目录。
    for _ in 0..n {
        if stopped() {
            return Err(invalid());
        }
        let path = meta.path(text(&mut r, &mut buf, 131072)?)?;
        match overlay.dirs.remove(&path) {
            Some(None) => entries(&mut r, size, &path, None, &mut buf, &stopped)?,
            _ if !allow(&path) => {
                catalog.changed(&path);
                entries(&mut r, size, &path, None, &mut buf, &stopped)?;
            }
            Some(Some(mut data)) => {
                entries(&mut r, size, &path, None, &mut buf, &stopped)?;
                let len = data.len() as u64;
                entries(&mut data, len, &path, Some(&mut block), &mut buf, &stopped)?;
            }
            None => entries(&mut r, size, &path, Some(&mut block), &mut buf, &stopped)?,
        }
        if block.len() == GROUPS {
            import(&mut catalog, &mut block)?;
        }
    }
    if u32::from_le_bytes(number(&mut r)?) != FORMAT || r.read(&mut [0])? != 0 {
        return Err(invalid());
    }
    let Checked(reader, hash) = r.into_inner();
    let digest: Hash = hash.finalize().into();
    let mut file = reader.into_inner();
    if (checked && number::<_, 32>(&mut file)? != digest) || file.read(&mut [0])? != 0 {
        return Err(invalid());
    }
    if overlay.base.is_some_and(|base| base != digest) {
        return Err(invalid());
    }
    for (path, data) in overlay.dirs {
        if stopped() {
            return Err(invalid());
        }
        let Some(mut data) = data else { continue };
        if !allow(&path) {
            catalog.changed(&path);
            continue;
        }
        let len = data.len() as u64;
        entries(&mut data, len, &path, Some(&mut block), &mut buf, &stopped)?;
        if block.len() == GROUPS {
            import(&mut catalog, &mut block)?;
        }
    }
    if block.len() != 0 {
        import(&mut catalog, &mut block)?;
    }
    let mut state = overlay.state.unwrap_or(Checkpoint { journal, tail: digest, ..Default::default() });
    state.base_bytes = size;
    state.base_tail = checked.then_some(digest);
    Ok((catalog, state))
}

fn write_entries(
    w: &mut impl Write,
    b: &Block,
    g: usize,
    buf: &mut Vec<u8>,
    stopped: &impl Fn() -> bool,
) -> io::Result<()> {
    let range = b.range(g);
    w.write_all(&(range.len() as u32).to_le_bytes())?;
    for i in range {
        if i % 4096 == 4095 && stopped() {
            return Err(invalid());
        }
        write_text(w, b.names.read(i, buf))?;
        w.write_all(&b.data[i].to_le_bytes())?;
    }
    Ok(())
}

fn snapshot(
    w: &mut impl Write,
    meta: Meta<'_>,
    catalog: &Mutex<Catalog>,
    journal: Journal,
    stopped: impl Fn() -> bool,
) -> io::Result<()> {
    let (blocks, n) = {
        let store = catalog.lock().map_err(|_| invalid())?;
        (store.blocks.clone(), store.len())
    };
    w.write_all(&FORMAT.to_le_bytes())?;
    write_text(w, meta.id)?;
    write_text(w, meta.scope)?;
    w.write_all(&journal.id.to_le_bytes())?;
    w.write_all(&journal.next.to_le_bytes())?;
    w.write_all(&i32::try_from(n).map_err(|_| invalid())?.to_le_bytes())?;
    let mut buf = Vec::new();
    for b in blocks {
        if stopped() {
            return Err(invalid());
        }
        for g in 0..b.len() {
            write_text(w, meta.relative(b.dirs.read(g, &mut buf))?)?;
            write_entries(w, &b, g, &mut buf, &stopped)?;
        }
    }
    w.write_all(&FORMAT.to_le_bytes())?;
    w.flush()
}

pub(crate) fn save(
    file: &mut File,
    meta: Meta<'_>,
    catalog: &Mutex<Catalog>,
    journal: Journal,
    stopped: impl Fn() -> bool,
) -> io::Result<Checkpoint> {
    // 即使内容与上一份完全一致也更换代次，替换成功但旧增量未删时不可重放旧记录。
    let mut nonce = [0; 16];
    if unsafe {
        BCryptGenRandom(std::ptr::null_mut(), nonce.as_mut_ptr(), 16, BCRYPT_USE_SYSTEM_PREFERRED_RNG)
    } != 0
    {
        return Err(io::Error::other("无法生成快照标识"));
    }
    let mut checked = Checked(file, Sha256::new());
    let mut w = BufWriter::with_capacity(128 * 1024, &mut checked);
    w.write_all(&CHECKED.to_le_bytes())?;
    w.write_all(&nonce)?;
    snapshot(&mut w, meta, catalog, journal, stopped)?;
    drop(w);
    let tail: Hash = checked.1.finalize().into();
    checked.0.write_all(&tail)?;
    Ok(Checkpoint {
        journal,
        tail,
        base_tail: Some(tail),
        base_bytes: checked.0.metadata()?.len(),
        ..Default::default()
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    // v1.8.2 的写入端生成，卷、目录、文件名和时间全部为测试数据。
    const OLD: &[u8] = include_bytes!("../../../tests/fixtures/index-1.8.2.idx");
    const HEADER: &str = "Q:\\\0a61c05bc04bd471c8be05dc9490104a3\0**\\node_modules|Q:\\tmp";

    #[test]
    fn append_to_legacy_base_with_limits_and_cancellation() {
        let tmp = platform::storage::temporary(&std::env::temp_dir(), "legacy");
        fs::write(&tmp, OLD).unwrap();
        let meta = Meta::parse(HEADER).unwrap();
        let (mut c, base) = load(File::open(&tmp).unwrap(), &[], meta, |_| true, || false).unwrap();
        c.remove(Some(r"Q:\私有")).unwrap();
        let c = Mutex::new(c);
        assert!(encode(base, meta, &c, base.journal, || true).is_err());
        for full in [
            Checkpoint { bytes: MAX_BYTES - 8, ..base },
            Checkpoint { changes: crate::catalog::MAX_CHANGES, ..base },
        ] {
            assert!(encode(full, meta, &c, base.journal, || false).unwrap().is_none());
        }
        let (end, log) = encode(base, meta, &c, base.journal, || false).unwrap().unwrap();
        assert!(load(File::open(&tmp).unwrap(), &log, meta, |_| true, || true).is_err());
        let (result, state) = load(File::open(&tmp).unwrap(), &log, meta, |_| true, || false).unwrap();
        assert_eq!(result.count, 5);
        assert!(result.get(r"Q:\私有").is_none());
        assert_eq!(state.tail, end.tail);
        assert_eq!(fs::read(&tmp).unwrap(), OLD);
        fs::remove_file(tmp).unwrap();
    }
    #[test]
    fn legacy_round_trip_rechecks_permissions() {
        let tmp = platform::storage::temporary(&std::env::temp_dir(), "idx");
        fs::write(&tmp, OLD).unwrap();
        let meta = || Meta::parse(HEADER).unwrap();
        let (c, state) = load(File::open(&tmp).unwrap(), &[], meta(), |s| s != r"Q:\私有", || false).unwrap();
        assert_eq!(state.journal, Journal { id: 555, next: 90210 });
        {
            assert_eq!(c.count, 5);
            assert!(c.get(r"Q:\私有").is_none());
            let (block, i) = c.get(r"Q:\示例 文档").unwrap();
            let mut buf = Vec::new();
            let range = block.range(i);
            assert_eq!(block.names.read(range.start, &mut buf), "MixEd-123.PDF");
            assert_eq!(block.names.read(range.start + 1, &mut buf), "记录_A🪶.PNG");
        }
        let other = Meta::parse("Q:\\\0a61c05bc04bd471c8be05dc9490104a3\0other").unwrap();
        assert!(load(File::open(&tmp).unwrap(), &[], other, |_| true, || false).is_err());
        let (full, _) = load(File::open(&tmp).unwrap(), &[], meta(), |_| true, || false).unwrap();
        snapshot(&mut File::create(&tmp).unwrap(), meta(), &Mutex::new(full), state.journal, || false)
            .unwrap();
        assert_eq!(fs::read(&tmp).unwrap(), OLD);
        fs::remove_file(tmp).unwrap();
    }
}
