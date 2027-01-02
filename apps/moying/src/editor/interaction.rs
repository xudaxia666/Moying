use super::*;
use bars::{handles, size_id, COLORS};
use windows_sys::Win32::UI::WindowsAndMessaging::EN_CHANGE;

impl CanvasClick {
    fn new(e: Event) -> Self {
        Self { at: e.pt, time: e.time, before: None }
    }
    fn near(&self, p: Point) -> bool {
        unsafe {
            (p.x - self.at.x).abs() <= GetSystemMetrics(SM_CXDOUBLECLK) / 2 + 1
                && (p.y - self.at.y).abs() <= GetSystemMetrics(SM_CYDOUBLECLK) / 2 + 1
        }
    }
    fn interrupted(&self, e: Event, mouse_down: bool) -> bool {
        match e.msg {
            WM_KEYDOWN | WM_SYSKEYDOWN | win::EDIT_KEY | WM_CANCELMODE => true,
            WM_RBUTTONDOWN | WM_MBUTTONDOWN | WM_MOUSEWHEEL => true,
            WM_COMMAND => (e.w >> 16) as u32 == EN_CHANGE,
            // 正常松手释放捕获也会发来此消息，只有中途失去捕获才取消。
            WM_CAPTURECHANGED => mouse_down,
            WM_MOUSEMOVE => mouse_down && !self.near(e.pt),
            WM_LBUTTONUP => !self.near(e.pt),
            _ => false,
        }
    }
}

impl Editor {
    fn track_pointer(&mut self, p: Point, scale: f32) {
        self.pointer = p;
        if let Some(bg) = &self.frozen {
            if self.doc.is_none() {
                let s = bg.windows.displays.at(bg.global(p));
                self.screen = bg.local(s);
                if bg.lease.is_some() {
                    self.dpi = win::dpi_at(s.center());
                }
            }
        } else {
            self.dpi = scale
        }
    }

    fn take_double_click(&mut self, w: &Window, e: Event) -> bool {
        let Some(click) = self.first_click.take() else { return false };
        let Some(doc) = &self.doc else { return false };
        if !self.prefs.double_click || self.mouse_down || !click.near(e.pt) {
            return false;
        }
        // 系统双击已经判定过间隔。只有普通按下（如跨到新建的文字框）才需自行核对时间。
        if e.msg != WM_LBUTTONDBLCLK && e.time.wrapping_sub(click.time) > unsafe { GetDoubleClickTime() } {
            return false;
        }
        // 自动贴窗的第一击之后可能刚好有工具条出现在鼠标下，沿用原来的完成优先级。
        if self.tool == Tool::Select {
            return e.msg != win::CAPTION_DOWN;
        }
        let hit = w.controls.at(e.pt);
        let blank = hit == IN_PLACE && self.inline.as_ref().is_some_and(|(_, text)| text.is_empty());
        if (hit != 0 && !blank)
            || (e.msg == win::CAPTION_DOWN && (!blank || w.controls.field(IN_PLACE) != e.w as HWND))
            || !self.range.contains(e.pt)
            || !self.projection.viewport.contains(e.pt)
            || self.active_handle(e.pt).is_some()
            || self.long.is_some() && settings::keys::down(VK_SPACE)
        {
            return false;
        }
        // 只撤回本次双击第一下产生的点、序号或擦除，保留此前的标注及撤销/重做历史。
        if let Some(before) = click.before {
            if doc.revision != before.revision + 1 {
                return false;
            }
            self.doc = Some(before);
        }
        true
    }

    fn document_for_mark(&mut self) -> &mut Document {
        let doc = self.doc.as_mut().unwrap();
        if let Some(click) = &mut self.first_click {
            // 仅点按需要暂存，原图像素和已有标注通过 Arc 共享。
            click.before = Some(doc.clone());
        }
        doc
    }

    pub(super) fn filter(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<bool> {
        if self.busy {
            return Ok(true);
        }
        if matches!(e.msg, WM_MOUSEMOVE | WM_LBUTTONDOWN | WM_LBUTTONUP | WM_LBUTTONDBLCLK | WM_MOUSEWHEEL) {
            self.track_pointer(e.pt, w.scale);
        }
        if self.cancel_ocr.is_some() {
            if matches!(e.msg, WM_KEYDOWN | WM_CLOSE) && (e.msg == WM_CLOSE || e.w as u16 == VK_ESCAPE) {
                if let Some(cancel) = self.cancel_ocr.take() {
                    cancel.store(true, Ordering::Relaxed)
                }
                w.repaint();
                return Ok(true);
            }
            return Ok(!(e.msg == WM_MOUSEMOVE
                || e.msg == WM_LBUTTONUP
                || e.msg == WM_LBUTTONDOWN && w.controls.at(e.pt) == STOP));
        }
        if self.menu != 0 {
            let rows = self.menu_rows();
            if e.msg == WM_KEYDOWN {
                let n = rows.len().max(1);
                match e.w as u16 {
                    VK_ESCAPE => self.menu = 0,
                    VK_DOWN => self.menu_focus = (self.menu_focus + 1) % n,
                    VK_UP => self.menu_focus = (self.menu_focus + n - 1) % n,
                    VK_RETURN | VK_SPACE => {
                        if let Some((id, _, _, _)) = rows.get(self.menu_focus) {
                            self.menu = 0;
                            self.act(w, *id, e, app)?
                        }
                    }
                    _ => {}
                }
                w.repaint();
                return Ok(true);
            }
            if matches!(e.msg, WM_LBUTTONDOWN | WM_LBUTTONDBLCLK | WM_RBUTTONDOWN) {
                let hit = w.controls.at(e.pt);
                if hit != self.menu && !rows.iter().any(|v| v.0 == hit) {
                    // 效果菜单旁的打码属性可直接操作，点画布仍只收起菜单。
                    let mosaic_control = matches!(self.menu, EFFECT_DOWN | MOSAIC_STYLES)
                        && matches!(hit, BRUSH | BOX | DIAMETER | MOSAIC_STYLES);
                    self.menu = 0;
                    w.repaint();
                    if !mosaic_control || e.msg == WM_RBUTTONDOWN {
                        self.ignore_up = e.msg != WM_RBUTTONDOWN;
                        return Ok(true);
                    }
                }
            }
        }
        if self.ignore_up && e.msg == WM_LBUTTONUP {
            self.ignore_up = false;
            return Ok(true);
        }
        if self.first_click.as_ref().is_some_and(|click| click.interrupted(e, self.mouse_down)) {
            self.first_click = None;
        }
        if matches!(e.msg, WM_LBUTTONDOWN | WM_LBUTTONDBLCLK | win::CAPTION_DOWN)
            && self.take_double_click(w, e)
        {
            self.finish(w, DONE, app)?;
            return Ok(true);
        }
        if matches!(e.msg, WM_LBUTTONDOWN | WM_LBUTTONDBLCLK) {
            self.notice = None;
            let hit = w.controls.at(e.pt);
            if hit != IN_PLACE && self.inline.is_some() {
                self.end_text(w, true)
            }
            if hit == MOVE_BAR {
                let b = w.controls.rect(MOVE_BAR);
                self.bar_drag =
                    Some(e.pt.shift(-b.x + (3. * self.dpi) as i32, -b.y + (3. * self.dpi) as i32));
                win::mouse_capture(w.hwnd, true);
                return Ok(true);
            }
            if size_id(hit) {
                w.controls.pressed = hit;
                w.controls.focus = hit;
                win::mouse_capture(w.hwnd, true);
                self.slider(&w.controls, hit, e.pt, None);
                w.repaint();
                return Ok(true);
            }
            if hit == MINI_MAP {
                w.controls.pressed = hit;
                win::mouse_capture(w.hwnd, true);
                self.map_at(w, e.pt);
                return Ok(true);
            }
            if hit == 0 {
                w.focus()
            }
        }
        if e.msg == WM_MOUSEMOVE || e.msg == WM_LBUTTONUP {
            if let Some(offset) = self.bar_drag {
                self.mode_at = Some(e.pt.shift(-offset.x, -offset.y));
                if e.msg == WM_LBUTTONUP {
                    self.bar_drag = None;
                    win::mouse_capture(w.hwnd, false)
                }
                w.repaint();
                return Ok(true);
            }
            let id = w.controls.pressed;
            if size_id(id) || id == MINI_MAP {
                if id == MINI_MAP {
                    self.map_at(w, e.pt)
                } else {
                    self.slider(&w.controls, id, e.pt, None)
                }
                if e.msg == WM_LBUTTONUP {
                    self.commit_slider(id);
                    w.controls.pressed = 0;
                    win::mouse_capture(w.hwnd, false);
                }
                w.repaint();
                return Ok(true);
            }
        }
        if let Some(view) = &mut self.long {
            if view.editing.is_some() && view.filter_dialog(w, e, self.doc.as_mut().unwrap())? {
                return Ok(true);
            }
        }
        Ok(false)
    }
    fn slider(&mut self, u: &Controls, id: u32, p: Point, direction: Option<i32>) {
        let value = |old: i32, min: i32, max: i32| {
            if let Some(step) = direction {
                (old + step).clamp(min, max)
            } else {
                u.slider_value(id, p, min, max)
            }
        };
        let style = &mut self.style;
        match id {
            RADIUS => self.frame.radius = value(self.frame.radius, 0, 48),
            WIDTH if matches!(self.tool, Tool::Rectangle | Tool::Ellipse) => {
                style.shape = value(style.shape, 1, 32)
            }
            WIDTH => style.stroke = value(style.stroke, 1, 32),
            DIAMETER => {
                style.mosaic = Mosaic::Brush;
                style.brush = value(style.brush, 1, 128)
            }
            SIZE => style.text_size = value(style.text_size, 12, 96),
            WM_SIZE_SLIDE => {
                let n = value(style.watermark.font_size.max(11), 11, 96);
                style.watermark.font_size = if n == 11 { 0 } else { n }
            }
            DENSITY => style.watermark.density = value(style.watermark.density, 1, 5),
            ANGLE => style.watermark.angle = value(style.watermark.angle, -90, 90),
            TRANSPARENCY => style.watermark.transparency = value(style.watermark.transparency, 0, 100),
            _ => {}
        }
        if self.tool == Tool::Watermark {
            self.preview_stamp(u)
        }
    }
    fn commit_slider(&mut self, id: u32) {
        if id == RADIUS && self.long.is_some() {
            if let Some(doc) = self.doc.as_mut() {
                doc.set_frame(self.frame)
            }
        }
        if (WM_SIZE_SLIDE..=TRANSPARENCY).contains(&id) {
            self.commit_stamp()
        }
    }
    fn preview_stamp(&mut self, u: &Controls) {
        let Some(doc) = &self.doc else { return };
        let old = self.stamp.as_ref().or_else(|| doc.watermark());
        let text = u
            .input(WM_TEXT)
            .or_else(|| old.map(|s| s.text.clone()))
            .unwrap_or_default()
            .replace(['\r', '\n'], " ");
        self.stamp = Some(Stamp {
            text,
            color: old.map_or(self.style.ink, |v| v.color),
            style: self.style.watermark.clone(),
            frame: doc.size(),
        })
    }
    fn commit_stamp(&mut self) {
        if let (Some(stamp), Some(doc)) = (self.stamp.take(), self.doc.as_mut()) {
            doc.set_watermark(stamp)
        }
    }
    fn end_text(&mut self, w: &mut Window, accept: bool) {
        if let Some((p, text)) = self.inline.take() {
            if accept {
                let mut s = Stroke::new(Tool::Text, p, &self.style, false);
                s.text = w.controls.input(IN_PLACE).unwrap_or(text).replace("\r\n", "\n");
                if let Some(doc) = self.doc.as_mut() {
                    doc.commit(s)
                }
            }
            w.controls.remove_edit(IN_PLACE);
            w.focus();
            w.repaint()
        }
    }
    pub(super) fn settle(&mut self, w: &mut Window) {
        self.end_text(w, true);
        self.commit_stamp();
        if let (Some(gesture), Some(doc)) = (self.gesture.take(), self.doc.as_mut()) {
            doc.commit(gesture)
        }
    }
    fn use_tool(&mut self, w: &mut Window, tool: Tool, toggle: bool) {
        self.settle(w);
        self.tool = if toggle && self.tool == tool { Tool::Select } else { tool };
        match tool {
            Tool::Rectangle | Tool::Ellipse => self.shape = tool,
            Tool::Number | Tool::Text => self.mark = tool,
            Tool::Mosaic | Tool::Highlight | Tool::Watermark | Tool::Erase => self.effect = tool,
            _ => {}
        }
        if self.tool == Tool::Watermark {
            if let Some(mark) = self.doc.as_ref().and_then(Document::watermark) {
                self.style.watermark = mark.style.clone()
            }
            w.controls.focus_field(WM_TEXT);
        }
        if let Some(v) = &mut self.long {
            v.reset_selection()
        }
        self.erase = None;
        self.erase_press = None;
        w.focus();
        w.repaint()
    }
    fn undo(&mut self, w: &mut Window, redo: bool) {
        self.end_text(w, true);
        self.commit_stamp();
        if let Some(d) = &mut self.doc {
            if redo {
                d.redo()
            } else {
                d.undo()
            }
            if let Some(v) = &mut self.long {
                self.frame = d.frame();
                v.reset_selection()
            }
            if let Some(stamp) = d.watermark() {
                self.style.watermark = stamp.style.clone()
            }
            w.controls.set_text(WM_TEXT, d.watermark().map(|s| s.text.as_str()).unwrap_or(""));
            self.erase = None;
            self.gesture = None;
            w.repaint();
        }
    }
    fn menu(&mut self, w: &Window, id: u32) {
        self.menu = if self.menu == id { 0 } else { id };
        self.menu_focus = 0;
        if self.menu == SHARE {
            self.client_available = crate::share::availability()
        }
        if let Some(i) = self.menu_rows().iter().position(|v| v.3) {
            self.menu_focus = i
        }
        w.repaint()
    }
    fn apply_color(&mut self, u: &Controls, color: u32) {
        if self.tool == Tool::Watermark {
            self.preview_stamp(u);
            if let Some(s) = self.stamp.as_mut() {
                s.color = color
            }
            self.commit_stamp()
        } else {
            self.style.ink = color
        }
    }
    fn act(&mut self, w: &mut Window, id: u32, e: Event, app: &mut App) -> Result<()> {
        if matches!(id, OPTIONS | MARK_DOWN | EFFECT_DOWN | SHARE | MOSAIC_STYLES) {
            self.menu(w, id);
            return Ok(());
        }
        self.menu = 0;
        self.first_click = None;
        w.repaint();
        if let Some(style) = bars::mosaic_choice(id) {
            self.style.mosaic_style = style;
            return Ok(());
        }
        match id {
            SHOT => self.switch_mode(w, Mode::Screenshot, app)?,
            RECORD => self.switch_mode(w, Mode::Recording, app)?,
            LONG => self.switch_mode(w, Mode::Long, app)?,
            HIDE => {
                if let Some(bg) = &mut self.frozen {
                    if let Some(lease) = &mut bg.lease {
                        let hide = !lease.hidden;
                        lease.set(hide);
                        ensure!(lease.hidden == hide, "无法隐藏或还原当前窗口，请检查窗口状态。");
                        bg.redraw = true;
                        w.hide();
                        win::timer(w.hwnd, 4, 235)
                    }
                }
            }
            SHADOW => {
                self.frame.shadow ^= true;
                self.commit_slider(RADIUS)
            }
            SHAPE => self.use_tool(w, self.shape, true),
            RECT => self.use_tool(w, Tool::Rectangle, false),
            ELLIPSE => self.use_tool(w, Tool::Ellipse, false),
            FILL => self.filled ^= true,
            ARROW => self.use_tool(w, Tool::Arrow, true),
            PEN => self.use_tool(w, Tool::Pen, true),
            EFFECT => {
                if self.tool == Tool::Erase {
                    self.use_tool(w, Tool::Mosaic, false)
                } else {
                    self.use_tool(w, self.effect, true)
                }
            }
            MARK => self.use_tool(w, self.mark, true),
            NUMBER => self.use_tool(w, Tool::Number, false),
            TEXT => self.use_tool(w, Tool::Text, false),
            NUMBERS => self.style.numbers = Numbers::Decimal,
            LETTERS => self.style.numbers = Numbers::Alphabetic,
            MOSAIC => self.use_tool(w, Tool::Mosaic, false),
            HIGHLIGHT => self.use_tool(w, Tool::Highlight, false),
            ERASER => {
                if self.tool == Tool::Erase {
                    self.use_tool(w, Tool::Mosaic, false)
                } else {
                    self.use_tool(w, Tool::Erase, false)
                }
            }
            BRUSH => self.style.mosaic = Mosaic::Brush,
            BOX => self.style.mosaic = Mosaic::Rectangle,
            WATERMARK => self.use_tool(w, Tool::Watermark, false),
            STAMP_CLEAR => {
                w.controls.set_text(WM_TEXT, "");
                self.preview_stamp(&w.controls);
                self.commit_stamp()
            }
            WM_RESET => {
                self.style.watermark = Default::default();
                self.preview_stamp(&w.controls);
                self.commit_stamp()
            }
            160..=167 => self.apply_color(&w.controls, COLORS[(id - COLOR) as usize]),
            CUSTOM => {
                let ink = self
                    .stamp
                    .as_ref()
                    .or_else(|| self.doc.as_ref().and_then(Document::watermark))
                    .filter(|_| self.tool == Tool::Watermark)
                    .map_or(self.style.ink, |v| v.color);
                if let Some(color) = shell::color(w.hwnd, ink, &mut w.controls.custom_colors) {
                    self.apply_color(&w.controls, color)
                }
            }
            RESELECT => self.reset(w),
            SELECT => self.use_tool(w, Tool::Select, false),
            UNDO | REDO => self.undo(w, id == REDO),
            CANCEL => self.exit(w),
            EXTRACT | TRANSLATE | DONE | PIN | SAVE | 170..=174 => self.finish(w, id, app)?,
            PRIVACY | AUTO_MASK => self.recognize(w, app, id == AUTO_MASK)?,
            STOP => {
                if let Some(cancel) = self.cancel_ocr.take() {
                    cancel.store(true, Ordering::Relaxed)
                }
            }
            RULES => app.rules(w.hwnd)?,
            _ => self.long_action(w, id, e, app)?,
        }
        Ok(())
    }

    fn active_handle(&self, p: Point) -> Option<(i32, i32)> {
        if self.long.is_some() || self.doc.is_none() {
            return None;
        }
        handles(self.range)
            .into_iter()
            .filter(|(_, _, q)| q.distance(p) <= 6. * self.dpi)
            .min_by_key(|(_, _, q)| (q.distance(p) * 100.) as i32)
            .map(|(dx, dy, _)| (dx, dy))
    }
    fn update_adjustment(&mut self, p: Point, commit: bool) -> Result<()> {
        let (Some(drag), Some(bg)) = (&self.adjust, &self.frozen) else { return Ok(()) };
        let (dx, dy) = (p.x - drag.start.x, p.y - drag.start.y);
        let limit = bg.shot.size();
        let r = drag.base;
        let moving = drag.dx == 0 && drag.dy == 0;
        let next = if moving {
            r.shift(dx, dy).fitted(limit)
        } else {
            let l = if drag.dx < 0 { (r.x + dx).clamp(0, r.right() - 1) } else { r.x };
            let t = if drag.dy < 0 { (r.y + dy).clamp(0, r.bottom() - 1) } else { r.y };
            let x = if drag.dx > 0 { (r.right() + dx).clamp(l + 1, limit.w) } else { r.right() };
            let y = if drag.dy > 0 { (r.bottom() + dy).clamp(t + 1, limit.h) } else { r.bottom() };
            Rect::edges(l, t, x, y)
        };
        if commit {
            self.commit_range(r, next, moving)?;
            self.adjust = None;
        } else {
            self.range = next;
        }
        Ok(())
    }

    /// 键盘和鼠标共用同一次换图。整体平移时，普通标注随选区移动，隐私遮盖仍对准原始像素。
    fn commit_range(&mut self, base: Rect, next: Rect, moving: bool) -> Result<()> {
        let (Some(bg), Some(doc)) = (&self.frozen, &mut self.doc) else { return Ok(()) };
        if next != base {
            let page = Page::region(bg.shot.clone(), next)?;
            doc.reframe(page, Point::new(base.x - next.x, base.y - next.y), moving);
            self.target = Some(Target::area(next.shift(bg.windows.desktop.x, bg.windows.desktop.y)));
            self.projection = Projection { origin: next.top_left(), zoom: 1., viewport: next };
            let display = bg.windows.displays.at(bg.global(next.center()));
            if bg.lease.is_some() && self.screen != bg.local(display) {
                self.dpi = win::dpi_at(display.center());
            }
            self.screen = bg.local(display);
            self.erase = None;
        }
        self.range = next;
        Ok(())
    }

    fn nudge(&mut self, w: &mut Window, vk: u16) -> Result<()> {
        let Some(bg) = &self.frozen else { return Ok(()) };
        let field = w.controls.field(w.controls.focus);
        if self.mode != Mode::Screenshot
            || self.mouse_down
            || self.bar_drag.is_some()
            || w.controls.pressed != 0
            || bg.redraw
            || !field.is_null() && unsafe { GetFocus() } == field
        {
            return Ok(());
        }
        let selected = self.doc.is_some();
        let (dx, dy) = match vk {
            VK_W | VK_A | VK_S | VK_D if !selected => return Ok(()),
            VK_LEFT | VK_A => (-1, 0),
            VK_RIGHT | VK_D => (1, 0),
            VK_UP | VK_W => (0, -1),
            VK_DOWN | VK_S => (0, 1),
            _ => return Ok(()),
        };
        if selected {
            let next = self.range.shift(dx, dy).fitted(bg.shot.size());
            self.first_click = None;
            if next != self.range {
                self.commit_range(self.range, next, true)?;
                w.repaint();
            }
        } else if self.prefs.loupe {
            let p = self.pointer.shift(dx, dy);
            let screen = bg.global(p);
            if !bg.shot.size().contains(p) || !bg.windows.displays.0.iter().any(|d| d.contains(screen)) {
                return Ok(());
            }
            // 真实选区同步移动系统指针，避免下一次点击跳回原位。合成快照不触碰用户鼠标。
            if bg.lease.is_some() {
                if win::foreground() != w.hwnd {
                    return Ok(());
                }
                ensure!(unsafe { SetCursorPos(screen.x, screen.y) } != 0, "无法移动取色指针");
            }
            // 连续按键时，复制和框选不能等到下一条鼠标消息才使用新坐标。
            self.track_pointer(p, w.scale);
            w.controls.mouse = p;
            if let Some(bg) = &mut self.frozen {
                bg.update(p, 0, self.mode);
            }
            w.repaint();
        }
        Ok(())
    }
    fn pointer_down(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()> {
        let p = e.pt;
        let double = e.msg == WM_LBUTTONDBLCLK;
        self.first_click = None;
        if self.doc.is_none() {
            if let Some(bg) = &mut self.frozen {
                bg.update(p, 0, self.mode);
                bg.drag = Some((bg.global(p), bg.hover));
                self.first_click = Some(CanvasClick::new(e));
            }
        } else {
            let hit = self.active_handle(p);
            if let Some((dx, dy)) = hit {
                self.adjust = Some(Adjust { base: self.range, start: p, dx, dy })
            } else if self.long_pointer_down(w, e, app)? {
                return Ok(());
            } else if self.range.contains(p) && self.projection.viewport.contains(p) {
                if double && self.tool == Tool::Select && self.prefs.double_click {
                    return self.finish(w, DONE, app);
                }
                if self.prefs.double_click && self.tool != Tool::Select {
                    self.first_click = Some(CanvasClick::new(e));
                }
                let point = self.projection.to_image(p);
                let erase_tolerance = self.erase_tolerance();
                let doc = self.doc.as_mut().unwrap();
                match self.tool {
                    Tool::Select if self.frozen.is_some() => {
                        self.adjust = Some(Adjust { base: self.range, start: p, dx: 0, dy: 0 })
                    }
                    Tool::Select => return Ok(()),
                    Tool::Erase => {
                        self.erase = doc.hit(point, true, erase_tolerance);
                        self.erase_press = self.erase
                    }
                    Tool::Text => {
                        self.inline = Some((point, String::new()));
                        w.controls.focus_field(IN_PLACE);
                        w.repaint();
                        return Ok(());
                    }
                    Tool::Watermark => {
                        self.commit_stamp();
                        return Ok(());
                    }
                    Tool::Number => {
                        let mut s = Stroke::new(Tool::Number, point, &self.style, false);
                        s.text = doc.next_number(s.style);
                        self.document_for_mark().commit(s)
                    }
                    _ => self.gesture = Some(Stroke::new(self.tool, point, &self.style, self.filled)),
                }
            } else {
                return Ok(());
            }
        }
        self.mouse_down = true;
        win::mouse_capture(w.hwnd, true);
        w.repaint();
        Ok(())
    }
    fn erase_tolerance(&self) -> i32 {
        (1. / self.projection.zoom).ceil() as i32 - 1
    }
    fn pointer_move(&mut self, w: &mut Window, e: Event) -> Result<()> {
        let p = e.pt;
        let hot = w.controls.at(p);
        let tip = self.tip.map_or(0, |v| v.0);
        if hot != tip {
            self.tip = (hot != 0 && hot != BLOCK).then(Instant::now).map(|now| (hot, now));
            if self.tip.is_some() {
                win::timer(w.hwnd, 9, 510)
            }
        }
        if self.adjust.is_some() {
            self.update_adjustment(p, false)?
        } else if let Some(stroke) = self.gesture.as_mut() {
            let r = self.doc.as_ref().unwrap().size();
            let point = self.projection.to_image(p).limit(Rect::size((r.w - 1).max(0), (r.h - 1).max(0)));
            stroke.extend(point);
        } else if self.long_pointer_move(w, p, false)? {
        } else if self.tool == Tool::Erase {
            self.erase = self
                .doc
                .as_ref()
                .and_then(|d| d.hit(self.projection.to_image(p), true, self.erase_tolerance()));
        } else if self.doc.is_none() {
            if let Some(bg) = &mut self.frozen {
                bg.update(p, 0, self.mode)
            }
        }
        if hot == 0 {
            let kind = if let Some((dx, dy)) = self.active_handle(p) {
                if dx == 0 {
                    IDC_SIZENS
                } else if dy == 0 {
                    IDC_SIZEWE
                } else if dx == dy {
                    IDC_SIZENWSE
                } else {
                    IDC_SIZENESW
                }
            } else if self.doc.is_none() {
                IDC_CROSS
            } else if !self.range.contains(p) {
                IDC_ARROW
            } else {
                match self.tool {
                    Tool::Select => IDC_SIZEALL,
                    Tool::Text => IDC_IBEAM,
                    Tool::Erase => IDC_HAND,
                    _ => IDC_CROSS,
                }
            };
            win::set_cursor(w.hwnd, kind)
        }
        w.repaint();
        Ok(())
    }
    fn pointer_up(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()> {
        self.mouse_down = false;
        win::mouse_capture(w.hwnd, false);
        let p = e.pt;
        if self.adjust.is_some() {
            self.update_adjustment(p, true)?
        } else if self.long_pointer_move(w, p, true)? {
        } else if let Some(mut stroke) = self.gesture.take() {
            if self.range.contains(p) {
                stroke.extend(self.projection.to_image(p))
            }
            if stroke.valid() {
                self.document_for_mark().commit(stroke)
            }
        } else if let Some(hit) = self.erase_press.take() {
            let tolerance = self.erase_tolerance();
            let doc = self.doc.as_mut().unwrap();
            if doc.hit(self.projection.to_image(p), true, tolerance) == Some(hit) {
                self.document_for_mark().erase(hit)
            }
            self.erase = None
        } else if let Some(bg) = &mut self.frozen {
            let drag = bg.drag_area(p, self.mode);
            if let Some((anchor, locked)) = bg.drag.take() {
                let delta = bg.global(p);
                if let Some(r) = drag {
                    self.first_click = None;
                    self.accept(w, Target::area(r), app)?;
                } else if (delta.x - anchor.x).abs() < 5 && (delta.y - anchor.y).abs() < 5 {
                    if self.mode != Mode::Screenshot {
                        bg.update(p, 0, self.mode)
                    }
                    let choice = if self.mode == Mode::Screenshot { locked } else { bg.hover };
                    self.accept(w, choice, app)?;
                } else {
                    self.first_click = None;
                    bg.update(p, 0, self.mode)
                }
            }
        }
        w.repaint();
        Ok(())
    }
    fn key_press(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()> {
        let vk = e.w as u16;
        if self.inline.is_some() {
            if vk == VK_ESCAPE {
                self.end_text(w, false)
            }
            return Ok(());
        }
        if self.long_key(w, e, app)? {
            return Ok(());
        }
        if matches!(vk, VK_LEFT | VK_RIGHT)
            && size_id(w.controls.focus)
            && !w.controls.rect(w.controls.focus).empty()
        {
            let id = w.controls.focus;
            self.slider(&w.controls, id, self.pointer, Some(if vk == VK_LEFT { -1 } else { 1 }));
            self.commit_slider(id);
            w.repaint();
            return Ok(());
        }
        if matches!(vk, VK_SHIFT | VK_RSHIFT | VK_LSHIFT) && self.doc.is_none() {
            if let Some(bg) = &mut self.frozen {
                bg.held = true;
                bg.update(self.pointer, 0, self.mode);
                w.repaint()
            }
            return Ok(());
        }
        if vk == VK_DOWN && matches!(w.controls.focus, MARK | EFFECT | SHARE | OPTIONS | MOSAIC_STYLES) {
            self.menu(
                w,
                match w.controls.focus {
                    MARK => MARK_DOWN,
                    EFFECT => EFFECT_DOWN,
                    id => id,
                },
            );
            return Ok(());
        }
        if let Some(bg) = &self.frozen {
            if self.prefs.loupe
                && Key::parse(&self.prefs.color_key, true) == Some(Key { mods: e.mods, vk: e.w as u32 })
                && bg.shot.size().contains(self.pointer)
            {
                let color = bg.shot.color(self.pointer.x, self.pointer.y);
                let value = format!("#{:06X}\r\nrgb({})", color & 0xffffff, loupe::rgb(color));
                let h = w.hwnd;
                app.submit_clip(
                    h,
                    move || Ok(Content::text(&value)),
                    move |app, r| {
                        app.with::<Editor, _>(h, |panel, w, _| {
                            panel.set_message(
                                w,
                                match r {
                                    Ok(()) => "色值已复制".into(),
                                    Err(e) => e.to_string(),
                                },
                            )
                        });
                    },
                );
                return Ok(());
            }
        }
        match vk {
            VK_ESCAPE => self.exit(w),
            VK_RETURN if self.doc.is_none() => {
                if let Some(bg) = &mut self.frozen {
                    bg.drag = None;
                    let display = bg.windows.displays.at(bg.global(self.pointer));
                    self.accept(w, Target::display(display), app)?
                }
            }
            VK_RETURN => self.finish(w, DONE, app)?,
            VK_C | VK_S if e.ctrl() && self.doc.is_some() => {
                self.finish(w, if vk == VK_S { SAVE } else { DONE }, app)?
            }
            VK_Z if e.ctrl() => self.undo(w, false),
            VK_Y if e.ctrl() && self.long.is_some() => self.undo(w, true),
            // 保留已有的自定义取色键及组合键，单次按键只执行一个动作。
            _ if e.mods == 0 => self.nudge(w, vk)?,
            _ => {}
        }
        Ok(())
    }
    fn recapture(&mut self, w: &mut Window, app: &App) -> Result<()> {
        win::cancel_timer(w.hwnd, 4);
        if let Some(bg) = &mut self.frozen {
            if !bg.redraw {
                return Ok(());
            }
            bg.redraw = false;
            win::flush();
            let changed = bg.lease.as_mut().is_some_and(WindowLease::confirm);
            let snapshot = Snapshot::read();
            if snapshot.desktop != bg.windows.desktop {
                w.close();
                bail!("显示器布局已改变，请重新截图。")
            }
            let shot = app.capture_pixels(snapshot.desktop);
            w.show();
            bg.shot = shot?;
            bg.windows = snapshot;
            bg.snap = Snap::default();
            bg.update(self.pointer, 0, self.mode);
            if let Some(d) = &mut self.doc {
                d.reframe(Page::region(bg.shot.clone(), self.range)?, Point::default(), false)
            }
            w.repaint();
            ensure!(changed, "当前窗口未响应隐藏或还原操作。");
        }
        Ok(())
    }
    pub(super) fn handle(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()> {
        match e.msg {
            win::ACTION => self.act(w, e.id(), e, app)?,
            WM_CLOSE => self.exit(w),
            WM_MOUSEMOVE => self.pointer_move(w, e)?,
            WM_LBUTTONDOWN | WM_LBUTTONDBLCLK => self.pointer_down(w, e, app)?,
            WM_LBUTTONUP => self.pointer_up(w, e, app)?,
            WM_MBUTTONDOWN if self.long.is_some() => {
                self.long_pointer_down(w, e, app)?;
            }
            WM_MBUTTONUP if self.long.is_some() => {
                self.long_pointer_move(w, e.pt, true)?;
            }
            WM_RBUTTONDOWN => {
                if self.inline.is_some() {
                    self.end_text(w, false)
                } else if self.tool != Tool::Select {
                    self.use_tool(w, Tool::Select, false)
                } else {
                    self.exit(w)
                }
            }
            WM_KEYDOWN | WM_SYSKEYDOWN => self.key_press(w, e, app)?,
            WM_KEYUP | WM_SYSKEYUP => {
                if matches!(e.w as u16, VK_SHIFT | VK_RSHIFT | VK_LSHIFT) {
                    if let Some(bg) = &mut self.frozen {
                        bg.held = false;
                        bg.update(self.pointer, 0, self.mode);
                        w.repaint()
                    }
                }
            }
            WM_MOUSEWHEEL => {
                if self.long.is_some() {
                    self.long_wheel(w, e, app)
                } else if let Some(bg) = &mut self.frozen {
                    if self.doc.is_none() && bg.drag.is_none() && bg.held {
                        bg.update(self.pointer, e.wheel(), self.mode);
                        w.repaint()
                    }
                }
            }
            win::EDIT_KEY => {
                let key = e.l as u16;
                if e.id() == IN_PLACE {
                    self.end_text(w, key != VK_ESCAPE)
                }
                if e.id() == WM_TEXT {
                    self.commit_stamp();
                    w.focus();
                    w.repaint()
                }
            }
            WM_COMMAND if (e.w >> 16) as u32 == EN_CHANGE => match e.w as u16 as u32 {
                WM_TEXT if self.tool == Tool::Watermark => {
                    self.preview_stamp(&w.controls);
                    w.repaint()
                }
                IN_PLACE => {
                    if let Some((_, s)) = &mut self.inline {
                        if let Some(value) = w.controls.input(IN_PLACE) {
                            *s = value;
                            w.repaint()
                        }
                    }
                }
                _ => {}
            },
            WM_TIMER => match e.w {
                4 => self.recapture(w, app)?,
                8 => {
                    self.notice = None;
                    win::cancel_timer(w.hwnd, 8);
                    w.repaint()
                }
                9 => {
                    win::cancel_timer(w.hwnd, 9);
                    w.repaint()
                }
                _ => {}
            },
            WM_CAPTURECHANGED | WM_CANCELMODE => {
                if let Some(adjust) = self.adjust.take() {
                    self.range = adjust.base
                }
                if let Some(bg) = &mut self.frozen {
                    bg.drag = None
                }
                self.gesture = None;
                self.erase_press = None;
                self.bar_drag = None;
                self.mouse_down = false;
                w.repaint()
            }
            WM_DPICHANGED if self.long.is_some() => {
                self.dpi = w.scale;
                w.repaint()
            }
            WM_DISPLAYCHANGE if self.frozen.is_some() => {
                w.close();
                app.balloon("截图", "显示器布局已改变，请重新截图。")
            }
            _ => {}
        }
        Ok(())
    }
}
