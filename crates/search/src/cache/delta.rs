//! 每次追加一个独立校验的批次。上一批摘要既标明顺序，也将首批绑定到对应的完整快照。
use super::*;
use crate::catalog::MAX_CHANGES;
use std::collections::BTreeMap;

const FORMAT: u32 = 0x4d590301;
pub(crate) const MAX_BYTES: usize = 16 * 1024 * 1024;
const DELETE: u8 = 0;
const PUT: u8 = 1;

#[derive(Default)]
pub(super) struct Overlay<'a> {
    pub base: Option<Hash>,
    pub state: Option<Checkpoint>,
    // 只保留每个目录最后一次记录的切片，删除与空目录必须区分。
    pub dirs: BTreeMap<String, Option<&'a [u8]>>,
}

pub(super) fn decode<'a>(
    log: &'a [u8],
    meta: Meta<'_>,
    stopped: &impl Fn() -> bool,
) -> io::Result<Overlay<'a>> {
    if log.len() > MAX_BYTES {
        return Err(invalid());
    }
    let mut map = Overlay::default();
    let mut r = log;
    let mut buf = Vec::new();
    let mut changes = 0;
    while !r.is_empty() {
        let batch = r;
        if stopped() || u32::from_le_bytes(number(&mut r)?) != FORMAT {
            return Err(invalid());
        }
        let parent = number(&mut r)?;
        if let Some(previous) = map.state {
            if parent != previous.tail {
                return Err(invalid());
            }
        } else {
            map.base = Some(parent);
        }
        let journal = point(&mut r)?;
        let n = u32::from_le_bytes(number(&mut r)?) as usize;
        changes += n;
        if changes > MAX_CHANGES {
            return Err(invalid());
        }
        for _ in 0..n {
            if stopped() {
                return Err(invalid());
            }
            let path = meta.path(text(&mut r, &mut buf, 131072)?)?;
            let data = match number(&mut r)? {
                [DELETE] => None,
                [PUT] => {
                    let start = r;
                    entries(&mut r, start.len() as u64, &path, None, &mut buf, stopped)?;
                    Some(&start[..start.len() - r.len()])
                }
                _ => return Err(invalid()),
            };
            map.dirs.insert(path, data);
        }
        let tail: Hash = Sha256::digest(&batch[..batch.len() - r.len()]).into();
        if number::<_, 32>(&mut r)? != tail {
            return Err(invalid());
        }
        map.state =
            Some(Checkpoint { journal, tail, changes, bytes: log.len() - r.len(), ..Default::default() });
    }
    Ok(map)
}

// 超大目录也只在内存中试编到硬上限，不向文件写入半批数据。
struct Batch(Vec<u8>, usize);
impl Write for Batch {
    fn write(&mut self, buf: &[u8]) -> io::Result<usize> {
        if self.0.len() + buf.len() > self.1 {
            return Err(io::ErrorKind::FileTooLarge.into());
        }
        self.0.extend_from_slice(buf);
        Ok(buf.len())
    }
    fn flush(&mut self) -> io::Result<()> {
        Ok(())
    }
}

pub(crate) fn encode(
    previous: Checkpoint,
    meta: Meta<'_>,
    catalog: &Mutex<Catalog>,
    journal: Journal,
    stopped: impl Fn() -> bool,
) -> io::Result<Option<(Checkpoint, Vec<u8>)>> {
    let Some(paths) = catalog.lock().map_err(|_| invalid())?.pending().cloned() else {
        return Ok(None);
    };
    let changes = previous.changes + paths.len();
    if changes > MAX_CHANGES {
        return Ok(None);
    }
    let mut w = Batch(Vec::new(), MAX_BYTES - previous.bytes);
    let mut buf = Vec::new();
    let result = (|| -> io::Result<Hash> {
        w.write_all(&FORMAT.to_le_bytes())?;
        w.write_all(&previous.tail)?;
        w.write_all(&journal.id.to_le_bytes())?;
        w.write_all(&journal.next.to_le_bytes())?;
        w.write_all(&(paths.len() as u32).to_le_bytes())?;
        for path in paths {
            if stopped() {
                return Err(invalid());
            }
            write_text(&mut w, meta.relative(&path)?)?;
            let dir = catalog.lock().map_err(|_| invalid())?.directory(&path);
            if let Some((b, group)) = dir {
                w.write_all(&[PUT])?;
                write_entries(&mut w, &b, group, &mut buf, &stopped)?;
            } else {
                w.write_all(&[DELETE])?;
            }
        }
        let tail: Hash = Sha256::digest(&w.0).into();
        w.write_all(&tail)?;
        Ok(tail)
    })();
    match result {
        Err(e) if e.kind() == io::ErrorKind::FileTooLarge => Ok(None),
        Err(e) => Err(e),
        Ok(tail) => Ok(Some((
            Checkpoint { journal, tail, changes, bytes: previous.bytes + w.0.len(), ..previous },
            w.0,
        ))),
    }
}
