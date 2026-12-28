//! 沿滚动方向采样，多条独立纹理带投票。空白、完全重复和方向不确定的画面不自动拼接。
use anyhow::{bail, ensure, Result};
use document::{Page, Piece};
use platform::{Pixels, Point, Rect};
use std::collections::HashMap;

const MAX_PIXELS: i64 = 32_000_000;
const BACKUP_PIXELS: i64 = 40_000_000;
const MAX_EDGE: i32 = 32760;
const BANDS: usize = 8;
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum Axis {
    #[default]
    Vertical,
    Horizontal,
}
impl Axis {
    pub fn length(&self, r: Rect) -> i32 {
        if *self == Self::Vertical {
            r.h
        } else {
            r.w
        }
    }
    fn cross(&self, r: Rect) -> i32 {
        if *self == Self::Vertical {
            r.w
        } else {
            r.h
        }
    }
    fn clip(self, size: Rect, from: i32, len: i32) -> Rect {
        if self == Self::Horizontal {
            Rect::new(from, 0, len, size.h)
        } else {
            Rect::new(0, from, size.w, len)
        }
    }
    fn start(self, position: i32) -> Point {
        if self == Self::Horizontal {
            Point::new(position, 0)
        } else {
            Point::new(0, position)
        }
    }
}
pub fn fingerprint(image: &Pixels) -> u64 {
    let row_step = (image.height() / 200).max(1) as usize;
    let mut value = 0xcbf29ce484222325u64;
    for y in (0..image.height()).step_by(row_step) {
        for rgba in image.row(y).as_chunks::<4>().0.iter().step_by((image.width() as usize / 160).max(1)) {
            value = (value ^ u32::from_le_bytes(*rgba) as u64).wrapping_mul(1099511628211)
        }
    }
    value
}
fn signatures(image: &Pixels, axis: Axis) -> Vec<[u64; BANDS]> {
    let n = axis.length(image.size()) as usize;
    let cross = axis.cross(image.size()) as usize;
    let mut result = vec![[0u64; BANDS]; n];
    for sample in 0..64usize {
        let point = (sample * 2 + 1) * cross / 128;
        let (mut pos, step) = if axis == Axis::Vertical {
            (point * 4, image.stride() as usize)
        } else {
            (point * image.stride() as usize, 4)
        };
        let raw = image.bytes();
        for row in &mut result {
            let rgb = u32::from_le_bytes(raw[pos..pos + 4].try_into().unwrap()) & 0x00fcfcfc;
            let h = &mut row[sample / 8];
            *h = (*h ^ rgb as u64).wrapping_mul(1099511628211);
            pos += step;
        }
    }
    result
}
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Match {
    Same,
    Shift(i32),
    Uncertain,
}
fn compare(old: &[[u64; BANDS]], next: &[[u64; BANDS]]) -> Match {
    let n = old.len();
    if n != next.len() || n < 32 {
        return Match::Uncertain;
    }
    if old == next {
        return Match::Same;
    }
    let margin = (n / 10).max(2);
    let max = n - 2 * margin - ((n - margin * 2) / 8).max(12);
    let mut votes = vec![0u32; max + 1];
    let mut unique = HashMap::with_capacity(n);
    for band in 0..BANDS {
        let key = |a: &[[u64; BANDS]], i: usize| {
            a[i - 1][band]
                .wrapping_mul(1099511628211)
                .wrapping_add(a[i][band])
                .wrapping_mul(1099511628211)
                .wrapping_add(a[i + 1][band])
        };
        unique.clear();
        for i in margin..n - margin {
            unique.entry(key(old, i)).and_modify(|v| *v = 0).or_insert(i);
        }
        for i in margin..n - margin {
            if let Some(&j) = unique.get(&key(next, i)) {
                if j > i && j - i <= max {
                    votes[j - i] += 1
                }
            }
        }
    }
    let mut best = None;
    let mut choices = (1..=max).filter(|&d| votes[d] >= 4).collect::<Vec<_>>();
    choices.sort_unstable_by_key(|&d| (u32::MAX - votes[d], d));
    for d in choices.into_iter().take(6) {
        let (mut matched, mut useful) = (0, 0);
        for i in margin..n - margin - d {
            for b in 0..BANDS {
                let a = old[i + d][b];
                let p = old[i + d - 1][b];
                let v = next[i][b];
                let u = next[i - 1][b];
                if a == p && v == u {
                    continue;
                }
                useful += 1;
                if a == v && p == u {
                    matched += 1
                }
            }
        }
        if useful < 8 || matched * 100 < useful * 82 {
            continue;
        }
        if let Some(first) = best {
            if votes[d] * 4 >= votes[first] * 3 {
                return Match::Uncertain;
            }
        } else {
            best = Some(d)
        }
    }
    best.map_or(Match::Uncertain, |d| Match::Shift(d as i32))
}

#[derive(Clone, Copy, Debug)]
pub struct Join {
    pub start: i32,
    pub shift: i32,
    pub seam: i32,
}
struct Part {
    piece: Piece,
    junction: Join,
}
pub struct Scroll {
    parts: Vec<Part>,
    tail: Pixels,
    start: i32,
    length: i32,
    axis: Axis,
    locked: usize,
    keep: usize,
    revision: u64,
    hashes: Vec<[u64; BANDS]>,
}
impl Scroll {
    pub fn new(first: Pixels, axis: Axis) -> Result<Self> {
        let size = first.size();
        ensure!(
            size.w.min(size.h) >= 16
                && size.w.max(size.h) >= 32
                && size.w.max(size.h) <= MAX_EDGE
                && size.w as i64 * size.h as i64 <= MAX_PIXELS,
            "选区尺寸不适合长截图。"
        );
        let keep = (BACKUP_PIXELS / (size.w as i64 * size.h as i64)).max(1) as usize;
        Ok(Self {
            parts: vec![],
            tail: first,
            start: 0,
            length: axis.length(size),
            axis,
            locked: 0,
            keep,
            revision: 0,
            hashes: vec![],
        })
    }
    pub fn axis(&self) -> Axis {
        self.axis
    }
    pub fn target(&self) -> Rect {
        self.tail.size()
    }
    pub fn count(&self) -> usize {
        self.parts.len() + 1
    }
    pub fn revision(&self) -> u64 {
        self.revision
    }
    pub fn tail(&self) -> &Pixels {
        &self.tail
    }
    pub fn start(&self) -> i32 {
        self.start
    }
    pub fn size(&self) -> Rect {
        self.axis.clip(self.target(), 0, self.length)
    }
    pub fn set_axis(&mut self, axis: Axis) -> Result<()> {
        ensure!(self.parts.is_empty(), "已拼接后无法切换方向。");
        ensure!(axis.length(self.target()) >= 32, "滚动方向至少 32 像素。");
        self.axis = axis;
        self.length = axis.length(self.target());
        self.hashes.clear();
        Ok(())
    }
    pub fn last(&self) -> Option<(Join, &Pixels)> {
        if self.parts.len() <= self.locked {
            return None;
        }
        self.parts.last().map(|p| (p.junction, &p.piece.image))
    }
    pub fn check(&mut self, next: &Pixels) -> Match {
        if self.tail.size() != next.size() {
            return Match::Uncertain;
        }
        if self.hashes.is_empty() {
            self.hashes = signatures(&self.tail, self.axis)
        }
        compare(&self.hashes, &signatures(next, self.axis))
    }
    pub fn append(&mut self, next: Pixels) -> Result<bool> {
        ensure!(next.size() == self.target(), "尺寸已变化，现有图未更改。");
        let step = match self.check(&next) {
            Match::Same => return Ok(false),
            Match::Uncertain => bail!("未找到可靠重叠，请回滚一些再追加。"),
            Match::Shift(d) => d,
        };
        let seam = ((self.axis.length(next.size()) - step) / 2).max(self.start + 1 - step);
        self.join(next, step, seam, false)?;
        Ok(true)
    }
    /// 新片段与最近可撤销视口共享数据。旧视口离开撤销预算或被编辑锁定后，只保留实际出现在成图中的像素。
    pub fn join(&mut self, next: Pixels, step: i32, seam: i32, replace: bool) -> Result<()> {
        let size = self.target();
        let n = self.axis.length(size);
        let (start, old_step) = if replace {
            let (j, _) = self.last().context("没有可以修改的接缝。")?;
            (j.start, j.shift)
        } else {
            (self.start, 0)
        };
        ensure!(
            next.size() == size
                && step >= 1
                && step <= n
                && seam >= 0
                && seam <= n - step
                && step + seam > start,
            "接缝超出可用范围，请调整。"
        );
        let new_length = self.length + step - old_step;
        ensure!(
            new_length <= MAX_EDGE
                && (new_length as i64) * self.axis.cross(size) as i64 <= MAX_PIXELS
                && (replace || self.parts.len() < 511),
            "已到单张长图上限，请完成当前图。"
        );
        let src = self.axis.clip(size, start, step + seam - start);
        let junction = Join { start, shift: step, seam };
        if replace {
            let last = self.parts.last_mut().unwrap();
            last.piece.src = src;
            last.junction = junction;
        } else {
            let lock = self.parts.len().saturating_add(1).saturating_sub(self.keep);
            self.compact(lock)?;
            let at = self.axis.start(self.length - n + start);
            let image = std::mem::replace(&mut self.tail, next);
            self.parts.push(Part { piece: Piece { image, src, at }, junction });
        }
        self.length = new_length;
        self.start = seam;
        self.hashes.clear();
        self.revision += 1;
        Ok(())
    }
    pub fn adjust(&mut self, step: i32, seam: i32) -> Result<()> {
        self.join(self.tail.clone(), step, seam, true)
    }
    fn compact(&mut self, until: usize) -> Result<()> {
        while self.locked < until {
            let piece = &mut self.parts[self.locked].piece;
            let compact = piece.image.crop(piece.src)?;
            piece.image = compact;
            piece.src = piece.image.size();
            self.locked += 1
        }
        Ok(())
    }
    pub fn lock_edits(&mut self) -> Result<()> {
        self.compact(self.parts.len())
    }
    pub fn undo(&mut self) -> bool {
        if self.last().is_none() {
            return false;
        }
        let p = self.parts.pop().unwrap();
        self.tail = p.piece.image;
        self.start = p.junction.start;
        self.length -= p.junction.shift;
        self.revision += 1;
        self.hashes.clear();
        true
    }
    pub fn page(&self) -> Page {
        let mut pieces: Vec<_> = self.parts.iter().map(|v| v.piece.clone()).collect();
        let n = self.axis.length(self.target());
        let src = self.axis.clip(self.target(), self.start, n - self.start);
        pieces.push(Piece {
            image: self.tail.clone(),
            src,
            at: self.axis.start(self.length - n + self.start),
        });
        Page { pieces, size: self.size() }
    }
    pub fn retained_bytes(&self) -> usize {
        self.parts.iter().map(|v| v.piece.image.bytes().len()).sum::<usize>() + self.tail.bytes().len()
    }
}
use anyhow::Context;

#[cfg(test)]
mod tests {
    use super::*;
    fn sample(w: i32, h: i32) -> Pixels {
        let mut img = Pixels::new(w, h).unwrap();
        let mut z = 4317u32;
        for pixel in img.bytes_mut().as_chunks_mut::<4>().0 {
            z = z.wrapping_mul(214013).wrapping_add(2531011);
            pixel.copy_from_slice(&(0xff000000 | z >> 8).to_le_bytes())
        }
        img
    }
    #[test]
    fn seam_undo_axes() {
        for axis in [Axis::Vertical, Axis::Horizontal] {
            let all = sample(800, 800);
            let page = |n| all.crop(axis.clip(all.size(), n, 480)).unwrap();
            let mut capture = Scroll::new(page(0), axis).unwrap();
            assert!(!capture.append(page(0)).unwrap());
            assert!(capture.append(page(160)).unwrap());
            assert!(capture.append(page(320)).unwrap());
            assert!(capture.append(page(160)).is_err());
            assert_eq!(capture.count(), 3);
            assert_eq!(capture.page().read(all.size()).unwrap().bytes(), all.bytes());
            capture.adjust(161, 120).unwrap();
            assert_eq!(axis.length(capture.size()), 801);
            capture.adjust(160, 110).unwrap();
            assert_eq!(capture.page().read(all.size()).unwrap().bytes(), all.bytes());
            assert!(capture.undo());
            assert!(capture.undo());
            assert!(!capture.undo());
            capture.join(page(160), 160, 120, false).unwrap();
            capture.lock_edits().unwrap();
            assert!(!capture.undo());
            capture.append(page(320)).unwrap();
            assert_eq!(capture.page().read(all.size()).unwrap().bytes(), all.bytes());
        }
    }
    #[test]
    fn repeated_and_fixed() {
        let mut capture = Scroll::new(Pixels::new(640, 480).unwrap(), Axis::Vertical).unwrap();
        let mut next = Pixels::new(640, 480).unwrap();
        next.solid(Rect::new(10, 10, 110, 20), 0xff101010);
        assert!(capture.append(next).is_err());
        let page = sample(420, 800);
        let frame = |y: i32| {
            let mut p = page.crop(Rect::new(0, y, 420, 480)).unwrap();
            p.solid(Rect::size(420, 38), 0xff303030);
            p.solid(Rect::new(0, 460, 420, 20), 0xff606060);
            p
        };
        let mut c = Scroll::new(frame(0), Axis::Vertical).unwrap();
        c.append(frame(160)).unwrap();
        c.append(frame(320)).unwrap();
        let stitched = c.page().read(c.size()).unwrap();
        assert_eq!(stitched.size(), page.size());
        for i in 38..780 {
            assert_eq!(stitched.row(i), page.row(i))
        }
    }
}
