use super::*;
use icons::icon;
pub(super) const COLORS: [u32; 8] =
    [0xf93b3a, 0xffa600, 0xffd500, 0x33c735, 0x228ffe, 0xb755ce, 0xffffff, 0x000000];
const ACTIVE: u32 = 0x2c4c69;
const LIT: u32 = 0x9ed5ff;
const HUD: u32 = 0x161719;
const FG: u32 = 0xe1e2e4;

fn mosaic_label(style: MosaicStyle) -> &'static str {
    match style {
        MosaicStyle::WarmQuiet => "暖灰",
        MosaicStyle::Mist => "柔雾",
        MosaicStyle::Ice => "冰蓝",
    }
}
pub(super) fn mosaic_choice(id: u32) -> Option<MosaicStyle> {
    MosaicStyle::ALL.iter().copied().find(|s| MOSAIC_CHOICE + s.code() as u32 == id)
}
fn mosaic_swatch(c: &Canvas, rect: Rect, style: MosaicStyle) {
    let mid = rect.center().y;
    for (dark, top, bottom) in [(true, rect.y, mid), (false, mid, rect.bottom())] {
        document::MosaicPaint::sample(style, dark).swatch(c, Rect::edges(rect.x, top, rect.right(), bottom))
    }
    c.round_border(rect, 2., 0x6475828c, 1.);
}

#[derive(Clone, Copy)]
struct Bar {
    r: Rect,
    s: f32,
    px: i32,
}
impl Bar {
    fn px(self, v: i32) -> i32 {
        (self.s * v as f32).round() as _
    }
    fn at(self, x: i32, y: i32, w: i32, h: i32) -> Rect {
        Rect::new(x, y, w, h).scaled(self.s).shift(self.r.x, self.r.y)
    }
    fn bg(self, c: &Canvas, u: &mut Controls) {
        c.round(self.r, 8. * self.s, BAR);
        u.hit(BLOCK, self.r);
    }
    fn btn(self, c: &Canvas, u: &mut Controls, id: u32, (x, w): (i32, i32), label: &str, on: bool) {
        let r = self.at(x, 6, w, 28);
        if on || u.hot(r) {
            c.round(r, 5. * self.s, if on { ACTIVE } else { 0x44464a })
        }
        c.center(label, r, self.px(self.px), if on { LIT } else { FG });
        u.hit(id, r)
    }
    fn text(self, c: &Canvas, x: i32, w: i32, label: &str, color: u32) {
        c.center(label, self.at(x, 4, w, 32), self.px(self.px), color)
    }
    fn btn_icon(self, c: &Canvas, u: &mut Controls, id: u32, (x, w): (i32, i32), label: &str, on: bool) {
        let r = self.at(x, 5, w, 30);
        if on || u.hot(r) {
            c.round(r, self.s * 5., if on { ACTIVE } else { 0x44464a })
        }
        let tone = if on { LIT } else { FG };
        icon(c, self.at(x + 2, 6, 27, 28), id, tone);
        c.center(label, self.at(x + 28, 5, w - 30, 30), self.px(self.px), tone);
        u.tip(id, r, label)
    }
    fn slider(self, c: &Canvas, u: &mut Controls, id: u32, r: Rect, value: i32, (min, max): (i32, i32)) {
        let x = r.x + 7 + ((r.w - 14) as f32 * (value - min) as f32 / (max - min) as f32).round() as i32;
        let y = r.center().y;
        c.round(Rect::new(r.x + 7, y - self.px(1), r.w - 14, self.px(2)), self.s, 0x818181);
        c.dot(x as _, y as _, 6.5 * self.s, BLUE);
        c.dot(x as _, y as _, 5.7 * self.s, WHITE);
        if id != 0 {
            u.hit(id, r)
        }
    }
    fn color(self, c: &Canvas, u: &mut Controls, x: i32, ink: u32) {
        for (i, color) in COLORS.into_iter().enumerate() {
            let p = x + i as i32 * 26;
            let r = self.at(p, 8, 24, 24);
            if color == ink || u.hot(r) {
                c.round_border(r, self.s * 6., if color == ink { LIT } else { 0xaaaaaa }, 1.3 * self.s)
            }
            let block = self.at(p + 3, 11, 18, 18);
            c.round(block, self.s * 4., color);
            if color == ink {
                icon(c, r, DONE, if color == WHITE || color == 0xffd500 { BLACK } else { WHITE });
            }
            u.tip(COLOR + i as u32, r, &format!("#{color:06X}"))
        }
        let r = self.at(x + 209, 8, 24, 24);
        let center = r.center();
        for i in 0..60 {
            let f = i as f32 / 60.;
            let v = f * std::f32::consts::TAU;
            let component = |k: f32| ((1.5 - ((f * 6. + k) % 6. - 3.).abs()).clamp(0., 1.) * 255.) as u32;
            let color = component(3.) << 16 | component(1.) << 8 | component(5.);
            c.dot(
                center.x as f32 + v.cos() * 8. * self.s,
                center.y as f32 + v.sin() * 8. * self.s,
                3. * self.s,
                color,
            )
        }
        c.oval(r, WHITE, 1.2 * self.s);
        c.dot(center.x as _, center.y as _, 5. * self.s, if COLORS.contains(&ink) { WHITE } else { ink });
        u.tip(CUSTOM, r, "自定义颜色")
    }
}
pub(super) fn size_id(id: u32) -> bool {
    matches!(id, RADIUS | SIZE | WIDTH | DIAMETER | WM_SIZE_SLIDE | DENSITY | ANGLE | TRANSPARENCY)
}

/// 优先保留原位。贴边选区可借用另一侧的空白；整屏没有空白时仍须让各条上的按钮可用。
fn outside_selection(r: Rect, alternate_y: i32, area: Rect, selection: Rect, gap: i32, u: &Controls) -> Rect {
    let left = area.x + gap;
    let right = area.right() - gap - r.w;
    let top = area.y + gap;
    let bottom = area.bottom() - gap - r.h;
    let bars = u.hits.iter().filter(|hit| hit.id == BLOCK);
    let below = bars.clone().map(|hit| hit.r.bottom()).max().unwrap_or(selection.bottom());
    [
        r,
        r.at(r.x, alternate_y),
        r.at(r.x, below + gap),
        r.at(area.center().x - r.w / 2, bottom),
        r.at(left, top),
        r.at(right, top),
        r.at(left, bottom),
        r.at(right, bottom),
    ]
    .into_iter()
    .map(|candidate| candidate.fitted(area))
    .min_by_key(|candidate| {
        let padded = candidate.inflate(gap);
        let blocked = bars.clone().any(|hit| !hit.r.intersect(padded).empty());
        (blocked, !selection.intersect(padded).empty())
    })
    .unwrap()
}

impl Editor {
    fn top_bar(&self, c: &Canvas, u: &mut Controls) {
        let width = 336;
        let s = self.dpi.min((self.screen.w - 12) as f32 / width as f32).max(0.5);
        let sz = Rect::size(width, 40).scaled(s);
        let r = if let Some(p) = self.mode_at {
            sz.at(p.x, p.y).fitted(u.area)
        } else {
            let inset = (12. * s) as i32;
            let top = sz.at(self.screen.center().x - sz.w / 2, self.screen.y + inset);
            if self.doc.is_some() {
                let bottom = self.screen.bottom() - inset - sz.h;
                outside_selection(top, bottom, self.screen, self.range, (8. * s) as i32, u)
            } else {
                top.fitted(self.screen)
            }
        };
        let b = Bar { r, s, px: (self.prefs.font - 1).clamp(12, 15) };
        b.bg(c, u);
        let grip = b.at(3, 3, 26, 34);
        icon(c, grip, MOVE_BAR, 0xbebebe);
        u.tip(MOVE_BAR, grip, "拖动模式条");
        let mut x = 30;
        for (mode, id, txt, width) in [
            (Mode::Screenshot, SHOT, "截图", 53),
            (Mode::Recording, RECORD, "录屏", 53),
            (Mode::Long, LONG, "长截图", 66),
        ] {
            if self.prefs.screenshot || mode == Mode::Recording {
                b.btn(c, u, id, (x, width), txt, self.mode == mode)
            } else {
                b.text(c, x, width, txt, 0x858688)
            }
            x += width + 2;
        }
        let lease = self.frozen.as_ref().and_then(|v| v.lease.as_ref());
        let available = lease.is_some_and(WindowLease::available);
        let hidden = lease.is_some_and(|v| v.hidden);
        let hit = b.at(x, 4, 120, 32);
        if available {
            if u.hot(hit) {
                c.round(hit, 5. * s, 0x44464a);
            }
            u.hit(HIDE, hit);
        }
        let color = if available { FG } else { 0x8c8d91 };
        let toggle = b.at(x + 3, 13, 14, 14);
        c.round_border(toggle, 4. * s, color, s);
        if hidden {
            icon(c, toggle.inflate(b.px(4)), DONE, LIT)
        }
        b.text(c, x + 19, 101, "隐藏当前窗口", color);
    }
    fn hint(&self, c: &Canvas, r: Rect, s: &str, px: i32) {
        let bounds = r.fitted(self.screen);
        c.round(bounds, 5. * self.dpi, HUD);
        c.center(s, bounds, px, WHITE)
    }
    pub(super) fn draw_editor(&mut self, c: &Canvas, u: &mut Controls) {
        c.clear(0x282c34);
        let a = u.area;
        let mut drag = None;
        if let Some(bg) = &self.frozen {
            let shot = &bg.shot;
            c.image_rect(shot, shot.size(), shot.size(), true, 1.);
            drag = bg.drag_area(self.pointer, self.mode).map(|r| bg.local(r));
            let r = if self.doc.is_some() {
                self.range
            } else {
                drag.unwrap_or_else(|| bg.local(bg.hover.bounds))
            };
            let shade = alpha(BLACK, 110);
            for part in [
                Rect::new(0, 0, a.w, r.y),
                Rect::new(0, r.bottom(), a.w, a.h - r.bottom()),
                Rect::new(0, r.y, r.x, r.h),
                Rect::new(r.right(), r.y, a.w - r.right(), r.h),
            ] {
                c.fill(part, shade)
            }
            if self.doc.is_some() {
                self.projection =
                    Projection { origin: self.range.top_left(), zoom: 1., viewport: self.range };
            } else {
                c.border(r, 0x33a8ff, 2. * self.dpi);
                let dragging = bg.drag.is_some();
                let size = if dragging {
                    drag.map(|a| format!("{} × {} px", a.w, a.h)).unwrap_or_default()
                } else {
                    let layers = if let Some((i, n)) = bg.snap.level() {
                        format!("   ·   滚轮选层 {i}/{n}")
                    } else {
                        String::new()
                    };
                    let action = if self.mode == Mode::Screenshot && self.prefs.double_click {
                        "   ·   双击完成"
                    } else {
                        ""
                    };
                    let fine = if self.mode == Mode::Screenshot && !bg.held && layers.is_empty() {
                        "   ·   Shift 细选"
                    } else {
                        ""
                    };
                    let dimensions = if self.prefs.loupe {
                        format!("{} × {} px   ·   ", r.w, r.h)
                    } else {
                        String::new()
                    };
                    format!(
                        "{dimensions}拖动选区   ·   单击{}{}{}{}   ·   Enter 整屏   ·   Esc 取消",
                        bg.hover.caption(),
                        action,
                        layers,
                        fine
                    )
                };
                if !size.is_empty() {
                    let font = ((self.prefs.font - 2) as f32 * self.dpi) as i32;
                    let w = c.measure(&size, Font::body(font), 5000).0 + 2 * font;
                    let mut hint = Rect::new(
                        self.screen.center().x - w / 2,
                        self.screen.y + (60. * self.dpi) as i32,
                        w,
                        (30. * self.dpi) as i32,
                    );
                    if dragging {
                        let gap = (8. * self.dpi) as i32;
                        hint = outside_selection(hint, r.bottom() + gap, self.screen, r, gap, u);
                    }
                    self.hint(c, hint, &size, font);
                }
            }
        }
        if let Some(v) = &mut self.long {
            self.screen = a;
            v.layout(a, self.doc.as_ref().unwrap().size(), self.dpi, self.tool);
            self.projection = v.projection();
            self.range = self.projection.to_view(self.doc.as_ref().unwrap().size());
        }
        if let Some(doc) = &self.doc {
            let projection = self.projection;
            let moving = self.long.as_ref().and_then(|v| v.moving());
            let preview = Preview {
                gesture: self.gesture.as_ref(),
                stamp: self.stamp.as_ref(),
                erase: self.erase,
                moving,
            };
            if self.adjust.is_none() {
                c.clip(projection.viewport, || {
                    c.transform(projection.zoom, projection.origin.x as _, projection.origin.y as _, || {
                        doc.draw_frame(c, projection.visible(), self.frame, preview);
                    })
                });
            }
            if let Some(v) = &self.long {
                v.draw(c, u, doc, self.dpi, self.prefs.font)
            } else {
                c.border(self.range.inflate(1), 0x1e90ff, self.dpi);
                for (_, _, p) in handles(self.range) {
                    c.dot(p.x as _, p.y as _, 4.1 * self.dpi, 0x1e90ff);
                    c.dot(p.x as _, p.y as _, 3.1 * self.dpi, WHITE)
                }
            }
            if self.tool == Tool::Mosaic
                && self.style.mosaic == Mosaic::Brush
                && self.range.contains(self.pointer)
                && self.projection.viewport.contains(self.pointer)
            {
                let d = (self.style.brush as f32 * projection.zoom).round() as i32;
                let r = Rect::new(self.pointer.x - d / 2, self.pointer.y - d / 2, d.max(2), d.max(2));
                c.oval(r.inflate(1), 0x99000000, 1.);
                c.oval(r, WHITE, 1.)
            }
            if let Some((p, text)) = &self.inline {
                let q = self.projection.to_view(Rect::new(p.x, p.y, 0, 0)).top_left();
                let px = ((self.style.text_size as f32 * projection.zoom).round() as i32).clamp(1, 1536);
                let avail = projection.viewport.intersect(projection.to_view(doc.size())).intersect(a);
                let font = Font::body(self.style.text_size).wrap();
                let (width, height) = c.measure(&format!("{text} "), font, 65535);
                let width = ((width as f32 * projection.zoom).ceil() as i32 + px + 6).clamp(70, 4096);
                let height = ((height as f32 * projection.zoom).ceil() as i32 + 6).clamp(18, 2048);
                let r = Rect::new(q.x, q.y, width, height).intersect(avail);
                let key = (
                    doc.revision,
                    projection.origin,
                    projection.zoom.to_bits(),
                    *p,
                    self.style.text_size,
                    self.style.ink,
                    self.frame.radius,
                    self.frame.shadow,
                );
                if !r.empty() {
                    c.border(r.inflate(1), 0xab218afa, 1.)
                }
                u.caption(c, IN_PLACE, r, (text, px), key, |surface, selection, offset| {
                    let dx = projection.origin.x - r.x;
                    let dy = projection.origin.y - r.y;
                    let visible = Rect::between(
                        projection.to_image(r.top_left()),
                        projection.to_image(Point::new(r.right(), r.bottom())),
                    )
                    .inflate(2);
                    surface.transform(projection.zoom, dx as _, dy as _, || {
                        doc.draw_frame(surface, visible, self.frame, Preview::default())
                    });
                    surface.transform(projection.zoom, (dx + offset.x) as _, (dy + offset.y) as _, || {
                        surface.selection(text, font, selection, *p);
                        let mut stroke = Stroke::new(Tool::Text, *p, &self.style, false);
                        stroke.text = text.replace("\r\n", "\n");
                        stroke.draw(surface)
                    });
                });
            }
            if self.adjust.is_none() {
                self.edit_bars(c, u)
            }
        }
        // 从画布按下开始就收起模式条及其热区，穿过原按钮位置时仍可框选、取色。
        if self.long.is_none()
            && self.adjust.is_none()
            && !self.frozen.as_ref().is_some_and(|bg| bg.drag.is_some())
        {
            self.top_bar(c, u);
        }
        if self.menu != 0 {
            self.draw_menu(c, u)
        }
        if self.frozen.is_some() && self.menu == 0 && self.inline.is_none() && u.at(self.pointer) == 0 {
            self.draw_loupe(c, u, drag.unwrap_or(self.range));
        }
        if let Some((id, time)) = &self.tip {
            let r = u.rect(*id);
            if self.menu == 0 && time.elapsed() >= Duration::from_millis(500) && r.contains(self.pointer) {
                if let Some(hit) = u.hits.iter().find(|h| h.id == *id && !h.tip.is_empty()) {
                    let px = ((self.prefs.font - 2) as f32 * self.dpi) as i32;
                    let width = c.measure(&hit.tip, Font::body(px), 1300).0 + 2 * px;
                    self.hint(
                        c,
                        Rect::new(r.center().x - width / 2, r.y - 3 * px, width, px * 2 + 6),
                        &hit.tip,
                        px,
                    )
                }
            }
        }
        if self.busy || self.cancel_ocr.is_some() {
            let area = self.screen;
            let p = area.center();
            let r = Rect::new(p.x - 135, p.y - 27, 270, 54).fitted(area);
            c.round(r, 9., 0xf01c2027);
            if self.cancel_ocr.is_some() {
                c.center("正在识别敏感文字…", Rect::new(r.x, r.y, r.w - 78, r.h), 14, WHITE);
                u.button(c, STOP, Rect::new(r.right() - 76, r.y + 12, 64, 30), "取消", 13, false)
            } else {
                c.center("正在处理图片…", r, 14, WHITE)
            }
        } else if let Some((msg, _)) = &self.notice {
            let px = ((self.prefs.font) as f32 * self.dpi) as i32;
            let w = c.measure(msg, Font::body(px), 2500).0 + 2 * px;
            self.hint(
                c,
                Rect::new(self.screen.center().x - w / 2, self.screen.y + px * 7, w, px * 3),
                msg,
                px,
            )
        }
        u.focus_ring(c);
        if let Some(view) = &self.long {
            view.dialog(c, u, self.dpi)
        }
    }

    fn edit_bars(&self, c: &Canvas, u: &mut Controls) {
        let is_long = self.long.is_some();
        let width = if is_long { 524 } else { 556 };
        let panel_w = match self.tool {
            Tool::Rectangle | Tool::Ellipse => 650,
            Tool::Mosaic => 700,
            Tool::Erase => 232,
            Tool::Watermark => 574,
            Tool::Text | Tool::Number => 514,
            Tool::Select => 0,
            _ => 420,
        };
        let panel_h = if self.tool == Tool::Watermark {
            86
        } else if panel_w == 0 {
            0
        } else {
            40
        };
        let area = self.screen.inflate(-6);
        let d = self.dpi.min(area.w as f32 / width.max(panel_w) as f32).max(0.5);
        let px = (self.prefs.font - 2).clamp(12, 15);
        let dims = |w: i32, h: i32| Rect::size(w, h).scaled(d);
        let gap = (8. * d) as i32;
        let edit = dims(width, 40);
        let panel = dims(panel_w, panel_h);
        let combined = edit.h + if panel_h > 0 { panel.h + gap } else { 0 };
        let x = if is_long { area.center().x - edit.w / 2 } else { self.range.right() - edit.w };
        let y = if is_long {
            area.bottom() - combined
        } else if self.range.bottom() + gap + combined <= area.bottom() {
            self.range.bottom() + gap
        } else if self.range.y - combined - gap > (74. * d) as i32 + area.y {
            self.range.y - combined - gap
        } else {
            (self.range.bottom() - combined - gap).min(area.bottom() - combined)
        };
        let r = edit.at(x, y).fitted(area);
        let b = Bar { r, s: d, px };
        b.bg(c, u);
        let mut x = 4;
        let effect = match self.effect {
            Tool::Highlight => HIGHLIGHT,
            Tool::Watermark => WATERMARK,
            Tool::Erase => ERASER,
            _ => MOSAIC,
        };
        let mark = if self.mark == Tool::Number { NUMBER } else { TEXT };
        for (id, glyph, caption, active) in [
            (OPTIONS, OPTIONS, "截图选项", self.menu == OPTIONS),
            (SHAPE, SHAPE, "形状", matches!(self.tool, Tool::Rectangle | Tool::Ellipse)),
            (ARROW, ARROW, "箭头", self.tool == Tool::Arrow),
            (PEN, PEN, "画笔", self.tool == Tool::Pen),
            (MARK, mark, self.mark.label(), self.tool == self.mark),
            (MARK_DOWN, MARK_DOWN, "文本 / 序号", self.menu == MARK_DOWN),
            (0, 0, "", false),
            (EFFECT, effect, self.effect.label(), self.tool == self.effect),
            (EFFECT_DOWN, EFFECT_DOWN, "马赛克 / 高亮 / 水印 / 打码", self.menu == EFFECT_DOWN),
            (0, 0, "", false),
            (PIN, PIN, "钉在桌面", false),
            (LONG, LONG, "长截图", false),
            (TRANSLATE, TRANSLATE, "翻译", false),
            (EXTRACT, EXTRACT, "提取文字", false),
            (0, 0, "", false),
            (UNDO, UNDO, "撤销 · Ctrl+Z", false),
            (SHARE, SHARE, "分享", self.menu == SHARE),
            (SAVE, SAVE, "保存 · Ctrl+S", false),
            (0, 0, "", false),
            (CANCEL, CANCEL, "取消 · Esc", false),
            (DONE, DONE, "完成 · 复制图片", false),
        ] {
            if id == LONG && is_long {
                continue;
            }
            if id == 0 {
                c.fill(b.at(x + 3, 10, 1, 20), 0x55575a);
                x += 8;
                continue;
            }
            let n = if matches!(id, MARK_DOWN | EFFECT_DOWN) { 18 } else { 32 };
            let button = b.at(x, 4, n, 32);
            let enabled =
                id != UNDO || self.doc.as_ref().is_some_and(Document::can_undo) || self.stamp.is_some();
            let hover = u.hot(button) && enabled;
            if hover || active {
                c.round(button, 5. * d, if active { ACTIVE } else { 0x46484c })
            }
            let color = if !enabled {
                0x626367
            } else if active {
                LIT
            } else if id == CANCEL {
                0xff433d
            } else if id == DONE {
                0x77dd00
            } else {
                FG
            };
            if n < 30 {
                let center = button.center();
                let dx = (4. * d) as i32;
                let dy = if active { -dx / 2 } else { dx / 2 };
                c.polyline(&[center.shift(-dx, -dy), center.shift(0, dy), center.shift(dx, -dy)], color, d)
            } else {
                icon(c, button, glyph, color)
            }
            if enabled {
                u.tip(id, button, caption)
            }
            x += n;
        }
        if panel_h > 0 {
            let px0 = if is_long { area.center().x - panel.w / 2 } else { r.right() - panel.w };
            let panel = panel.at(px0, r.bottom() + gap).fitted(area);
            self.properties(c, u, Bar { r: panel, s: d, px })
        }
        if !is_long || self.long.as_ref().is_some_and(|v| v.appearance) {
            let size = dims(308, 32);
            let pos = if is_long {
                Point::new(area.x + 8, area.y + (48. * d) as i32)
            } else if self.range.y >= area.y + size.h + gap {
                Point::new(self.range.x, self.range.y - size.h - gap)
            } else {
                Point::new(self.range.x, self.range.y + gap)
            };
            let mut r_size = size.at(pos.x, pos.y).fitted(area);
            if !r_size.intersect(r).empty() {
                r_size = r_size.at(r_size.x, r.y - gap - r_size.h).fitted(area)
            }
            if !is_long {
                r_size = outside_selection(r_size, self.range.bottom() + gap, area, self.range, gap, u);
            }
            let b = Bar { r: r_size, s: d, px };
            c.round(r_size, 4. * d, HUD);
            u.hit(BLOCK, r_size);
            let doc = self.doc.as_ref().unwrap().size();
            c.center(&format!("{} × {}", doc.w, doc.h), b.at(4, 1, 100, 30), b.px(px), WHITE);
            c.center("圆角", b.at(104, 1, 38, 30), b.px(px), WHITE);
            b.slider(c, u, RADIUS, b.at(142, 0, 76, 32), self.frame.radius, (0, 48));
            c.center(&self.frame.radius.to_string(), b.at(217, 1, 26, 30), b.px(px), WHITE);
            c.center("阴影", b.at(243, 1, 35, 30), b.px(px), WHITE);
            let sw = b.at(282, 9, 14, 14);
            c.oval(sw, if self.frame.shadow { BLUE } else { 0x888888 }, d);
            if self.frame.shadow {
                c.oval(sw.inflate(-b.px(3)), BLUE, 0.)
            }
            u.hit(SHADOW, b.at(242, 0, 66, 32))
        }
    }

    fn properties(&self, c: &Canvas, u: &mut Controls, b: Bar) {
        b.bg(c, u);
        let style = &self.style;
        let mut x = 8;
        match self.tool {
            Tool::Mosaic => {
                b.btn(c, u, BRUSH, (x, 52), "笔刷", style.mosaic == Mosaic::Brush);
                b.btn(c, u, BOX, (x + 56, 52), "框选", style.mosaic == Mosaic::Rectangle);
                b.text(c, 118, 64, "笔刷直径", FG);
                b.slider(c, u, DIAMETER, b.at(182, 4, 130, 32), style.brush, (1, 128));
                b.text(c, 312, 60, &format!("{} px", style.brush), FG);
                let button = b.at(373, 5, 98, 30);
                let open = self.menu == MOSAIC_STYLES;
                c.round(
                    button,
                    5. * b.s,
                    if open {
                        ACTIVE
                    } else if u.hot(button) {
                        0x44464a
                    } else {
                        0x35383e
                    },
                );
                mosaic_swatch(c, b.at(380, 10, 25, 20), style.mosaic_style);
                b.text(c, 406, 46, mosaic_label(style.mosaic_style), if open { LIT } else { FG });
                let middle = b.at(452, 4, 16, 32).center();
                let dy = if open { -b.px(2) } else { b.px(2) };
                c.polyline(
                    &[middle.shift(-b.px(4), -dy), middle.shift(0, dy), middle.shift(b.px(4), -dy)],
                    FG,
                    b.s,
                );
                u.tip(MOSAIC_STYLES, button, "打码样式 · 用于新笔迹、框选和一键打码");
                b.btn_icon(c, u, AUTO_MASK, (475, 88), "一键打码", false);
                b.btn_icon(c, u, ERASER, (568, 89), "消除打码", false);
                let r = b.at(662, 4, 32, 32);
                icon(c, r, RULES, FG);
                u.tip(RULES, r, "打码规则…");
                return;
            }
            Tool::Erase => {
                b.text(c, 4, 174, "单击移除一处打码", FG);
                b.btn(c, u, MOSAIC, (172, 54), "返回", false);
                return;
            }
            Tool::Watermark => {
                let stamp = self.stamp.as_ref().or_else(|| self.doc.as_ref().and_then(Document::watermark));
                let text = stamp.map(|v| v.text.as_str()).unwrap_or_default();
                let field = b.at(9, 6, 226, 28);
                u.edit(
                    c,
                    WM_TEXT,
                    field,
                    text,
                    b.px(b.px),
                    EditOptions { confirm: true, ..Default::default() },
                );
                b.btn(c, u, STAMP_CLEAR, (236, 22), "×", false);
                b.color(c, u, 269, stamp.map_or(style.ink, |s| s.color));
                b.btn(c, u, WM_RESET, (511, 54), "重置", false);
                let wm = &style.watermark;
                for (i, (id, title, value, min, max, desc)) in [
                    (
                        WM_SIZE_SLIDE,
                        "字号",
                        wm.font_size,
                        11,
                        96,
                        if wm.font_size == 0 { "自动".into() } else { wm.font_size.to_string() },
                    ),
                    (
                        DENSITY,
                        "密度",
                        wm.density,
                        1,
                        5,
                        ["稀疏", "较疏", "标准", "较密", "密集"][(wm.density - 1) as usize].into(),
                    ),
                    (ANGLE, "方向", wm.angle, -90, 90, format!("{}°", wm.angle)),
                    (TRANSPARENCY, "透明度", wm.transparency, 0, 100, format!("{}%", wm.transparency)),
                ]
                .into_iter()
                .enumerate()
                {
                    let x = 10 + 140 * i as i32;
                    c.label(title, b.at(x, 39, 64, 21), b.px(b.px), WHITE);
                    c.text(&desc, b.at(x + 53, 39, 72, 21), Font::body(b.px(b.px)).right(), 0xb9d9f5);
                    b.slider(c, u, id, b.at(x, 59, 128, 23), value.max(min), (min, max))
                }
                return;
            }
            Tool::Rectangle | Tool::Ellipse => {
                b.btn_icon(c, u, RECT, (7, 67), "矩形", self.tool == Tool::Rectangle);
                b.btn_icon(c, u, ELLIPSE, (76, 67), "椭圆", self.tool == Tool::Ellipse);
                b.btn_icon(c, u, FILL, (147, 67), "实心", self.filled);
                x = 215;
            }
            Tool::Number => {
                b.btn(c, u, NUMBERS, (x, 45), "123", style.numbers == Numbers::Decimal);
                b.btn(c, u, LETTERS, (x + 48, 45), "ABC", style.numbers == Numbers::Alphabetic);
                x = 105
            }
            Tool::Text => x = 24,
            _ => {}
        }
        let text = matches!(self.tool, Tool::Text | Tool::Number);
        let shape = matches!(self.tool, Tool::Ellipse | Tool::Rectangle);
        let value = if text {
            style.text_size
        } else if shape {
            style.shape
        } else {
            style.stroke
        };
        let tone = if shape && self.filled { 0x888888 } else { FG };
        b.text(c, x, 44, if text { "字号" } else { "粗细" }, tone);
        let slider = if self.tool == Tool::Text { 145 } else { 79 };
        b.slider(
            c,
            u,
            if text {
                SIZE
            } else if shape && self.filled {
                0
            } else {
                WIDTH
            },
            b.at(x + 45, 4, slider, 32),
            value,
            if text { (12, 96) } else { (1, 32) },
        );
        b.text(c, x + 45 + slider, 50, &format!("{value} px"), tone);
        b.color(c, u, (b.r.w as f32 / b.s).round() as i32 - 242, style.ink);
    }
    pub(super) fn menu_rows(&self) -> Vec<(u32, &'static str, &'static str, bool)> {
        match self.menu {
            OPTIONS => {
                let mut rows = vec![];
                if self.long.is_none() {
                    rows.push((RESELECT, "重新选区", "清除当前范围", false))
                }
                rows.push((
                    SELECT,
                    if self.long.is_some() { "停止绘制" } else { "移动选区" },
                    if self.long.is_some() { "" } else { "方向键 / WASD" },
                    self.tool == Tool::Select,
                ));
                rows.push((PRIVACY, "识别敏感文字并遮盖…", "", false));
                rows
            }
            MARK_DOWN => vec![
                (TEXT, "文本", "输入文字", self.mark == Tool::Text),
                (NUMBER, "序号", "数字或字母", self.mark == Tool::Number),
            ],
            EFFECT_DOWN => vec![
                (MOSAIC, "马赛克", "涂抹或框选遮盖", self.effect == Tool::Mosaic),
                (HIGHLIGHT, "高亮", "划出重点", self.effect == Tool::Highlight),
                (WATERMARK, "水印", "添加平铺文字", self.effect == Tool::Watermark),
                (AUTO_MASK, "一键打码", "识别当前选区", false),
                (ERASER, "消除打码", "单击移除一处", self.tool == Tool::Erase),
                (RULES, "打码规则…", "管理与导入", false),
            ],
            MOSAIC_STYLES => MosaicStyle::ALL
                .iter()
                .map(|&style| {
                    (
                        MOSAIC_CHOICE + style.code() as u32,
                        mosaic_label(style),
                        "",
                        self.style.mosaic_style == style,
                    )
                })
                .collect(),
            SHARE => crate::share::CLIENTS
                .iter()
                .enumerate()
                .map(|(i, v)| {
                    (
                        COPY_CLIENT + i as u32,
                        v.name,
                        if self.client_available[i] { "打开客户端" } else { "未找到" },
                        false,
                    )
                })
                .collect(),
            _ => vec![],
        }
    }
    fn draw_menu(&self, c: &Canvas, u: &mut Controls) {
        let rows = self.menu_rows();
        let at = u.rect(self.menu);
        let width = if self.menu == MOSAIC_STYLES {
            156.
        } else if self.prefs.font >= 16 {
            278.
        } else {
            228.
        };
        let s = if self.menu == MOSAIC_STYLES {
            // 属性条靠近屏幕中间时，整列样式仍须留在同侧，不能盖住开关。
            let room = (at.y - self.screen.y).max(self.screen.bottom() - at.bottom());
            self.dpi.min(room as f32 / (16. + 36. * rows.len() as f32)).min(self.screen.w as f32 / width)
        } else {
            self.dpi
        };
        let w = (width * s) as i32;
        let rh = (36. * s) as i32;
        let h = rows.len() as i32 * rh + (10. * s) as i32;
        let gap = (6. * s) as i32;
        let y = if at.y - gap - h >= self.screen.y { at.y - gap - h } else { at.bottom() + gap };
        let block = Rect::new(at.center().x - w / 2, y, w, h).fitted(self.screen);
        c.round(block, 8. * s, BAR);
        c.round_border(block, 8. * s, 0x606060, s);
        u.hit(BLOCK, block);
        for (i, (id, label, tip, on)) in rows.iter().enumerate() {
            let r = Rect::new(
                block.x + (4. * s) as i32,
                block.y + (5. * s) as i32 + i as i32 * rh,
                w - (8. * s) as i32,
                rh,
            );
            if *on || i == self.menu_focus || u.hot(r) {
                c.round(r, 5. * s, if *on { ACTIVE } else { 0x45484c })
            }
            let px = ((self.prefs.font - 1) as f32 * s) as i32;
            let x = if self.menu == SHARE {
                c.icon(0xe72d, Rect::new(r.x, r.y, rh, rh), px + 4, FG);
                rh
            } else if self.menu == OPTIONS {
                (11. * s) as i32
            } else if let Some(style) = mosaic_choice(*id) {
                let sample = Rect::new(r.x + rh / 4, r.y + rh / 6, rh * 4 / 3, rh * 2 / 3);
                mosaic_swatch(c, sample, style);
                rh * 11 / 6
            } else {
                icon(c, Rect::new(r.x, r.y, rh, rh).inflate(-2), *id, FG);
                rh
            };
            c.label(label, Rect::new(r.x + x, r.y, r.w - x - rh, r.h), px, WHITE);
            c.text(
                tip,
                Rect::new(r.center().x - 14, r.y, r.w / 2 + 14 - rh * 3 / 4, r.h),
                Font::body(px - 1).right(),
                0xc5cbd2,
            );
            if *on {
                icon(c, Rect::new(r.right() - rh * 3 / 4, r.y, rh * 3 / 4, r.h), DONE, LIT)
            }
            u.hit(*id, r)
        }
    }
}
pub(super) fn handles(r: Rect) -> [(i32, i32, Point); 8] {
    [(-1, -1), (0, -1), (1, -1), (-1, 0), (1, 0), (-1, 1), (0, 1), (1, 1)].map(|(x, y)| {
        (
            x,
            y,
            Point::new(
                match x {
                    -1 => r.x,
                    0 => r.center().x,
                    _ => r.right(),
                },
                match y {
                    -1 => r.y,
                    0 => r.center().y,
                    _ => r.bottom(),
                },
            ),
        )
    })
}
