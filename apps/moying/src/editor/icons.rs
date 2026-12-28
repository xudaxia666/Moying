//! 在 24 × 24 的逻辑方格内绘制工具图标，窗口缩放和工具条缩放共用同一套路径。
use super::id::*;
use platform::{Point, Rect};
use ui::{Canvas, Font};
pub fn icon(c: &Canvas, area: Rect, which: u32, color: u32) {
    let s = area.w.min(area.h) as f32 / 32.;
    c.transform(s, area.center().x as f32 - 12. * s, area.center().y as f32 - 12. * s, || {
        let line = |pts: &[(i32, i32)]| {
            c.polyline(&pts.iter().map(|&(x, y)| Point::new(x, y)).collect::<Vec<_>>(), color, 1.5)
        };
        let r = Rect::new;
        match which {
            OPTIONS | MOVE_BAR => {
                for x in [9, 14] {
                    for y in [7, 12, 17] {
                        c.dot(x as _, y as _, 0.95, color)
                    }
                }
            }
            SHAPE => {
                c.round_border(r(4, 4, 13, 12), 3., color, 1.5);
                c.oval(r(10, 10, 11, 10), ui::BAR, 0.);
                c.oval(r(10, 10, 11, 10), color, 1.5)
            }
            RECT => c.border(r(4, 5, 16, 14), color, 1.5),
            ELLIPSE => c.oval(r(4, 5, 16, 14), color, 1.5),
            FILL => c.round(r(5, 5, 14, 14), 2., color),
            ARROW => {
                line(&[(5, 19), (19, 5)]);
                line(&[(10, 5), (19, 5), (19, 14)])
            }
            PEN => {
                line(&[(4, 19), (6, 13), (16, 3), (20, 7), (10, 17), (4, 19)]);
                line(&[(8, 21), (21, 21)])
            }
            NUMBER => {
                c.oval(r(4, 4, 16, 16), color, 1.5);
                line(&[(10, 10), (12, 8), (12, 15)])
            }
            TEXT => {
                line(&[(4, 8), (4, 5), (20, 5), (20, 8)]);
                line(&[(12, 5), (12, 19)]);
                line(&[(8, 19), (16, 19)])
            }
            MARK_DOWN | EFFECT_DOWN => line(&[(7, 10), (12, 15), (17, 10)]),
            MOSAIC => {
                c.round_border(r(4, 4, 16, 16), 3., color, 1.5);
                c.fill(r(5, 5, 7, 7), color);
                c.fill(r(12, 12, 7, 7), color)
            }
            HIGHLIGHT => {
                line(&[(5, 15), (15, 4), (20, 9), (10, 19), (5, 15)]);
                line(&[(4, 20), (18, 20)])
            }
            WATERMARK => {
                line(&[(5, 11), (11, 5)]);
                line(&[(5, 18), (18, 5)]);
                line(&[(12, 19), (19, 12)])
            }
            ERASER => {
                line(&[(4, 14), (14, 4), (20, 10), (10, 20), (4, 14)]);
                line(&[(10, 20), (20, 20)]);
                line(&[(8, 10), (14, 16)])
            }
            AUTO_MASK | EXTRACT => {
                for (x, y, dx, dy) in [(4, 4, 1, 1), (20, 4, -1, 1), (4, 20, 1, -1), (20, 20, -1, -1)] {
                    line(&[(x + 4 * dx, y), (x, y), (x, y + 4 * dy)])
                }
                if which == EXTRACT {
                    c.text("A", r(5, 3, 14, 18), Font::body(12).bold().center(), color)
                } else {
                    c.fill(r(7, 7, 6, 6), color);
                    c.fill(r(13, 13, 4, 4), color)
                }
            }
            RULES => {
                for (y, x) in [(6, 15), (12, 8), (18, 14)] {
                    line(&[(4, y), (20, y)]);
                    c.dot(x as _, y as _, 2.8, color);
                    c.dot(x as _, y as _, 1.2, ui::BAR)
                }
            }
            PIN => {
                line(&[(7, 4), (17, 4), (15, 8), (19, 14), (5, 14), (9, 8), (7, 4)]);
                line(&[(12, 14), (12, 21)])
            }
            LONG => {
                c.oval(r(4, 16, 4, 4), color, 1.4);
                c.oval(r(16, 16, 4, 4), color, 1.4);
                line(&[(7, 17), (16, 9)]);
                line(&[(17, 17), (8, 9)]);
                line(&[(4, 13), (4, 9), (6, 6), (10, 4), (14, 4), (18, 6), (20, 9), (20, 13)])
            }
            TRANSLATE => {
                c.text("中", r(2, 1, 15, 17), Font::body(13).center(), color);
                c.text("A", r(12, 8, 11, 14), Font::body(12).center(), color)
            }
            UNDO | REDO => {
                let flip = |v| if which == UNDO { v } else { 24 - v };
                line(&[(flip(8), 5), (flip(4), 9), (flip(8), 13)]);
                line(&[
                    (flip(4), 9),
                    (flip(15), 9),
                    (flip(18), 10),
                    (flip(20), 13),
                    (flip(20), 15),
                    (flip(18), 18),
                    (flip(15), 19),
                    (flip(8), 19),
                ])
            }
            SHARE => line(&[
                (3, 19),
                (5, 13),
                (8, 10),
                (13, 9),
                (13, 4),
                (21, 12),
                (13, 19),
                (13, 14),
                (9, 14),
                (5, 17),
                (3, 19),
            ]),
            SAVE => {
                line(&[(12, 4), (12, 16)]);
                line(&[(6, 11), (12, 17), (18, 11)]);
                line(&[(4, 17), (4, 20), (20, 20), (20, 17)])
            }
            CANCEL => {
                line(&[(6, 6), (18, 18)]);
                line(&[(18, 6), (6, 18)])
            }
            DONE => line(&[(4, 13), (10, 18), (20, 6)]),
            _ => {}
        }
    })
}
