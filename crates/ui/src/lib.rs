//! 窗口绘制和文档导出共享 Direct2D 原语。界面布局使用 96 DPI，图像编辑使用原图像素。
mod paint;
pub mod widgets;
pub mod window;
pub use paint::*;
pub use platform::{Pixels, Point, Rect};
pub const PAPER: u32 = 0xfcfbf9;
pub const INK: u32 = 0x1c1b1b;
pub const MUTED: u32 = 0x635f5d;
pub const DIVIDER: u32 = 0xdedad6;
pub const EDGE: u32 = 0xc1bab2;
pub const RED: u32 = 0xc73027;
pub const HOVER: u32 = 0xf4f1ed;
pub const DARK: u32 = 0x242323;
pub const BLUE: u32 = 0x168aff;
pub const BAR: u32 = 0x292b30;
pub const WHITE: u32 = 0xffffff;
pub const BLACK: u32 = 0;

/// 纹理是固定、不透明的 128 × 128 图块，整图导出和 Direct2D 共用同一份像素。
pub struct MosaicTile(Box<[u32]>);
impl MosaicTile {
    pub fn new(f: impl Fn(i32, i32) -> u32) -> Self {
        Self((0..128 * 128).map(|i| f(i % 128, i / 128) | 0xff000000).collect())
    }
}

#[derive(Clone, Copy)]
pub enum MosaicFill {
    Solid(u32),
    Pattern(&'static MosaicTile),
}
impl MosaicFill {
    pub fn color(self, x: i32, y: i32) -> u32 {
        match self {
            Self::Solid(rgb) => rgb | 0xff000000,
            Self::Pattern(tile) => tile.0[(y.rem_euclid(128) * 128 + x.rem_euclid(128)) as usize],
        }
    }
}

pub fn alpha(rgb: u32, opacity: u8) -> u32 {
    (rgb & 0xffffff) | ((opacity.max(1) as u32) << 24)
}
