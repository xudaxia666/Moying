use crate::index::{fold, Block, Text};
use memchr::memmem::Finder;
use std::sync::{
    atomic::{AtomicBool, Ordering},
    Arc,
};
use std::thread;

#[derive(PartialEq, Copy, Clone, Debug)]
pub enum Kind {
    All = 0,
    Folder = 1,
    Document = 2,
    Pdf = 3,
    Image = 4,
    Video = 5,
    Audio = 6,
    Archive = 7,
}
impl TryFrom<i32> for Kind {
    type Error = ();
    fn try_from(i: i32) -> Result<Self, ()> {
        Ok(match i {
            0 => Self::All,
            1 => Self::Folder,
            2 => Self::Document,
            3 => Self::Pdf,
            4 => Self::Image,
            5 => Self::Video,
            6 => Self::Audio,
            7 => Self::Archive,
            _ => return Err(()),
        })
    }
}
impl Kind {
    fn accepts(self, name: &[u8], dir: bool) -> bool {
        if self == Self::All {
            return true;
        }
        if dir {
            return self == Self::Folder;
        }
        let mut parts = name.rsplit(|b| *b == b'.');
        let ext = parts.next().unwrap_or_default();
        if ext.len() == name.len() {
            return false;
        }
        match self {
            Self::Document => matches!(
                ext,
                b"doc"
                    | b"docx"
                    | b"xls"
                    | b"xlsx"
                    | b"ppt"
                    | b"pptx"
                    | b"pdf"
                    | b"txt"
                    | b"rtf"
                    | b"md"
                    | b"csv"
                    | b"odt"
                    | b"wps"
            ),
            Self::Image => matches!(
                ext,
                b"jpg"
                    | b"jpeg"
                    | b"bmp"
                    | b"png"
                    | b"gif"
                    | b"webp"
                    | b"tif"
                    | b"tiff"
                    | b"heic"
                    | b"svg"
                    | b"avif"
                    | b"ico"
            ),
            // 名称键已在入库时统一小写，类型筛选不读文件内容。扩展名与 FileQuery 保持一致。
            Self::Video => matches!(
                ext,
                b"mp4"
                    | b"mkv"
                    | b"mov"
                    | b"avi"
                    | b"webm"
                    | b"wmv"
                    | b"flv"
                    | b"m4v"
                    | b"mpg"
                    | b"mpeg"
                    | b"m2v"
                    | b"ts"
                    | b"mts"
                    | b"m2ts"
                    | b"3gp"
                    | b"3g2"
                    | b"rm"
                    | b"rmvb"
                    | b"asf"
                    | b"vob"
                    | b"ogv"
                    | b"f4v"
                    | b"mxf"
                    | b"divx"
            ),
            Self::Audio => matches!(
                ext,
                b"mp3"
                    | b"wav"
                    | b"flac"
                    | b"aac"
                    | b"m4a"
                    | b"ogg"
                    | b"wma"
                    | b"opus"
                    | b"ape"
                    | b"aiff"
                    | b"aif"
                    | b"alac"
                    | b"ac3"
                    | b"dts"
                    | b"amr"
                    | b"mid"
                    | b"midi"
                    | b"mka"
                    | b"oga"
                    | b"m4b"
                    | b"wv"
                    | b"au"
                    | b"mp2"
                    | b"caf"
                    | b"dsf"
                    | b"dff"
                    | b"aifc"
                    | b"m4r"
                    | b"tta"
                    | b"weba"
            ),
            // 区分有压缩后缀的数字分卷和普通编号文件，如 data.7z.001 和 data.001。
            Self::Archive if ext.len() == 3 && ext.iter().all(u8::is_ascii_digit) => {
                matches!(parts.next(), Some(b"7z" | b"zip" | b"rar")) && parts.next().is_some()
            }
            Self::Archive => matches!(
                ext,
                b"zip"
                    | b"7z"
                    | b"rar"
                    | b"tar"
                    | b"gz"
                    | b"tgz"
                    | b"bz2"
                    | b"tbz"
                    | b"tbz2"
                    | b"xz"
                    | b"txz"
                    | b"zst"
                    | b"tzst"
                    | b"lz"
                    | b"lzma"
                    | b"lz4"
                    | b"cab"
                    | b"arj"
                    | b"ace"
                    | b"zipx"
                    | b"z"
                    | b"lzh"
                    | b"lha"
                    | b"cpio"
                    | b"bz"
                    | b"tlz"
            ),
            Self::Pdf => ext == b"pdf",
            _ => false,
        }
    }
}

struct Term {
    find: Finder<'static>,
    slash: Option<usize>,
    suffix: bool,
}
impl Term {
    fn new(s: &str) -> Self {
        let lower = fold(s);
        let slash = lower.rfind('\\');
        let suffix = slash.is_none() && lower.starts_with("*.");
        let key = if suffix { &lower[1..] } else { &lower };
        Self {
            find: Finder::new(key.as_bytes()).into_owned(),
            slash,
            suffix,
        }
    }
    fn name(&self, s: &[u8]) -> bool {
        if self.suffix {
            s.ends_with(self.find.needle())
        } else {
            self.find.find(s).is_some()
        }
    }
    // 整块查找后按偏移定位条目，单条名称中的重复命中只记一次。
    fn scan(&self, text: &Text, mut hit: impl FnMut(usize)) {
        let mut row = 0;
        let mut prev = usize::MAX;
        let len = self.find.needle().len();
        if len == 1 && !self.suffix {
            // 高频单字符按条目短路，避免在同一个长路径中找出每一次重复出现。
            let byte = self.find.needle()[0];
            let mut start = 0;
            for (i, &end) in text.ends.iter().enumerate() {
                if text.bytes[start..end as usize].contains(&byte) {
                    hit(i);
                }
                start = end as usize;
            }
            return;
        }
        for at in self.find.find_iter(&text.bytes) {
            if at >= text.ends[row] as usize {
                if row + 12 < text.ends.len() && at >= text.ends[row + 12] as usize {
                    row += text.ends[row..].partition_point(|&end| end as usize <= at);
                } else {
                    while at >= text.ends[row] as usize {
                        row += 1;
                    }
                }
            }
            if row != prev {
                // 后缀可能与同名中的前一个匹配重叠，例如 .x.x.x 搜 *.x.x。
                if !self.suffix || text.key(row).ends_with(self.find.needle()) {
                    hit(row);
                }
                prev = row;
            }
        }
    }
}

// 每块按原始行号记位图。名称和路径互斥，分页时只展开请求的行。
#[derive(Default)]
struct Bits {
    words: Vec<u64>,
    before: Vec<u32>,
    count: u32,
}
impl Bits {
    fn new(n: usize) -> Self {
        Self {
            words: vec![0; n.div_ceil(64)],
            ..Self::default()
        }
    }
    fn insert(&mut self, i: usize) {
        self.words[i / 64] |= 1 << (i % 64);
    }
    fn fill(&mut self, from: u32, end: u32) {
        let mut i = from as usize;
        while i < end as usize {
            let hi = (end as usize - i).min(64 - i % 64);
            self.words[i / 64] |= (u64::MAX >> (64 - hi)) << (i % 64);
            i += hi;
        }
    }
    fn finish(&mut self) {
        self.before.reserve(self.words.len());
        for &w in &self.words {
            self.before.push(self.count);
            self.count += w.count_ones();
        }
    }
    fn row(&self, rank: u32) -> u32 {
        let i = self.before.partition_point(|&n| n <= rank) - 1;
        let mut w = self.words[i];
        for _ in self.before[i]..rank {
            w &= w - 1;
        }
        (i as u32) * 64 + w.trailing_zeros()
    }
    fn rank(&self, index: usize) -> Option<u32> {
        let i = index / 64;
        let mask = 1u64 << (index % 64);
        (self.words[i] & mask != 0)
            .then(|| self.before[i] + (self.words[i] & (mask - 1)).count_ones())
    }
}

#[derive(Default)]
struct Hits {
    names: Bits,
    paths: Bits,
}

struct Plan {
    terms: Vec<Term>,
    explicit: bool,
    kind: Kind,
    names_only: bool,
}
impl Plan {
    fn new(text: &str, kind: Kind, names_only: bool) -> Self {
        let q = text.trim().replace('/', "\\");
        let explicit = q.contains(['\\', ':']);
        Self {
            terms: q
                .split(' ')
                .filter(|s| !s.is_empty())
                .map(Term::new)
                .collect(),
            explicit,
            kind,
            names_only,
        }
    }

    fn run(&self, b: &Block) -> Hits {
        let mut names = Bits::new(b.data.len());
        let mut paths = Bits::new(b.data.len());
        if !self.terms.is_empty() && !self.explicit {
            let term = &self.terms[0];
            term.scan(&b.names, |i| names.insert(i));
            if !term.suffix && !self.names_only {
                term.scan(&b.dirs, |g| paths.fill(b.starts[g], b.starts[g + 1]));
            }
            // 组合查询对名称和完整路径分别求交，最后再去重。首词在本块没有命中就直接跳过后续词。
            for next in &self.terms[1..] {
                if names.words.iter().chain(&paths.words).all(|&w| w == 0) {
                    break;
                }
                let mut files = Bits::new(b.data.len());
                let mut folders = Bits::new(b.data.len());
                next.scan(&b.names, |i| files.insert(i));
                if !next.suffix && !self.names_only {
                    next.scan(&b.dirs, |g| folders.fill(b.starts[g], b.starts[g + 1]));
                }
                for i in 0..paths.words.len() {
                    paths.words[i] =
                        (paths.words[i] | names.words[i]) & (files.words[i] | folders.words[i]);
                    names.words[i] &= files.words[i];
                }
            }
            for (i, w) in paths.words.iter_mut().enumerate() {
                *w &= !names.words[i];
            }
        } else {
            let mut found = vec![false; self.terms.len()];
            let mut prefix = Vec::new();
            for g in 0..b.dirs.ends.len() {
                let mut folder = b.dirs.key(g);
                if self.explicit && !folder.ends_with(b"\\") {
                    prefix.clear();
                    prefix.extend_from_slice(folder);
                    prefix.push(b'\\');
                    folder = &prefix;
                }
                let mut useful = false;
                let mut possible = true;
                for (i, t) in self.terms.iter().enumerate() {
                    found[i] = !t.suffix && t.find.find(folder).is_some();
                    if found[i] {
                        useful = true;
                    } else if let Some(slash) = t.slash {
                        if !folder.ends_with(&t.find.needle()[..=slash]) {
                            possible = false;
                            break;
                        }
                        useful = true;
                    }
                }
                if self.explicit && (!useful || !possible) {
                    continue;
                }
                let first = b.starts[g];
                let end = b.starts[g + 1];
                if self.explicit && found.iter().all(|&f| f) {
                    paths.fill(first, end);
                    continue;
                }
                for i in first as usize..end as usize {
                    let name = b.names.key(i);
                    if !self.explicit && self.terms.iter().all(|t| t.name(name)) {
                        names.insert(i);
                    } else if useful
                        && possible
                        && self.terms.iter().enumerate().all(|(n, t)| {
                            if found[n] {
                                true
                            } else if let Some(slash) = t.slash {
                                name.starts_with(&t.find.needle()[slash + 1..])
                            } else {
                                t.name(name)
                            }
                        })
                    {
                        paths.insert(i);
                    }
                }
            }
        }
        if self.kind != Kind::All {
            for p in 0..names.words.len() {
                let mut mask = names.words[p] | paths.words[p];
                while mask != 0 {
                    let bit = mask.trailing_zeros() as usize;
                    let i = p * 64 + bit;
                    if !self.kind.accepts(b.names.key(i), b.data[i] < 0) {
                        names.words[p] &= !(1 << bit);
                        paths.words[p] &= !(1 << bit);
                    }
                    mask &= mask - 1;
                }
            }
        }
        names.finish();
        paths.finish();
        Hits { names, paths }
    }
}

#[derive(Default)]
pub struct Results {
    hits: Vec<Hits>,
    ends: Vec<u32>,
    pub names: u32,
    pub total: u32,
}
impl Results {
    pub fn query(
        blocks: &[Arc<Block>],
        text: &str,
        kind: Kind,
        names_only: bool,
        stop: &AtomicBool,
    ) -> Result<Self, ()> {
        let plan = Plan::new(text, kind, names_only);
        let mut result = Self::default();
        // 空检索仅建块边界，目录条数来自不可变块，无需生成全量命中表。
        if plan.terms.is_empty() && kind == Kind::All {
            for b in blocks {
                result.total += b.data.len() as u32;
                result.ends.push(result.total);
            }
            result.names = result.total;
            return Ok(result);
        }
        if blocks.is_empty() {
            return Ok(result);
        }
        let mut hits: Vec<_> = (0..blocks.len()).map(|_| Hits::default()).collect();
        let jobs = blocks.len().min(4);
        let size = blocks.len().div_ceil(jobs);
        thread::scope(|s| {
            let plan = &plan;
            for (src, dst) in blocks.chunks(size).zip(hits.chunks_mut(size)) {
                let mut run = move || {
                    for (b, output) in src.iter().zip(dst.iter_mut()) {
                        if stop.load(Ordering::Relaxed) {
                            break;
                        }
                        *output = plan.run(b);
                    }
                };
                if jobs == 1 {
                    run();
                } else {
                    s.spawn(run);
                }
            }
        });
        if stop.load(Ordering::Relaxed) {
            return Err(());
        }
        for h in &hits {
            result.names += h.names.count;
            result.ends.push(result.names);
        }
        result.total = result.names;
        for h in &hits {
            result.total += h.paths.count;
            result.ends.push(result.total);
        }
        result.hits = hits;
        Ok(result)
    }
    pub fn rank(&self, b: usize, item: usize) -> Option<u32> {
        let base = |k: usize| if k == 0 { 0 } else { self.ends[k - 1] };
        if self.hits.is_empty() {
            return Some(base(b) + item as u32);
        }
        let h = &self.hits[b];
        h.names
            .rank(item)
            .map(|i| i + base(b))
            .or_else(|| h.paths.rank(item).map(|i| i + base(b + self.hits.len())))
    }
    pub fn at(&self, i: u32) -> Option<(usize, u32)> {
        if i >= self.total {
            return None;
        }
        let k = self.ends.partition_point(|&x| x <= i);
        let rank = if k > 0 { i - self.ends[k - 1] } else { i };
        if self.hits.is_empty() {
            return Some((k, rank));
        }
        let b = k % self.hits.len();
        let hits = &self.hits[b];
        Some((
            b,
            if i < self.names {
                hits.names.row(rank)
            } else {
                hits.paths.row(rank)
            },
        ))
    }
}
