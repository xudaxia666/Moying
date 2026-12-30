//! 单独运行该用例，避免并发测试的 I/O 进入进程计数器。
use super::*;
use crate::{Kind, Rows};
use std::fs::File;
use std::os::windows::fs::OpenOptionsExt;
use std::time::SystemTime;
use windows_sys::Win32::Storage::FileSystem::FILE_FLAG_BACKUP_SEMANTICS;
use windows_sys::Win32::System::Threading::{GetCurrentProcess, GetProcessIoCounters, IO_COUNTERS};

const DIRS: usize = 640;
const FILES: usize = 16;
const STEPS: usize = 144;

fn written() -> u64 {
    let mut io = IO_COUNTERS::default();
    assert_ne!(unsafe { GetProcessIoCounters(GetCurrentProcess(), &mut io) }, 0);
    io.WriteTransferCount
}

fn measure(f: impl FnOnce() -> Result<()>) -> u64 {
    let before = written();
    f().unwrap();
    written() - before
}

fn scanner(root: &Path) -> Scanner {
    let data = root.join("sample");
    let storage = Storage::new(root, &data);
    let options = Options { update_interval_seconds: 300, ..Options::default() };
    let volume = Volume {
        root: data.to_str().unwrap().into(),
        id: "745549a10c8d49fb8000ff032b764460".into(),
        portable: false,
        ntfs: false,
    };
    Scanner::new(volume, storage, options)
}

fn folder(dir: usize) -> String {
    format!("样本-{dir:04}")
}

fn name(i: usize) -> String {
    format!("Report-资料-{i:02}.pdf")
}

// 固定父目录时间，避免本机 NTFS 的目录时间更新时机影响同负载对照。
fn fix_time(dir: &Path) {
    File::options()
        .write(true)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
        .open(dir)
        .unwrap()
        .set_modified(SystemTime::UNIX_EPOCH + Duration::from_secs(1_700_000_000))
        .unwrap();
}

fn edit(s: &Scanner, step: usize) {
    for offset in [0, 1] {
        let dir = s.root.join(folder((step * 37 + offset) % DIRS));
        let time = SystemTime::UNIX_EPOCH + Duration::from_secs(1_700_000_000 + step as u64);
        File::options().write(true).open(dir.join(name(offset))).unwrap().set_modified(time).unwrap();
        fix_time(&dir);
        s.refresh(&dir, false).unwrap();
    }
}

// 在重新扫描之前比较全部结果，防止本轮目录扫描掩盖漏写。
fn results(s: &Scanner) -> Vec<(PathBuf, bool, i64)> {
    let query = |term, kind| {
        Rows::run(std::slice::from_ref(&s.index), term, kind, false, &AtomicBool::new(false)).unwrap()
    };
    let rows = query("", Kind::All);
    assert_eq!(rows.count as usize, DIRS * (1 + FILES));
    assert_eq!(query("样本-0001 *.pdf", Kind::Pdf).count as usize, FILES);
    let mut all = (0..rows.count)
        .map(|i| {
            let row = rows.row(i).unwrap();
            (row.path(), row.is_dir, row.ticks)
        })
        .collect::<Vec<_>>();
    all.sort_unstable();
    all
}

#[test]
#[ignore = "独占进程计量真实文件写入，见 docs/search-index-writes.md"]
fn index_write_volume() {
    let root = platform::storage::temporary(&std::env::temp_dir(), "index-io");
    let mut s = scanner(&root);
    for dir in 0..DIRS {
        let path = s.root.join(folder(dir));
        fs::create_dir_all(&path).unwrap();
        for i in 0..FILES {
            File::create(path.join(name(i))).unwrap();
        }
        fix_time(&path);
    }
    let started = Instant::now();
    let mut save = Persistence::default();
    let cold = measure(|| {
        s.reconcile(false)?;
        save.flush(&s, Duration::ZERO, true)
    });
    let mut periods = Vec::new();
    for step in 1..=STEPS {
        edit(&s, step);
        periods.push(measure(|| save.flush(&s, Duration::from_secs(300 * step as u64), false)));
    }
    let end = Duration::from_secs(300 * STEPS as u64);
    let idle = measure(|| save.flush(&s, end + Duration::from_secs(3600), false));
    edit(&s, STEPS + 1);
    let exit = measure(|| save.flush(&s, end + Duration::from_secs(3900), true));
    let expected = results(&s);
    drop(s);
    let mut s = scanner(&root);
    let restart = measure(|| {
        save = s.load()?;
        for (actual, wanted) in results(&s).iter().zip(&expected) {
            assert_eq!(actual, wanted);
        }
        s.reconcile(false)?;
        save.flush(&s, Duration::ZERO, true)?;
        for (actual, wanted) in results(&s).iter().zip(&expected) {
            assert_eq!(actual, wanted);
        }
        save.flush(&s, Duration::from_secs(60), true)
    });
    let periodic = periods.iter().sum::<u64>();
    let daily = periodic + idle + exit + restart;
    // 再把剩余增量强制合完，和本来就只有完整快照的基线在相同终态核对。
    let log = s.storage.cache(s.volume()).with_extension("idx.delta");
    let settle = measure(|| {
        if log.exists() {
            Persistence::default().flush(&s, Duration::ZERO, true)?;
        }
        Ok(())
    });
    assert!(!log.exists());
    let mut full = scanner(&root);
    full.load().unwrap();
    for (actual, wanted) in results(&full).iter().zip(&expected) {
        assert_eq!(actual, wanted);
    }
    let snapshots = periods.iter().filter(|&&bytes| bytes == cold).count();
    assert!(snapshots > 0);
    assert_eq!(periods.iter().filter(|&&bytes| bytes != 0).count(), STEPS / 3);
    println!(
        "cold={cold} periodic={periodic} idle={idle} exit={exit} restart={restart} daily={daily} total={} settle={settle} settled_total={} elapsed={:?}",
        cold + daily, cold + daily + settle, started.elapsed()
    );
    println!(
        "full={snapshots} increments={:?}",
        periods.iter().copied().filter(|&n| n > 0 && n != cold).collect::<Vec<_>>()
    );
    assert_eq!(s.storage.cache(s.volume()).metadata().unwrap().len(), cold);
    fs::remove_dir_all(root).unwrap();
}
