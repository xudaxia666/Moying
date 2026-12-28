//! 与窗口、显卡、操作系统无关的原始图像与像素坐标。
mod geometry;
use anyhow::{ensure, Context, Result};
pub use geometry::{Point, Rect};
use std::sync::Arc;
/// 以 BGRA 预乘像素在采集、编辑、D2D 和缩略图之间共享。跨线程只传像素，不传 COM 句柄。
#[derive(Clone)]
pub struct Pixels {
    w: i32,
    h: i32,
    bytes: Arc<Vec<u8>>,
}
impl std::fmt::Debug for Pixels {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "Pixels({}×{})", self.w, self.h)
    }
}
pub fn checked_len(w: i32, h: i32) -> Result<usize> {
    ensure!(
        w > 0 && h > 0 && w <= 131072 && h <= 131072 && w as i64 * h as i64 <= 128_000_000,
        "图像尺寸超出可处理范围（{w} × {h}）"
    );
    Ok(w as usize * h as usize * 4)
}
impl Pixels {
    pub fn new(w: i32, h: i32) -> Result<Self> {
        let n = checked_len(w, h)?;
        let mut data = Vec::new();
        data.try_reserve_exact(n).context("图像内存不足")?;
        data.resize(n, 0);
        Ok(Self { w, h, bytes: Arc::new(data) })
    }
    pub fn from_bgra(w: i32, h: i32, data: Vec<u8>) -> Result<Self> {
        ensure!(data.len() == checked_len(w, h)?, "图像数据长度不符");
        Ok(Self { w, h, bytes: Arc::new(data) })
    }
    pub fn width(&self) -> i32 {
        self.w
    }
    pub fn height(&self) -> i32 {
        self.h
    }
    pub fn size(&self) -> Rect {
        Rect::size(self.w, self.h)
    }
    pub fn stride(&self) -> u32 {
        self.w as u32 * 4
    }
    pub fn bytes(&self) -> &[u8] {
        &self.bytes
    }
    pub fn identity(&self) -> std::sync::Weak<Vec<u8>> {
        Arc::downgrade(&self.bytes)
    }
    pub fn bytes_mut(&mut self) -> &mut [u8] {
        Arc::make_mut(&mut self.bytes).as_mut_slice()
    }
    pub fn row(&self, y: i32) -> &[u8] {
        let w = self.w as usize * 4;
        &self.bytes[y as usize * w..(y as usize + 1) * w]
    }
    pub fn row_mut(&mut self, y: i32) -> &mut [u8] {
        let w = self.w as usize * 4;
        &mut self.bytes_mut()[y as usize * w..(y as usize + 1) * w]
    }
    pub fn color(&self, x: i32, y: i32) -> u32 {
        if !self.size().contains(Point::new(x, y)) {
            return 0;
        }
        let i = (y * self.w + x) as usize * 4;
        u32::from_le_bytes(self.bytes[i..i + 4].try_into().unwrap())
    }
    pub fn solid(&mut self, r: Rect, argb: u32) {
        let cut = r.intersect(self.size());
        if cut.empty() {
            return;
        }
        let px = argb.to_le_bytes();
        for y in cut.y..cut.bottom() {
            for pixel in self.row_mut(y)[cut.x as usize * 4..cut.right() as usize * 4].as_chunks_mut::<4>().0
            {
                pixel.copy_from_slice(&px);
            }
        }
    }
    pub fn crop(&self, r: Rect) -> Result<Self> {
        ensure!(self.size().encloses(r) && !r.empty(), "裁剪区域无效");
        if r == self.size() {
            return Ok(self.clone());
        }
        let mut dst = Self::new(r.w, r.h)?;
        dst.blit(self, r, Point::default());
        Ok(dst)
    }
    pub fn blit(&mut self, src: &Self, rect: Rect, to: Point) {
        let dx = to.x - rect.x;
        let dy = to.y - rect.y;
        let r = src.size().intersect(rect).intersect(self.size().shift(-dx, -dy));
        if r.empty() {
            return;
        }
        let range = |x: i32| (x * 4) as usize..((x + r.w) * 4) as usize;
        for y in r.y..r.bottom() {
            self.row_mut(y + dy)[range(r.x + dx)].copy_from_slice(&src.row(y)[range(r.x)]);
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn offscreen_clip_and_clone() {
        let mut src = Pixels::new(60, 40).unwrap();
        src.solid(Rect::new(-1, -1, 30, 30), 0xff030201);
        let mut dst = src.clone();
        dst.blit(&src, Rect::size(55, 40), Point::new(40, 15));
        assert_eq!(dst.color(59, 37), 0xff030201);
        assert_eq!(src.color(59, 37), 0);
        assert_eq!(dst.crop(Rect::new(20, 20, 40, 20)).unwrap().color(39, 17), 0xff030201);
        assert!(src.crop(Rect::new(-1, -1, 2, 2)).is_err());
    }
}
