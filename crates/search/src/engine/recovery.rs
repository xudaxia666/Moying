//! 只操作合成卷。快速模式注入服务回包，绝不请求系统盘或已安装的共享服务。
use super::*;
use crate::{protocol::Update, Kind, Rows};
use std::{fs::File, os::windows::fs::OpenOptionsExt};
use windows_sys::Win32::{
    Foundation::LocalFree,
    Security::{Authorization::*, SetFileSecurityW, DACL_SECURITY_INFORMATION},
};

struct Sample {
    dir: PathBuf,
    storage: Storage,
    volume: Volume,
}

impl Sample {
    fn new() -> Self {
        let dir = platform::storage::temporary(&std::env::temp_dir(), "index-recovery");
        let root = dir.join("sample");
        fs::create_dir_all(&root).unwrap();
        let volume = Volume {
            root: root.to_str().unwrap().to_owned(),
            id: "745549a10c8d49fb8000ff032b764460".into(),
            portable: false,
            ntfs: true,
        };
        let storage = Storage::new(&dir, &root);
        Self { dir, storage, volume }
    }
    fn scanner(&self) -> Scanner {
        let mut opt = Options { update_interval_seconds: 300, ..Default::default() };
        opt.set_paths(&[r"**\node_modules".into()]).unwrap();
        Scanner::new(self.volume.clone(), self.storage.clone(), opt)
    }
    fn base(&self) -> PathBuf {
        self.storage.cache(&self.volume)
    }
    fn delta(&self) -> PathBuf {
        self.storage.delta(&self.volume)
    }
    fn reload(&self) -> Scanner {
        let mut s = self.scanner();
        s.load().unwrap();
        s
    }
    fn invalid(&self) {
        let mut s = self.scanner();
        assert!(s.load().is_err());
        assert_eq!(s.index.count(), 0);
        assert_eq!(s.journal, Journal::default());
    }
}
impl Drop for Sample {
    fn drop(&mut self) {
        fs::remove_dir_all(&self.dir).unwrap();
    }
}

fn rows(s: &Scanner, term: &str) -> Rows {
    Rows::run(std::slice::from_ref(&s.index), term, Kind::All, false, &AtomicBool::new(false)).unwrap()
}

fn flush(p: &mut Persistence, s: &Scanner, secs: u64) {
    p.flush(s, Duration::from_secs(secs), false).unwrap();
}

#[test]
fn offline_changes_fast_cursor_and_service_fallback() {
    let sample = Sample::new();
    let mut s = sample.scanner();
    let mut p = Persistence::default();
    let old = s.root.join("Foo");
    fs::create_dir_all(old.join("子目录")).unwrap();
    fs::write(old.join(r"子目录\原稿.PDF"), []).unwrap();
    s.options.fast = true;
    let first = Journal { id: 22, next: 45 };
    s.reconcile_with(false, |v, from, _| {
        assert_eq!(from, Journal::default());
        Ok(Update {
            full: true,
            point: first,
            folders: vec![
                v.root.clone(),
                old.to_str().unwrap().into(),
                old.join("子目录").to_str().unwrap().into(),
            ],
        })
    })
    .unwrap();
    p.flush(&s, Duration::ZERO, true).unwrap();
    let base = fs::read(sample.base()).unwrap();
    let new = s.root.join("foo");
    fs::rename(&old, &new).unwrap();
    let mut s = sample.scanner();
    s.options.fast = true;
    let mut p = s.load().unwrap();
    let next = Journal { id: 22, next: 90 };
    s.reconcile_with(false, |v, from, _| {
        assert_eq!(from, first);
        Ok(Update { full: false, point: next, folders: vec![v.root.clone()] })
    })
    .unwrap();
    p.flush(&s, Duration::ZERO, true).unwrap();
    let reloaded = sample.reload();
    assert_eq!(reloaded.journal, next);
    assert_eq!(reloaded.index.count(), 3);
    assert_eq!(rows(&reloaded, "*.pdf").row(0).unwrap().path(), new.join(r"子目录\原稿.PDF"));
    // 只有游标变化也要作为独立批次保存，不能把已完成的增量回放丢失。
    let point = Journal { id: 22, next: 121 };
    s.reconcile_with(false, |_, from, _| {
        assert_eq!(from, next);
        Ok(Update { full: false, point, folders: vec![] })
    })
    .unwrap();
    flush(&mut p, &s, 900);
    assert_eq!(sample.reload().journal, point);
    fs::remove_dir_all(&new).unwrap();
    fs::create_dir_all(s.root.join("node_modules")).unwrap();
    fs::write(s.root.join(r"node_modules\ignored.txt"), []).unwrap();
    s.reconcile_with(false, |_, from, _| {
        assert_eq!(from, point);
        anyhow::bail!("模拟服务不可用")
    })
    .unwrap();
    assert_eq!(s.index.progress().retry, 30);
    assert!(!s.index.progress().ntfs);
    flush(&mut p, &s, 1800);
    let reloaded = sample.reload();
    assert_eq!(reloaded.journal, Journal::default());
    assert_eq!(reloaded.index.count(), 0);
    assert_eq!(lock(&reloaded.index.catalog).len(), 1);
    assert_eq!(fs::read(sample.base()).unwrap(), base);
    // 模拟监听溢出后的全卷校验及恢复。
    fs::write(s.root.join("恢复.txt"), []).unwrap();
    s.journal = Journal::default();
    s.reconcile_with(false, |v, from, _| {
        assert_eq!(from, Journal::default());
        Ok(Update { full: true, point, folders: vec![v.root.clone()] })
    })
    .unwrap();
    flush(&mut p, &s, 2700);
    assert!(s.index.progress().ntfs);
    assert_eq!(sample.reload().journal, point);
    assert_eq!(rows(&sample.reload(), "恢复").count, 1);
}

#[test]
fn damaged_or_mismatched_batches_never_publish_partial_results() {
    let sample = Sample::new();
    let mut s = sample.scanner();
    let mut p = Persistence::default();
    s.reconcile(false).unwrap();
    p.flush(&s, Duration::ZERO, true).unwrap();
    let base = fs::read(sample.base()).unwrap();
    let mut first = Vec::new();
    for i in 1..=3 {
        fs::write(s.root.join(format!("{i}.pdf")), []).unwrap();
        s.refresh(&s.root, false).unwrap();
        s.journal = Journal { id: 44, next: i as i64 };
        flush(&mut p, &s, 900 * i);
        if i == 1 {
            first = fs::read(sample.delta()).unwrap();
        }
    }
    let good = fs::read(sample.delta()).unwrap();
    let mut flipped = good.clone();
    flipped[41] ^= 1;
    for damaged in [
        Vec::new(),
        flipped,
        good[..good.len() - 1].to_vec(),
        good[first.len()..].to_vec(),
        [first.as_slice(), good.as_slice()].concat(),
        [good.as_slice(), &[1]].concat(),
    ] {
        fs::write(sample.delta(), damaged).unwrap();
        sample.invalid();
    }
    // 恰好只剩完整的第一批时必须从该批游标继续，不能前移到丢失的批次。
    fs::write(sample.delta(), first).unwrap();
    let partial = sample.reload();
    assert_eq!((partial.index.count(), partial.journal.next), (1, 1));
    fs::write(sample.delta(), &good).unwrap();
    let mut corrupt = base.clone();
    corrupt[12] ^= 1;
    fs::write(sample.base(), &corrupt).unwrap();
    sample.invalid();
    fs::write(sample.base(), &base).unwrap();
    let restored = sample.reload();
    assert_eq!((restored.index.count(), restored.journal.next), (3, 3));
    let mut other = sample.scanner();
    other.options.set_paths(&[]).unwrap();
    assert!(other.load().is_err());
    let mut second_volume = sample.volume.clone();
    second_volume.id = "00000000000000000000000000000000".into();
    fs::write(sample.storage.cache(&second_volume), base).unwrap();
    fs::write(sample.storage.delta(&second_volume), good).unwrap();
    let mut other = Scanner::new(second_volume, sample.storage.clone(), s.options.clone());
    assert!(other.load().is_err());
}

#[test]
fn lost_notifications_on_shutdown_recheck_offline_changes_once() {
    let sample = Sample::new();
    let mut s = sample.scanner();
    s.reconcile(false).unwrap();
    s.journal = Journal { id: 7, next: 20 };
    let mut save = Persistence::default();
    save.flush(&s, Duration::ZERO, true).unwrap();
    let base = fs::read(sample.base()).unwrap();
    fs::write(s.root.join("已收到.txt"), []).unwrap();
    let mut changes = Changes::default();
    changes.normal.insert(s.root.clone(), false);
    s.index.stop(true);
    changes.finish(&mut s, true).unwrap();
    save.flush(&s, Duration::from_secs(12), true).unwrap();
    fs::write(s.root.join("离线.txt"), []).unwrap();
    let mut next = sample.scanner();
    let mut save = next.load().unwrap();
    assert_eq!(next.journal, Journal::default());
    assert_eq!(rows(&next, "已收到").count, 1);
    assert_eq!(rows(&next, "离线").count, 0);
    next.reconcile(false).unwrap();
    save.flush(&next, Duration::ZERO, true).unwrap();
    let log = fs::read(sample.delta()).unwrap();
    let mut restarted = sample.scanner();
    let mut save = restarted.load().unwrap();
    assert_eq!(restarted.index.count(), 2);
    restarted.reconcile(false).unwrap();
    save.flush(&restarted, Duration::ZERO, true).unwrap();
    flush(&mut save, &restarted, 86400);
    restarted.index.stop(true);
    save.flush(&restarted, Duration::from_secs(86401), true).unwrap();
    assert_eq!(fs::read(sample.base()).unwrap(), base);
    assert_eq!(fs::read(sample.delta()).unwrap(), log);
}

#[test]
fn failed_write_retries_and_disable_preserves_last_commit() {
    let sample = Sample::new();
    let mut s = sample.scanner();
    let mut p = Persistence::default();
    s.reconcile(false).unwrap();
    p.flush(&s, Duration::ZERO, true).unwrap();
    fs::write(s.root.join("一.txt"), []).unwrap();
    s.refresh(&s.root, false).unwrap();
    flush(&mut p, &s, 900);
    let log = fs::read(sample.delta()).unwrap();
    let locked = File::options().read(true).share_mode(0).open(sample.delta()).unwrap();
    fs::write(s.root.join("二.txt"), []).unwrap();
    s.refresh(&s.root, false).unwrap();
    assert!(p.flush(&s, Duration::from_secs(1800), false).is_err());
    drop(locked);
    assert_eq!(fs::read(sample.delta()).unwrap(), log);
    assert_eq!(sample.reload().index.count(), 1);
    flush(&mut p, &s, 2700);
    assert_eq!(sample.reload().index.count(), 2);
    fs::write(s.root.join("三.txt"), []).unwrap();
    s.refresh(&s.root, false).unwrap();
    s.index.stop(false);
    assert!(p.flush(&s, Duration::from_secs(2800), true).is_err());
    assert_eq!(sample.reload().index.count(), 2);
    let mut restarted = sample.scanner();
    let mut state = restarted.load().unwrap();
    restarted.reconcile(false).unwrap();
    state.flush(&restarted, Duration::ZERO, true).unwrap();
    assert_eq!(sample.reload().index.count(), 3);
    // 运行中被截断时不把新批次接到坏尾部，直接用当前完整目录修复。
    File::options().write(true).open(sample.delta()).unwrap().set_len(7).unwrap();
    fs::write(s.root.join("四.txt"), []).unwrap();
    restarted.refresh(&restarted.root, false).unwrap();
    flush(&mut state, &restarted, 900);
    assert!(!sample.delta().exists());
    assert_eq!(sample.reload().index.count(), 4);
}

#[test]
fn long_interval_and_interrupted_merge() {
    let sample = Sample::new();
    let mut s = sample.scanner();
    let mut p = Persistence::default();
    s.reconcile(false).unwrap();
    p.flush(&s, Duration::ZERO, true).unwrap();
    let base = fs::read(sample.base()).unwrap();
    // 构造一个超过最小合并阈值的目录。只用作缓存记录，不访问同名文件。
    let mut b = Block::default();
    b.dirs.push(s.root.to_str().unwrap()).unwrap();
    for i in 0..3000 {
        b.names.push(&format!("目录样本-{i:04}.pdf")).unwrap();
        b.data.push(1);
    }
    b.starts = vec![0, 3000];
    s.put(b.clone()).unwrap();
    flush(&mut p, &s, 900);
    // 实时更新也不能让例行合并落在一小时内。
    s.index.interval.store(0, Ordering::Release);
    b.data[14] = 3;
    s.put(b.clone()).unwrap();
    flush(&mut p, &s, 1800);
    assert_eq!(fs::read(sample.base()).unwrap(), base);
    s.index.interval.store(7200, Ordering::Release);
    b.data[14] = 4;
    s.put(b.clone()).unwrap();
    flush(&mut p, &s, 3600);
    assert_eq!(fs::read(sample.base()).unwrap(), base);
    let old = fs::read(sample.delta()).unwrap();
    assert!(old.len() > 64 * 1024);
    b.data[14] = 2;
    s.put(b).unwrap();
    let locked = File::options().read(true).share_mode(0).open(sample.base()).unwrap();
    assert!(p.flush(&s, Duration::from_secs(7200), false).is_err());
    drop(locked);
    assert_eq!(fs::read(sample.base()).unwrap(), base);
    assert_eq!(fs::read(sample.delta()).unwrap(), old);
    assert_eq!(rows(&sample.reload(), "0014").row(0).unwrap().ticks, 4);
    flush(&mut p, &s, 8100);
    assert!(!sample.delta().exists());
    let merged = sample.reload();
    assert_eq!(merged.index.count(), 3000);
    assert_eq!(rows(&merged, "0014").row(0).unwrap().ticks, 2);
    fs::write(sample.delta(), old).unwrap();
    sample.invalid();
}

// 仅更改本用例新建子目录当前用户的列举权。即使断言中止也先恢复，以便回收测试目录。
struct Denied(PathBuf);
impl Denied {
    fn set(&self, denied: bool) {
        let sid = platform::security::user_sid().unwrap();
        let deny = if denied { format!("(D;;0x1;;;{sid})") } else { String::new() };
        let acl = platform::wide(format!("D:P{deny}(A;;FA;;;{sid})"));
        unsafe {
            let mut desc = std::ptr::null_mut();
            assert_ne!(
                ConvertStringSecurityDescriptorToSecurityDescriptorW(
                    acl.as_ptr(),
                    SDDL_REVISION_1,
                    &mut desc,
                    std::ptr::null_mut()
                ),
                0
            );
            let ok = SetFileSecurityW(platform::wide(&self.0).as_ptr(), DACL_SECURITY_INFORMATION, desc);
            LocalFree(desc);
            assert_ne!(ok, 0);
        }
    }
}
impl Drop for Denied {
    fn drop(&mut self) {
        self.set(false);
    }
}

#[test]
fn revocation_precedes_normal_batch_and_covers_base_and_new_directories() {
    let sample = Sample::new();
    let mut s = sample.scanner();
    let mut p = Persistence::default();
    let parent = s.root.join("restricted");
    fs::create_dir_all(&parent).unwrap();
    fs::write(parent.join("old.pdf"), []).unwrap();
    s.reconcile(false).unwrap();
    p.flush(&s, Duration::ZERO, true).unwrap();
    fs::create_dir_all(parent.join("new")).unwrap();
    fs::write(parent.join(r"new\new.pdf"), []).unwrap();
    s.refresh(&parent, false).unwrap();
    s.journal = Journal { id: 12, next: 34 };
    flush(&mut p, &s, 900);
    assert_eq!(rows(&sample.reload(), "*.pdf").count, 2);
    let deny = Denied(parent.clone());
    deny.set(true);
    assert!(!can_list(&parent, &s.root, &mut HashSet::new()));
    let filtered = sample.reload();
    assert_eq!(rows(&filtered, "*.pdf").count, 0);
    assert_eq!(filtered.journal, Journal::default());
    let mut changes = Changes::default();
    changes.security.insert(parent.clone(), true);
    changes.normal.insert(s.root.clone(), false);
    changes.apply(&mut s, false).unwrap();
    assert_eq!(changes.normal.len(), 1);
    assert_eq!(rows(&s, "*.pdf").count, 0);
    flush(&mut p, &s, 1800);
    drop(deny);
    assert_eq!(rows(&sample.reload(), "*.pdf").count, 0);
    s.refresh(&s.root, false).unwrap();
    flush(&mut p, &s, 2700);
    assert_eq!(rows(&sample.reload(), "*.pdf").count, 2);
}
