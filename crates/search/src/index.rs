use std::str;

// 快照入站按目录分块。偏移量限定在块内，结果定位不需要为每个条目保存完整路径。
pub const GROUPS: usize = 512;
pub const MAX_TICKS: i64 = 3_155_378_975_999_999_999;

pub fn fold(s: &str) -> String {
    if s.is_ascii() {
        return s.to_ascii_lowercase();
    }
    s.chars()
        .map(|ch| {
            if ch.is_ascii() {
                return ch.to_ascii_lowercase();
            }
            // 保持单字符映射，避免把 ß 等展开成多字符，影响边界和后缀匹配。
            let mut it = ch.to_uppercase();
            let c = it.next().unwrap();
            if it.next().is_none() && !c.is_ascii() {
                c
            } else {
                ch
            }
        })
        .collect()
}

#[derive(Default, Clone)]
pub struct Text {
    pub bytes: Vec<u8>,
    pub ends: Vec<u32>,
    upper: Vec<u8>,
    original: Vec<(u32, Box<str>)>,
}

impl Text {
    pub fn push(&mut self, s: &str) -> Result<(), ()> {
        let start = self.bytes.len();
        let key;
        let value = if s.is_ascii() {
            s
        } else {
            key = fold(s);
            if !key.eq_ignore_ascii_case(s) {
                self.original.push((self.ends.len() as u32, s.into()));
                key.as_str()
            } else {
                s
            }
        };
        let end = start + value.len() + 1;
        if end > u32::MAX as usize {
            return Err(());
        }
        self.upper.resize(end.div_ceil(8), 0);
        self.bytes.extend_from_slice(value.as_bytes());
        // ASCII 大小写仅需每字节一个标记。零字节隔开相邻名称，杜绝跨条目命中。
        for (i, b) in self.bytes[start..].iter_mut().enumerate() {
            if b.is_ascii_uppercase() {
                self.upper[(start + i) / 8] |= 1 << ((start + i) & 7);
                *b = b.to_ascii_lowercase();
            }
        }
        self.bytes.push(0);
        self.ends.push(end as u32);
        Ok(())
    }
    fn start(&self, i: usize) -> usize {
        if i == 0 {
            0
        } else {
            self.ends[i - 1] as usize
        }
    }
    pub fn key(&self, i: usize) -> &[u8] {
        &self.bytes[self.start(i)..self.ends[i] as usize - 1]
    }
    pub fn write(&self, i: usize, out: &mut Vec<u8>) {
        if let Ok(p) = self.original.binary_search_by_key(&(i as u32), |v| v.0) {
            let original = &self.original[p].1;
            out.extend_from_slice(&(original.len() as u32).to_le_bytes());
            out.extend_from_slice(original.as_bytes());
            return;
        }
        let key = self.key(i);
        let start = self.start(i);
        out.extend_from_slice(&(key.len() as u32).to_le_bytes());
        for (n, &b) in key.iter().enumerate() {
            let at = start + n;
            out.push(if self.upper[at / 8] & (1 << (at & 7)) != 0 { b.to_ascii_uppercase() } else { b });
        }
    }
    pub fn exact(&self, i: usize, s: &str) -> bool {
        if let Ok(at) = self.original.binary_search_by_key(&(i as u32), |v| v.0) {
            return &*self.original[at].1 == s;
        }
        let key = self.key(i);
        let start = self.start(i);
        key.len() == s.len()
            && key.iter().zip(s.as_bytes()).enumerate().all(|(n, (&a, &b))| {
                let offset = start + n;
                let upper = self.upper[offset >> 3] & (1 << (offset & 7)) != 0;
                if upper {
                    a.to_ascii_uppercase() == b
                } else {
                    a == b
                }
            })
    }
    pub fn read<'a>(&self, i: usize, buf: &'a mut Vec<u8>) -> &'a str {
        buf.clear();
        self.write(i, buf);
        str::from_utf8(&buf[4..]).expect("validated UTF-8")
    }
    fn finish(&mut self) {
        self.bytes.shrink_to_fit();
        self.ends.shrink_to_fit();
        self.upper.shrink_to_fit();
    }
}

#[derive(Default, Clone)]
pub struct Block {
    pub dirs: Text,
    pub names: Text,
    pub data: Vec<i64>,
    pub starts: Vec<u32>,
}

impl Block {
    pub fn len(&self) -> usize {
        self.dirs.ends.len()
    }
    pub fn range(&self, i: usize) -> std::ops::Range<usize> {
        self.starts[i] as usize..self.starts[i + 1] as usize
    }
    pub fn append(&mut self, src: &Block, i: usize) -> Result<(), ()> {
        if self.len() >= GROUPS {
            return Err(());
        }
        let mut buf = Vec::new();
        if self.starts.is_empty() {
            self.starts.push(0);
        }
        self.dirs.push(src.dirs.read(i, &mut buf))?;
        for j in src.range(i) {
            self.names.push(src.names.read(j, &mut buf))?;
            self.data.push(src.data[j]);
        }
        self.starts.push(self.data.len().try_into().map_err(|_| ())?);
        Ok(())
    }
    pub fn compact(&mut self) {
        self.data.shrink_to_fit();
        self.dirs.finish();
        self.names.finish();
    }
    pub fn locate(&self, n: u32) -> (usize, u32) {
        let g = self.starts.partition_point(|&v| v <= n) - 1;
        (g, n - self.starts[g])
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn spelling_and_boundaries() {
        let mut t = Text::default();
        let samples = ["FoO.Bar", "江南aZ", "GrüßE", "Я", "İıΩ", "🚀"];
        for s in samples {
            t.push(s).unwrap();
        }
        for (i, s) in samples.iter().enumerate() {
            let mut out = vec![];
            t.write(i, &mut out);
            assert_eq!(&out[4..], s.as_bytes());
            assert_eq!(t.key(i), fold(s).as_bytes());
        }
        assert_eq!(t.bytes.iter().filter(|&&b| b == 0).count(), samples.len());
    }
}
