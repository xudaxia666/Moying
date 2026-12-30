use super::*;
use crate::{
    cache::{Checkpoint, Meta},
    catalog::MAX_CHANGES,
};
use platform::storage::Pending;
use std::{
    fs::File,
    io::{self, Read, Seek, SeekFrom, Write},
    os::windows::{fs::OpenOptionsExt, io::AsRawHandle},
};
use windows_sys::Win32::Storage::FileSystem::{
    GetFileInformationByHandle, BY_HANDLE_FILE_INFORMATION, FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ,
};

// 切换范围、拔插或重建时新旧扫描线程可短暂并存。只串行化取文件和提交，不锁住查询或整卷扫描。
static FILES: Mutex<()> = Mutex::new(());
const SAVE_INTERVAL: Duration = Duration::from_secs(900);
const MERGE_SECONDS: u64 = 3600;

#[derive(Default)]
pub(super) struct Persistence {
    state: Option<Checkpoint>,
    last_save: Duration,
    last_merge: Duration,
    initial_age: Duration,
}

fn open_cache(path: &Path) -> Result<Option<File>> {
    match File::options().read(true).custom_flags(FILE_FLAG_OPEN_REPARSE_POINT).open(path) {
        Ok(file) => {
            let attr = file.metadata()?;
            ensure!(attr.is_file() && !is_link(&attr), "索引文件不可用");
            Ok(Some(file))
        }
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(None),
        Err(e) => Err(e.into()),
    }
}

fn matches_version(file: &mut File, bytes: u64, tail: Option<[u8; 32]>) -> Result<bool> {
    if file.metadata()?.len() != bytes {
        return Ok(false);
    }
    if let Some(expected) = tail {
        file.seek(SeekFrom::End(-32))?;
        let mut actual = [0; 32];
        file.read_exact(&mut actual)?;
        return Ok(actual == expected);
    }
    Ok(true)
}

impl Scanner {
    fn cancelled(&self) -> bool {
        self.index.stopped() && !self.index.persist.load(Ordering::Acquire)
    }
    pub(super) fn load(&mut self) -> Result<Persistence> {
        let (base, log) = {
            let _guard = lock(&FILES);
            ensure!(guid(&self.volume().id), "卷标识无效");
            self.storage.check_directory()?;
            let Some(base) = open_cache(&self.storage.cache(self.volume()))? else {
                return Ok(Persistence::default());
            };
            let mut log = Vec::new();
            if let Some(file) = open_cache(&self.storage.delta(self.volume()))? {
                let size = file.metadata()?.len();
                ensure!(size > 0 && size <= cache::MAX_BYTES as u64, "增量大小无效");
                file.take(size).read_to_end(&mut log)?;
                ensure!(log.len() as u64 == size, "增量已截断");
            }
            (base, log)
        };
        let initial_age = base.metadata()?.modified()?.elapsed().unwrap_or_default();
        let mut verified = HashSet::new();
        let header = self.volume().header(&self.options);
        let meta = Meta::parse(&header).map_err(|_| anyhow::anyhow!("卷信息无效"))?;
        // 包括增量新目录在内，整卷重验范围、权限和尾校验后一次发布，失败不沿用任何游标。
        let (fresh, state) = cache::load(
            base,
            &log,
            meta,
            |s| {
                let p = Path::new(s);
                !self.filter.matches(p) && can_list(p, &self.root, &mut verified)
            },
            || self.index.stopped(),
        )?;
        self.check()?;
        self.journal =
            if fresh.pending().is_some_and(|p| p.is_empty()) { state.journal } else { Journal::default() };
        *lock(&self.index.catalog) = fresh;
        Ok(Persistence { state: Some(state), initial_age, ..Default::default() })
    }
    fn replace(&self, meta: Meta<'_>) -> Result<Checkpoint> {
        let mut state = Checkpoint::default();
        let pending = Pending::create(&self.storage.path, |f| {
            state = cache::save(f, meta, &self.index.catalog, self.journal, || self.cancelled())?;
            Ok(())
        })?;
        let _guard = lock(&FILES);
        ensure!(!self.cancelled(), "写入已取消");
        self.storage.check_directory()?;
        let delta = self.storage.delta(self.volume());
        let old = open_cache(&delta)?.is_some();
        // 先原子替换，再丢弃已合并的增量。中间崩溃会留下代次不匹配的旧日志，加载时拒绝。
        pending.replace(&self.storage.cache(self.volume()), false)?;
        if old {
            fs::remove_file(delta)?;
        }
        Ok(state)
    }
    // 缓存被外部移除、截断或已换代时不能盲目追加。返回 false 让调用者用当前完整目录修复。
    fn append(&self, old: Checkpoint, data: &[u8]) -> Result<bool> {
        let _guard = lock(&FILES);
        ensure!(!self.cancelled(), "写入已取消");
        self.storage.check_directory()?;
        let Some(mut base) = open_cache(&self.storage.cache(self.volume()))? else {
            return Ok(false);
        };
        if !matches_version(&mut base, old.base_bytes, old.base_tail)? {
            return Ok(false);
        }
        let path = self.storage.delta(self.volume());
        let opened = File::options()
            .read(true)
            .write(true)
            .create_new(old.bytes == 0)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
            .share_mode(FILE_SHARE_READ)
            .open(&path);
        let mut f = match opened {
            Err(e) if matches!(e.kind(), io::ErrorKind::NotFound | io::ErrorKind::AlreadyExists) => {
                return Ok(false);
            }
            other => other?,
        };
        // 追加会修改原文件，不能跟随重解析点，也不能经硬链接改到其他文件。
        let mut info = BY_HANDLE_FILE_INFORMATION::default();
        ensure!(
            unsafe { GetFileInformationByHandle(f.as_raw_handle(), &mut info) } != 0
                && info.nNumberOfLinks == 1
                && !is_link(&f.metadata()?),
            "增量文件不可用"
        );
        if !matches_version(&mut f, old.bytes as u64, (old.bytes != 0).then_some(old.tail))? {
            return Ok(false);
        }
        if let Err(e) = f.write_all(data).and_then(|()| f.sync_all()) {
            // 失败时保留待写集合。回滚也失败则下次校验拒绝残批，不推进游标。
            if old.bytes == 0 {
                drop(f);
                let _ = fs::remove_file(path);
            } else {
                let _ = f.set_len(old.bytes as u64).and_then(|()| f.sync_all());
            }
            return Err(e.into());
        }
        Ok(true)
    }
}

impl Persistence {
    fn due(&self, now: Duration, interval: i32) -> bool {
        let period = MERGE_SECONDS.max(interval.clamp(0, 86400) as u64);
        self.initial_age.saturating_add(now.saturating_sub(self.last_merge)) >= Duration::from_secs(period)
    }

    // 时间只决定何时允许合并。增量足够小就继续追加，启动、退出和跨过整点都不强制重写。
    pub(super) fn flush(&mut self, s: &Scanner, now: Duration, force: bool) -> Result<()> {
        if !force && now.saturating_sub(self.last_save) < SAVE_INTERVAL {
            return Ok(());
        }
        if self.state.is_some_and(|v| v.journal == s.journal)
            && lock(&s.index.catalog).pending().is_some_and(|p| p.is_empty())
        {
            return Ok(());
        }
        self.last_save = now;
        ensure!(guid(&s.volume().id) && !s.cancelled(), "卷已停止或无效");
        fs::create_dir_all(&s.storage.path)?;
        s.storage.check_directory()?;
        let header = s.volume().header(&s.options);
        let meta = Meta::parse(&header).map_err(|_| anyhow::anyhow!("卷信息无效"))?;
        if let Some(old) = self.state {
            let due = self.due(now, s.index.interval.load(Ordering::Acquire));
            let batch = cache::encode(old, meta, &s.index.catalog, s.journal, || s.cancelled())?;
            if let Some((next, data)) = batch {
                let threshold = (old.base_bytes as usize / 4).clamp(64 * 1024, cache::MAX_BYTES / 2);
                let merge = due && (next.bytes >= threshold || next.changes >= MAX_CHANGES / 2);
                if !merge && s.append(old, &data)? {
                    self.state = Some(next);
                    lock(&s.index.catalog).saved();
                    return Ok(());
                }
            } else if !due && !force {
                // 高峰期触及硬上限时在内存继续合并，等允许合并或正常退出再提交。
                return Ok(());
            }
        }
        self.state = Some(s.replace(meta)?);
        self.initial_age = Duration::ZERO;
        self.last_merge = now;
        lock(&s.index.catalog).saved();
        Ok(())
    }
}
