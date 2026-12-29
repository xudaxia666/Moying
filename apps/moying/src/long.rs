//! 长截图的取帧、窗口遮挡校验、自动滚轮、接缝预览与可回到原窗口的编辑会话。
use crate::{
    app::App,
    editor::{icons::icon, id::*, Editor},
    panels::{Modal, Panel},
    share,
};
use anyhow::{bail, ensure, Context, Result};
use capture::{
    scroll::{self, Axis, FrameState, Scroll},
    Displays, Grabber, WindowLease,
};
use document::Page;
use library::Archive;
use platform::{shell, Pixels, Point, Rect};
use std::{
    ptr::null_mut,
    sync::mpsc::{self, Sender},
    time::{Duration, Instant},
};
use ui::{
    widgets::{Controls, EditOptions},
    window::{self as win, Event, Window},
    *,
};
use windows_sys::Win32::{
    Foundation::*,
    Graphics::Gdi::*,
    UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
};

const VERTICAL: u32 = 10;
const HORIZONTAL: u32 = 11;
const DRIVE: u32 = 12;
const ADJUST: u32 = 14;
const POLL: usize = 1;
const ACTION_DELAY: u32 = 75;

struct Wheel {
    leaf: HWND,
    root: HWND,
    pid: u32,
    at: Point,
}
fn pid(h: HWND) -> u32 {
    let mut n = 0;
    unsafe {
        GetWindowThreadProcessId(h, &mut n);
    }
    n
}
impl Wheel {
    fn pick(rect: Rect) -> Option<Self> {
        unsafe {
            let at = rect.center();
            let leaf = WindowFromPoint(platform::geometry::native(at));
            let root = GetAncestor(leaf, GA_ROOT);
            let proc = pid(leaf);
            if leaf.is_null()
                || root.is_null()
                || proc == 0
                || proc == std::process::id()
                || proc != pid(root)
                || !win::visible(root)
            {
                return None;
            }
            let mut name = [0; 128];
            GetClassNameW(root, name.as_mut_ptr(), name.len() as _);
            if matches!(
                platform::string(&name).as_str(),
                "Progman" | "WorkerW" | "Shell_TrayWnd" | "Shell_SecondaryTrayWnd"
            ) {
                return None;
            }
            Some(Self { leaf, root, pid: proc, at })
        }
    }
    fn current(&self, exact: bool) -> bool {
        unsafe {
            let leaf = WindowFromPoint(platform::geometry::native(self.at));
            win::visible(self.root)
                && IsIconic(self.root) == 0
                && self.pid == pid(self.root)
                && !leaf.is_null()
                && GetAncestor(leaf, GA_ROOT) == self.root
                && (!exact || leaf == self.leaf && pid(leaf) == self.pid)
        }
    }
    fn step(&self, axis: Axis) -> bool {
        // 仅向原命中窗口投递标准滚轮，切换、遮挡或销毁后不向新目标发送。
        if !self.current(true) || i16::try_from(self.at.x).is_err() || i16::try_from(self.at.y).is_err() {
            return false;
        }
        let pos = (self.at.x as u16 as u32) | ((self.at.y as u16 as u32) << 16);
        let (msg, delta) = if axis == Axis::Vertical { (WM_MOUSEWHEEL, -120) } else { (WM_MOUSEHWHEEL, 120) };
        unsafe {
            SendMessageTimeoutW(
                self.leaf,
                msg,
                (delta << 16) as usize,
                pos as isize,
                SMTO_ABORTIFHUNG,
                180,
                &mut 0,
            ) != 0
        }
    }
}

fn bar_bounds(region: Rect) -> Rect {
    let area = win::work(region.center()).inflate(-5);
    let dpi = win::dpi_at(region.center());
    let size = Rect::size(552, 42).scaled(dpi);
    let r = size.at(region.right() - size.w, region.y).fitted(area);
    let gap = (9. * dpi) as i32;
    [
        r.at(r.x, region.bottom() + gap),
        r.at(r.x, region.y - r.h - gap),
        r.at(region.right() + gap, r.y),
        r.at(region.x - r.w - gap, r.y),
    ]
    .into_iter()
    .find(|p| area.encloses(*p))
    .unwrap_or_else(|| r.at(r.x, region.bottom() - r.h - gap).fitted(area))
}
fn set_hole(h: HWND, outer: Rect, inner: Rect) -> Result<()> {
    unsafe {
        let area = CreateRectRgn(0, 0, outer.w, outer.h);
        let hole = CreateRectRgn(
            inner.x - outer.x,
            inner.y - outer.y,
            inner.right() - outer.x,
            inner.bottom() - outer.y,
        );
        let ok = CombineRgn(area, area, hole, RGN_DIFF);
        DeleteObject(hole);
        if ok == 0 || SetWindowRgn(h, area, 1) == 0 {
            DeleteObject(area);
            bail!("无法设置长截图边框。")
        }
    }
    Ok(())
}
struct Shade;
impl Panel for Shade {
    fn draw(&mut self, c: &Canvas, _: &mut Controls, _: &App) {
        c.clear(BLACK)
    }
    fn event(&mut self, _: &mut Window, _: Event, _: &mut App) -> Result<()> {
        Ok(())
    }
}
struct Border {
    bar: HWND,
    region: Rect,
    editable: bool,
    drag: Option<(Rect, Point, i32, i32)>,
    gap: i32,
}
impl Border {
    fn place(&self, h: HWND) -> Result<()> {
        let outer = self.region.inflate(self.gap);
        win::set_bounds(h, outer);
        set_hole(h, outer, self.region)?;
        win::invalidate(h);
        Ok(())
    }
    fn grips(&self) -> [(i32, i32, Point); 8] {
        let r = self.region.inflate(self.gap / 2);
        [(-1, -1), (0, -1), (1, -1), (-1, 0), (1, 0), (-1, 1), (0, 1), (1, 1)].map(|(x, y)| {
            (
                x,
                y,
                Point::new(
                    if x == 0 {
                        r.center().x
                    } else if x < 0 {
                        r.x
                    } else {
                        r.right()
                    },
                    if y == 0 {
                        r.center().y
                    } else if y < 0 {
                        r.y
                    } else {
                        r.bottom()
                    },
                ),
            )
        })
    }
}
impl Panel for Border {
    fn draw(&mut self, c: &Canvas, _: &mut Controls, _: &App) {
        c.clear(0x303a48);
        let r = self.region.inflate(self.gap).at(0, 0);
        c.border(r, BLUE, 1.);
        c.border(r.inflate(2 - self.gap), BLUE, 2.);
        if self.editable {
            for (_, _, p) in self.grips() {
                c.dot(
                    (p.x - self.region.x + self.gap) as _,
                    (p.y - self.region.y + self.gap) as _,
                    self.gap as f32 * 0.43,
                    WHITE,
                )
            }
        }
    }
    fn event(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()> {
        if !self.editable {
            return Ok(());
        }
        let hit =
            self.grips().iter().copied().find(|(_, _, p)| p.distance(e.screen) < self.gap as f32 * 1.35);
        match e.msg {
            WM_LBUTTONDOWN => {
                let (x, y, _) = hit.unwrap_or_default();
                self.drag = Some((self.region, e.screen, x, y));
                win::mouse_capture(w.hwnd, true);
                app.with::<Scrolling, _>(self.bar, |s, w, _| {
                    s.pause(w);
                    s.resizing = true;
                });
            }
            WM_MOUSEMOVE => {
                if let Some((old, at, dx, dy)) = self.drag {
                    let limit = win::display(old.center());
                    let (x, y) = (e.screen.x - at.x, e.screen.y - at.y);
                    self.region = if dx == 0 && dy == 0 {
                        old.shift(x, y).fitted(limit)
                    } else {
                        let left = if dx < 0 { (old.x + x).clamp(limit.x, old.right() - 16) } else { old.x };
                        let top = if dy < 0 { (old.y + y).clamp(limit.y, old.bottom() - 16) } else { old.y };
                        let right = if dx > 0 {
                            (old.right() + x).clamp(left + 16, limit.right())
                        } else {
                            old.right()
                        };
                        let bottom = if dy > 0 {
                            (old.bottom() + y).clamp(top + 16, limit.bottom())
                        } else {
                            old.bottom()
                        };
                        Rect::edges(left, top, right, bottom)
                    };
                    self.place(w.hwnd)?;
                    app.with::<Scrolling, _>(self.bar, |s, _, _| {
                        let _ = set_hole(s.shade, limit, self.region);
                    });
                } else {
                    win::set_cursor(
                        w.hwnd,
                        match hit {
                            Some((0, _, _)) => IDC_SIZENS,
                            Some((_, 0, _)) => IDC_SIZEWE,
                            Some((x, y, _)) if x == y => IDC_SIZENWSE,
                            Some(_) => IDC_SIZENESW,
                            _ => IDC_SIZEALL,
                        },
                    )
                }
            }
            WM_LBUTTONUP | WM_CAPTURECHANGED if self.drag.is_some() => {
                self.drag = None;
                win::mouse_capture(w.hwnd, false);
                let border = w.hwnd;
                app.with::<Scrolling, _>(self.bar, |s, w, app| {
                    s.resizing = false;
                    if let Err(err) = s.resize(w, self.region, app) {
                        s.tell(w, &err.to_string())
                    }
                    self.region = s.region;
                    let _ = self.place(border);
                    s.schedule(w);
                });
            }
            _ => {}
        }
        Ok(())
    }
}

struct Mini {
    page: Page,
    editing: bool,
}
impl Panel for Mini {
    fn draw(&mut self, c: &Canvas, u: &mut Controls, _: &App) {
        c.clear(BAR);
        let (w, h) = (u.area.w, u.area.h);
        c.center(
            &format!(
                "{} · {} 段",
                if self.editing { "采集原图" } else { "拼接预览" },
                self.page.pieces.len()
            ),
            Rect::new(3, 2, w - 6, 24),
            12,
            WHITE,
        );
        let r = self.page.size;
        let ratio = ((w - 14) as f32 / r.w as f32).min((h - 54) as f32 / r.h as f32);
        let sz = r.scaled(ratio);
        c.transform(ratio, ((w - sz.w) / 2) as _, (27 + (h - 54 - sz.h) / 2) as _, || self.page.draw(c, r));
        c.center(&format!("{} × {}", r.w, r.h), Rect::new(3, h - 24, w - 6, 22), 12, 0xd1d5df)
    }
    fn event(&mut self, _: &mut Window, _: Event, _: &mut App) -> Result<()> {
        Ok(())
    }
}

struct PendingFrame {
    tag: u64,
    // 空闲和自动滚动只需校验指纹，不额外保留一张完整的屏幕图像。
    candidate: Option<Pixels>,
}

struct Scrolling {
    region: Rect,
    doc: Scroll,
    archive: Option<Archive>,
    _lease: Option<WindowLease>,
    restore_bar: Option<HWND>,
    shade: HWND,
    frame: HWND,
    mini: HWND,
    show_mini: bool,
    editor: HWND,
    edit_revision: u64,
    target: Option<Wheel>,
    driving: bool,
    pending: Option<PendingFrame>,
    ignored: Option<u64>,
    last: u64,
    rejected: Option<(u64, String)>,
    last_step: Option<(u64, Instant)>,
    unchanged: u32,
    wait: Instant,
    started: Instant,
    notice: Option<String>,
    moving: Option<(Point, Point)>,
    reader: Sender<(Rect, u64)>,
    in_flight: bool,
    generation: u64,
    resizing: bool,
    suspended: bool,
    can_exclude: bool,
}
impl Scrolling {
    fn tell(&mut self, w: &Window, s: &str) {
        self.notice = Some(s.into());
        win::timer(w.hwnd, 3, 2800);
        w.repaint()
    }
    fn hide_layers(&self, h: HWND) {
        for hwnd in [h, self.frame, self.shade, self.mini] {
            win::hide(hwnd)
        }
    }
    fn show_layers(&self, h: HWND) {
        win::show(self.shade, false);
        win::show(self.frame, false);
        if self.show_mini && !win::rect(self.mini).contains(self.region.center()) {
            win::show(self.mini, false)
        }
        win::show(h, false);
    }
    fn pause(&mut self, w: &Window) {
        self.driving = false;
        self.generation += 1;
        self.last_step = None;
        self.unchanged = 0;
        self.pending = None;
        win::cancel_timer(w.hwnd, POLL);
        w.repaint();
    }
    fn schedule(&self, w: &Window) {
        if !self.suspended && !self.resizing {
            win::timer(w.hwnd, POLL, if self.driving || self.pending.is_some() { ACTION_DELAY } else { 300 })
        }
    }
    fn current(&self) -> bool {
        self.target.as_ref().is_none_or(|t| t.current(false))
    }
    fn take(&mut self, w: &Window, r: Rect) -> Result<Pixels> {
        let hide = !self.can_exclude;
        if hide {
            self.hide_layers(w.hwnd)
        }
        win::flush();
        let shot = capture::read_area(r);
        if hide {
            self.show_layers(w.hwnd)
        }
        shot
    }
    fn resize(&mut self, w: &Window, region: Rect, app: &mut App) -> Result<()> {
        let display = win::display(self.region.center());
        let result = (|| -> Result<()> {
            ensure!(self.doc.count() == 1 && self.editor.is_null(), "已有拼接内容，不能更改范围。");
            ensure!(
                display.encloses(region) && region.w.min(region.h) >= 16 && region.w.max(region.h) >= 32,
                "请在同一屏幕内选择有效的范围。"
            );
            let frame = self.take(w, region)?;
            let axis = if region.h < 32 {
                Axis::Horizontal
            } else if region.w < 32 {
                Axis::Vertical
            } else {
                self.doc.axis()
            };
            let scroll = Scroll::new(frame, axis)?;
            self.doc = scroll;
            self.region = region;
            win::set_bounds(w.hwnd, bar_bounds(self.region));
            self.target = Wheel::pick(region);
            self.ignored = None;
            self.rejected = None;
            self.last = scroll::fingerprint(self.doc.tail());
            self.sync(w, app);
            Ok(())
        })();
        set_hole(self.shade, display, self.region)?;
        result
    }
    fn sync(&mut self, w: &Window, app: &mut App) {
        let can_resize = self.doc.count() == 1 && self.editor.is_null();
        app.with::<Border, _>(self.frame, |b, frame, _| {
            b.editable = can_resize;
            frame.repaint()
        });
        self.show_preview(w, app);
        w.repaint()
    }
    fn show_preview(&self, w: &Window, app: &mut App) {
        let bar = w.bounds();
        let d = w.scale;
        let r = self.region;
        let bounds = win::work(r.center()).inflate(8);
        let size =
            if self.doc.axis() == Axis::Vertical { Rect::size(148, 245) } else { Rect::size(256, 150) }
                .scaled(d);
        let gap = (14. * d) as i32;
        let x = r.right() - size.w;
        let places = [
            (r.right() + gap, r.y),
            (r.x - size.w - gap, r.y),
            (x, r.y - size.h - gap),
            (x, r.bottom() + gap),
            (bounds.right() - size.w - gap, bounds.y + gap),
            (bounds.x + gap, bounds.y + gap),
            (bounds.x + gap, bounds.bottom() - gap - size.h),
        ];
        let candidate = places.into_iter().map(|(x, y)| size.at(x, y)).find(|p| {
            bounds.encloses(*p)
                && p.intersect(bar).empty()
                && !p.contains(r.center())
                && (self.can_exclude || p.intersect(r).empty())
        });
        if self.suspended || !self.show_mini || candidate.is_none() {
            win::hide(self.mini);
            return;
        }
        let place = candidate.unwrap();
        app.with::<Mini, _>(self.mini, |m, window, _| {
            m.page = self.doc.page();
            m.editing = !self.editor.is_null();
            win::set_bounds(window.hwnd, place);
            win::show(window.hwnd, false);
            window.repaint()
        });
    }
    fn accept_frame(
        &mut self,
        frame: Pixels,
        signature: u64,
        state: FrameState,
        w: &Window,
        app: &mut App,
    ) -> Result<bool> {
        if self.ignored == Some(signature) || self.last == signature {
            return Ok(false);
        }
        if let Some((previous, why)) = &self.rejected {
            if *previous == signature {
                bail!("{why}")
            }
        }
        match self.doc.append_frame(frame, state) {
            Ok(false) if state == FrameState::Moving => Ok(false),
            Ok(changed) => {
                self.last = signature;
                self.rejected = None;
                if changed {
                    self.ignored = None;
                    self.notice = None;
                    self.sync(w, app);
                }
                Ok(changed)
            }
            Err(err) => {
                self.rejected = Some((signature, err.to_string()));
                Err(err)
            }
        }
    }
    fn auto(&mut self, w: &Window) -> Result<()> {
        if self.driving {
            self.pause(w);
            self.schedule(w);
            return Ok(());
        }
        ensure!(
            self.target.as_ref().is_some_and(|v| v.current(true)),
            "选区下的窗口无法接收滚轮，请手动滚动页面。"
        );
        self.driving = true;
        self.started = Instant::now();
        self.wait = self.started;
        self.last_step = None;
        self.unchanged = 0;
        self.pending = None;
        self.generation += 1;
        self.notice = None;
        self.schedule(w);
        Ok(())
    }
    fn on_frame(&mut self, w: &Window, app: &mut App, image: Pixels) -> Result<()> {
        if !self.current() {
            self.pending = None;
            if self.driving {
                bail!("目标窗口已切换或被遮挡，自动滚动已停止。")
            }
            return Ok(());
        }
        let tag = scroll::fingerprint(&image);
        let rejected = self.rejected.as_ref().is_some_and(|(previous, _)| *previous == tag);
        if self.pending.as_ref().is_none_or(|pending| pending.tag != tag) {
            let moving = !self.driving && tag != self.last && Some(tag) != self.ignored;
            let candidate = (moving && !rejected).then_some(image);
            let prior = self.pending.replace(PendingFrame { tag, candidate });
            if self.driving && self.wait.elapsed() > Duration::from_millis(4500) {
                bail!("画面持续变化，已停止自动滚动，请手动缓慢滚动。")
            }
            // 手动连滚可能跨过整个选区。后一帧确认画面仍在变化时，先尝试保留上一帧的可靠重叠。
            // 回到原画面时丢弃短暂变化。自动滚动仍须连续两次取到同一帧才可追加、投递下一格。
            if moving {
                if let Some(PendingFrame { tag, candidate: Some(frame) }) = prior {
                    self.accept_frame(frame, tag, FrameState::Moving, w, app)?;
                }
            }
            return Ok(());
        }
        self.pending = None;
        self.wait = Instant::now();
        if self.driving || !rejected {
            self.accept_frame(image, tag, FrameState::Stable, w, app)?;
        }
        if !self.driving {
            return Ok(());
        }
        if let Some((previous, time)) = self.last_step {
            if previous == tag {
                if time.elapsed() < Duration::from_millis(580) {
                    return Ok(());
                }
                self.unchanged += 1;
                if self.unchanged >= 3 {
                    bail!("已到页面边缘，或当前窗口未响应滚轮。")
                }
            } else {
                self.unchanged = 0
            }
        }
        ensure!(
            self.target.as_ref().is_some_and(|t| t.step(self.doc.axis())),
            "窗口未接受自动滚动，请手动滚动。"
        );
        self.last_step = Some((tag, Instant::now()));
        Ok(())
    }
    fn poll(&mut self, w: &mut Window, app: &mut App) -> Result<()> {
        if self.in_flight || self.resizing || self.suspended {
            return Ok(());
        }
        if !self.current() {
            self.pending = None;
            if self.driving {
                bail!("选区被遮挡，请先返回原窗口。")
            }
            return Ok(());
        }
        if !self.can_exclude {
            let frame = self.take(w, self.region)?;
            self.on_frame(w, app, frame)?;
            self.schedule(w);
        } else {
            self.in_flight = true;
            self.reader.send((self.region, self.generation)).context("无法读取屏幕。")?;
        }
        Ok(())
    }
    fn latest(&mut self, w: &Window, app: &mut App) -> Result<()> {
        ensure!(self.current(), "目标窗口已切换，请先返回原窗口。");
        let frame = self.take(w, self.region)?;
        ensure!(self.current(), "目标窗口已切换，已停止追加。");
        let tag = scroll::fingerprint(&frame);
        self.accept_frame(frame, tag, FrameState::Stable, w, app)?;
        Ok(())
    }
    fn edit(&mut self, w: &mut Window, app: &mut App, output: Option<u32>, capture_tail: bool) -> Result<()> {
        self.pause(w);
        if capture_tail {
            if let Err(err) = self.latest(w, app) {
                if !platform::confirm(w.hwnd, "滚动长截图", &format!("{err}\n要仅使用已经拼好的部分吗？"))
                {
                    self.schedule(w);
                    return Ok(());
                }
            }
        }
        self.suspended = true;
        self.hide_layers(w.hwnd);
        let result = (|| -> Result<()> {
            if self.editor.is_null() || !app.panels.has(self.editor) {
                self.editor = Editor::long_editor(app, self.doc.page(), w.hwnd, self.archive.clone())?;
                self.edit_revision = self.doc.revision();
            } else {
                let fresh = self.doc.revision() != self.edit_revision;
                let page = fresh.then(|| self.doc.page());
                app.with::<Editor, _>(self.editor, move |ed, view, _| {
                    if let Some(page) = page {
                        ed.doc.as_mut().unwrap().replace_long(page)?
                    }
                    view.show();
                    view.repaint();
                    Ok::<_, anyhow::Error>(())
                })
                .context("编辑器已关闭")??;
                self.edit_revision = self.doc.revision()
            }
            if let Some(id) = output {
                app.with::<Editor, _>(self.editor, |ed, view, a| {
                    if (COPY_CLIENT..COPY_CLIENT + 5).contains(&id) {
                        ed.client_available = share::availability();
                    }
                    ed.finish(view, id, a)
                })
                .context("编辑器已关闭")??;
            }
            Ok(())
        })();
        if result.is_err() {
            if !self.editor.is_null() && app.panels.has(self.editor) {
                win::show(self.editor, true)
            } else {
                self.suspended = false;
                self.show_layers(w.hwnd);
                self.schedule(w)
            }
        }
        result
    }

    fn seam(&mut self, w: &Window, app: &mut App, manual: bool) -> Result<()> {
        self.pause(w);
        let (prev, next, start, step, seam) = if manual {
            ensure!(self.current(), "目标窗口已切换，请返回原窗口。");
            let next = self.take(w, self.region)?;
            ensure!(scroll::fingerprint(&next) != self.last, "画面尚未滚动。");
            let n = self.doc.axis().length(self.region);
            let step = (n / 2).max(self.doc.start() + 1).min(n);
            (self.doc.tail().clone(), next, self.doc.start(), step, (n - step) / 2)
        } else {
            let (j, prior) = self.doc.last().context("当前没有可调整的接缝。")?;
            (prior.clone(), self.doc.tail().clone(), j.start, j.shift, j.seam)
        };
        let (view, modal) = Modal::create(
            w.hwnd,
            if manual { "墨影 · 手动拼接" } else { "墨影 · 调整最后一处接缝" },
            640,
            458,
        )?;
        self.suspended = true;
        app.panel(
            view,
            Seam {
                modal,
                prev,
                next,
                start,
                step,
                seam,
                axis: self.doc.axis(),
                manual,
                error: String::new(),
            },
            true,
        );
        Ok(())
    }
    fn action(&mut self, w: &mut Window, id: u32, app: &mut App) -> Result<()> {
        if self.suspended || self.resizing {
            return Ok(());
        }
        if id == DRIVE {
            return self.auto(w);
        }
        self.pause(w);
        match id {
            VERTICAL | HORIZONTAL => {
                if self.editor.is_null() {
                    self.doc.set_axis(if id == VERTICAL { Axis::Vertical } else { Axis::Horizontal })?;
                    self.sync(w, app);
                    self.rejected = None;
                }
            }
            OPTIONS => {
                let mut menu = shell::Menu::default();
                menu.add("追加当前画面")
                    .add("手动拼接当前画面…")
                    .choice("拼接预览", self.show_mini, true)
                    .add(if self.editor.is_null() { "取消长截图" } else { "返回编辑" });
                match menu.show(w.hwnd, w.controls.anchor(id)) {
                    Some(0) => {
                        self.ignored = None;
                        self.rejected = None;
                        self.latest(w, app)?
                    }
                    Some(1) => self.seam(w, app, true)?,
                    Some(2) => {
                        self.show_mini ^= true;
                        self.show_preview(w, app)
                    }
                    Some(3) => self.action(w, CANCEL, app)?,
                    _ => {}
                }
            }
            UNDO => {
                let ignored = self.last;
                if self.doc.undo() {
                    self.ignored = Some(ignored);
                    self.rejected = None;
                    self.last = scroll::fingerprint(self.doc.tail());
                    self.sync(w, app);
                    self.tell(w, "已撤销上一段，回滚对齐后可继续追加。")
                }
            }
            ADJUST => self.seam(w, app, false)?,
            PEN => self.edit(w, app, None, true)?,
            SAVE | DONE => self.edit(w, app, Some(id), true)?,
            SHARE => {
                let available = share::availability();
                let mut menu = shell::Menu::default();
                for (i, client) in share::CLIENTS.iter().enumerate() {
                    menu.choice(
                        format!("{}    {}", client.name, if available[i] { "打开客户端" } else { "未找到" }),
                        false,
                        available[i],
                    );
                }
                if let Some(i) = menu.show(w.hwnd, w.controls.anchor(id)) {
                    self.edit(w, app, Some(COPY_CLIENT + i as u32), true)?
                }
            }
            CANCEL => {
                if self.editor.is_null() {
                    if self.doc.count() <= 1
                        || platform::confirm(
                            w.hwnd,
                            "取消长截图",
                            "已拼接的长图尚未输出。确定丢弃这次长截图吗？",
                        )
                    {
                        w.close()
                    }
                } else {
                    self.edit(w, app, None, false)?
                }
            }
            _ => {}
        }
        if !w.closed {
            self.schedule(w)
        }
        w.repaint();
        Ok(())
    }
}
impl Panel for Scrolling {
    fn draw(&mut self, c: &Canvas, u: &mut Controls, app: &App) {
        u.native_tips = false;
        c.clear(BAR);
        let font = app.prefs.font.min(16) - 2;
        let h = u.area.h;
        let enabled = self.doc.count() == 1 && self.editor.is_null();
        let grip = Rect::new(3, 4, 30, 34);
        icon(c, grip, OPTIONS, 0xc4c7cd);
        u.tip(OPTIONS, grip, "长截图选项");
        c.center("选择方向", Rect::new(34, 0, 66, h), font, WHITE);
        for (i, (id, title)) in [(VERTICAL, "竖向"), (HORIZONTAL, "横向")].into_iter().enumerate() {
            let r = Rect::new(100 + i as i32 * 58, 3, 57, h - 6);
            let checked = (id == HORIZONTAL) == (self.doc.axis() == Axis::Horizontal);
            let a = Rect::new(r.x + 4, r.center().y - 6, 12, 12);
            c.oval(a, if checked { BLUE } else { 0x84878c }, 1.);
            if checked {
                c.oval(a.inflate(-2), BLUE, 0.)
            }
            c.center(
                title,
                Rect::new(r.x + 18, r.y, 36, r.h),
                font,
                if checked || enabled { WHITE } else { 0x888888 },
            );
            if enabled {
                u.hit(id, r)
            }
        }
        let r = Rect::new(219, 6, 84, 30);
        c.round(r, 15., if self.driving { 0xb75537 } else { 0x0099ff });
        c.center(if self.driving { "停止滚动" } else { "自动滚动" }, r, font, WHITE);
        u.hit(DRIVE, r);
        for (i, (id, glyph, tip)) in [
            (UNDO, UNDO, "撤销上一段"),
            (ADJUST, LONG, "调整最后一处接缝"),
            (PEN, PEN, "编辑长截图"),
            (SHARE, SHARE, "分享长截图"),
            (SAVE, SAVE, "保存长截图"),
            (CANCEL, CANCEL, if self.editor.is_null() { "取消长截图" } else { "返回编辑" }),
            (DONE, DONE, "完成并复制"),
        ]
        .into_iter()
        .enumerate()
        {
            let r = Rect::new(308 + 34 * i as i32, 5, 32, 32);
            let enabled = !matches!(id, UNDO | ADJUST) || self.doc.last().is_some();
            if enabled && u.hot(r) {
                c.round(r, 5., 0x44484d)
            }
            icon(
                c,
                r,
                glyph,
                if !enabled {
                    0x64676c
                } else if id == DONE {
                    0x7bdc25
                } else if id == CANCEL {
                    0xff5145
                } else {
                    0xe1e4e6
                },
            );
            if enabled {
                u.tip(id, r, tip)
            }
        }
        if let Some(text) = &self.notice {
            let r = Rect::new(33, 4, 274, h - 8);
            if !u.hot(r) {
                c.fill(r, BAR);
                c.center(text, r, 12, 0xffd584)
            }
        } else if let Some(hit) = u.hits.iter().find(|v| !v.tip.is_empty() && v.r.contains(u.mouse)) {
            let r = Rect::new(34, 3, 178, h - 6);
            c.fill(r, BAR);
            c.center(&hit.tip, r, 13, WHITE)
        }
    }
    fn before(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<bool> {
        if e.msg == WM_LBUTTONDOWN && w.controls.at(w.logical(e.pt)) == OPTIONS {
            self.moving = Some((w.bounds().top_left(), e.screen));
            win::mouse_capture(w.hwnd, true);
            return Ok(true);
        }
        if let Some((origin, p)) = self.moving {
            if e.msg == WM_MOUSEMOVE {
                if e.screen.distance(p) > 3. {
                    let r = w
                        .bounds()
                        .at(origin.x + e.screen.x - p.x, origin.y + e.screen.y - p.y)
                        .fitted(win::work(e.screen));
                    win::set_bounds(w.hwnd, r);
                    self.show_preview(w, app)
                }
                return Ok(true);
            }
            if e.msg == WM_LBUTTONUP {
                win::mouse_capture(w.hwnd, false);
                self.moving = None;
                if e.screen.distance(p) <= 3. {
                    self.action(w, OPTIONS, app)?
                }
                return Ok(true);
            }
            if e.msg == WM_CAPTURECHANGED {
                self.moving = None
            }
        }
        Ok(false)
    }
    fn event(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()> {
        let result = match e.msg {
            win::ACTION => self.action(w, e.id(), app),
            WM_CLOSE => self.action(w, CANCEL, app),
            WM_TIMER if e.w == POLL => self.poll(w, app),
            WM_TIMER if e.w == 3 => {
                self.notice = None;
                w.repaint();
                win::cancel_timer(w.hwnd, 3);
                Ok(())
            }
            WM_KEYDOWN => match e.w as u16 {
                VK_ESCAPE => self.action(w, CANCEL, app),
                VK_RETURN => self.action(w, DONE, app),
                VK_S if e.ctrl() => self.action(w, SAVE, app),
                VK_Z if e.ctrl() => self.action(w, UNDO, app),
                _ => Ok(()),
            },
            WM_DISPLAYCHANGE => {
                self.pause(w);
                self.tell(w, "显示器布局已变化，请先编辑或保存。");
                Ok(())
            }
            _ => Ok(()),
        };
        if let Err(e) = result {
            self.pause(w);
            self.schedule(w);
            self.tell(w, &e.to_string())
        }
        Ok(())
    }
    fn close(&mut self, _: &mut Window, app: &mut App) {
        for h in [self.frame, self.shade, self.mini] {
            app.close_panel(h)
        }
        if let Some(h) = self.restore_bar.take() {
            if !app.exiting && platform::valid_window(h) {
                app.restore_recorder(h)
            }
        }
    }
}

struct Seam {
    modal: Modal,
    prev: Pixels,
    next: Pixels,
    start: i32,
    step: i32,
    seam: i32,
    axis: Axis,
    manual: bool,
    error: String,
}
impl Seam {
    fn numbers(&mut self, w: &Window) -> Result<()> {
        let parse =
            |id| w.controls.input(id).unwrap_or_default().trim().parse::<i32>().context("请输入整数像素。");
        let step = parse(11)?;
        let seam = parse(12)?;
        let length = self.axis.length(self.prev.size());
        ensure!(
            (1..=length).contains(&step) && seam >= 0 && seam <= length - step && step + seam > self.start,
            "接缝超出可用范围，请调整。"
        );
        self.step = step;
        self.seam = seam;
        Ok(())
    }
    fn apply(&mut self, w: &Window, app: &mut App) -> Result<()> {
        self.numbers(w)?;
        app.with::<Scrolling, _>(self.modal.owner, |s, bar, a| {
            if self.manual {
                s.doc.join(self.next.clone(), self.step, self.seam, false)?
            } else {
                s.doc.adjust(self.step, self.seam)?
            }
            s.ignored = None;
            s.rejected = None;
            s.last = scroll::fingerprint(s.doc.tail());
            s.sync(bar, a);
            s.tell(bar, "接缝已调整。");
            Ok::<_, anyhow::Error>(())
        })
        .context("长截图窗口已关闭。")?
    }
}
impl Panel for Seam {
    fn draw(&mut self, c: &Canvas, u: &mut Controls, _: &App) {
        c.clear(PAPER);
        let (w, h) = (u.area.w, u.area.h);
        let area = Rect::new(16, 14, w - 32, h - 150);
        c.fill(area, 0x272a31);
        let horizontal = self.axis == Axis::Horizontal;
        let length = self.axis.length(self.prev.size());
        let midpoint = self.step + self.seam;
        let spread = (length / 4).max(28);
        let top = midpoint.saturating_sub(spread).max(self.start);
        let end = (midpoint + spread).min(length + self.step);
        let crop = if horizontal {
            Rect::new(top, 0, end - top, self.prev.height())
        } else {
            Rect::new(0, top, self.prev.width(), end - top)
        };
        let scale = (area.w as f32 / crop.w as f32).min(area.h as f32 / crop.h as f32);
        let x = area.center().x as f32 - (crop.x + crop.w / 2) as f32 * scale;
        let y = area.center().y as f32 - (crop.y + crop.h / 2) as f32 * scale;
        let a = if horizontal {
            Rect::new(top, 0, midpoint - top, crop.h)
        } else {
            Rect::new(0, top, crop.w, midpoint - top)
        };
        let b = if horizontal {
            Rect::new(midpoint, 0, end - midpoint, crop.h)
        } else {
            Rect::new(0, midpoint, crop.w, end - midpoint)
        };
        let src = if horizontal { b.shift(-self.step, 0) } else { b.shift(0, -self.step) };
        c.clip(area, || {
            c.transform(scale, x, y, || {
                c.image_rect(&self.prev, a, a, false, 1.);
                c.image_rect(&self.next, src, b, false, 1.);
                let line = if horizontal {
                    Rect::new(midpoint, 0, 1, crop.h)
                } else {
                    Rect::new(0, midpoint, crop.w, 1)
                };
                c.fill(line, 0xaaf7483d)
            })
        });
        for (id, label, value, x) in [
            (11, if horizontal { "新增宽度" } else { "新增高度" }, self.step, 20),
            (12, "接缝偏移", self.seam, w / 2),
        ] {
            c.label(label, Rect::new(x, h - 125, 85, 32), 14, INK);
            u.edit(
                c,
                id,
                Rect::new(x + 84, h - 125, 100, 32),
                &value.to_string(),
                14,
                EditOptions::default(),
            );
            c.label("px", Rect::new(x + 193, h - 125, 31, 32), 13, MUTED)
        }
        c.label(
            if self.error.is_empty() {
                "请核对接缝两侧是否有漏行或重复。"
            } else {
                &self.error
            },
            Rect::new(18, h - 89, w - 36, 31),
            13,
            if self.error.is_empty() { MUTED } else { RED },
        );
        u.button(c, 1, Rect::new(w - 196, h - 48, 80, 34), "取消", 14, false);
        u.button(c, 2, Rect::new(w - 102, h - 48, 84, 34), "应用", 14, true)
    }
    fn event(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()> {
        if e.msg == WM_COMMAND && (e.w >> 16) as u32 == EN_CHANGE {
            self.error = self.numbers(w).err().map(|v| v.to_string()).unwrap_or_default();
            w.repaint();
        }
        if e.msg == WM_CLOSE
            || e.msg == WM_KEYDOWN && e.w == VK_ESCAPE as usize
            || e.msg == win::ACTION && e.id() == 1
            || e.msg == win::EDIT_KEY && e.l as u16 == VK_ESCAPE
        {
            w.close()
        }
        if e.msg == win::ACTION && e.id() == 2 || e.msg == win::EDIT_KEY && e.l as u16 == VK_RETURN {
            if let Err(err) = self.apply(w, app) {
                self.error = err.to_string();
                w.repaint()
            } else {
                w.close()
            }
        }
        Ok(())
    }
    fn close(&mut self, _: &mut Window, app: &mut App) {
        app.with::<Scrolling, _>(self.modal.owner, |s, w, _| {
            s.suspended = false;
            s.schedule(w)
        });
    }
}
fn start_reader(app: &App, h: HWND) -> Sender<(Rect, u64)> {
    let (writer, rx) = mpsc::channel::<(Rect, u64)>();
    let bus = app.bus.clone();
    let hwnd = h as isize;
    std::thread::spawn(move || {
        let mut state = None;
        while let Ok((r, generation)) = rx.recv() {
            let result = (|| {
                if !matches!(state,Some((size,_)) if size==r) {
                    state = Some((r, Grabber::new(r.w, r.h)?))
                }
                state.as_mut().unwrap().1.read(r.x, r.y)
            })();
            bus.post(move |app| {
                app.with::<Scrolling, _>(hwnd as HWND, move |s, w, a| {
                    s.in_flight = false;
                    // 菜单、续截、停止、重选或切换方向都会更新代次，迟到帧不能追加或触发滚轮。
                    if s.generation != generation || s.suspended || s.resizing || s.region != r {
                        return;
                    }
                    if let Err(err) = result.and_then(|img| s.on_frame(w, a, img)) {
                        s.pause(w);
                        s.tell(w, &err.to_string());
                    }
                    s.schedule(w);
                });
            })
        }
    });
    writer
}
impl App {
    pub fn start_long(
        &mut self,
        region: Rect,
        first: Pixels,
        lease: Option<WindowLease>,
        archive: Option<Archive>,
        restore_bar: Option<HWND>,
    ) -> Result<()> {
        ensure!(Displays::get().single(region), "请在同一屏幕选择长截图。");
        let last = scroll::fingerprint(&first);
        let doc = Scroll::new(first, if region.h < 32 { Axis::Horizontal } else { Axis::Vertical })?;
        let target = Wheel::pick(region);
        let screen = win::display(region.center());
        let bar = Window::popup("墨影 · 滚动长截图", bar_bounds(region), true)?;
        bar.rounded(true);
        let floating = WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
        let mut shade = Window::create(
            "长截图选区",
            screen,
            WS_POPUP,
            floating | WS_EX_TRANSPARENT | WS_EX_LAYERED,
            null_mut(),
        )?;
        shade.physical = true;
        unsafe {
            SetLayeredWindowAttributes(shade.hwnd, 0, 116, LWA_ALPHA);
        }
        set_hole(shade.hwnd, screen, region)?;
        let frame_state =
            Border { bar: bar.hwnd, region, editable: true, drag: None, gap: (8. * bar.scale) as i32 };
        let mut border =
            Window::create("长截图范围", region.inflate(frame_state.gap), WS_POPUP, floating, null_mut())?;
        border.physical = true;
        frame_state.place(border.hwnd)?;
        let mini = Window::create(
            "拼接预览",
            Rect::size(148, 230),
            WS_POPUP,
            floating | WS_EX_TRANSPARENT,
            null_mut(),
        )?;
        let can_exclude = [bar.hwnd, border.hwnd, shade.hwnd, mini.hwnd].into_iter().all(capture::exclude);
        let shaded = self.panel(shade, Shade, false);
        let frame = self.panel(border, frame_state, false);
        let mini = self.register_panel(mini, Mini { page: doc.page(), editing: false });
        let mut s = Scrolling {
            region,
            doc,
            archive,
            _lease: lease,
            restore_bar,
            shade: shaded,
            frame,
            mini,
            show_mini: true,
            editor: null_mut(),
            edit_revision: 0,
            target,
            driving: false,
            pending: None,
            ignored: None,
            last,
            rejected: None,
            last_step: None,
            unchanged: 0,
            wait: Instant::now(),
            started: Instant::now(),
            notice: None,
            moving: None,
            reader: start_reader(self, bar.hwnd),
            in_flight: false,
            generation: 0,
            resizing: false,
            suspended: false,
            can_exclude,
        };
        s.schedule(&bar);
        s.show_preview(&bar, self);
        s.tell(&bar, "手动滚动页面，或点击「自动滚动」");
        self.panel(bar, s, false);
        Ok(())
    }
    pub fn resume_long(&mut self, h: HWND, editor: HWND, changed: bool) -> Result<()> {
        self.with::<Scrolling, _>(h, |s, w, app| {
            ensure!(s.editor == editor, "长图编辑窗口已改变。");
            ensure!(Displays::get().single(s.region), "显示器布局已变化，请保存已编辑的长图。");
            if changed {
                s.doc.lock_edits()?
            }
            s.suspended = false;
            s.generation += 1;
            s.pending = None;
            s.in_flight = false;
            s.show_layers(h);
            s.sync(w, app);
            s.schedule(w);
            s.tell(w, "编辑已保留，继续滚动后可返回编辑。");
            Ok::<_, anyhow::Error>(())
        })
        .context("原长截图窗口已关闭")?
    }
    pub fn scroll_busy(&self) -> bool {
        self.panels
            .find::<Scrolling>()
            .and_then(|h| self.panels.get::<Scrolling>(h))
            .is_some_and(|p| !p.suspended)
    }
}

#[cfg(feature = "qa")]
pub(crate) fn verify_scroll_frames(app: &mut App) -> Result<()> {
    // 在隔离桌面回放连续滚动。只向取帧回调传入合成页面，不读取用户屏幕，也不发送真实滚轮。
    let page = Factory::new()?.image(Rect::size(720, 1720), |c| {
        c.clear(WHITE);
        for i in 0..43 {
            let y = i * 40;
            c.label(
                &format!("第 {:02} 行   旅行手记   {:04} 年", i + 1, 1990 + i),
                Rect::new(212, y, 280, 40),
                16,
                INK,
            );
            c.label(&format!("行程记录  {:03} 公里", i * 17), Rect::new(511, y, 190, 40), 15, MUTED);
            c.fill(Rect::new(205, y + 39, 497, 1), 0xeae6e0);
        }
    })?;
    let frame = |offset| -> Result<Pixels> {
        let mut image = page.crop(Rect::new(0, offset, 720, 480))?;
        image.blit(&page, Rect::size(720, 82), Point::default());
        image.blit(&page, Rect::new(215, 0, 190, 480), Point::default());
        Ok(image)
    };
    let screen = win::display(win::rect(app.root.hwnd).center());
    let region = Rect::new(screen.x, screen.y, 720, 480);
    app.start_long(region, frame(0)?, None, None, None)?;
    let bar = app.panels.find::<Scrolling>().context("未打开长截图")?;
    let result = app.with::<Scrolling, _>(bar, |s, w, a| -> Result<()> {
        win::cancel_timer(w.hwnd, POLL);
        s.target = None;
        for y in [1, 40, 120, 240, 311] {
            let detected = s.doc.check(&frame(y)?);
            ensure!(detected == scroll::Match::Shift(y), "列表位移 {y} 识别为 {detected:?}");
        }
        s.driving = true;
        for y in [95, 218, 350] {
            s.on_frame(w, a, frame(y)?)?;
        }
        ensure!(s.doc.count() == 1 && s.last_step.is_none(), "自动滚动未等待画面稳定");
        s.pause(w);
        for y in [200, 0, 0, 83, 174, 270, 375, 508, 635, 758, 871, 983, 1103, 1210, 1240, 1240] {
            s.on_frame(w, a, frame(y)?)?;
        }
        ensure!(s.doc.size() == page.size(), "滚动后长图尺寸错误 {:?}", s.doc.size());
        let body = Rect::new(190, 82, 530, 1638);
        ensure!(s.doc.page().read(body)?.bytes() == page.crop(body)?.bytes(), "连续滚动丢行或重复");
        s.on_frame(w, a, frame(1120)?)?;
        ensure!(s.on_frame(w, a, frame(1120)?).is_err() && s.doc.size() == page.size(), "向上回滚被误拼");
        Ok(())
    });
    app.close_panel(bar);
    result.context("长截图窗口已关闭")?
}
