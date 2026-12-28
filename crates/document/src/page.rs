use anyhow::{ensure, Result};
use platform::{Pixels, Point, Rect};
use ui::Canvas;

#[derive(Clone, Debug)]
pub struct Piece {
    pub image: Pixels,
    pub src: Rect,
    pub at: Point,
}
impl Piece {
    pub fn bounds(&self) -> Rect {
        self.src.at(self.at.x, self.at.y)
    }
}
#[derive(Debug, Clone)]
pub struct Page {
    pub size: Rect,
    pub pieces: Vec<Piece>,
}
impl Page {
    pub fn single(pixels: Pixels) -> Self {
        let r = pixels.size();
        Self { size: r, pieces: vec![Piece { image: pixels, src: r, at: Point::default() }] }
    }
    pub fn region(image: Pixels, r: Rect) -> Result<Self> {
        ensure!(!r.empty() && image.size().encloses(r), "选区尺寸无效。");
        Ok(Self { size: Rect::size(r.w, r.h), pieces: vec![Piece { image, src: r, at: Point::default() }] })
    }
    pub fn read(&self, r: Rect) -> Result<Pixels> {
        ensure!(self.size.encloses(r) && !r.empty(), "图像区域不可用。");
        // 纵向长图按目标行顺序连续写入，避免先将整张大图清零再重复写像素。
        if self
            .pieces
            .iter()
            .all(|p| p.at.x == 0 && p.src.x == 0 && p.image.width() == self.size.w && p.src.w == self.size.w)
            && r.w == self.size.w
        {
            let mut bytes = Vec::new();
            let n = r.w as usize * r.h as usize * 4;
            bytes.try_reserve_exact(n)?;
            let mut cursor = r.y;
            for piece in &self.pieces {
                let part = r.intersect(piece.bounds());
                if part.empty() {
                    continue;
                }
                ensure!(part.y == cursor, "长图分块不连续。");
                let start = (piece.src.y + part.y - piece.at.y) as usize * piece.image.stride() as usize;
                let end = start + part.h as usize * piece.image.stride() as usize;
                bytes.extend_from_slice(&piece.image.bytes()[start..end]);
                cursor = part.bottom();
            }
            return Pixels::from_bgra(r.w, r.h, bytes);
        }
        let mut out = Pixels::new(r.w, r.h)?;
        for piece in &self.pieces {
            let part = r.intersect(piece.bounds());
            if !part.empty() {
                out.blit(
                    &piece.image,
                    part.shift(piece.src.x - piece.at.x, piece.src.y - piece.at.y),
                    Point::new(part.x - r.x, part.y - r.y),
                );
            }
        }
        Ok(out)
    }
    pub fn draw(&self, c: &Canvas, visible: Rect) {
        for piece in &self.pieces {
            let r = piece.bounds().intersect(visible);
            if !r.empty() {
                c.image_rect(
                    &piece.image,
                    r.shift(piece.src.x - piece.at.x, piece.src.y - piece.at.y),
                    r,
                    false,
                    1.,
                )
            }
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CutMode {
    Crop,
    Rows,
    Columns,
}
#[derive(Debug, Clone, Copy)]
pub struct Cut {
    pub mode: CutMode,
    pub bounds: Rect,
    original: Rect,
}
/// 一段投影的 src 是该操作当时的原图区域，delta 是到最终文档的平移。
#[derive(Debug, Clone, Copy)]
pub(crate) struct Patch {
    pub src: Rect,
    pub delta: Point,
}
impl Patch {
    pub fn output(self) -> Rect {
        self.src.shift(self.delta.x, self.delta.y)
    }
}
#[derive(Debug, Clone, Copy, Default)]
struct Axis {
    start: i32,
    at: i32,
    gap: i32,
}
impl Axis {
    /// 旧图被裁掉的尾部属于一个确定的区间。续截的新行越过该区间后仍须显示。
    fn segments(self, lo: i32, hi: i32) -> [(i32, i32, i32); 2] {
        let split = self.at - self.start;
        [(lo, hi.min(split), self.start), (lo.max(split), hi, self.start + self.gap)]
    }
    fn back(self, n: i32) -> i32 {
        n + self.start + if n + self.start >= self.at { self.gap } else { 0 }
    }
    fn forward(self, n: i32) -> i32 {
        (n - self.start - (n - self.at).clamp(0, self.gap)).max(0)
    }
}
impl Cut {
    pub fn new(mode: CutMode, r: Rect, original: Rect) -> Result<Self> {
        let bounds = r.intersect(original);
        ensure!(
            !bounds.empty()
                && match mode {
                    CutMode::Crop => bounds != original,
                    CutMode::Rows => bounds.h < original.h,
                    CutMode::Columns => bounds.w < original.w,
                },
            "请保留至少一行和一列图片内容。"
        );
        Ok(Self { mode, bounds, original })
    }
    fn axes(&self) -> (Axis, Axis) {
        let r = self.bounds;
        match self.mode {
            CutMode::Crop => (
                Axis { start: r.x, at: r.right(), gap: self.original.w - r.right() },
                Axis { start: r.y, at: r.bottom(), gap: self.original.h - r.bottom() },
            ),
            CutMode::Rows => (Axis::default(), Axis { start: 0, at: r.y, gap: r.h }),
            CutMode::Columns => (Axis { start: 0, at: r.x, gap: r.w }, Axis::default()),
        }
    }
    pub fn back(&self, p: Point) -> Point {
        let (x, y) = self.axes();
        Point::new(x.back(p.x), y.back(p.y))
    }
    pub fn forward(&self, r: Rect) -> Rect {
        let (x, y) = self.axes();
        Rect::edges(x.forward(r.x), y.forward(r.y), x.forward(r.right()), y.forward(r.bottom()))
    }
    pub(crate) fn unproject(&self, patches: &[Patch]) -> Vec<Patch> {
        let (x, y) = self.axes();
        let mut out = Vec::with_capacity(patches.len() + 1);
        for p in patches {
            for (l, r, dx) in x.segments(p.src.x, p.src.right()) {
                if l >= r {
                    continue;
                }
                for (t, b, dy) in y.segments(p.src.y, p.src.bottom()) {
                    if t >= b {
                        continue;
                    }
                    out.push(Patch {
                        src: Rect::edges(l + dx, t + dy, r + dx, b + dy),
                        delta: p.delta.shift(-dx, -dy),
                    });
                }
            }
        }
        out
    }
}
