use bitmap::{Point, Rect};
use windows_sys::Win32::Foundation::{POINT, RECT};
pub fn point(p: POINT) -> Point {
    Point::new(p.x, p.y)
}
pub fn native(p: Point) -> POINT {
    POINT { x: p.x, y: p.y }
}
pub fn rect(r: RECT) -> Rect {
    Rect::edges(r.left, r.top, r.right, r.bottom)
}
pub fn raw(r: Rect) -> RECT {
    RECT { left: r.x, top: r.y, right: r.right(), bottom: r.bottom() }
}
pub fn mouse(l: isize) -> Point {
    Point::new(l as i16 as i32, (l >> 16) as i16 as i32)
}
#[test]
fn negative() {
    assert_eq!(mouse(0xfffe_ffff), Point::new(-1, -2));
}
