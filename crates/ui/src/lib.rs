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
pub fn mosaic_color(x: i32, y: i32) -> u32 {
    let block = (x.rem_euclid(128) / 8 + 16 * (y.rem_euclid(128) / 8)) as u32;
    let seed = block.wrapping_add(412).wrapping_mul(2654435761);
    let gray = 64 + ((seed >> 13) % 7) * 14;
    0xff000000 | (gray << 16) | ((gray + 4) << 8) | (gray + 8)
}
pub fn alpha(rgb: u32, opacity: u8) -> u32 {
    (rgb & 0xffffff) | ((opacity.max(1) as u32) << 24)
}
