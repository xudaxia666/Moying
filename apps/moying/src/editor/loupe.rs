//! 放大镜随截图层整帧绘制。取色、准星和复制使用同一张冻结原图的同一个物理像素。
use super::*;

const ZOOM: i32 = 6;
const SURFACE: u32 = 0x1d1e21;
const SUBTLE: u32 = 0xc0c3c9;

pub(super) fn rgb(color: u32) -> String {
    format!("{}, {}, {}", color >> 16 & 255, color >> 8 & 255, color & 255)
}

fn place(p: Point, screen: Rect, size: Rect, gap: i32, u: &Controls, selection: Rect) -> Rect {
    let right = p.x + gap;
    let left = p.x - gap - size.w;
    let below = p.y + gap;
    let above = p.y - gap - size.h;
    // 反向拖框松手后仍要避开选区。深入选区取色时恢复通常的右下位置。
    let avoid = if selection.inflate(-gap).contains(p) { Rect::default() } else { selection };
    // 同等条件下固定在右下，靠边优先整体换侧，避免贴边滑动时盖住准星。
    [(right, below), (left, below), (right, above), (left, above)]
        .into_iter()
        .map(|(x, y)| size.at(x, y))
        .min_by_key(|candidate| {
            let r = candidate.fitted(screen);
            let overlap: i64 = u
                .hits
                .iter()
                .map(|hit| {
                    let part = r.intersect(hit.r);
                    i64::from(part.w) * i64::from(part.h)
                })
                .sum();
            let covered = r.intersect(avoid);
            (r.inflate(gap - 1).contains(p), overlap, covered.w * covered.h, r != *candidate)
        })
        .unwrap()
        .fitted(screen)
}

fn magnify(c: &Canvas, shot: &Pixels, p: Point, view: Rect, scale: f32) {
    // 界面随 DPI 缩放，原图每个像素始终放大 6 倍。奇数行列让中心恰好落在一个完整像素上。
    let cells = ((view.w + ZOOM - 1) / ZOOM) | 1;
    let src = Rect::size(cells, cells).at(p.x - cells / 2, p.y - cells / 2);
    let side = cells * ZOOM;
    let m = view.center();
    let dest = Rect::new(m.x - side / 2, m.y - side / 2, side, side);
    let center = Rect::new(m.x - ZOOM / 2, m.y - ZOOM / 2, ZOOM, ZOOM);
    // 放大的单格是偶数像素，线宽也取偶数，横竖两条线才能严格对称。
    let line = 2 * (scale.round() as i32).clamp(1, 2);
    c.clip(view, || {
        // 超出原图的格子保留底色，不把边缘像素拉伸到中心。
        c.image_rect(shot, src, dest, true, 1.);
        let x = m.x - line / 2;
        let y = m.y - line / 2;
        for arm in [
            Rect::edges(view.x, y, center.x, y + line),
            Rect::edges(center.right(), y, view.right(), y + line),
            Rect::edges(x, view.y, x + line, center.y),
            Rect::edges(x, center.bottom(), x + line, view.bottom()),
        ] {
            c.fill(arm, BLUE)
        }
        c.border(center.inflate(1), BLUE, 1.);
    });
}

impl Editor {
    pub(super) fn draw_loupe(&self, c: &Canvas, u: &Controls, selection: Rect) {
        let Some(bg) = &self.frozen else { return };
        let p = self.pointer;
        if !self.prefs.loupe
            || !bg.shot.size().contains(p)
            || self.gesture.is_some()
            || self.bar_drag.is_some()
        {
            return;
        }
        if self.doc.is_some() && self.adjust.is_none() && self.range.contains(p) && self.tool != Tool::Select
        {
            return;
        }

        let point = bg.global(p);
        let screen = bg.local(bg.windows.displays.at(point));
        let d = if bg.lease.is_some() && screen != self.screen { win::dpi_at(point) } else { self.dpi };
        let unit = |n: i32| (n as f32 * d).round() as i32;
        let px = unit(self.prefs.font - 2);
        let pad = unit(9);
        let row = px + unit(8);
        let hint =
            (!self.prefs.color_key.is_empty()).then(|| format!("按 {} 复制色值", self.prefs.color_key));
        let hint_px = (px - unit(1)).max(unit(11));
        let mut width = unit(130).max(px * 10 + unit(10));
        if let Some(text) = hint.as_ref().filter(|_| self.prefs.color_key.len() > 4) {
            width = width.max(c.measure(text, Font::body(hint_px), 2048).0 + 2 * pad);
        }
        let footer = row * if hint.is_some() { 4 } else { 3 } + unit(14);
        let size = Rect::size(width, width + footer);
        let area = place(p, screen, size, unit(17), u, selection);
        let view = Rect::new(area.x, area.y, area.w, (area.h - footer).max(0));
        let color = bg.shot.color(p.x, p.y);
        let radius = unit(8);
        c.round(area.shift(0, unit(1)).inflate(1), (radius + 1) as f32, 0x28000000);
        c.rounded_clip(area, radius, || {
            c.fill(area, SURFACE);
            if !view.empty() {
                magnify(c, &bg.shot, p, view, d);
            }
            let top = view.bottom() + unit(7);
            let line = |i| Rect::new(area.x + pad, top + i * row, area.w - 2 * pad, row);
            let coord = line(0);
            let value = line(1);
            c.label("坐标", coord, px, SUBTLE);
            let numbers = Rect::edges(coord.x + 2 * px + unit(4), coord.y, coord.right(), coord.bottom());
            let xy = format!("{}, {}", point.x, point.y);
            let mut font = Font::body(px).right();
            if xy.len() > 11 {
                let measured = c.measure(&xy, font, 2048).0;
                if measured > numbers.w && measured > 0 {
                    font.size = (px * numbers.w / measured).max(1);
                }
            }
            c.text(&xy, numbers, font, WHITE);
            c.label("色值", value, px, SUBTLE);
            let swatch = Rect::new(value.x + 2 * px + unit(6), value.center().y - px / 2, px, px);
            c.round(swatch, unit(3) as f32, color);
            c.round_border(swatch, unit(3) as f32, 0x60ffffff, 1.);
            c.text(&format!("#{:06X}", color & 0xffffff), value, Font::body(px).right(), WHITE);
            c.label("RGB", line(2), px, SUBTLE);
            c.text(&rgb(color), line(2), Font::body(px).right(), WHITE);
            if let Some(text) = &hint {
                c.label(text, line(3), hint_px, 0xb2b5bc)
            }
        });
        c.round_border(area, radius as f32, 0x35000000, d);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rgb_uses_the_same_channel_order_as_hex() {
        assert_eq!(rgb(0xffcddfe3), "205, 223, 227");
        assert_eq!(rgb(0xff0000ff), "0, 0, 255");
    }

    #[test]
    fn stays_on_the_pointed_display_and_avoids_tools() {
        let screen = Rect::new(1366, 200, 1920, 1080);
        let size = Rect::size(260, 448);
        let mut controls = Controls::new(null_mut());
        let p = screen.center();
        let first = place(p, screen, size, 34, &controls, Rect::default());
        assert_eq!(first.top_left(), p.shift(34, 34));
        let reverse = Rect::new(p.x, p.y, 550, 320);
        assert!(place(p, screen, size, 34, &controls, reverse).intersect(reverse).empty());
        controls.hit(BLOCK, first);
        assert!(place(p, screen, size, 34, &controls, Rect::default()).intersect(first).empty());
        for x in [screen.x, p.x, screen.right() - 1] {
            for y in [screen.y, p.y, screen.bottom() - 1] {
                let point = Point::new(x, y);
                let rect = place(point, screen, size, 34, &controls, Rect::default());
                assert!(screen.encloses(rect));
                assert!(!rect.inflate(33).contains(point));
            }
        }
    }
}
