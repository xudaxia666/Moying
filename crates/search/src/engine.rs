mod persistence;
use crate::{
    cache,
    catalog::Catalog,
    index::{Block, MAX_TICKS},
    protocol::{self, Journal},
    storage::*,
    watch::{Event, Watch},
};
use anyhow::{ensure, Context, Result};
use persistence::Persistence;
use platform::storage::is_link;
use std::{
    collections::{HashMap, HashSet},
    fs,
    os::windows::fs::MetadataExt,
    path::{Path, PathBuf},
    sync::{
        atomic::{AtomicBool, AtomicI32, Ordering},
        mpsc::{self, Receiver},
        Arc, Mutex, MutexGuard,
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};

#[derive(Debug, Default, Clone)]
pub struct Progress {
    pub scanning: bool,
    pub ntfs: bool,
    pub skipped: u64,
    pub warning: String,
    pub retry: u64,
    pub journal: Journal,
}
pub struct Index {
    pub volume: Volume,
    pub catalog: Mutex<Catalog>,
    state: Mutex<Progress>,
    stop: AtomicBool,
    persist: AtomicBool,
    pub interval: AtomicI32,
}
pub fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(|e| e.into_inner())
}
impl Index {
    fn new(volume: Volume, interval: i32) -> Self {
        Self {
            volume,
            catalog: Mutex::new(Catalog::default()),
            state: Mutex::new(Progress { scanning: true, ..Progress::default() }),
            stop: AtomicBool::new(false),
            persist: AtomicBool::new(false),
            interval: AtomicI32::new(interval),
        }
    }
    pub fn progress(&self) -> Progress {
        lock(&self.state).clone()
    }
    pub fn stopped(&self) -> bool {
        self.stop.load(Ordering::Acquire)
    }
    pub fn revision(&self) -> u64 {
        lock(&self.catalog).revision
    }
    pub fn count(&self) -> u32 {
        lock(&self.catalog).count
    }
    fn stop(&self, persist: bool) {
        self.persist.store(persist, Ordering::Release);
        self.stop.store(true, Ordering::Release)
    }
}
struct Scanner {
    index: Arc<Index>,
    storage: Storage,
    options: Options,
    filter: Exclusions,
    root: PathBuf,
    journal: Journal,
    retry: Option<(Instant, u64)>,
    applying: bool,
}
impl Scanner {
    fn new(volume: Volume, storage: Storage, options: Options) -> Self {
        Self {
            root: PathBuf::from(&volume.root),
            index: Arc::new(Index::new(volume, options.update_interval_seconds)),
            filter: Exclusions::new(&options, &storage.path),
            storage,
            options,
            journal: Journal::default(),
            retry: None,
            applying: false,
        }
    }
    fn check(&self) -> Result<()> {
        ensure!(
            !self.index.stopped() || (self.applying && self.index.persist.load(Ordering::Acquire)),
            "已停止扫描"
        );
        Ok(())
    }
    fn set_status(&self, f: impl FnOnce(&mut Progress)) {
        f(&mut lock(&self.index.state))
    }
    fn volume(&self) -> &Volume {
        &self.index.volume
    }
    fn read(&self, path: &Path) -> Result<(Block, Vec<PathBuf>)> {
        self.check()?;
        let attr = path.symlink_metadata()?;
        ensure!(attr.is_dir() && !is_link(&attr), "已跳过链接目录");
        let mut block = Block::default();
        let mut children = Vec::new();
        block
            .dirs
            .push(path.to_str().context("目录编码不可用")?)
            .map_err(|_| anyhow::anyhow!("目录名称无效"))?;
        block.starts.push(0);
        for (i, entry) in fs::read_dir(path)?.enumerate() {
            if i % 512 == 0 {
                self.check()?
            }
            let item = entry?;
            let Ok(meta) = item.metadata() else { continue };
            let dir = meta.is_dir();
            if (dir || path == self.root) && self.filter.matches(&item.path()) {
                continue;
            }
            let os = item.file_name();
            let Some(name) = os.to_str() else { continue };
            if name.is_empty() || name.contains(['\\', '/', ':', '\0']) || matches!(name, "." | "..") {
                continue;
            }
            if dir && !is_link(&meta) {
                children.push(item.path())
            }
            // 快照使用公元 1 年起的 100 纳秒计数。Windows 文件时间的纪元为 1601 年。
            let ticks =
                meta.last_write_time().saturating_add(504_911_232_000_000_000).min(MAX_TICKS as u64) as i64;
            block.names.push(name).map_err(|_| anyhow::anyhow!("文件名过长"))?;
            block.data.push(if dir { ticks | i64::MIN } else { ticks });
        }
        block.starts.push(u32::try_from(block.data.len())?);
        Ok((block, children))
    }
    fn put(&self, block: Block) -> Result<()> {
        lock(&self.index.catalog).put(block).map_err(|_| anyhow::anyhow!("索引空间不足"))
    }
    fn skip(&self, path: &Path) {
        self.set_status(|s| {
            s.skipped += 1;
            if path == self.root {
                s.warning = "磁盘暂时不可访问".into()
            }
        });
    }
    fn tree(&self, root: &Path) -> Result<()> {
        let mut stack = vec![root.to_owned()];
        while let Some(p) = stack.pop() {
            self.check()?;
            if self.filter.matches(&p) {
                continue;
            }
            match self.read(&p) {
                Ok((block, children)) => {
                    self.put(block)?;
                    stack.extend(children)
                }
                Err(_) => self.skip(&p),
            }
        }
        Ok(())
    }
    fn remove(&self, path: Option<&str>) -> Result<()> {
        lock(&self.index.catalog).remove(path).map_err(|_| anyhow::anyhow!("无法更新目录索引"))
    }
    fn refresh(&self, path: &Path, recursive: bool) -> Result<()> {
        if !path.starts_with(&self.root) || self.filter.matches(path) {
            return Ok(());
        }
        let Some(name) = path.to_str() else { return Ok(()) };
        if !can_list(path, &self.root, &mut HashSet::new()) {
            if recursive || lock(&self.index.catalog).get(name).is_some() {
                self.remove(Some(name))?
            }
            return Ok(());
        }
        if recursive {
            self.remove(Some(name))?;
            return self.tree(path);
        }
        let mut previous = HashSet::new();
        {
            let index = lock(&self.index.catalog);
            if let Some((b, i)) = index.get(name) {
                let mut data = vec![];
                for k in b.range(i).filter(|&j| b.data[j] < 0) {
                    previous.insert(path.join(b.names.read(k, &mut data)));
                }
            }
        }
        let Ok((b, children)) = self.read(path) else {
            self.skip(path);
            return self.remove(Some(name));
        };
        self.put(b)?;
        for child in &children {
            previous.remove(child);
        }
        // 先删除再新增。只改大小写时，按忽略大小写的前缀清旧树不能同时删掉新树。
        for stale in previous {
            if let Some(s) = stale.to_str() {
                if lock(&self.index.catalog).get(s).is_some() {
                    self.remove(Some(s))?
                }
            }
        }
        for child in children {
            if lock(&self.index.catalog).get(child.to_str().unwrap_or("")).is_none() {
                self.tree(&child)?
            }
        }
        Ok(())
    }

    fn fast(&mut self, update: protocol::Update) -> Result<()> {
        if update.full {
            lock(&self.index.catalog).begin_scan();
            let mut verified = HashSet::new();
            for path in &update.folders {
                self.check()?;
                let p = Path::new(path);
                if self.filter.matches(p) {
                    continue;
                }
                if !can_list(p, &self.root, &mut verified) {
                    self.skip(p);
                    continue;
                }
                match self.read(p) {
                    Ok((b, _)) => self.put(b)?,
                    Err(_) => self.skip(p),
                }
            }
            self.check()?;
            self.remove(None)?;
        } else {
            for path in &update.folders {
                self.check()?;
                self.refresh(Path::new(path), false)?
            }
        }
        self.check()?;
        self.journal = update.point;
        if self.retry.is_some() {
            self.storage.log(self.volume(), "加速已恢复", 0)
        }
        self.retry = None;
        self.set_status(|s| {
            s.ntfs = true;
            s.retry = 0;
            s.journal = self.journal;
            s.warning.clear()
        });
        Ok(())
    }
    fn reconcile(&mut self, retry: bool) -> Result<()> {
        self.reconcile_with(retry, protocol::fetch)
    }
    fn reconcile_with(
        &mut self,
        retry: bool,
        fetch: impl FnOnce(&Volume, Journal, &AtomicBool) -> Result<protocol::Update>,
    ) -> Result<()> {
        if !retry {
            self.set_status(|s| {
                s.scanning = true;
                s.skipped = 0;
                s.warning.clear()
            })
        }
        if self.options.fast && self.volume().ntfs && !self.volume().portable {
            let update = fetch(self.volume(), self.journal, &self.index.stop);
            // 退出取消了后台重试，尚未应用服务回包，保留普通扫描的待写数据走收尾流程。
            if retry && self.index.stopped() {
                return Ok(());
            }
            if let Err(e) = update.and_then(|u| self.fast(u)) {
                self.check()?;
                let delay = self.retry.map_or(30, |(_, t)| (t * 2).min(900));
                self.retry = Some((Instant::now(), delay));
                let code = e.downcast_ref::<std::io::Error>().and_then(|v| v.raw_os_error()).unwrap_or(-1);
                self.storage.log(self.volume(), "快速索引失败", code);
                self.set_status(|s| {
                    s.ntfs = false;
                    s.retry = delay;
                    s.warning = format!("加速不可用，已用普通扫描，{delay} 秒后重试（{code}）")
                });
                if retry {
                    return Ok(());
                }
            } else {
                return Ok(());
            }
        }
        self.journal = Journal::default();
        self.set_status(|s| s.journal = Journal::default());
        lock(&self.index.catalog).begin_scan();
        self.tree(&self.root)?;
        self.check()?;
        self.remove(None)
    }
    fn run(&mut self, rebuild: bool) -> Result<()> {
        let (tx, rx) = mpsc::sync_channel(8192);
        let mut watcher = Watch::start(&self.root, tx.clone());
        let mut save = if rebuild {
            Persistence::default()
        } else {
            self.load().unwrap_or_else(|_| {
                self.storage.log(self.volume(), "快照校验失败，重新扫描", 0);
                Persistence::default()
            })
        };
        let clock = Instant::now();
        self.check()?;
        self.reconcile(false)?;
        let mut dirty = Changes::default();
        dirty.drain(&rx, &self.filter);
        if !dirty.reset {
            dirty.apply(self, true)?;
        }
        self.set_status(|s| s.scanning = false);
        if !dirty.reset
            && !watcher.overflow.load(Ordering::Acquire)
            && save.flush(self, clock.elapsed(), true).is_err()
        {
            self.set_status(|s| s.warning = "索引缓存写入失败。".into())
        }
        let mut batch = Instant::now();
        let mut check_watch = Instant::now();
        while !self.index.stopped() {
            thread::sleep(Duration::from_millis(160));
            if self.index.stopped() {
                break;
            }
            let interval = self.index.interval.load(Ordering::Acquire).clamp(0, 86400) as u64;
            dirty.drain(&rx, &self.filter);
            if dirty.reset
                || watcher.overflow.swap(false, Ordering::AcqRel)
                || (watcher.failed.load(Ordering::Acquire)
                    && check_watch.elapsed() >= Duration::from_secs(120))
            {
                // 丢通知时旧游标不可证明内容完整。重新建立监听后按当前权限核对全卷。
                drop(watcher);
                while rx.try_recv().is_ok() {}
                watcher = Watch::start(&self.root, tx.clone());
                dirty = Changes::default();
                self.journal = Journal::default();
                self.reconcile(false)?;
                self.set_status(|s| s.scanning = false);
                check_watch = Instant::now();
                dirty.drain(&rx, &self.filter);
                if dirty.reset || watcher.overflow.load(Ordering::Acquire) {
                    continue;
                }
            }
            let now = interval == 0
                || batch.elapsed() >= Duration::from_secs(interval)
                || dirty.normal.len() >= 8192;
            dirty.apply(self, now)?;
            if now {
                batch = Instant::now()
            }
            if self.retry.is_some_and(|(t, d)| t.elapsed() >= Duration::from_secs(d)) {
                self.reconcile(true)?
            }
            if !watcher.overflow.load(Ordering::Acquire) && save.flush(self, clock.elapsed(), false).is_err()
            {
                self.set_status(|s| s.warning = "索引缓存写入失败。".into())
            }
        }
        if self.index.persist.load(Ordering::Acquire) {
            // 正常关闭也要接收周期未到的普通通知。最后一个目录被清空时同样需要写删除记录。
            let overflow = watcher.overflow.clone();
            let failed = watcher.failed.clone();
            drop(watcher);
            dirty.drain(&rx, &self.filter);
            dirty.finish(self, overflow.load(Ordering::Acquire) || failed.load(Ordering::Acquire))?;
            if let Err(e) = save.flush(self, clock.elapsed(), true) {
                self.storage.log(self.volume(), "退出保存索引失败", 0);
                return Err(e);
            }
        }
        Ok(())
    }
}

#[derive(Default)]
struct Changes {
    normal: HashMap<PathBuf, bool>,
    security: HashMap<PathBuf, bool>,
    reset: bool,
}
impl Changes {
    fn finish(&mut self, s: &mut Scanner, lost: bool) -> Result<()> {
        // 即使监听中断也处理已收齐的通知。队列自身溢出时只优先处理撤权，
        // 普通通知可能只含重命名的一端，留给下次启动重新扫描。
        if self.reset || lost {
            s.journal = Journal::default();
        }
        self.apply(s, !self.reset)
    }
    fn drain(&mut self, rx: &Receiver<Event>, filter: &Exclusions) {
        for message in rx.try_iter().take(8192) {
            let q = if message.security { &mut self.security } else { &mut self.normal };
            for path in message.paths {
                if filter.matches(&path) {
                    continue;
                }
                if let Some(parent) = path.parent() {
                    q.entry(parent.into()).or_insert(false);
                }
                if message.security {
                    q.insert(path, true);
                }
                if q.len() > 32768 || message.security && q.len() > 8192 {
                    self.reset = true;
                    return;
                }
            }
        }
    }
    fn apply(&mut self, s: &mut Scanner, batch: bool) -> Result<()> {
        // 正常退出允许完成这一批，停用及重建仍立即取消。
        s.applying = true;
        let result = self.refresh(s, batch);
        s.applying = false;
        result
    }
    fn refresh(&mut self, s: &Scanner, batch: bool) -> Result<()> {
        // 优先处理权限撤回，避免因普通更新设置了较长周期而暴露旧数据。
        for (p, recursive) in self.security.drain() {
            s.check()?;
            s.refresh(&p, recursive)?
        }
        if batch {
            for (p, recursive) in self.normal.drain() {
                s.check()?;
                s.refresh(&p, recursive)?
            }
        }
        Ok(())
    }
}

struct Active {
    index: Arc<Index>,
    handle: JoinHandle<()>,
}
impl Active {
    fn spawn(volume: Volume, storage: Storage, options: Options, rebuild: bool) -> Self {
        let mut s = Scanner::new(volume, storage, options);
        let index = s.index.clone();
        let handle = thread::spawn(move || {
            if s.run(rebuild).is_err() && !s.index.stopped() {
                s.set_status(|p| {
                    p.warning = "索引中断，请检查磁盘访问权限后重新建库。".into();
                    p.scanning = false;
                });
            }
        });
        Self { index, handle }
    }
    fn stop(self, persist: bool) -> JoinHandle<()> {
        self.index.stop(persist);
        self.handle
    }
}

pub struct Session {
    pub storage: Storage,
    pub options: Options,
    pub connected: Vec<Volume>,
    active: Vec<Active>,
    stopping: Vec<JoinHandle<()>>,
    generation: u64,
    started: bool,
}
impl Session {
    pub fn new(storage: Storage) -> Self {
        Self {
            storage,
            options: Options::default(),
            connected: vec![],
            active: vec![],
            stopping: vec![],
            generation: 0,
            started: false,
        }
    }
    pub fn started(&self) -> bool {
        self.started
    }
    pub fn generation(&self) -> u64 {
        self.generation
    }
    pub fn start(&mut self, connected: Vec<Volume>) -> Result<()> {
        if self.started {
            return Ok(());
        }
        let mut opt = self.storage.load()?;
        if !opt.exclusions_initialized && opt.paths().is_empty() {
            opt.set_paths(&defaults(&connected))?;
            self.storage.save(&opt)?;
        } else if !self.storage.started() {
            self.storage.save(&opt)?
        }
        self.options = opt;
        self.started = true;
        self.poll(connected, false);
        Ok(())
    }
    pub fn configure(&mut self, mut next: Options, rebuild: bool) -> Result<()> {
        ensure!(self.started, "文件搜索未启用");
        let same = self.options.same_scope(&next);
        if same {
            next.excluded = self.options.excluded.clone();
            next.excluded_patterns = self.options.excluded_patterns.clone();
            next.portable_ids = self.options.portable_ids.clone();
        }
        if self.options != next {
            self.storage.save(&next)?
        }
        self.options = next;
        if !same || rebuild {
            self.retire(false);
            self.poll(self.connected.clone(), rebuild)
        } else {
            for active in &self.active {
                active.index.interval.store(self.options.update_interval_seconds, Ordering::Release)
            }
        }
        Ok(())
    }
    pub fn poll(&mut self, connected: Vec<Volume>, rebuild: bool) {
        if !self.started {
            return;
        }
        self.stopping.retain(|v| !v.is_finished());
        self.connected = connected;
        // 扫描、监听和快照共用同一种根目录拼写。扩展长度的 Win32 路径不接受正斜杠。
        for volume in &mut self.connected {
            if volume.root.contains('/') {
                volume.root = volume.root.replace('/', "\\");
            }
        }
        let mut old = std::mem::take(&mut self.active);
        for v in self.connected.iter().filter(|v| self.options.includes(v)) {
            let active = if let Some(i) = old.iter().position(|i| i.index.volume == *v) {
                old.remove(i)
            } else {
                self.generation += 1;
                Active::spawn(v.clone(), self.storage.clone(), self.options.clone(), rebuild)
            };
            self.active.push(active)
        }
        for v in old {
            self.generation += 1;
            self.stopping.push(v.stop(false))
        }
    }
    pub fn indexes(&self) -> Vec<Arc<Index>> {
        self.active.iter().map(|a| a.index.clone()).collect()
    }
    pub fn count(&self) -> u64 {
        self.active.iter().map(|a| a.index.count() as u64).sum()
    }
    pub fn revision(&self) -> u64 {
        self.active.iter().fold(self.generation << 40, |a, v| a.wrapping_add(v.index.revision()))
    }
    pub fn scanning(&self) -> bool {
        self.active.iter().any(|a| a.index.progress().scanning)
    }
    pub fn active_volume(&self, root: &str) -> Option<Arc<Index>> {
        self.active.iter().find(|i| i.index.volume.root.eq_ignore_ascii_case(root)).map(|i| i.index.clone())
    }
    pub fn check_path(&self, path: &Path) -> Result<()> {
        let active = self
            .active
            .iter()
            .find(|v| path.starts_with(&v.index.volume.root))
            .context("此磁盘当前未纳入搜索。")?;
        let v = &active.index.volume;
        let online = Volume::at(v.root.as_bytes()[0]);
        ensure!(
            online.as_ref() == Some(v)
                && self.options.includes(v)
                && !Exclusions::new(&self.options, &self.storage.path).matches(path),
            "此磁盘已断开或搜索范围已改变。"
        );
        ensure!(
            path.parent().is_some_and(|p| can_list(p, Path::new(&v.root), &mut HashSet::new()))
                && path.try_exists()?,
            "目标已被移动或无访问权限。"
        );
        Ok(())
    }
    fn retire(&mut self, persist: bool) {
        self.generation += 1;
        for active in self.active.drain(..) {
            self.stopping.push(active.stop(persist));
        }
    }
    pub fn disable(&mut self) {
        self.started = false;
        self.retire(false);
        self.connected.clear()
    }
    pub fn shutdown(&mut self) {
        self.retire(true);
        self.started = false;
        for h in self.stopping.drain(..) {
            let _ = h.join();
        }
    }
    pub fn stop_and_clear(&mut self) -> impl FnOnce() -> Result<u64> + Send + 'static {
        self.disable();
        let tasks = std::mem::take(&mut self.stopping);
        let storage = self.storage.clone();
        move || {
            for h in tasks {
                h.join().map_err(|_| anyhow::anyhow!("未能停止索引写入。"))?
            }
            storage.cache_bytes(true)
        }
    }
}
impl Drop for Session {
    fn drop(&mut self) {
        self.shutdown()
    }
}

#[cfg(test)]
mod write_volume;

#[cfg(test)]
mod recovery;

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{Kind, Rows};
    fn wait(condition: impl Fn() -> bool) {
        let start = Instant::now();
        while !condition() {
            assert!(start.elapsed() < Duration::from_secs(12), "等待目录更新超时");
            thread::sleep(Duration::from_millis(35))
        }
    }
    #[test]
    fn live_updates_switch_and_snapshot() {
        let root = platform::storage::temporary(&std::env::temp_dir(), "indexing");
        let data = root.join("test");
        let docs = data.join("合同");
        fs::create_dir_all(&docs).unwrap();
        fs::write(docs.join("资料.PDF"), [0]).unwrap();
        fs::write(data.join("合同.txt"), [0]).unwrap();
        let volume = Volume {
            root: data.to_string_lossy().replace('\\', "/"),
            id: "745549a10c8d49fb8000ff032b764460".into(),
            portable: false,
            ntfs: false,
        };
        let store = Storage::new(&root, &data);
        let mut opt = Options::default();
        opt.set_paths(&[r"**\node_modules".into()]).unwrap();
        store.save(&opt).unwrap();
        let mut s = Session::new(store.clone());
        s.start(vec![volume.clone()]).unwrap();
        wait(|| !s.scanning() && s.count() == 3);
        let stop = AtomicBool::new(false);
        let query =
            |s: &Session, text: &str, kind| Rows::run(&s.indexes(), text, kind, false, &stop).unwrap();
        let rows = query(&s, "合同", Kind::All);
        assert_eq!((rows.names, rows.count), (2, 3));
        assert_eq!(rows.row(2).unwrap().name, "资料.PDF");
        assert_eq!(query(&s, "合同 *.pdf", Kind::Pdf).count, 1);
        assert_eq!(rows.locate(docs.join("资料.PDF").to_str().unwrap()), Some(2));
        wait(|| store.cache(&volume).is_file());
        let original = fs::read(store.cache(&volume)).unwrap();
        let held = s.indexes()[0].clone();
        opt.update_interval_seconds = 1;
        s.configure(opt.clone(), false).unwrap();
        assert!(Arc::ptr_eq(&s.indexes()[0], &held));
        fs::write(docs.join("变更.mp4"), [1]).unwrap();
        wait(|| s.count() == 4);
        assert_eq!(query(&s, "变更", Kind::Video).count, 1);
        fs::create_dir_all(docs.join("node_modules")).unwrap();
        fs::write(docs.join(r"node_modules\ignored.mp4"), [2]).unwrap();
        fs::rename(&docs, data.join("历史")).unwrap();
        wait(|| query(&s, "历史", Kind::All).count == 3);
        assert_eq!(rows.row(2).unwrap().path(), docs.join("资料.PDF"));
        assert_eq!(query(&s, "合同", Kind::All).count, 1);
        opt.update_interval_seconds = 86400;
        s.configure(opt.clone(), false).unwrap();
        fs::write(data.join("尚未到期.txt"), [2]).unwrap();
        thread::sleep(Duration::from_millis(450));
        assert_eq!(s.count(), 4);
        s.shutdown();
        assert_eq!(fs::read(store.cache(&volume)).unwrap(), original);
        assert!(store.delta(&volume).is_file());
        let mut scanner = Scanner::new(held.volume.clone(), store.clone(), opt);
        scanner.load().unwrap();
        assert_eq!(scanner.index.count(), 5);
        let file = store.cache(&volume);
        let mut bytes = fs::read(&file).unwrap();
        bytes.pop();
        fs::write(&file, bytes).unwrap();
        lock(&scanner.index.catalog).clear();
        assert!(scanner.load().is_err());
        assert_eq!(scanner.index.count(), 0);
        s.start(vec![volume.clone()]).unwrap();
        wait(|| !s.scanning() && s.count() == 5 && !store.delta(&volume).exists());
        assert_eq!(query(&s, "尚未到期", Kind::All).count, 1);
        let repaired = fs::read(&file).unwrap();
        s.configure(s.options.clone(), true).unwrap();
        wait(|| !s.scanning() && s.count() == 5 && fs::read(&file).is_ok_and(|v| v != repaired));
        s.disable();
        assert!(s.indexes().is_empty());
        assert!(store.cache(&volume).is_file());
        let clear = s.stop_and_clear();
        assert!(clear().unwrap() > 0);
        assert!(!store.cache(&volume).exists());
        assert!(store.started());
        fs::remove_dir_all(root).unwrap();
    }
}
