#[derive(serde::Serialize, serde::Deserialize, Debug, Default, Copy, Clone, PartialEq, Eq, Hash)]
pub struct Point {
    pub x: i32,
    pub y: i32,
}
impl Point {
    pub const fn new(x: i32, y: i32) -> Self {
        Self { x, y }
    }
    pub fn shift(self, x: i32, y: i32) -> Self {
        Self::new(self.x + x, self.y + y)
    }
    pub fn distance(self, other: Self) -> f32 {
        ((self.x - other.x) as f32).hypot((self.y - other.y) as f32)
    }
    pub fn limit(self, r: Rect) -> Point {
        Self::new(self.x.clamp(r.x, r.right().max(r.x)), self.y.clamp(r.y, r.bottom().max(r.y)))
    }
}

/// 右边、下边为开区间。选区碰到相邻屏幕边缘不会多取一行或一列。
#[derive(serde::Serialize, serde::Deserialize, Debug, Default, Copy, Clone, PartialEq, Eq, Hash)]
pub struct Rect {
    pub x: i32,
    pub y: i32,
    pub w: i32,
    pub h: i32,
}
impl Rect {
    pub const fn new(x: i32, y: i32, w: i32, h: i32) -> Self {
        Self { x, y, w, h }
    }
    pub const fn size(w: i32, h: i32) -> Self {
        Self::new(0, 0, w, h)
    }
    pub fn edges(l: i32, t: i32, r: i32, b: i32) -> Self {
        Self::new(l, t, (r - l).max(0), (b - t).max(0))
    }
    pub fn between(a: Point, b: Point) -> Self {
        Self::edges(a.x.min(b.x), a.y.min(b.y), a.x.max(b.x), a.y.max(b.y))
    }
    pub fn top_left(self) -> Point {
        Point::new(self.x, self.y)
    }
    pub fn center(self) -> Point {
        Point::new(self.x + self.w / 2, self.y + self.h / 2)
    }
    pub fn right(self) -> i32 {
        self.x + self.w
    }
    pub fn bottom(self) -> i32 {
        self.y + self.h
    }
    pub fn empty(self) -> bool {
        self.w <= 0 || self.h <= 0
    }
    pub fn contains(self, p: Point) -> bool {
        p.x >= self.x && p.y >= self.y && p.x < self.right() && p.y < self.bottom()
    }
    pub fn encloses(self, r: Self) -> bool {
        r.x >= self.x && r.y >= self.y && r.right() <= self.right() && r.bottom() <= self.bottom()
    }
    pub fn intersect(self, b: Self) -> Self {
        Self::edges(
            self.x.max(b.x),
            self.y.max(b.y),
            self.right().min(b.right()),
            self.bottom().min(b.bottom()),
        )
    }
    pub fn union(self, b: Self) -> Self {
        if self.empty() {
            return b;
        }
        if b.empty() {
            return self;
        }
        Self::edges(
            self.x.min(b.x),
            self.y.min(b.y),
            self.right().max(b.right()),
            self.bottom().max(b.bottom()),
        )
    }
    pub fn inflate(self, d: i32) -> Self {
        Self::new(self.x - d, self.y - d, self.w + d * 2, self.h + d * 2)
    }
    pub fn shift(self, x: i32, y: i32) -> Self {
        Self::new(self.x + x, self.y + y, self.w, self.h)
    }
    pub fn at(self, x: i32, y: i32) -> Self {
        Self::new(x, y, self.w, self.h)
    }
    pub fn scaled(self, s: f32) -> Self {
        let p = |v: i32| (v as f32 * s).round() as i32;
        Self::edges(p(self.x), p(self.y), p(self.right()), p(self.bottom()))
    }
    pub fn fitted(self, bounds: Self) -> Self {
        let w = self.w.min(bounds.w);
        let h = self.h.min(bounds.h);
        Self::new(
            self.x.clamp(bounds.x, bounds.right() - w),
            self.y.clamp(bounds.y, bounds.bottom() - h),
            w,
            h,
        )
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn signed_desktop() {
        assert!(!Rect::new(-1920, 0, 1920, 1200).contains(Point::new(0, 300)));
    }
    #[test]
    fn scale_edges() {
        for n in 1..99 {
            assert_eq!(Rect::size(n, 10).scaled(1.25).right(), Rect::new(n, 0, 70, 10).scaled(1.25).x);
        }
    }
}
