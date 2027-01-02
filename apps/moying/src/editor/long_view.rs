use super::*;
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Zoom {
    Width,
    Height,
    All,
    Actual,
    Custom,
}
enum Drag {
    Pan(Point, Point),
    Move(usize, Point, Point),
    Cut(Point),
}
const EDIT_TEXT: u32 = 220;
const EDIT_SIZE: u32 = 221;
const EDIT_COLOR: u32 = 222;
const EDIT_FILL: u32 = 223;
const CANCEL_CUT: u32 = 224;
pub struct LongView {
    pub parent: HWND,
    pub appearance: bool,
    pub editing: Option<Stroke>,
    selected: Option<usize>,
    mode: Zoom,
    scale: f32,
    offset: Point,
    viewport: Rect,
    mini: Rect,
    image: Rect,
    navigation: bool,
    pub cutting: Option<CutMode>,
    selection: Rect,
    drag: Option<Drag>,
    direct: bool,
}
impl LongView {
    fn new(parent: HWND) -> Self {
        Self {
            parent,
            appearance: false,
            editing: None,
            selected: None,
            mode: Zoom::Width,
            scale: 1.,
            offset: Point::default(),
            viewport: Rect::default(),
            mini: Rect::default(),
            image: Rect::default(),
            navigation: true,
            cutting: None,
            selection: Rect::default(),
            drag: None,
            direct: false,
        }
    }
    pub fn reset_selection(&mut self) {
        self.cutting = None;
        self.selection = Rect::default();
        self.selected = None;
        self.drag = None;
        self.editing = None
    }
    pub fn moving(&self) -> Option<(usize, Point)> {
        if let Some(Drag::Move(id, _, delta)) = self.drag {
            Some((id, delta))
        } else {
            None
        }
    }
    pub fn layout(&mut self, area: Rect, size: Rect, dpi: f32, tool: Tool) {
        self.image = size;
        let px = |v: i32| (v as f32 * dpi).round() as i32;
        let y =
            px(if self.cutting.is_some() || self.selected.is_some() || self.appearance { 88 } else { 48 });
        let bottom = px(match tool {
            Tool::Select => 54,
            Tool::Watermark => 149,
            _ => 103,
        });
        let mut view = Rect::new(px(8), y, (area.w - px(16)).max(1), (area.h - y - bottom).max(1));
        self.mini = Rect::default();
        if self.navigation && view.w > px(385) && view.h > px(180) {
            let horizontal = size.w > size.h;
            let rail = px(86);
            let slot = if horizontal {
                view.h -= rail;
                Rect::new(view.x, view.bottom() + px(7), view.w, rail - px(10))
            } else {
                view.w -= rail;
                Rect::new(view.right() + px(8), view.y, rail - px(12), view.h)
            };
            let s = (slot.w as f32 / size.w as f32).min(slot.h as f32 / size.h as f32);
            let sz = size.scaled(s);
            self.mini =
                Rect::new(slot.center().x - sz.w / 2, slot.center().y - sz.h / 2, sz.w.max(1), sz.h.max(1))
        }
        self.viewport = view;
        let (fw, fh) = (view.w as f32 / size.w as f32, view.h as f32 / size.h as f32);
        self.scale = match self.mode {
            Zoom::Width => fw.min(1.),
            Zoom::Height => fh.min(1.),
            Zoom::All => fw.min(fh).min(1.),
            Zoom::Actual => 1.,
            Zoom::Custom => self.scale,
        };
        self.restrict();
    }
    fn restrict(&mut self) {
        let sz = self.image.scaled(self.scale);
        self.offset.x = self.offset.x.clamp(0, (sz.w - self.viewport.w).max(0));
        self.offset.y = self.offset.y.clamp(0, (sz.h - self.viewport.h).max(0));
    }
    pub(super) fn projection(&self) -> Projection {
        let sz = self.image.scaled(self.scale);
        Projection {
            origin: Point::new(
                self.viewport.x + (self.viewport.w - sz.w).max(0) / 2 - self.offset.x,
                self.viewport.y + (self.viewport.h - sz.h).max(0) / 2 - self.offset.y,
            ),
            zoom: self.scale,
            viewport: self.viewport,
        }
    }
    fn zoom_by(&mut self, delta: i32, percent: i32, anchor: Point) {
        let view = self.projection();
        let p = if self.viewport.contains(anchor) { anchor } else { self.viewport.center() };
        let factor = (1. + percent as f32 / 100.).powf(delta as f32 / 120.);
        self.mode = Zoom::Custom;
        self.scale = (view.zoom * factor).clamp(0.02, 16.);
        let map = |src: i32| (src as f32 * self.scale / view.zoom).round() as i32;
        self.offset = Point::new(
            map(p.x - view.origin.x) + self.viewport.x - p.x,
            map(p.y - view.origin.y) + self.viewport.y - p.y,
        );
        self.restrict()
    }
    pub fn draw(&self, c: &Canvas, u: &mut Controls, doc: &Document, dpi: f32, font: i32) {
        let view = self.projection();
        let s = self.image.scaled(self.scale);
        let screen = u.area;
        c.clip(self.viewport, || {
            if let Some(i) = self.selected {
                if let Some(mut r) = doc.selected_bounds(i) {
                    if let Some((_, delta)) = self.moving() {
                        r = r.shift(delta.x, delta.y)
                    }
                    c.border(view.to_view(r).inflate(3), BLUE, 2.)
                }
            }
            if !self.selection.empty() {
                let r = view.to_view(self.selection);
                c.fill(r, if self.cutting == Some(CutMode::Crop) { 0x332487ff } else { 0x68ec4139 });
                c.border(r, if self.cutting == Some(CutMode::Crop) { BLUE } else { 0xe94038 }, 2.)
            }
            if s.h > self.viewport.h {
                let height = (self.viewport.h * self.viewport.h / s.h).max(14);
                let y =
                    self.viewport.y + (self.viewport.h - height) * self.offset.y / (s.h - self.viewport.h);
                c.round(Rect::new(self.viewport.right() - 7, y, 6, height), 3., 0xa8898f9a)
            }
            if s.w > self.viewport.w {
                let width = (self.viewport.w * self.viewport.w / s.w).max(14);
                let x = self.viewport.x + (self.viewport.w - width) * self.offset.x / (s.w - self.viewport.w);
                c.round(Rect::new(x, self.viewport.bottom() - 7, width, 6), 3., 0xa8898f9a)
            }
        });
        if !self.mini.empty() {
            let scale =
                (self.mini.w as f32 / self.image.w as f32).min(self.mini.h as f32 / self.image.h as f32);
            c.fill(self.mini.inflate(3), 0x1d1f26);
            c.transform(scale, self.mini.x as _, self.mini.y as _, || {
                doc.draw(c, self.image, Preview::default())
            });
            c.border(
                view.visible().intersect(self.image).scaled(scale).shift(self.mini.x, self.mini.y),
                BLUE,
                2.,
            );
            u.tip(MINI_MAP, self.mini.inflate(5), "拖动缩略图定位");
        }
        let d = dpi.min(screen.w as f32 / 666.).max(0.4);
        let px = ((font - 1) as f32 * d) as i32;
        let r = |x, y, w, h| Rect::new(x, y, w, h).scaled(d);
        c.fill(r(0, 0, (screen.w as f32 / d) as i32, 44), 0x202226);
        for (id, x, width, text, active) in [
            (SELECT, 8, 56, "选择", self.cutting.is_none()),
            (CROP, 67, 56, "裁剪", self.cutting == Some(CutMode::Crop)),
            (DELETE_STRIP, 126, 56, "删段", matches!(self.cutting, Some(CutMode::Rows | CutMode::Columns))),
            (FRAME, 185, 56, "外观", self.appearance),
            (REDO, 244, 60, "重做", false),
            (ZOOM, 307, 96, "缩放 ▾", false),
        ] {
            let b = r(x, 6, width, 32);
            let enabled = id != REDO || doc.can_redo();
            if active || u.hot(b) {
                c.round(b, 5. * d, if active { 0x2d4c69 } else { 0x40434a })
            }
            let title = if id == ZOOM {
                format!("{}%  ▾", (self.scale * 100.).round() as i32)
            } else {
                text.into()
            };
            c.center(&title, b, px, if enabled { WHITE } else { 0x777a80 });
            if enabled {
                u.hit(id, b)
            }
        }
        if !self.parent.is_null() {
            let b = r(408, 6, 95, 32);
            c.round(b, 5. * d, if u.hot(b) { 0x3a96ef } else { 0x196abc });
            c.center("继续截图", b, px, WHITE);
            u.hit(RESUME, b)
        }
        c.text(
            &format!("{} × {} px", self.image.w, self.image.h),
            Rect::new((510. * d) as _, 0, screen.w - (524. * d) as i32, (44. * d) as _),
            Font::body(px).right(),
            0xd1d4db,
        );
        if self.selected.is_some() || self.cutting.is_some() {
            let note = match (self.cutting, self.selection.empty()) {
                (Some(CutMode::Crop), true) => "拖选要保留的区域".into(),
                (Some(CutMode::Rows), true) => "拖选要删除的行".into(),
                (Some(CutMode::Columns), true) => "拖选要删除的列".into(),
                (Some(CutMode::Crop), false) => format!("保留 {} × {}", self.selection.w, self.selection.h),
                (Some(CutMode::Rows), false) => format!("删除 {} 行", self.selection.h),
                (Some(CutMode::Columns), false) => format!("删除 {} 列", self.selection.w),
                _ => "已选中标注".into(),
            };
            c.label(&note, r(16, 49, 190, 31), px, WHITE);
            let options = if self.selected.is_some() {
                vec![(EDIT, "修改标注"), (DELETE, "删除")]
            } else {
                let mut list = vec![(APPLY, "应用"), (CANCEL_CUT, "取消")];
                if self.cutting != Some(CutMode::Crop) {
                    list.push((AXIS, "切换行 / 列"))
                }
                list
            };
            for (i, (id, text)) in options.into_iter().enumerate() {
                let b = r(207 + 107 * i as i32, 49, 100, 31);
                c.round(b, 5. * d, if u.hot(b) { 0x475a70 } else { 0x393c42 });
                c.center(text, b, px, WHITE);
                u.hit(id, b);
            }
        }
    }

    pub(super) fn dialog(&self, c: &Canvas, u: &mut Controls, dpi: f32) {
        let Some(s) = &self.editing else { return };
        let r = Rect::size(400, 248).scaled(dpi.min(u.area.w as f32 / 410.));
        let r = r.at(u.area.center().x - r.w / 2, u.area.center().y - r.h / 2).fitted(u.area);
        let d = r.w as f32 / 400.;
        let b = |x, y, w, h| Rect::new(x, y, w, h).scaled(d).shift(r.x, r.y);
        let px = (14. * d).round() as i32;
        c.fill(u.area, 0x88000000);
        u.hit(BLOCK, u.area);
        c.round(r, 10. * d, ui::PAPER);
        c.text(
            &format!("修改标注 · {}", s.tool.label()),
            b(20, 10, 350, 36),
            Font::body(px + 3).bold(),
            ui::INK,
        );
        if matches!(s.tool, Tool::Text | Tool::Number) {
            u.edit(
                c,
                EDIT_TEXT,
                b(20, 53, 360, 54),
                &s.text,
                px,
                EditOptions { multiline: s.tool == Tool::Text, ..Default::default() },
            );
        } else if matches!(s.tool, Tool::Rectangle | Tool::Ellipse) {
            u.toggle(c, EDIT_FILL, b(20, 56, 180, 38), "实心", s.filled, px)
        }
        let is_text = matches!(s.tool, Tool::Text | Tool::Number);
        let value = if is_text { s.size } else { s.width };
        c.label(
            &format!("{}  {} px", if is_text { "字号" } else { "粗细" }, value),
            b(20, 121, 102, 33),
            px,
            ui::INK,
        );
        u.slider(
            c,
            EDIT_SIZE,
            b(120, 121, 161, 33),
            if is_text { (value - 12) as f32 / 84. } else { (value - 1) as f32 / 31. },
            false,
        );
        let color = b(319, 121, 58, 32);
        c.round(color, 5. * d, s.color);
        c.round_border(color, 5. * d, ui::EDGE, d);
        u.tip(EDIT_COLOR, color, "自定义颜色");
        u.button(c, REVERT_EDIT, b(188, 192, 84, 34), "取消", px, false);
        u.button(c, CONFIRM_EDIT, b(282, 192, 98, 34), "应用", px, true);
    }
    pub fn filter_dialog(&mut self, w: &mut Window, e: Event, doc: &mut Document) -> Result<bool> {
        if self.editing.is_none() {
            return Ok(false);
        }
        match e.msg {
            WM_KEYDOWN | win::EDIT_KEY => {
                let vk = if e.msg == win::EDIT_KEY { e.l as u16 } else { e.w as u16 };
                if vk == VK_ESCAPE {
                    self.editing = None;
                    w.focus();
                    w.repaint();
                    return Ok(true);
                }
                if vk == VK_RETURN {
                    self.update(w, doc, CONFIRM_EDIT, e.pt)?;
                    return Ok(true);
                }
            }
            WM_CLOSE => {
                self.editing = None;
                w.repaint();
                return Ok(true);
            }
            WM_LBUTTONDOWN if w.controls.at(e.pt) == EDIT_SIZE => {
                w.controls.pressed = EDIT_SIZE;
                win::mouse_capture(w.hwnd, true);
            }
            WM_MOUSEMOVE | WM_LBUTTONUP if w.controls.pressed == EDIT_SIZE => {
                self.update(w, doc, EDIT_SIZE, e.pt)?;
                if e.msg == WM_LBUTTONUP {
                    w.controls.pressed = 0;
                    win::mouse_capture(w.hwnd, false)
                }
                return Ok(true);
            }
            WM_LBUTTONDOWN | WM_LBUTTONDBLCLK | WM_LBUTTONUP | WM_MOUSEMOVE | WM_COMMAND => return Ok(false),
            _ => {}
        }
        Ok(true)
    }
    fn update(&mut self, w: &mut Window, doc: &mut Document, id: u32, p: Point) -> Result<()> {
        let Some(s) = &mut self.editing else { return Ok(()) };
        match id {
            CONFIRM_EDIT => {
                if let Some(v) = w.controls.input(EDIT_TEXT) {
                    s.text = v.replace("\r\n", "\n")
                }
                ensure!(s.valid(), "标注内容不能为空。");
                if let Some(i) = self.selected {
                    doc.adjust(i, s.clone())
                }
                self.editing = None;
                w.focus()
            }
            REVERT_EDIT => {
                self.editing = None;
                w.focus()
            }
            EDIT_SIZE => {
                if matches!(s.tool, Tool::Text | Tool::Number) {
                    s.size = w.controls.slider_value(id, p, 12, 96)
                } else {
                    s.width = w.controls.slider_value(id, p, 1, 32)
                }
            }
            EDIT_FILL => s.filled ^= true,
            EDIT_COLOR => {
                if let Some(v) = shell::color(w.hwnd, s.color, &mut w.controls.custom_colors) {
                    s.color = v
                }
            }
            _ => {}
        }
        w.repaint();
        Ok(())
    }
}

impl Editor {
    pub fn long_editor(app: &mut App, page: Page, parent: HWND, archive: Option<Archive>) -> Result<HWND> {
        let mut w = Window::create(
            "墨影 · 编辑长截图",
            win::centered(916, 720, win::cursor()),
            WS_OVERLAPPEDWINDOW,
            WS_EX_APPWINDOW,
            null_mut(),
        )?;
        w.physical = true;
        let mut editor = Self::new(&app.prefs, Mode::Screenshot, None, archive);
        editor.long = Some(LongView::new(parent));
        editor.dpi = w.scale;
        editor.frame = Frame::default();
        editor.doc = Some(Document::new(page));
        Ok(app.panel(w, editor, true))
    }
    pub(super) fn map_at(&mut self, w: &Window, p: Point) {
        if let Some(v) = &mut self.long {
            let r = v.mini;
            if !r.empty() {
                let size = v.image.scaled(v.scale);
                v.offset = Point::new(
                    ((p.x - r.x) as f32 / r.w as f32 * size.w as f32) as i32 - v.viewport.w / 2,
                    ((p.y - r.y) as f32 / r.h as f32 * size.h as f32) as i32 - v.viewport.h / 2,
                );
                v.restrict();
                w.repaint()
            }
        }
    }
    pub(super) fn long_action(&mut self, w: &mut Window, id: u32, e: Event, app: &mut App) -> Result<()> {
        if self.long.is_none() {
            return Ok(());
        }
        self.settle(w);
        let v = self.long.as_mut().unwrap();
        let doc = self.doc.as_mut().unwrap();
        if v.editing.is_some() {
            return v.update(w, doc, id, e.pt);
        }
        match id {
            CROP | DELETE_STRIP | AXIS => {
                self.tool = Tool::Select;
                let axis = if id == CROP {
                    CutMode::Crop
                } else if id == AXIS {
                    if v.cutting == Some(CutMode::Rows) {
                        CutMode::Columns
                    } else {
                        CutMode::Rows
                    }
                } else if doc.size().w > doc.size().h {
                    CutMode::Columns
                } else {
                    CutMode::Rows
                };
                v.appearance = false;
                v.reset_selection();
                v.cutting = Some(axis)
            }
            APPLY => {
                if let Some(mode) = v.cutting {
                    doc.cut(mode, v.selection)?;
                    if mode == CutMode::Crop {
                        v.offset = Point::default()
                    }
                    v.reset_selection()
                }
            }
            CANCEL_CUT => v.reset_selection(),
            FRAME => {
                v.reset_selection();
                v.appearance ^= true;
            }
            EDIT => {
                if let Some(s) = v.selected.and_then(|i| doc.ink(i)) {
                    v.editing = Some(s.clone());
                    if matches!(s.tool, Tool::Text | Tool::Number) {
                        w.controls.focus_field(EDIT_TEXT)
                    }
                }
            }
            DELETE => {
                if let Some(i) = v.selected.take() {
                    doc.remove_stroke(i)
                }
            }
            RESUME => {
                let parent = v.parent;
                let changed = doc.modified() || self.frame != Frame::default();
                app.resume_long(parent, w.hwnd, changed)?;
                w.hide()
            }
            ZOOM => {
                let mut m = shell::Menu::default();
                for (title, mode) in [
                    ("适合宽度", Zoom::Width),
                    ("适合高度", Zoom::Height),
                    ("显示整图", Zoom::All),
                    ("实际像素 100%", Zoom::Actual),
                ] {
                    m.choice(title, v.mode == mode, true);
                }
                m.sep()
                    .add("放大\tCtrl +")
                    .add("缩小\tCtrl −")
                    .choice("滚轮直接缩放", v.direct, true)
                    .choice("缩略导航", v.navigation, true);
                match m.show(w.hwnd, w.controls.anchor(id)) {
                    Some(i @ 0..=3) => v.mode = [Zoom::Width, Zoom::Height, Zoom::All, Zoom::Actual][i],
                    Some(i @ 5..=6) => {
                        v.zoom_by(if i == 5 { 120 } else { -120 }, app.prefs.zoom_step, v.viewport.center())
                    }
                    Some(7) => v.direct ^= true,
                    Some(8) => v.navigation ^= true,
                    _ => {}
                }
            }
            _ => {}
        }
        w.repaint();
        Ok(())
    }
    pub(super) fn long_wheel(&mut self, w: &Window, e: Event, app: &App) {
        let Some(v) = &mut self.long else { return };
        if v.direct || e.ctrl() {
            v.zoom_by(e.wheel(), app.prefs.zoom_step, e.pt)
        } else {
            let jump = (-e.wheel() as f32 * w.scale * 66. / 120.).round() as i32;
            let scaled = v.image.scaled(v.scale);
            if (e.shift() || scaled.h <= v.viewport.h) && scaled.w > v.viewport.w {
                v.offset.x += jump
            } else {
                v.offset.y += jump
            }
            v.restrict()
        }
        w.repaint();
    }
    pub(super) fn long_key(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<bool> {
        let Some(v) = &mut self.long else { return Ok(false) };
        let key = e.w as u16;
        if e.ctrl() && matches!(key, VK_OEM_PLUS | VK_ADD | VK_OEM_MINUS | VK_SUBTRACT | VK_0) {
            if key == VK_0 {
                v.mode = Zoom::Actual
            } else {
                v.zoom_by(
                    if matches!(key, VK_OEM_PLUS | VK_ADD) { 120 } else { -120 },
                    app.prefs.zoom_step,
                    v.viewport.center(),
                )
            }
            w.repaint();
            return Ok(true);
        }
        let id = match key {
            VK_ESCAPE if v.selected.is_some() || v.cutting.is_some() => CANCEL_CUT,
            VK_RETURN if v.cutting.is_some() => APPLY,
            VK_F2 if v.selected.is_some() => EDIT,
            VK_DELETE if v.selected.is_some() => DELETE,
            _ => return Ok(false),
        };
        self.long_action(w, id, e, app)?;
        Ok(true)
    }
    pub(super) fn long_pointer_down(&mut self, w: &Window, e: Event, _app: &mut App) -> Result<bool> {
        let Some(v) = &mut self.long else { return Ok(false) };
        if !v.viewport.contains(e.pt) {
            return Ok(true);
        }
        let point = self.projection.to_image(e.pt).limit(v.image);
        if e.msg == WM_MBUTTONDOWN || settings::keys::down(VK_SPACE) {
            v.drag = Some(Drag::Pan(e.pt, v.offset));
        } else if v.cutting.is_some() {
            v.drag = Some(Drag::Cut(point));
            v.selection = Rect::default();
        } else if self.tool == Tool::Select {
            let doc = self.doc.as_ref().unwrap();
            let found = doc.hit(point, false, (4. / v.scale).ceil() as i32);
            v.selected = found.map(|hit| hit.index);
            if let Some(index) = v.selected {
                v.appearance = false;
                if e.msg == WM_LBUTTONDBLCLK {
                    v.editing = doc.ink(index).cloned();
                    w.repaint();
                    return Ok(true);
                }
                v.drag = Some(Drag::Move(index, point, Point::default()));
            } else {
                v.drag = None;
                w.repaint();
                return Ok(false);
            }
        } else {
            return Ok(false);
        }
        win::mouse_capture(w.hwnd, true);
        w.repaint();
        Ok(true)
    }
    pub(super) fn long_pointer_move(&mut self, w: &Window, p: Point, finish: bool) -> Result<bool> {
        let Some(v) = &mut self.long else { return Ok(false) };
        let Some(drag) = v.drag.as_mut() else { return Ok(false) };
        let here = self.projection.to_image(p).limit(v.image);
        match drag {
            Drag::Pan(a, start) => {
                v.offset = start.shift(a.x - p.x, a.y - p.y);
                v.restrict()
            }
            Drag::Move(index, a, delta) => {
                *delta = here.shift(-a.x, -a.y);
                if finish {
                    self.doc.as_mut().unwrap().translate(*index, *delta)
                }
            }
            Drag::Cut(a) => {
                let cut = Rect::between(*a, here);
                v.selection = match v.cutting {
                    Some(CutMode::Columns) => Rect::new(cut.x, 0, cut.w, v.image.h),
                    Some(CutMode::Rows) => Rect::new(0, cut.y, v.image.w, cut.h),
                    _ => cut,
                }
            }
        }
        if finish {
            v.drag = None;
            win::mouse_capture(w.hwnd, false)
        }
        w.repaint();
        Ok(true)
    }
}

#[cfg(feature = "qa")]
impl Editor {
    pub(crate) fn verify_long(app: &mut App, out: &std::path::Path, f: &ui::Factory) -> Result<()> {
        use crate::qa::{click, drag, render, send, settle};
        use capture::scroll::{Axis, Scroll};
        use std::fs;
        let logo = platform::pixels::decode(include_bytes!("../../../../assets/ink-settings.png"), 780)?;
        let page = f.image(Rect::size(760, 3000), |c| {
            c.clear(WHITE);
            for i in 0..5 {
                let y = i * 600;
                c.clip(Rect::new(0, y, 760, 173), || c.image(&logo, Rect::new(220, y - 40, 540, 222)));
                c.text(
                    &format!("旅行手记   {:02}", i + 1),
                    Rect::new(45, y + 44, 340, 56),
                    Font::body(32).bold(),
                    0x302e2c,
                );
                c.label("山水之间   ·   行程记录", Rect::new(46, y + 103, 260, 30), 16, 0x736a60);
                for j in 0..6 {
                    let y = y + 180 + j * 65;
                    c.fill(Rect::new(45, y, 667, 1), 0xeae6e0);
                    c.label(
                        &format!("{:02} 月 {:02} 日", i + 1, j + 10),
                        Rect::new(52, y, 160, 64),
                        17,
                        0x8e8077,
                    );
                    c.text(
                        ["晨起看日出", "竹林小径", "沿溪而行", "山寺午茶", "傍晚观景", "夜宿山村"]
                            [j as usize],
                        Rect::new(239, y, 220, 64),
                        Font::body(19).bold(),
                        0x37332e,
                    );
                    c.label(&format!("{:02} : 30", 7 + j * 2), Rect::new(599, y, 105, 64), 18, 0x746e67);
                }
            }
        })?;
        let part = |n| page.crop(Rect::new(0, n, 760, 900));
        let mut scroll = Scroll::new(part(0)?, Axis::Vertical)?;
        for offset in [525, 1050] {
            scroll.join(part(offset)?, 525, 150, false)?
        }
        let root = app.data.join("长图成品");
        fs::create_dir_all(&root)?;
        let archive = Archive {
            root: root.clone(),
            group: settings::Grouping::Direct,
            start: chrono::Local::now().naive_local(),
        };
        let h = Editor::long_editor(app, scroll.page(), null_mut(), Some(archive))?;
        app.with::<Editor, _>(h, |e, w, _| {
            win::set_bounds(h, Rect::new(0, 0, 970, 780));
            w.scale = 1.;
            e.dpi = 1.;
        });
        let draw = |a: &mut App, name: &str| -> Result<()> {
            let path = out.join(name);
            render::<Editor>(a, h, f, (!name.is_empty()).then_some(path.as_path()))?;
            Ok(())
        };
        let action = |a: &mut App, id| -> Result<()> {
            click::<Editor>(a, h, id)?;
            draw(a, "")
        };
        let point = |a: &App, x, y| {
            a.panels.get::<Editor>(h).unwrap().projection.to_view(Rect::new(x, y, 1, 1)).top_left()
        };
        let stroke = |a: &mut App, r: Rect| -> Result<()> {
            let (x, y) = (point(a, r.x, r.y), point(a, r.right(), r.bottom()));
            drag(a, h, x, y)?;
            draw(a, "")
        };
        let size = |a: &App| a.panels.get::<Editor>(h).unwrap().doc.as_ref().unwrap().size();
        draw(app, "long-initial.png")?;
        action(app, SHAPE)?;
        stroke(app, Rect::new(35, 39, 220, 100))?;
        action(app, SELECT)?;
        let mark = point(app, 35, 39);
        drag(app, h, mark, mark)?;
        send(app, h, WM_LBUTTONDBLCLK, 1, mark)?;
        send(app, h, WM_LBUTTONUP, 0, mark)?;
        draw(app, "")?;
        ensure!(
            app.panels.get::<Editor>(h).unwrap().long.as_ref().unwrap().editing.is_some(),
            "长图选择模式双击已有标注应进入修改"
        );
        action(app, REVERT_EDIT)?;
        stroke(app, Rect::new(35, 39, 12, 8))?;
        action(app, EDIT)?;
        draw(app, "long-annotation.png")?;
        action(app, CONFIRM_EDIT)?;
        action(app, DELETE)?;
        action(app, UNDO)?;
        action(app, DELETE_STRIP)?;
        stroke(app, Rect::new(220, 245, 90, 65))?;
        draw(app, "long-strip.png")?;
        action(app, APPLY)?;
        ensure!(size(app) == Rect::size(760, 1885), "删段尺寸错误 {:?}", size(app));
        action(app, UNDO)?;
        ensure!(size(app) == Rect::size(760, 1950), "撤销丢失原片段");
        action(app, REDO)?;
        app.with::<Editor, _>(h, |p, _, _| {
            let doc = p.doc.as_mut().unwrap();
            doc.redact(&[Rect::new(536, 430, 152, 70)], doc.revision, false)
        })
        .unwrap()?;
        scroll.lock_edits()?;
        for offset in [1575, 2100] {
            scroll.join(part(offset)?, 525, 150, false)?
        }
        app.with::<Editor, _>(h, |p, _, _| p.doc.as_mut().unwrap().replace_long(scroll.page())).unwrap()?;
        draw(app, "long-resumed.png")?;
        ensure!(size(app) == Rect::size(760, 2935), "续截丢失删段");
        let map = app.with::<Editor, _>(h, |_, w, _| w.controls.rect(MINI_MAP)).unwrap();
        ensure!(!map.empty(), "缩略图导航缺失");
        drag(app, h, map.center(), Point::new(map.center().x, map.bottom() - 6))?;
        draw(app, "long-end.png")?;
        ensure!(
            app.panels.get::<Editor>(h).unwrap().projection.visible().bottom() >= 2935,
            "导航无法抵达长图末尾"
        );
        drag(app, h, map.center(), Point::new(map.center().x, map.y + 7))?;
        draw(app, "")?;
        action(app, CROP)?;
        stroke(app, Rect::new(8, 9, 720, 490))?;
        action(app, APPLY)?;
        ensure!(size(app) == Rect::size(720, 490), "裁剪结果尺寸不符");
        action(app, UNDO)?;
        ensure!(size(app) == Rect::size(760, 2935), "撤销裁剪后未恢复长图");
        // 缩小画布后从框选直接点直径，导出时仍须按原图像素涂抹。
        app.with::<Editor, _>(h, |p, _, _| {
            let view = p.long.as_mut().unwrap();
            view.mode = Zoom::Custom;
            view.scale = 0.5;
        });
        action(app, EFFECT)?;
        action(app, BOX)?;
        action(app, DIAMETER)?;
        stroke(app, Rect::new(240, 210, 180, 0))?;
        draw(app, "long-brush.png")?;
        send(app, h, WM_KEYDOWN, VK_RETURN as usize, Point::default())?;
        settle(app)?;
        ensure!(!app.panels.has(h) && app.delivery.copied.len() == 1, "长图未完成或重复复制");
        let files = fs::read_dir(&root)?.collect::<std::io::Result<Vec<_>>>()?;
        let png = app.delivery.copied[0].formats().next().unwrap().1;
        ensure!(files.len() == 1 && fs::read(files[0].path())? == png, "长图归档错误");
        let full = platform::pixels::decode(png, 0)?;
        ensure!(
            full.size() == Rect::size(760, 2935) && full.color(550, 460) == 0xff000000,
            "长图打码位置发生变化"
        );
        ensure!(
            full.color(330, 210) == 0xfffcfbf9
                && (177..=243).all(|y| (full.color(330, y) != 0xffffffff) == (178..=242).contains(&y)),
            "长图笔刷直径未按原图的 65 像素输出"
        );
        ensure!(full.row(2770) == page.row(2835), "续截位置错误");
        fs::write(out.join("long-final.png"), png)?;

        let h = Editor::long_editor(app, Page::single(full.clone()), null_mut(), None)?;
        render::<Editor>(app, h, f, None)?;
        click::<Editor>(app, h, EFFECT)?;
        render::<Editor>(app, h, f, None)?;
        let ed = app.panels.get::<Editor>(h).unwrap();
        let p = ed.range.intersect(ed.projection.viewport).center();
        ensure!(ed.tool == Tool::Mosaic, "长图未选中马赛克");
        drag(app, h, p, p)?;
        let ed = app.panels.get::<Editor>(h).context("长图单击时提前退出")?;
        ensure!(ed.doc.as_ref().unwrap().redacted(), "长图第一击没有产生打码 {p:?}");
        send(app, h, WM_LBUTTONDBLCLK, 1, p)?;
        send(app, h, WM_LBUTTONUP, 0, p)?;
        settle(app)?;
        ensure!(!app.panels.has(h), "长图标注双击后仍在编辑 {p:?}");
        ensure!(app.delivery.copied.len() == 2, "长图累计复制次数错误 {}", app.delivery.copied.len());
        let png = app.delivery.copied[1].formats().next().unwrap().1;
        ensure!(platform::pixels::decode(png, 0)?.bytes() == full.bytes(), "双击为长图添加了多余打码");
        Ok(())
    }
}
