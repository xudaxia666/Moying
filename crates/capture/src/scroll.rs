//! 沿滚动方向采样，多条独立纹理带投票。空白、完全重复和方向不确定的画面不自动拼接。
use anyhow::{bail, ensure, Result};
use document::{Page, Piece};
use platform::{Pixels, Point, Rect};
use std::collections::HashMap;

const MAX_PIXELS: i64 = 32_000_000;
const BACKUP_PIXELS: i64 = 40_000_000;
const MAX_EDGE: i32 = 32760;
const BANDS: usize = 16;
const SAMPLES: usize = 4;
type Band = [u32; SAMPLES];
type Line = [Band; BANDS];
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
fn signatures(image: &Pixels, axis: Axis) -> Vec<Line> {
    let n = axis.length(image.size()) as usize;
    let cross = axis.cross(image.size()) as usize;
    let mut result = vec![[[0; SAMPLES]; BANDS]; n];
    for sample in 0..BANDS * SAMPLES {
        let point = (sample * 2 + 1) * cross / (2 * BANDS * SAMPLES);
        let (mut pos, step) = if axis == Axis::Vertical {
            (point * 4, image.stride() as usize)
        } else {
            (point * image.stride() as usize, 4)
        };
        let raw = image.bytes();
        for row in &mut result {
            row[sample / SAMPLES][sample % SAMPLES] =
                u32::from_le_bytes(raw[pos..pos + 4].try_into().unwrap()) & 0x00ffffff;
            pos += step;
        }
    }
    result
}
// 生成候选时只看连续三行的粗略颜色，最终用原始采样逐通道核对，避免重绘跨过量化边界时整带失配。
fn key(lines: &[Line], i: usize, band: usize) -> u64 {
    let mut hash = 0u64;
    for line in &lines[i - 1..=i + 1] {
        for rgb in line[band] {
            hash = (hash ^ (rgb & 0x00e0e0e0) as u64).wrapping_mul(1099511628211);
        }
    }
    hash
}
fn similar(a: &Band, b: &Band) -> bool {
    a == b
        || a.iter()
            .zip(b)
            .all(|(&x, &y)| (0..3).all(|k| ((x >> (k * 8)) as u8).abs_diff((y >> (k * 8)) as u8) <= 8))
}
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Match {
    Same,
    Shift(i32),
    Uncertain,
}
#[derive(Clone, Copy, PartialEq, Eq)]
pub enum FrameState {
    Moving,
    Stable,
}
fn compare(old: &[Line], next: &[Line]) -> Option<(usize, usize)> {
    let n = old.len();
    // 不预先裁掉两头。短选区滚动一格时，真正的重叠可能恰好落在边沿。
    let max = n - (n / 8).max(12);
    let mut votes = vec![0u32; max + 1];
    let mut unique = HashMap::with_capacity(n);
    let mut moving = vec![[false; BANDS]; n];
    for band in 0..BANDS {
        unique.clear();
        for i in 1..n - 1 {
            unique.entry(key(old, i, band)).and_modify(|v| *v = 0).or_insert(i);
        }
        let mut changed = !similar(&old[0][band], &next[0][band]);
        for i in 1..n {
            let here = !similar(&old[i][band], &next[i][band]);
            moving[i][band] = changed || here;
            changed = here;
            if i == n - 1 || !moving[i][band] {
                continue;
            }
            if let Some(&j) = unique.get(&key(next, i, band)) {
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
        let (mut first, mut last) = (n, 0);
        let mut bands = 0u32;
        for i in 1..n - d {
            for b in 0..BANDS {
                // 两端原位都发生变化才参与验证，固定侧栏、吸顶导航和页脚不应稀释正文的匹配率。
                if !moving[i][b] || !moving[i + d][b] {
                    continue;
                }
                let a = &old[i + d][b];
                let p = &old[i + d - 1][b];
                let v = &next[i][b];
                let u = &next[i - 1][b];
                if similar(a, p) && similar(v, u) {
                    continue;
                }
                useful += 1;
                if similar(a, v) && similar(p, u) {
                    matched += 1;
                    bands |= 1 << b;
                    first = first.min(i);
                    last = i;
                }
            }
        }
        // 只在一条窄带或一小块区域匹配时，可能只是滚动条、悬浮提示在移动。
        if useful < 8
            || bands.count_ones() < 2
            || matched * 100 < useful * 82
            || last.saturating_sub(first) < (n - d) / 6
        {
            continue;
        }
        if let Some((prior, _)) = best {
            if votes[d] * 4 >= votes[prior] * 3 {
                return None;
            }
        } else {
            // 接缝要落在两帧都能看见的正文内，几何中心可能仍在吸顶栏中。
            best = Some((d, (first + last) / 2))
        }
    }
    best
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
    samples: Vec<Line>,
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
            samples: vec![],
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
        self.samples.clear();
        Ok(())
    }
    pub fn last(&self) -> Option<(Join, &Pixels)> {
        if self.parts.len() <= self.locked {
            return None;
        }
        self.parts.last().map(|p| (p.junction, &p.piece.image))
    }
    pub fn check(&mut self, next: &Pixels) -> Match {
        self.alignment(next).0
    }
    fn alignment(&mut self, next: &Pixels) -> (Match, i32) {
        if self.tail.size() != next.size() || self.axis.length(next.size()) < 32 {
            return (Match::Uncertain, 0);
        }
        if self.samples.is_empty() {
            self.samples = signatures(&self.tail, self.axis)
        }
        let lines = signatures(next, self.axis);
        // 静止时的细微重绘也按同一容差判定，避免自动滚动在发出第一格滚轮前就误报。
        if self.samples.iter().flatten().zip(lines.iter().flatten()).all(|(a, b)| similar(a, b)) {
            return (Match::Same, 0);
        }
        match compare(&self.samples, &lines) {
            Some((step, seam)) => (Match::Shift(step as i32), seam as i32),
            None => (Match::Uncertain, 0),
        }
    }
    pub fn append(&mut self, next: Pixels) -> Result<bool> {
        self.append_frame(next, FrameState::Stable)
    }
    pub fn append_frame(&mut self, next: Pixels, state: FrameState) -> Result<bool> {
        ensure!(next.size() == self.target(), "尺寸已变化，现有图未更改。");
        let (result, seam) = self.alignment(&next);
        let step = match result {
            Match::Same => return Ok(false),
            // 连续滚动时仅保留位移足够的可靠中间帧，避免小步滚动耗尽分段数。停稳后再处理短尾段或报错。
            Match::Uncertain if state == FrameState::Moving => return Ok(false),
            Match::Shift(d) if state == FrameState::Moving && d * 3 < self.axis.length(next.size()) => {
                return Ok(false);
            }
            Match::Uncertain => bail!("未找到可靠重叠，请回滚一些再追加。"),
            Match::Shift(d) => d,
        };
        self.join(next, step, seam.max(self.start + 1 - step), false)?;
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
        self.samples.clear();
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
        self.samples.clear();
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

    #[test]
    fn fixed_navigation_and_tall_header() {
        let page = sample(640, 940);
        let frame = |y| {
            let mut p = page.crop(Rect::new(0, y, 640, 480)).unwrap();
            // 模拟整窗选区，左侧导航和上下工具栏不随正文移动。
            for r in [Rect::size(216, 480), Rect::size(640, 144), Rect::new(0, 448, 640, 32)] {
                p.blit(&page, r, r.top_left());
            }
            p
        };
        let mut c = Scroll::new(frame(0), Axis::Vertical).unwrap();
        for y in [230, 460] {
            let next = frame(y);
            assert_eq!(c.check(&next), Match::Shift(230));
            assert!(c.append(next).unwrap());
        }
        let body = Rect::new(216, 144, 424, 764);
        assert_eq!(c.page().read(body).unwrap().bytes(), page.crop(body).unwrap().bytes());
    }

    #[test]
    fn short_overlap_on_both_axes() {
        let page = sample(860, 860);
        for axis in [Axis::Vertical, Axis::Horizontal] {
            let frame = |n| page.crop(axis.clip(page.size(), n, 480)).unwrap();
            let mut c = Scroll::new(frame(0), axis).unwrap();
            assert!(c.append(frame(380)).unwrap());
            assert_eq!(c.page().read(page.size()).unwrap().bytes(), page.bytes());
        }
    }

    #[test]
    fn slight_repaint_does_not_break_alignment() {
        let page = sample(640, 640);
        let mut c = Scroll::new(page.crop(Rect::size(640, 480)).unwrap(), Axis::Vertical).unwrap();
        let mut repainted = page;
        for px in repainted.bytes_mut().as_chunks_mut::<4>().0 {
            for channel in &mut px[..3] {
                *channel = channel.saturating_add(2);
            }
        }
        assert_eq!(c.check(&repainted.crop(Rect::size(640, 480)).unwrap()), Match::Same);
        assert_eq!(c.check(&repainted.crop(Rect::new(0, 160, 640, 480)).unwrap()), Match::Shift(160));
    }

    #[test]
    fn no_join_for_repeated_rows_or_scrollbar_alone() {
        let mut repeated = Pixels::new(640, 640).unwrap();
        let stripe = sample(640, 32);
        for y in (0..640).step_by(32) {
            repeated.blit(&stripe, stripe.size(), Point::new(0, y));
        }
        let first = repeated.crop(Rect::size(640, 480)).unwrap();
        let mut c = Scroll::new(first.clone(), Axis::Vertical).unwrap();
        assert_eq!(c.check(&repeated.crop(Rect::new(0, 77, 640, 480)).unwrap()), Match::Uncertain);
        let mut scrollbar = first;
        scrollbar.blit(&stripe, Rect::size(12, 32), Point::new(628, 140));
        let mut next = scrollbar.clone();
        next.blit(&repeated, Rect::new(628, 140, 12, 32), Point::new(628, 140));
        next.blit(&stripe, Rect::size(12, 32), Point::new(628, 95));
        let mut c = Scroll::new(scrollbar, Axis::Vertical).unwrap();
        assert_eq!(c.check(&next), Match::Uncertain);
    }

    #[test]
    fn moving_widget_does_not_scroll_a_stationary_page() {
        let page = sample(640, 480);
        let frame = |y| {
            let mut image = page.clone();
            image.blit(&page, Rect::size(160, 36), Point::new(240, y));
            image
        };
        let mut c = Scroll::new(frame(220), Axis::Vertical).unwrap();
        assert_eq!(c.check(&frame(60)), Match::Uncertain);
    }
}
