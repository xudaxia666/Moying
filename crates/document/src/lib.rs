//! 文档的真值是原始像素分块和可重放的命令序列。窗口、缩略导航和导出共用同一套坐标映射。
mod mark;
mod mosaic;
pub mod output;
mod page;
use anyhow::{ensure, Result};
pub use mark::{number, Stamp, Stroke, Tool};
pub use mosaic::MosaicPaint;
use page::Patch;
pub use page::{Cut, CutMode, Page, Piece};
use platform::{Pixels, Point, Rect};
use settings::{MosaicStyle, Numbers};
use std::sync::Arc;
use ui::{Canvas, Factory};

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Frame {
    pub radius: i32,
    pub shadow: bool,
}
impl Frame {
    pub fn pad(self) -> i32 {
        if self.shadow {
            16
        } else {
            0
        }
    }
}
#[derive(Clone, Debug)]
struct MaskArea {
    rect: Rect,
    // 隐私预览确认的黑色遮盖没有样式，不允许按单项擦除。
    paint: Option<MosaicPaint>,
}
#[derive(Clone, Debug)]
enum Mark {
    Ink(Stroke),
    Mask(Vec<MaskArea>),
    Watermark(Stamp),
}
impl Mark {
    fn private(&self) -> bool {
        matches!(self, Self::Mask(_)) || matches!(self,Self::Ink(s) if s.tool==Tool::Mosaic)
    }
}
#[derive(Clone, Debug)]
enum Op {
    Draw(Arc<Mark>, Point),
    Cut(Cut),
    Clear,
    Frame(Frame),
    Removed,
}
impl Op {
    fn ink(s: Stroke) -> Self {
        Self::Draw(Arc::new(Mark::Ink(s)), Point::default())
    }
    fn moved(&mut self, d: Point, moving: bool) {
        if let Self::Draw(mark, offset) = self {
            if !moving || mark.private() {
                *offset = offset.shift(d.x, d.y)
            }
        }
    }
}
#[derive(Clone, Debug)]
enum Edit {
    Add(Op),
    Replace(usize, Op),
}
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Hit {
    pub index: usize,
    pub item: usize,
    pub bounds: Rect,
}
#[derive(Clone, Debug)]
pub struct Document {
    page: Page,
    ops: Vec<Op>,
    undo: Vec<Edit>,
    redo: Vec<Edit>,
    pub revision: u64,
}
impl Document {
    pub fn new(page: Page) -> Self {
        Self { page, ops: vec![], undo: vec![], redo: vec![], revision: 0 }
    }
    pub fn size(&self) -> Rect {
        self.ops.iter().fold(self.page.size, |s, op| match op {
            Op::Cut(cut) => cut.forward(s),
            _ => s,
        })
    }
    pub fn source_size(&self) -> Rect {
        self.page.size
    }
    pub fn replace_long(&mut self, page: Page) -> Result<()> {
        if self.modified() {
            ensure!(page.size.encloses(self.page.size), "已编辑的图像不能被缩短。")
        }
        self.page = page;
        self.revision += 1;
        Ok(())
    }
    /// 调整边缘时所有标注锚定原图；整体拖动选区时仅隐私层跟住原始屏幕内容。
    pub fn reframe(&mut self, page: Page, d: Point, moving: bool) {
        for op in &mut self.ops {
            op.moved(d, moving)
        }
        for edit in self.undo.iter_mut().chain(self.redo.iter_mut()) {
            match edit {
                Edit::Add(op) | Edit::Replace(_, op) => op.moved(d, moving),
            }
        }
        self.page = page;
        self.revision += 1;
    }
    pub fn can_undo(&self) -> bool {
        !self.undo.is_empty()
    }
    pub fn can_redo(&self) -> bool {
        !self.redo.is_empty()
    }
    pub fn modified(&self) -> bool {
        self.can_undo() || self.can_redo()
    }
    fn start(&self) -> usize {
        self.ops.iter().rposition(|op| matches!(op, Op::Clear)).map_or(0, |i| i + 1)
    }
    pub fn redacted(&self) -> bool {
        self.ops[self.start()..].iter().any(|op| matches!(op,Op::Draw(m,_) if m.private()))
    }
    pub fn frame(&self) -> Frame {
        self.ops
            .iter()
            .rev()
            .find_map(|op| match op {
                Op::Frame(f) => Some(*f),
                _ => None,
            })
            .unwrap_or_default()
    }
    pub fn set_frame(&mut self, frame: Frame) {
        if self.frame() != frame {
            self.add(Op::Frame(frame))
        }
    }
    pub fn next_number(&self, style: Numbers) -> String {
        let labels = self.ops[self.start()..]
            .iter()
            .filter_map(|op| {
                if let Op::Draw(m, _) = op {
                    match m.as_ref() {
                        Mark::Ink(s) if s.tool == Tool::Number && s.style == style => Some(&s.text),
                        _ => None,
                    }
                } else {
                    None
                }
            })
            .collect::<Vec<_>>();
        let mut n = labels.len() + 1;
        while labels.contains(&&number(n, style)) {
            n += 1
        }
        number(n, style)
    }
    fn watermark_index(&self) -> Option<usize> {
        let start = self.start();
        self.ops[start..]
            .iter()
            .rposition(|op| matches!(op,Op::Draw(m,_) if matches!(m.as_ref(),Mark::Watermark(_))))
            .map(|i| i + start)
    }
    pub fn watermark(&self) -> Option<&Stamp> {
        if let Op::Draw(m, _) = &self.ops[self.watermark_index()?] {
            if let Mark::Watermark(stamp) = m.as_ref() {
                return Some(stamp);
            }
        }
        None
    }
    pub fn set_watermark(&mut self, stamp: Stamp) {
        if self.watermark() == Some(&stamp) || self.watermark().is_none() && stamp.text.trim().is_empty() {
            return;
        }
        self.add(Op::Draw(Arc::new(Mark::Watermark(stamp)), Point::default()))
    }
    pub fn clear(&mut self) {
        if self.ops[self.start()..].iter().any(|op| matches!(op, Op::Draw(_, _))) {
            self.add(Op::Clear)
        }
    }
    pub fn commit(&mut self, mut s: Stroke) {
        if s.valid() {
            if s.tool == Tool::Mosaic {
                s.mosaic_paint = self.mosaic_paint(s.mosaic_paint.style, s.bounds(), &[]);
            }
            self.add(Op::ink(s))
        }
    }
    pub fn cut(&mut self, mode: CutMode, r: Rect) -> Result<()> {
        self.add(Op::Cut(Cut::new(mode, r, self.size())?));
        Ok(())
    }
    pub fn redact(&mut self, regions: &[Rect], expected: u64, automatic: bool) -> Result<()> {
        self.redact_with_style(regions, expected, automatic.then(MosaicStyle::default))
    }
    pub fn redact_with_style(
        &mut self,
        regions: &[Rect],
        expected: u64,
        style: Option<MosaicStyle>,
    ) -> Result<()> {
        ensure!(self.revision == expected, "截图内容已变化，请重新识别后遮盖。");
        let bounds = self.size();
        // 长图上可能有大量识别框。按纵坐标筛选相邻框，保留原顺序用于命中、消除和重放。
        let mut nearby = regions.to_vec();
        nearby.sort_unstable_by_key(|r| r.y);
        let height = nearby.iter().map(|r| r.h).max().unwrap_or(0);
        let boxes: Vec<_> = regions
            .iter()
            .map(|r| r.intersect(bounds))
            .filter(|r| !r.empty())
            .map(|rect| {
                let paint = style.map(|s| {
                    let start = nearby.partition_point(|b| b.y + height <= rect.y - 2);
                    let end = nearby.partition_point(|b| b.y < rect.bottom() + 2);
                    self.mosaic_paint(s, rect, &nearby[start..end])
                });
                MaskArea { rect, paint }
            })
            .collect();
        if !boxes.is_empty() {
            self.add(Op::Draw(Arc::new(Mark::Mask(boxes)), Point::default()))
        }
        Ok(())
    }
    fn add(&mut self, op: Op) {
        self.ops.push(op);
        self.undo.push(Edit::Add(Op::Removed));
        self.redo.clear();
        self.revision += 1;
    }
    fn replace(&mut self, index: usize, op: Op) {
        let previous = std::mem::replace(&mut self.ops[index], op);
        self.undo.push(Edit::Replace(index, previous));
        self.redo.clear();
        self.revision += 1;
    }
    pub fn undo(&mut self) {
        if let Some(edit) = self.undo.pop() {
            self.redo.push(match edit {
                Edit::Add(_) => Edit::Add(self.ops.pop().unwrap()),
                Edit::Replace(i, op) => Edit::Replace(i, std::mem::replace(&mut self.ops[i], op)),
            });
            self.revision += 1;
        }
    }
    pub fn redo(&mut self) {
        if let Some(edit) = self.redo.pop() {
            self.undo.push(match edit {
                Edit::Add(op) => {
                    self.ops.push(op);
                    Edit::Add(Op::Removed)
                }
                Edit::Replace(i, op) => Edit::Replace(i, std::mem::replace(&mut self.ops[i], op)),
            });
            self.revision += 1;
        }
    }
    pub fn ink(&self, index: usize) -> Option<&Stroke> {
        if let Some(Op::Draw(m, _)) = self.ops.get(index) {
            if let Mark::Ink(s) = m.as_ref() {
                return Some(s);
            }
        }
        None
    }
    pub fn adjust(&mut self, index: usize, stroke: Stroke) {
        if !stroke.valid() || self.ink(index).is_none() {
            return;
        }
        if let Some(Op::Draw(_, offset)) = self.ops.get(index) {
            self.replace(index, Op::Draw(Arc::new(Mark::Ink(stroke)), *offset))
        }
    }
    pub fn translate(&mut self, index: usize, by: Point) {
        if by == Point::default() {
            return;
        }
        if let Some(Op::Draw(m, offset)) = self.ops.get(index) {
            if !m.private() {
                self.replace(index, Op::Draw(m.clone(), offset.shift(by.x, by.y)))
            }
        }
    }
    pub fn remove_stroke(&mut self, index: usize) {
        if self.ink(index).is_some_and(|s| s.tool != Tool::Mosaic) {
            self.replace(index, Op::Removed)
        }
    }
    fn bounds(&self, index: usize, mut r: Rect) -> Rect {
        if let Some(Op::Draw(_, offset)) = self.ops.get(index) {
            r = r.shift(offset.x, offset.y)
        }
        for op in &self.ops[index + 1..] {
            if let Op::Cut(cut) = op {
                r = cut.forward(r)
            }
        }
        r.intersect(self.size())
    }
    pub fn selected_bounds(&self, index: usize) -> Option<Rect> {
        self.ink(index).map(|s| self.bounds(index, s.bounds()))
    }
    pub fn hit(&self, mut p: Point, erase: bool, tolerance: i32) -> Option<Hit> {
        if !self.size().contains(p) {
            return None;
        }
        for (i, op) in self.ops.iter().enumerate().rev() {
            match op {
                Op::Clear => break,
                Op::Cut(cut) => p = cut.back(p),
                Op::Draw(m, d) => {
                    let q = p.shift(-d.x, -d.y);
                    let found = match m.as_ref() {
                        Mark::Ink(s) if s.tool == Tool::Mosaic => {
                            if erase && s.hit_mosaic(q, tolerance) {
                                Some((0, s.bounds()))
                            } else {
                                None
                            }
                        }
                        Mark::Ink(s) if !erase && s.bounds().inflate(tolerance).contains(q) => {
                            Some((0, s.bounds()))
                        }
                        Mark::Mask(boxes) if erase => boxes
                            .iter()
                            .enumerate()
                            .rev()
                            .find(|(_, b)| b.paint.is_some() && b.rect.inflate(tolerance).contains(q))
                            .map(|(n, b)| (n, b.rect)),
                        _ => None,
                    };
                    if let Some((item, r)) = found {
                        return Some(Hit { index: i, item, bounds: self.bounds(i, r) });
                    }
                }
                _ => {}
            }
        }
        None
    }
    pub fn erase(&mut self, hit: Hit) {
        let Some(Op::Draw(m, d)) = self.ops.get(hit.index) else { return };
        let new = match m.as_ref() {
            Mark::Ink(s) if s.tool == Tool::Mosaic => Op::Removed,
            Mark::Mask(boxes) if boxes.get(hit.item).is_some_and(|b| b.paint.is_some()) => {
                let mut boxes = boxes.clone();
                boxes.remove(hit.item);
                if boxes.is_empty() {
                    Op::Removed
                } else {
                    Op::Draw(Arc::new(Mark::Mask(boxes)), *d)
                }
            }
            _ => return,
        };
        self.replace(hit.index, new)
    }

    /// 倒推每一层所需的原图区域，跳过视口外数据。裁剪、连续删段和续截都不复制整图。
    pub fn draw(&self, c: &Canvas, visible: Rect, preview: Preview<'_>) {
        let visible = visible.intersect(self.size());
        if visible.empty() {
            return;
        }
        let mut ranges = vec![];
        let mut end = self.ops.len();
        let mut map = vec![Patch { src: visible, delta: Point::default() }];
        for (i, op) in self.ops.iter().enumerate().rev() {
            if let Op::Cut(cut) = op {
                let previous = cut.unproject(&map);
                ranges.push((i + 1..end, map));
                end = i;
                map = previous;
            }
        }
        let start = self.start();
        let watermark = self.watermark_index();
        for p in &map {
            c.clip(p.output(), || {
                c.transform(1., p.delta.x as f32, p.delta.y as f32, || self.page.draw(c, p.src))
            });
        }
        ranges.push((0..end, map));
        for (range, map) in ranges.iter().rev() {
            for i in range.clone() {
                if i < start {
                    continue;
                }
                let Op::Draw(m, d) = &self.ops[i] else { continue };
                if matches!(m.as_ref(), Mark::Watermark(_))
                    && (watermark != Some(i) || preview.stamp.is_some())
                {
                    continue;
                }
                let offset = match preview.moving {
                    Some((id, delta)) if id == i => d.shift(delta.x, delta.y),
                    _ => *d,
                };
                for p in map {
                    let region = p.src.shift(-offset.x, -offset.y);
                    if let Mark::Ink(s) = m.as_ref() {
                        if s.bounds().intersect(region).empty() {
                            continue;
                        }
                    }
                    let d = p.delta.shift(offset.x, offset.y);
                    c.clip(p.output(), || {
                        c.transform(1., d.x as f32, d.y as f32, || {
                            let highlight = preview.erase.filter(|hit| hit.index == i);
                            match m.as_ref() {
                                Mark::Ink(s) => {
                                    s.draw(c);
                                    if highlight.is_some() {
                                        s.highlight(c)
                                    }
                                }
                                Mark::Mask(boxes) => {
                                    for b in boxes {
                                        if b.rect.intersect(region).empty() {
                                            continue;
                                        }
                                        if let Some(paint) = b.paint {
                                            paint.draw_box(c, b.rect)
                                        } else {
                                            c.fill(b.rect, 0)
                                        }
                                    }
                                    if let Some(b) = highlight.and_then(|v| boxes.get(v.item)) {
                                        c.fill(b.rect, ui::alpha(ui::BLUE, 116));
                                        c.border(b.rect, ui::BLUE, 1.)
                                    }
                                }
                                Mark::Watermark(stamp) => stamp.draw(c, region),
                            }
                        })
                    });
                }
            }
        }
        c.clip(visible, || {
            if let Some(stamp) = preview.stamp {
                stamp.draw(c, visible)
            }
            if let Some(gesture) = preview.gesture {
                if gesture.tool == Tool::Mosaic {
                    gesture
                        .draw_mosaic(c, self.mosaic_paint(gesture.mosaic_paint.style, gesture.bounds(), &[]))
                } else {
                    gesture.draw(c)
                }
            }
        });
    }
    pub fn draw_frame(&self, c: &Canvas, visible: Rect, frame: Frame, preview: Preview<'_>) {
        let area = self.size();
        let r = frame.radius.clamp(0, area.w.min(area.h) / 2);
        if frame.shadow {
            let mut last = 0;
            for spread in (0..=11).rev() {
                let target = (66. * (-(spread * spread) as f32 / 40.5).exp()).round() as i32;
                let a = ((target - last) * 255 / (255 - last)) as u8;
                last = target;
                if a > 0 {
                    c.round(area.shift(0, 3).inflate(spread), (r + spread) as _, ui::alpha(0, a))
                }
            }
        }
        if r == 0 {
            self.draw(c, visible, preview)
        } else {
            c.rounded_clip(area, r, || self.draw(c, visible, preview))
        }
    }
    pub fn render_region(&self, f: &Factory, frame: Frame, part: Rect) -> Result<Pixels> {
        let pad = frame.pad();
        let window = part.shift(-pad, -pad);
        let size = self.size();
        ensure!(size.inflate(pad).encloses(window) && !part.empty(), "输出范围无效");
        // 原图加普通遮盖是取字、长图复制和隐私预览最常见的导出。直接拼回目标行，
        // 避免为几十个小遮盖反复上传整张视口。与画布共用相同的不透明色层。
        if frame == Frame::default() && !self.ops.iter().any(|v| matches!(v, Op::Cut(_))) {
            let ops = &self.ops[self.start()..];
            if ops.iter().all(|op| match op {
                Op::Draw(m, _) => matches!(m.as_ref(), Mark::Mask(_)),
                Op::Frame(_) | Op::Removed => true,
                _ => false,
            }) {
                let mut pixels = self.page.read(part)?;
                for op in ops {
                    let Op::Draw(m, d) = op else { continue };
                    let Mark::Mask(boxes) = m.as_ref() else { continue };
                    let origin = Point::new(part.x - d.x, part.y - d.y);
                    for b in boxes {
                        if let Some(paint) = b.paint {
                            paint.write_box(&mut pixels, b.rect, origin);
                        } else {
                            pixels.solid(b.rect.shift(-origin.x, -origin.y), 0xff000000);
                        }
                    }
                }
                return Ok(pixels);
            }
        }
        // 单个 D2D 目标受设备纹理尺寸约束，横向超宽图也要拆分。
        if part.w > 4096 || part.h > 4096 {
            let mut result = Pixels::new(part.w, part.h)?;
            for y in (0..part.h).step_by(2048) {
                for x in (0..part.w).step_by(2048) {
                    let tile = Rect::new(part.x + x, part.y + y, 2048, 2048).intersect(part);
                    let image = self.render_region(f, frame, tile)?;
                    result.blit(&image, image.size(), Point::new(x, y))
                }
            }
            return Ok(result);
        }
        f.image(part, |c| {
            c.transform(1., -window.x as f32, -window.y as f32, || {
                self.draw_frame(c, window, frame, Preview::default())
            })
        })
    }
    pub fn render(&self, f: &Factory, frame: Frame) -> Result<Pixels> {
        let size = self.size().inflate(frame.pad()).at(0, 0);
        self.render_region(f, frame, size)
    }
    pub fn encode(&self, f: &Factory, frame: Frame) -> Result<Vec<u8>> {
        let r = self.size().inflate(frame.pad());
        let mut bytes = Vec::new();
        output::write_strips(
            r.w,
            r.h,
            |y, h| self.render_region(f, frame, Rect::new(0, y, r.w, h)),
            &mut bytes,
        )?;
        Ok(bytes)
    }
}
#[derive(Clone, Copy, Default)]
pub struct Preview<'a> {
    pub gesture: Option<&'a Stroke>,
    pub stamp: Option<&'a Stamp>,
    pub erase: Option<Hit>,
    pub moving: Option<(usize, Point)>,
}

#[cfg(test)]
mod tests {
    use super::*;
    use settings::{Mosaic, Style};
    fn test_page(w: i32, h: i32) -> Page {
        let mut page = Pixels::new(w, h).unwrap();
        for y in 0..h {
            for x in 0..w {
                let color = 0xff000000 | (y as u32) << 12 | x as u32;
                page.row_mut(y)[x as usize * 4..x as usize * 4 + 4].copy_from_slice(&color.to_le_bytes());
            }
        }
        Page::single(page)
    }
    #[test]
    fn mosaic_replaces_pixels_in_preview_tiles_and_output() {
        let _apt = platform::Apartment::sta().unwrap();
        let factory = Factory::new().unwrap();
        let masks = [Rect::new(7, 10, 75, 29), Rect::new(91, 8, 92, 31)];
        let page = |secret| {
            let mut p = Pixels::new(192, 52).unwrap();
            p.solid(p.size(), 0xffffffff);
            p.solid(Rect::new(86, 0, 106, 52), 0xff202123);
            for r in masks {
                p.solid(r, secret);
            }
            Page::single(p)
        };
        for &style in MosaicStyle::ALL {
            let mut doc = Document::new(page(0xffd02a73));
            doc.redact_with_style(&masks, 0, Some(style)).unwrap();
            let output = doc.render(&factory, Frame::default()).unwrap();
            let drawn = factory.image(doc.size(), |c| doc.draw(c, doc.size(), Preview::default())).unwrap();
            assert!(drawn.bytes() == output.bytes(), "预览与直接合成不符 {style:?}");
            let tile = Rect::new(17, 15, 153, 22);
            let crop = doc.render_region(&factory, Frame::default(), tile).unwrap();
            assert!(crop.bytes() == output.crop(tile).unwrap().bytes(), "跨块色层不一致 {style:?}");
            let mut other = Document::new(page(0xff013f55));
            for r in masks {
                let mut s = Stroke::new(
                    Tool::Mosaic,
                    r.top_left(),
                    &Style { mosaic: Mosaic::Rectangle, mosaic_style: style, ..Style::default() },
                    false,
                );
                s.extend(Point::new(r.right() - 1, r.bottom() - 1));
                other.commit(s);
            }
            let manual = other.render(&factory, Frame::default()).unwrap();
            assert!(manual.bytes() == output.bytes(), "手动框选和自动打码受原文影响 {style:?}");
            assert!(manual.bytes().as_chunks::<4>().0.iter().all(|p| p[3] == 255));
            if style == MosaicStyle::WarmQuiet {
                assert_eq!(output.color(38, 21), 0xfffcfbf9);
                assert_eq!(output.color(134, 21), 0xff262626);
            }
        }
    }
    #[test]
    fn mosaic_brush_stays_opaque_across_edits() {
        let _apt = platform::Apartment::sta().unwrap();
        let f = Factory::new().unwrap();
        for &style in MosaicStyle::ALL {
            let draw = |secret| {
                let mut p = Pixels::new(140, 90).unwrap();
                p.solid(p.size(), 0xffeeeeee);
                p.solid(Rect::new(25, 23, 70, 24), secret);
                let mut doc = Document::new(Page::single(p));
                let mut s = Stroke::new(
                    Tool::Mosaic,
                    Point::new(18, 35),
                    &Style { mosaic_style: style, ..Style::default() },
                    false,
                );
                s.extend(Point::new(110, 35));
                s.extend(Point::new(110, 70));
                let preview = f
                    .image(doc.size(), |c| {
                        doc.draw(c, doc.size(), Preview { gesture: Some(&s), ..Default::default() })
                    })
                    .unwrap();
                doc.commit(s);
                let hit = doc.hit(Point::new(45, 35), true, 0).unwrap();
                doc.erase(hit);
                doc.undo();
                let output = doc.render(&f, Frame::default()).unwrap();
                assert!(preview.bytes() == output.bytes(), "涂抹预览不一致 {style:?}");
                assert_eq!(output.color(25, 65), 0xffeeeeee);
                output
            };
            assert!(draw(0xffffffff).bytes() == draw(0xff000000).bytes(), "笔刷漏出原图 {style:?}");
        }
    }
    #[test]
    fn erase_topmost_only_and_restore() {
        let _apt = platform::Apartment::sta().unwrap();
        let f = Factory::new().unwrap();
        let mut d = Document::new(test_page(300, 280));
        let raw = d.render(&f, Frame::default()).unwrap();
        let boxes = [Rect::new(12, 10, 40, 34), Rect::new(70, 18, 25, 20)];
        d.redact(&boxes, 0, true).unwrap();
        assert!(d.redact(&boxes, 0, true).is_err());
        let before = d.render(&f, Frame::default()).unwrap();
        assert_eq!(before.color(72, 20) >> 24, 255);
        assert_ne!(before.color(72, 20), raw.color(72, 20));
        let mut stroke = Stroke::new(
            Tool::Mosaic,
            Point::new(42, 15),
            &Style { mosaic: Mosaic::Rectangle, ..Style::default() },
            false,
        );
        stroke.extend(Point::new(66, 29));
        d.commit(stroke);
        let hit = d.hit(Point::new(47, 18), true, 0).unwrap();
        assert_eq!(hit.index, 1);
        d.erase(hit);
        assert_eq!(d.render(&f, Frame::default()).unwrap().bytes(), before.bytes());
        d.erase(d.hit(Point::new(47, 18), true, 0).unwrap());
        let after = d.render(&f, Frame::default()).unwrap();
        assert_eq!(after.color(45, 20), raw.color(45, 20));
        assert_eq!(after.color(72, 20), before.color(72, 20));
        d.undo();
        assert_eq!(d.render(&f, Frame::default()).unwrap().bytes(), before.bytes());
        d.redo();
        assert_eq!(d.render(&f, Frame::default()).unwrap().bytes(), after.bytes());
    }
    #[test]
    fn cuts_keep_edited_coordinates_on_resume() {
        let _apt = platform::Apartment::sta().unwrap();
        let f = Factory::new().unwrap();
        let mut d = Document::new(test_page(200, 400));
        d.redact(&[Rect::new(50, 195, 20, 40)], 0, false).unwrap();
        d.cut(CutMode::Rows, Rect::new(0, 201, 200, 15)).unwrap();
        d.cut(CutMode::Crop, Rect::new(10, 30, 175, 340)).unwrap();
        d.replace_long(test_page(200, 500)).unwrap();
        let after = d.render(&f, Frame::default()).unwrap();
        assert_eq!(after.size(), Rect::size(175, 440));
        assert_eq!(after.color(43, 175), 0xff000000);
        assert_eq!(after.color(0, 340), 0xff000000 | (400 << 12) | 10);
        assert_eq!(after.color(6, 339), 0xff000000 | (384 << 12) | 16);
        d.undo();
        d.undo();
        assert_eq!(d.size(), Rect::size(200, 500));
    }
    #[test]
    fn mask_follows_pixels_and_numbering() {
        let mut doc = Document::new(test_page(100, 100));
        let style = Style::default();
        doc.redact(&[Rect::new(25, 30, 20, 15)], 0, true).unwrap();
        doc.reframe(test_page(100, 100), Point::new(40, 35), true);
        assert!(doc.hit(Point::new(32, 38), true, 0).is_none());
        assert!(doc.hit(Point::new(74, 66), true, 0).is_some());
        for n in 1..=27 {
            let mut s = Stroke::new(Tool::Number, Point::default(), &style, false);
            s.style = Numbers::Alphabetic;
            s.text = doc.next_number(s.style);
            assert_eq!(s.text, number(n, s.style));
            doc.commit(s)
        }
        doc.undo();
        assert_eq!(doc.next_number(Numbers::Alphabetic), "AA");
        assert_eq!(doc.next_number(Numbers::Decimal), "1");
    }
    #[test]
    fn output_honors_frame() {
        let _apt = platform::Apartment::sta().unwrap();
        let f = Factory::new().unwrap();
        let doc = Document::new(test_page(80, 80));
        let frame = Frame { radius: 18, shadow: true };
        let image = doc.render(&f, frame).unwrap();
        assert_eq!(image.size(), Rect::size(112, 112));
        assert_eq!(image.color(0, 0), 0);
        assert_eq!(image.color(36, 56), 0xff000000 | (40 << 12) | 20);
    }
}
