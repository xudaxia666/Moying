//! 截图保存及历史图片组。与搜索开关、全盘索引和录屏目录无关。
use anyhow::{ensure, Context, Result};
use chrono::{DateTime, Local, NaiveDate, NaiveDateTime};
use platform::storage::{is_link, Pending};
use settings::{Grouping, Preset};
use std::{
    collections::BTreeMap,
    fs,
    io::{self, Write},
    path::{Path, PathBuf},
    sync::atomic::{AtomicBool, Ordering},
    time::SystemTime,
};

const DATES: [&str; 3] = ["%Y-%m-%d", "%Y%m%d", "%Y年%m月%d日"];
pub fn category(kind: Grouping, t: NaiveDateTime) -> String {
    let fmt = match kind {
        Grouping::Day => DATES[0],
        Grouping::CompactDay => DATES[1],
        Grouping::ChineseDay => DATES[2],
        Grouping::Month => "%Y-%m",
        Grouping::Year => "%Y年",
        Grouping::Direct => return String::new(),
    };
    t.format(fmt).to_string()
}
pub fn category_label(kind: Grouping, t: NaiveDateTime) -> String {
    let caption = match kind {
        Grouping::Month => "按月",
        Grouping::Year => "按年",
        Grouping::Direct => return "直接保存到截图目录".into(),
        _ => "按天",
    };
    format!("{caption}  ·  {}", category(kind, t))
}
pub fn relative(kind: Grouping, t: NaiveDateTime) -> PathBuf {
    PathBuf::from(category(kind, t)).join(t.format("墨影-%Y-%m-%d %H-%M-%S.png").to_string())
}
#[derive(Clone)]
pub struct Archive {
    pub root: PathBuf,
    pub group: Grouping,
    pub start: NaiveDateTime,
}
impl Archive {
    pub fn from_preset(p: &Preset) -> Self {
        Self { root: PathBuf::from(&p.folder), group: p.grouping, start: Local::now().naive_local() }
    }
    /// 按下热键即锁定时间和路径；长图续截和跨午夜编辑沿用这个对象。
    pub fn save(&self, png: &[u8]) -> Result<PathBuf> {
        ensure!(self.root.is_absolute() && self.root.is_dir(), "截图目录不可用。");
        let dir = self.root.join(category(self.group, self.start));
        if !dir.exists() {
            match fs::create_dir(&dir) {
                Ok(()) => {}
                Err(e) if e.kind() == io::ErrorKind::AlreadyExists => {}
                Err(e) => return Err(e.into()),
            }
        }
        ensure!(!is_link(&fs::symlink_metadata(&dir)?), "截图目录是链接，请检查保存位置。");
        let mut pending = Pending::create(&dir, |f| Ok(f.write_all(png)?))?;
        let stem = self.start.format("墨影-%Y-%m-%d %H-%M-%S").to_string();
        let mut seq = 0u64;
        loop {
            let path = dir.join(if seq == 0 { format!("{stem}.png") } else { format!("{stem}-{seq}.png") });
            match pending.commit_new(&path) {
                Ok(()) => return Ok(path),
                Err(e) if e.kind() == io::ErrorKind::AlreadyExists && path.is_file() => {
                    seq += 1;
                }
                Err(e) => return Err(e).context("截图归档失败"),
            }
        }
    }
}
#[derive(Clone, Debug)]
pub struct Entry {
    pub path: PathBuf,
    pub time: NaiveDateTime,
    pub sequence: u64,
    pub modified: SystemTime,
    pub len: u64,
}
impl Entry {
    pub fn unchanged(&self) -> bool {
        fs::symlink_metadata(&self.path).is_ok_and(|m| {
            m.is_file() && !is_link(&m) && m.len() == self.len && m.modified().ok() == Some(self.modified)
        })
    }
}
fn stamp(path: &Path) -> Option<(NaiveDateTime, u64)> {
    let file = path.file_stem()?.to_str()?.strip_prefix("墨影-")?;
    let t = NaiveDateTime::parse_from_str(file.get(..19)?, "%Y-%m-%d %H-%M-%S").ok()?;
    let seq = match file.get(19..)? {
        "" => 0,
        s => s.strip_prefix('-')?.parse().ok()?,
    };
    Some((t, seq))
}
#[derive(Clone, Debug)]
pub struct Day {
    pub date: NaiveDate,
    pub entries: Vec<Entry>,
    pub partial: bool,
    directories: Vec<PathBuf>,
}
fn picture(p: PathBuf, m: &fs::Metadata) -> Option<Entry> {
    if !m.is_file()
        || is_link(m)
        || !matches!(
            p.extension()?.to_str()?.to_ascii_lowercase().as_str(),
            "png" | "jpeg" | "jpg" | "bmp" | "gif"
        )
    {
        return None;
    }
    let modified = m.modified().ok()?;
    let (time, sequence) = stamp(&p).unwrap_or_else(|| (DateTime::<Local>::from(modified).naive_local(), 0));
    Some(Entry { path: p, time, sequence, modified, len: m.len() })
}
fn directory(path: &Path) -> io::Result<fs::ReadDir> {
    let meta = fs::symlink_metadata(path)?;
    if !meta.is_dir() || is_link(&meta) {
        return Err(io::Error::new(io::ErrorKind::InvalidInput, "日期目录已变化"));
    }
    fs::read_dir(path)
}
impl Day {
    pub fn empty(date: NaiveDate) -> Self {
        Self { date, entries: Vec::new(), partial: false, directories: Vec::new() }
    }
    pub fn pending(&self) -> bool {
        !self.directories.is_empty()
    }
    fn order(&mut self) {
        self.entries.sort_unstable_by(|a, b| {
            (b.time, b.sequence).cmp(&(a.time, a.sequence)).then_with(|| a.path.cmp(&b.path))
        });
    }
    /// 日期目录延迟到接近可见范围才打开。重新确认类型，避免扫描期间被换成链接。
    pub fn load(mut self, cancel: &AtomicBool) -> Self {
        for folder in std::mem::take(&mut self.directories) {
            let Ok(files) = directory(&folder) else {
                self.partial = true;
                continue;
            };
            for item in files {
                if cancel.load(Ordering::Relaxed) {
                    return self;
                }
                let Ok(item) = item else {
                    self.partial = true;
                    continue;
                };
                let Ok(m) = item.metadata() else {
                    self.partial = true;
                    continue;
                };
                if let Some(pic) = picture(item.path(), &m) {
                    self.entries.push(pic)
                }
            }
        }
        self.order();
        self
    }
}
pub fn discover(path: &Path, today: NaiveDate, cancel: &AtomicBool) -> Result<Vec<Day>> {
    let mut groups = BTreeMap::from([(today, Day::empty(today))]);
    let mut folders = vec![path.to_path_buf()];
    let mut partial = false;
    while let Some(folder) = folders.pop() {
        let entries = match if folder == path { fs::read_dir(path) } else { directory(&folder) } {
            Ok(v) => v,
            Err(_) if folder != path => {
                partial = true;
                continue;
            }
            Err(e) => return Err(e).context("无法读取截图目录"),
        };
        for file in entries {
            if cancel.load(Ordering::Relaxed) {
                return Ok(Vec::new());
            }
            let Ok(file) = file else {
                partial = true;
                continue;
            };
            let Ok(meta) = file.metadata() else {
                partial = true;
                continue;
            };
            if is_link(&meta) {
                continue;
            }
            let p = file.path();
            if meta.is_dir() && folder == path {
                let name = file.file_name();
                let Some(s) = name.to_str() else { continue };
                let day = DATES.iter().find_map(|fmt| {
                    NaiveDate::parse_from_str(s, fmt).ok().filter(|d| d.format(fmt).to_string() == s)
                });
                let period = NaiveDate::parse_from_str(&format!("{s}-01"), "%Y-%m-%d").is_ok()
                    && s.len() == 7
                    || s.strip_suffix('年')
                        .is_some_and(|s| s.len() == 4 && s.parse::<u16>().is_ok_and(|y| y > 0));
                if let Some(date) = day {
                    groups.entry(date).or_insert_with(|| Day::empty(date)).directories.push(p);
                } else if period {
                    folders.push(p)
                }
            } else if let Some(pic) = picture(p, &meta) {
                let date = pic.time.date();
                groups.entry(date).or_insert_with(|| Day::empty(date)).entries.push(pic)
            }
        }
    }
    let mut first = groups.remove(&today).unwrap();
    first.partial = partial;
    Ok(std::iter::once(first)
        .chain(groups.into_values().rev())
        .map(|mut day| {
            if !day.pending() {
                day.order()
            }
            day
        })
        .collect())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn all_layouts_and_sequence() {
        let root = platform::storage::temporary(&std::env::temp_dir(), "pictures");
        fs::create_dir(&root).unwrap();
        for &group in Grouping::ALL {
            let start = NaiveDate::from_ymd_opt(2026, 12, 27).unwrap().and_hms_opt(23, 59, 59).unwrap();
            let archive = Archive { root: root.clone(), group, start };
            assert_eq!(archive.save(&[1]).unwrap(), root.join(relative(group, start)));
            for _ in 0..10 {
                archive.save(&[2]).unwrap();
            }
        }
        fs::create_dir(root.join("other")).unwrap();
        fs::write(root.join("other").join("skip.png"), [0]).unwrap();
        let date = NaiveDate::from_ymd_opt(2026, 12, 27).unwrap();
        let days = discover(&root, date, &AtomicBool::new(false)).unwrap();
        assert!(days[0].pending());
        assert_eq!(days[0].entries.len(), 33);
        let days = days.into_iter().map(|d| d.load(&AtomicBool::new(false))).collect::<Vec<_>>();
        assert_eq!(days.len(), 1);
        assert_eq!(days[0].entries.len(), 66);
        assert_eq!(days[0].entries[0].sequence, 10);
        assert_eq!(days[0].entries[6].sequence, 9);
        let other = date.pred_opt().unwrap();
        let mut days = discover(&root, other, &AtomicBool::new(false)).unwrap();
        assert_eq!(days[0].date, other);
        assert!(days[0].entries.is_empty());
        let day = days.pop().unwrap();
        fs::rename(root.join("20261227"), root.join("moved")).unwrap();
        let loaded = day.load(&AtomicBool::new(false));
        assert!(loaded.partial);
        assert_eq!(loaded.entries.len(), 55);
        fs::remove_dir_all(root).unwrap();
    }
}
