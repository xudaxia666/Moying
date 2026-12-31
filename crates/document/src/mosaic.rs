//! 打码不保存被盖住的像素。提交时确定底色，裁剪、分块导出和撤销后重放同一组不透明色层。
use super::{Document, Mark, Op};
use platform::{Pixels, Point, Rect};
use settings::MosaicStyle;
use std::sync::OnceLock;
use ui::{Canvas, MosaicFill, MosaicTile};

const LIGHT: u32 = 0xffffff;
const DARK: u32 = 0x202123;

#[derive(Clone, Copy, Debug)]
pub struct MosaicPaint {
    pub style: MosaicStyle,
    background: u32,
}

impl Document {
    /// 只沿打码外接框的外侧取色，避开同批待盖的区域。按通道取中位数，减少邻近文字干扰。
    pub(super) fn mosaic_paint(&self, style: MosaicStyle, r: Rect, batch: &[Rect]) -> MosaicPaint {
        let size = self.size();
        let mut channels = [[0u8; 28]; 3];
        let mut n = 0;
        let mut sample = |mut p: Point| {
            if !size.contains(p) || batch.iter().any(|b| b.contains(p)) {
                return;
            }
            // 反推原图坐标时一并排除既有打码，不能将已遮盖的内容当作新笔迹的底色。
            for op in self.ops.iter().rev() {
                match op {
                    Op::Cut(cut) => p = cut.back(p),
                    Op::Draw(mark, offset) if mark.private() => {
                        let local = p.shift(-offset.x, -offset.y);
                        let covered = match mark.as_ref() {
                            Mark::Ink(s) => s.hit_mosaic(local, 1),
                            Mark::Mask(boxes) => boxes.iter().any(|b| b.rect.contains(local)),
                            Mark::Watermark(_) => false,
                        };
                        if covered {
                            return;
                        }
                    }
                    _ => {}
                }
            }
            let Some(piece) = self.page.pieces.iter().find(|piece| piece.bounds().contains(p)) else {
                return;
            };
            let c = piece.image.color(piece.src.x + p.x - piece.at.x, piece.src.y + p.y - piece.at.y);
            if c >> 24 == 255 {
                for (channel, v) in channels.iter_mut().zip(c.to_le_bytes()) {
                    channel[n] = v;
                }
                n += 1;
            }
        };
        for i in 0..7 {
            let x = r.x + (2 * i + 1) * r.w / 14;
            let y = r.y + (2 * i + 1) * r.h / 14;
            sample(Point::new(x, r.y - 2));
            sample(Point::new(x, r.bottom() + 1));
            sample(Point::new(r.x - 2, y));
            sample(Point::new(r.right() + 1, y));
        }
        if n == 0 {
            return MosaicPaint::sample(style, false);
        }
        let [b, g, r] = channels.map(|mut ch| {
            ch[..n].sort_unstable();
            ch[n / 2]
        });
        MosaicPaint { style, background: u32::from_le_bytes([b, g, r, 0]) }
    }
}

impl MosaicPaint {
    pub fn sample(style: MosaicStyle, dark: bool) -> Self {
        Self { style, background: if dark { DARK } else { LIGHT } }
    }

    fn dark(self) -> bool {
        let [b, g, r, _] = self.background.to_le_bytes().map(u32::from);
        299 * r + 587 * g + 114 * b < 128000
    }

    fn edge(self) -> i32 {
        match self.style {
            MosaicStyle::WarmQuiet => 4,
            MosaicStyle::Mist => 7,
            MosaicStyle::Ice => 0,
        }
    }

    fn layer(self, inset: i32) -> MosaicFill {
        use MosaicStyle::*;
        let dark = self.dark();
        let edge = self.edge();
        let strength = if inset >= edge {
            1.
        } else {
            let v = (inset as f32 + 0.5) / edge as f32;
            0.065 + 0.935 * v * v * (3. - 2. * v)
        };
        // 深浅背景分别使用样稿的色差。边缘靠近预设底色，覆盖范围和不透明度不变。
        if self.style == WarmQuiet {
            let delta = if dark { [6., 5., 3.] } else { [3., 4., 6.] };
            return MosaicFill::Solid(tint(self.background, delta, dark, strength));
        }
        // 纹理仅按样式、明暗和边缘层级缓存，与原图内容无关。
        static MIST: [[OnceLock<MosaicTile>; 8]; 2] = [const { [const { OnceLock::new() }; 8] }; 2];
        static ICE: [OnceLock<MosaicTile>; 2] = [const { OnceLock::new() }; 2];
        let slot =
            if self.style == Mist { &MIST[dark as usize][inset as usize] } else { &ICE[dark as usize] };
        MosaicFill::Pattern(
            slot.get_or_init(|| MosaicTile::new(|x, y| pattern(self.style, x, y, dark, strength))),
        )
    }

    pub fn swatch(self, c: &Canvas, r: Rect) {
        c.mosaic(r, &[], 0, self.layer(self.edge()))
    }

    fn layers(self, thickness: i32) -> impl Iterator<Item = (i32, MosaicFill)> {
        (0..=self.edge().min((thickness - 1) / 2)).map(move |i| (i, self.layer(i)))
    }

    pub(super) fn draw_box(self, c: &Canvas, rect: Rect) {
        for (i, fill) in self.layers(rect.w.min(rect.h)) {
            c.mosaic(rect.inflate(-i), &[], 0, fill);
        }
    }

    pub(super) fn draw_brush(self, c: &Canvas, points: &[Point], width: i32) {
        for (i, fill) in self.layers(width) {
            c.mosaic(Rect::default(), points, width - 2 * i, fill);
        }
    }

    pub(super) fn write_box(self, image: &mut Pixels, rect: Rect, origin: Point) {
        // 先收缩完整色层，再裁到输出分块，避免长图分段处多出一圈浅边。
        for (i, fill) in self.layers(rect.w.min(rect.h)) {
            let part = rect.inflate(-i).shift(-origin.x, -origin.y).intersect(image.size());
            if part.empty() {
                break;
            }
            if let MosaicFill::Solid(color) = fill {
                image.solid(part, color);
                continue;
            }
            for y in part.y..part.bottom() {
                let row = image.row_mut(y);
                for x in part.x..part.right() {
                    let at = x as usize * 4;
                    let color = fill.color(x + origin.x, y + origin.y);
                    row[at..at + 4].copy_from_slice(&color.to_le_bytes());
                }
            }
        }
    }
}

fn tint(background: u32, delta: [f32; 3], dark: bool, strength: f32) -> u32 {
    let rgb = background.to_be_bytes();
    let mut result = [255; 4];
    let k = if dark { strength } else { -strength };
    for i in 0..3 {
        result[i + 1] = (rgb[i + 1] as f32 + delta[i] * k).round() as u8;
    }
    u32::from_be_bytes(result)
}

fn grain(x: u32, y: u32) -> f32 {
    let mut a = x.wrapping_mul(1597334677) ^ y.wrapping_mul(3812015801);
    a = (a ^ (a >> 16)).wrapping_mul(2246822519);
    a = (a ^ (a >> 13)).wrapping_mul(3266489917);
    (a ^ (a >> 16)) as f32 / 4294967296.
}

fn noise(x: f32, y: f32) -> f32 {
    let (i, j) = (x as u32, y as u32);
    let smooth = |t: f32| t * t * (3. - 2. * t);
    let (u, v) = (smooth(x.fract()), smooth(y.fract()));
    let row = |j| (1. - u) * grain(i, j) + u * grain(i + 1, j);
    (1. - v) * row(j) + v * row(j + 1)
}

fn pattern(style: MosaicStyle, x: i32, y: i32, dark: bool, strength: f32) -> u32 {
    let (u, v) = (x as f32, y as f32);
    let delta = match style {
        MosaicStyle::Mist => {
            let t = 16. + 40. * noise(u / 9.8 + 6.2, v / 8. + 2.6) + 4. * (noise(u / 4.2, v / 5.) - 0.5);
            if dark {
                [t - 2., t, t + 3.]
            } else {
                [t - 6., t - 8., t - 11.]
            }
        }
        MosaicStyle::Ice => {
            let t = 22.
                + 13. * ((u + v) / 21.).sin()
                + 14. * (grain(x as _, y as _) - 0.5)
                + 9. * noise(u / 19., v / 15.);
            if dark {
                [t - 8., t + 7., t + 18.]
            } else {
                [t + 12., t, t - 11.]
            }
        }
        MosaicStyle::WarmQuiet => unreachable!(),
    };
    tint(if dark { DARK } else { LIGHT }, delta.map(|v| v.max(4.)), dark, strength)
}
