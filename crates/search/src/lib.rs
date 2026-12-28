//! 分块目录、查询、权限与监听都在 Rust 内部传值，主程序无需外置搜索 DLL。
mod cache;
mod catalog;
mod engine;
mod index;
pub mod protocol;
mod query;
mod storage;
mod watch;
use anyhow::{ensure, Result};
pub use engine::{Index, Progress, Session};
use index::{fold, Block};
pub use query::Kind;
use std::{
    path::PathBuf,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc,
    },
};
pub use storage::{can_list, defaults, pattern, Exclusions, Options, Storage, Volume};

pub const FILTERS: [&str; 8] = ["全部", "文件夹", "文档", "PDF", "图片", "视频", "音频", "压缩包"];
#[derive(Clone, Debug)]
pub struct Row {
    pub folder: String,
    pub name: String,
    pub is_dir: bool,
    pub ticks: i64,
}
impl Row {
    pub fn path(&self) -> PathBuf {
        PathBuf::from(&self.folder).join(&self.name)
    }
    pub fn local_time(&self) -> String {
        if self.ticks == 0 {
            return String::new();
        }
        chrono::DateTime::from_timestamp(self.ticks / 10_000_000 - 62_135_596_800, 0)
            .map(|d| d.with_timezone(&chrono::Local).format("%Y-%m-%d %H:%M:%S").to_string())
            .unwrap_or_default()
    }
}
enum MatchSet {
    Indexed(query::Results),
    Simple(Vec<(usize, u32)>),
}
pub struct Rows {
    blocks: Vec<Arc<Block>>,
    set: MatchSet,
    pub count: u32,
    pub names: u32,
}
impl Rows {
    pub fn run(
        indexes: &[Arc<Index>],
        text: &str,
        kind: Kind,
        names_only: bool,
        cancel: &AtomicBool,
    ) -> Result<Self> {
        let mut blocks = vec![];
        for idx in indexes {
            ensure!(!idx.stopped(), "搜索已关闭。");
            blocks.extend(engine::lock(&idx.catalog).blocks.iter().cloned());
        }
        Self::query(blocks, text, kind, names_only, cancel)
    }
    fn query(
        blocks: Vec<Arc<Block>>,
        text: &str,
        kind: Kind,
        names_only: bool,
        cancel: &AtomicBool,
    ) -> Result<Self> {
        ensure!(!text.contains('\0') && text.len() <= 131072, "搜索词过长或包含无效字符。");
        let total: u64 = blocks.iter().map(|b| b.data.len() as u64).sum();
        ensure!(total <= i32::MAX as u64, "索引内容超出可显示范围。");
        if let Ok(hits) = query::Results::query(&blocks, text, kind, names_only, cancel) {
            ensure!(!cancel.load(Ordering::Acquire), "已取消。");
            return Ok(Self { blocks, count: hits.total, names: hits.names, set: MatchSet::Indexed(hits) });
        }
        Self::fallback(blocks, text, kind, names_only, cancel)
    }
    fn fallback(
        blocks: Vec<Arc<Block>>,
        text: &str,
        kind: Kind,
        names_only: bool,
        cancel: &AtomicBool,
    ) -> Result<Self> {
        // 保留基础筛选路径供块查询异常时使用。用户取消和权限失效不能触发重跑。
        ensure!(!cancel.load(Ordering::Acquire), "已取消。");
        let lower = fold(&text.trim().replace('/', "\\"));
        let terms: Vec<_> = lower.split(' ').filter(|v| !v.is_empty()).collect();
        let mut names = vec![];
        let mut paths = vec![];
        let mut tmp = vec![];
        for (b, block) in blocks.iter().enumerate() {
            for g in 0..block.len() {
                ensure!(!cancel.load(Ordering::Acquire), "已取消。");
                let folder = fold(block.dirs.read(g, &mut tmp));
                for i in block.range(g) {
                    let name = fold(block.names.read(i, &mut tmp));
                    if !kind.accepts(name.as_bytes(), block.data[i] < 0) {
                        continue;
                    }
                    let fits = |value: &str| {
                        terms.iter().all(|v| {
                            if v.starts_with("*.") {
                                name.ends_with(&v[1..])
                            } else {
                                value.contains(v)
                            }
                        })
                    };
                    if fits(&name) {
                        names.push((b, i as u32))
                    } else if !names_only && fits(&format!("{}\\{name}", folder.trim_end_matches('\\'))) {
                        paths.push((b, i as u32))
                    }
                }
            }
        }
        let n = names.len() as u32;
        names.extend(paths);
        Ok(Self { blocks, count: names.len() as u32, names: n, set: MatchSet::Simple(names) })
    }
    pub fn row(&self, index: u32) -> Option<Row> {
        let (b, i) = match &self.set {
            MatchSet::Indexed(v) => v.at(index)?,
            MatchSet::Simple(v) => *v.get(index as usize)?,
        };
        let block = self.blocks.get(b)?;
        let (group, _) = block.locate(i);
        let mut buf = vec![];
        let folder = block.dirs.read(group, &mut buf).to_owned();
        let name = block.names.read(i as usize, &mut buf).to_owned();
        let data = block.data[i as usize];
        Some(Row { folder, name, is_dir: data < 0, ticks: data & i64::MAX })
    }
    pub fn locate(&self, path: &str) -> Option<u32> {
        let split = path.rfind('\\')?;
        let parent = if split == 2 { &path[..3] } else { &path[..split] };
        let name = &path[split + 1..];
        for (k, b) in self.blocks.iter().enumerate() {
            for g in 0..b.len() {
                if b.dirs.exact(g, parent) {
                    let row = b.range(g).find(|&i| b.names.exact(i, name))?;
                    return match &self.set {
                        MatchSet::Indexed(set) => set.rank(k, row),
                        MatchSet::Simple(set) => {
                            set.iter().position(|p| *p == (k, row as u32)).map(|v| v as _)
                        }
                    };
                }
            }
        }
        None
    }
}

impl Kind {
    pub fn matches(self, name: &str) -> bool {
        self.accepts(fold(name).as_bytes(), false)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn name_priority_and_filter_equivalence() {
        let mut blocks = vec![];
        for d in 0..7 {
            let mut block = Block::default();
            block.dirs.push(&format!(r"Q:\合同目录{d}")).unwrap();
            block.starts.push(0);
            for n in 0..131 {
                block
                    .names
                    .push(&format!(
                        "{}{n}{}",
                        if n % 3 == 0 { "合同" } else { "材料" },
                        [".pdf", ".mp4", ".wav", ".jpg", ".zip.001", ".txt", ".docx"][n % 7]
                    ))
                    .unwrap();
                block.data.push(638_100_000_000_000_000 | if n == 130 { i64::MIN } else { 0 });
            }
            block.starts.push(131);
            blocks.push(Arc::new(block));
        }
        let stop = AtomicBool::new(false);
        for i in 0..8 {
            for text in ["", "合同", "合同 .pdf", "*.mp4", "1", "不存在"] {
                let kind = Kind::try_from(i).unwrap();
                let native = Rows::query(blocks.clone(), text, kind, false, &stop).unwrap();
                let basic = Rows::fallback(blocks.clone(), text, kind, false, &stop).unwrap();
                assert_eq!((native.count, native.names), (basic.count, basic.names), "query {text} {kind:?}");
                for j in 0..native.count {
                    let p = native.row(j).unwrap().path();
                    assert_eq!(basic.row(j).unwrap().path(), p);
                    assert_eq!(native.locate(p.to_str().unwrap()), Some(j))
                }
            }
        }
    }
}
