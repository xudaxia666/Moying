//! 选窗、截图和长图编辑共用画布与输出命令。窗口原点和显示缩放不写入标注数据。
mod bars;
mod effects;
pub(crate) mod icons;
mod interaction;
mod long_view;
mod loupe;
use crate::{
    app::App,
    delivery::{Destination, Export},
    panels::Panel,
};
use anyhow::{bail, ensure, Context, Result};
use capture::{Kind, Mode, Snap, Snapshot, Target, WindowLease};
use document::{CutMode, Document, Frame, Hit, Page, Preview, Stamp, Stroke, Tool};
use library::Archive;
use long_view::LongView;
use platform::{clipboard::Content, shell, Pixels, Point, Rect};
use settings::{Key, Mosaic, MosaicStyle, Numbers, Settings, Style};
use std::{
    ptr::null_mut,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc,
    },
    time::{Duration, Instant},
};
use ui::{
    alpha,
    widgets::{Controls, EditOptions},
    window::{self as win, Event, Window},
    Canvas, Font, BAR, BLACK, BLUE, WHITE,
};
use windows_sys::Win32::{
    Foundation::HWND,
    UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
};
pub mod id {
    pub const MOVE_BAR: u32 = 101;
    pub const SHOT: u32 = 102;
    pub const RECORD: u32 = 103;
    pub const LONG: u32 = 104;
    pub const HIDE: u32 = 105;
    pub const RADIUS: u32 = 106;
    pub const SHADOW: u32 = 107;
    pub const OPTIONS: u32 = 110;
    pub const SHAPE: u32 = 111;
    pub const ARROW: u32 = 112;
    pub const PEN: u32 = 113;
    pub const MARK: u32 = 114;
    pub const MARK_DOWN: u32 = 115;
    pub const EFFECT: u32 = 116;
    pub const EFFECT_DOWN: u32 = 117;
    pub const PIN: u32 = 118;
    pub const TRANSLATE: u32 = 119;
    pub const EXTRACT: u32 = 120;
    pub const UNDO: u32 = 121;
    pub const SHARE: u32 = 122;
    pub const SAVE: u32 = 123;
    pub const CANCEL: u32 = 124;
    pub const DONE: u32 = 125;
    pub const RECT: u32 = 130;
    pub const ELLIPSE: u32 = 131;
    pub const FILL: u32 = 132;
    pub const NUMBER: u32 = 133;
    pub const TEXT: u32 = 134;
    pub const MOSAIC: u32 = 135;
    pub const HIGHLIGHT: u32 = 136;
    pub const WATERMARK: u32 = 137;
    pub const ERASER: u32 = 138;
    pub const AUTO_MASK: u32 = 139;
    pub const RULES: u32 = 140;
    pub const PRIVACY: u32 = 141;
    pub const RESELECT: u32 = 142;
    pub const SELECT: u32 = 143;
    pub const BRUSH: u32 = 144;
    pub const BOX: u32 = 145;
    pub const NUMBERS: u32 = 146;
    pub const LETTERS: u32 = 147;
    pub const SIZE: u32 = 148;
    pub const WIDTH: u32 = 149;
    pub const DIAMETER: u32 = 150;
    pub const WM_TEXT: u32 = 151;
    pub const STAMP_CLEAR: u32 = 152;
    pub const WM_RESET: u32 = 153;
    pub const WM_SIZE_SLIDE: u32 = 154;
    pub const DENSITY: u32 = 155;
    pub const ANGLE: u32 = 156;
    pub const TRANSPARENCY: u32 = 157;
    pub const IN_PLACE: u32 = 158;
    pub const COLOR: u32 = 160;
    pub const CUSTOM: u32 = 168;
    pub const COPY_CLIENT: u32 = 170;
    pub const REDO: u32 = 181;
    pub const ZOOM: u32 = 182;
    pub const CROP: u32 = 183;
    pub const DELETE_STRIP: u32 = 184;
    pub const FRAME: u32 = 185;
    pub const RESUME: u32 = 186;
    pub const AXIS: u32 = 187;
    pub const APPLY: u32 = 188;
    pub const EDIT: u32 = 189;
    pub const DELETE: u32 = 190;
    pub const MINI_MAP: u32 = 191;
    pub const STOP: u32 = 192;
    pub const CONFIRM_EDIT: u32 = 194;
    pub const REVERT_EDIT: u32 = 196;
    pub const MOSAIC_STYLES: u32 = 197;
    pub const MOSAIC_CHOICE: u32 = 200;
    pub const BLOCK: u32 = 999;
}
use id::*;

pub struct Frozen {
    pub shot: Pixels,
    pub windows: Snapshot,
    pub lease: Option<WindowLease>,
    pub drag: Option<(Point, Target)>,
    snap: Snap,
    hover: Target,
    held: bool,
    pub redraw: bool,
}
impl Frozen {
    fn take(app: &App, front: HWND, mode: Mode) -> Result<Self> {
        let lease = WindowLease::for_capture(front, app.root.hwnd);
        let windows = Snapshot::read();
        let shot = app.capture_pixels(windows.desktop)?;
        let held = settings::keys::down(VK_SHIFT);
        let mut snap = Snap::default();
        let hover = snap.update(&windows, win::cursor(), held, 0, mode);
        Ok(Self { shot, windows, lease: Some(lease), drag: None, snap, hover, held, redraw: false })
    }
    #[cfg(feature = "qa")]
    pub fn from_fixture(shot: Pixels) -> Self {
        let size = shot.size();
        Self {
            shot,
            windows: Snapshot::empty(size, capture::Displays(vec![size])),
            lease: None,
            drag: None,
            snap: Snap::default(),
            hover: Target::display(size),
            held: false,
            redraw: false,
        }
    }
    fn local(&self, r: Rect) -> Rect {
        r.shift(-self.windows.desktop.x, -self.windows.desktop.y)
    }
    fn global(&self, p: Point) -> Point {
        p.shift(self.windows.desktop.x, self.windows.desktop.y)
    }
    fn update(&mut self, pt: Point, delta: i32, mode: Mode) {
        let screen = self.global(pt);
        if self.drag.is_none() {
            self.hover = self.snap.update(&self.windows, screen, self.held, delta, mode)
        }
    }
    fn drag_area(&self, p: Point, mode: Mode) -> Option<Rect> {
        let (start, _) = self.drag?;
        let limit =
            if mode == Mode::Screenshot { self.windows.desktop } else { self.windows.displays.at(start) };
        let mut r = Rect::between(start, self.global(p).limit(limit));
        if mode == Mode::Recording {
            r.w &= !1;
            r.h &= !1
        }
        (r.w.min(r.h) >= if mode == Mode::Screenshot { 3 } else { 16 }).then_some(r)
    }
}

#[derive(Clone, Copy, Debug, Default)]
struct Projection {
    origin: Point,
    zoom: f32,
    viewport: Rect,
}
impl Projection {
    fn to_image(self, p: Point) -> Point {
        Point::new(
            ((p.x - self.origin.x) as f32 / self.zoom).floor() as i32,
            ((p.y - self.origin.y) as f32 / self.zoom).floor() as i32,
        )
    }
    fn to_view(self, r: Rect) -> Rect {
        r.scaled(self.zoom).shift(self.origin.x, self.origin.y)
    }
    fn visible(self) -> Rect {
        Rect::between(
            self.to_image(self.viewport.top_left()),
            self.to_image(Point::new(self.viewport.right(), self.viewport.bottom())),
        )
        .inflate(2)
    }
}
struct Adjust {
    base: Rect,
    start: Point,
    dx: i32,
    dy: i32,
}
struct CanvasClick {
    at: Point,
    time: u32,
    before: Option<Document>,
}
/// 截图临时隐藏主窗时，区分前台、后台和最小化。后两种状态也带有 WS_VISIBLE。
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum HomeRestore {
    None,
    Foreground,
    Background,
    Minimized,
}
impl HomeRestore {
    pub(crate) fn remember(home: HWND, front: HWND, hide: bool) -> Self {
        if !hide || !win::visible(home) {
            Self::None
        } else if unsafe { IsIconic(home) } != 0 {
            Self::Minimized
        } else if front == home {
            Self::Foreground
        } else {
            Self::Background
        }
    }
    fn restore(self, root: &Window) {
        if win::visible(root.hwnd) {
            return;
        }
        match self {
            Self::None => {}
            Self::Foreground => root.show(),
            Self::Minimized => unsafe {
                ShowWindow(root.hwnd, SW_SHOWMINNOACTIVE);
            },
            Self::Background => unsafe {
                // 只撤销截图时的隐藏，不改窗口层级，也不抢回其他应用的键盘焦点。
                SetWindowPos(
                    root.hwnd,
                    null_mut(),
                    0,
                    0,
                    0,
                    0,
                    SWP_SHOWWINDOW
                        | SWP_NOACTIVATE
                        | SWP_NOZORDER
                        | SWP_NOOWNERZORDER
                        | SWP_NOMOVE
                        | SWP_NOSIZE,
                );
            },
        }
    }
}
pub struct Editor {
    pub mode: Mode,
    pub frozen: Option<Frozen>,
    pub prefs: Settings,
    pub archive: Option<Archive>,
    pub style: Style,
    pub doc: Option<Document>,
    pub target: Option<Target>,
    pub range: Rect,
    pub frame: Frame,
    pub long: Option<LongView>,
    projection: Projection,
    pub tool: Tool,
    shape: Tool,
    mark: Tool,
    effect: Tool,
    filled: bool,
    gesture: Option<Stroke>,
    adjust: Option<Adjust>,
    erase: Option<Hit>,
    erase_press: Option<Hit>,
    inline: Option<(Point, String)>,
    stamp: Option<Stamp>,
    pub client_available: [bool; 5],
    pub menu: u32,
    menu_focus: usize,
    mode_at: Option<Point>,
    bar_drag: Option<Point>,
    pointer: Point,
    screen: Rect,
    pub(crate) dpi: f32,
    mouse_down: bool,
    ignore_up: bool,
    pub busy: bool,
    pub cancel_ocr: Option<Arc<AtomicBool>>,
    pub notice: Option<(String, Instant)>,
    pub completed: bool,
    pub restore_bar: Option<HWND>,
    pub(crate) restore_home: HomeRestore,
    first_click: Option<CanvasClick>,
    tip: Option<(u32, Instant)>,
}
impl Editor {
    pub fn new(p: &Settings, mode: Mode, frozen: Option<Frozen>, archive: Option<Archive>) -> Self {
        let pointer = frozen
            .as_ref()
            .map(|v| win::cursor().shift(-v.windows.desktop.x, -v.windows.desktop.y))
            .unwrap_or_default();
        let screen =
            frozen.as_ref().map(|v| v.local(v.windows.displays.at(v.global(pointer)))).unwrap_or_default();
        let dpi = frozen.as_ref().map(|v| win::dpi_at(v.global(pointer))).unwrap_or(1.);
        let style = p.style.clone();
        let frame = Frame { radius: style.radius, shadow: style.shadow };
        Self {
            mode,
            frozen,
            prefs: p.clone(),
            archive,
            style,
            doc: None,
            target: None,
            range: Rect::default(),
            frame,
            long: None,
            projection: Projection { zoom: 1., ..Default::default() },
            tool: Tool::Select,
            shape: Tool::Rectangle,
            mark: Tool::Number,
            effect: Tool::Mosaic,
            filled: false,
            gesture: None,
            adjust: None,
            erase: None,
            erase_press: None,
            inline: None,
            stamp: None,
            client_available: [false; 5],
            menu: 0,
            menu_focus: 0,
            mode_at: None,
            bar_drag: None,
            pointer,
            screen,
            dpi,
            mouse_down: false,
            ignore_up: false,
            busy: false,
            cancel_ocr: None,
            notice: None,
            completed: false,
            restore_bar: None,
            restore_home: HomeRestore::None,
            first_click: None,
            tip: None,
        }
    }
    pub fn set_message(&mut self, w: &Window, message: impl Into<String>) {
        self.notice = Some((message.into(), Instant::now()));
        win::timer(w.hwnd, 8, 2800);
        w.repaint();
    }
    fn reset(&mut self, w: &mut Window) {
        self.doc = None;
        self.target = None;
        self.range = Rect::default();
        self.gesture = None;
        self.adjust = None;
        self.erase = None;
        self.stamp = None;
        self.inline = None;
        self.tool = Tool::Select;
        self.menu = 0;
        self.first_click = None;
        self.mouse_down = false;
        self.mode_at = None;
        if let Some(bg) = &mut self.frozen {
            bg.drag = None;
            bg.snap = Snap::default();
            bg.update(self.pointer, 0, self.mode)
        }
        w.controls.clear();
        w.repaint()
    }
    fn accept(&mut self, w: &mut Window, target: Target, app: &mut App) -> Result<()> {
        let Some(bg) = self.frozen.as_mut() else { return Ok(()) };
        let range = bg.local(target.bounds).intersect(bg.shot.size());
        if range.empty() {
            return Ok(());
        }
        self.range = range;
        self.target = Some(target);
        match self.mode {
            Mode::Screenshot => {
                self.doc = Some(Document::new(Page::region(bg.shot.clone(), range)?));
                self.projection = Projection { origin: range.top_left(), zoom: 1., viewport: range };
                self.screen = bg.local(bg.windows.displays.at(target.bounds.center()));
                if bg.lease.is_some() {
                    self.dpi = win::dpi_at(target.bounds.center());
                }
                self.tool = Tool::Select;
                self.mode_at = None;
                w.repaint()
            }
            Mode::Recording | Mode::Long => {
                if !bg.windows.displays.single(target.bounds)
                    || range.w.min(range.h) < 16
                    || (self.mode == Mode::Long && range.w.max(range.h) < 32)
                {
                    self.reset(w);
                    self.set_message(w, "请在单个显示器内重新框选有效区域。");
                    return Ok(());
                }
                let mut choice = bg.windows.record_target(target);
                if self.mode == Mode::Recording && choice.kind == Kind::Area {
                    choice.bounds.w &= !1;
                    choice.bounds.h &= !1;
                }
                let first = if self.mode == Mode::Long { Some(bg.shot.crop(range)?) } else { None };
                w.hide();
                let lease = bg.lease.take();
                self.restore_bar = self.restore_bar.or_else(|| app.hide_before_capture());
                win::flush();
                let result = if let Some(first) = first {
                    app.start_long(choice.bounds, first, lease, self.archive.clone(), self.restore_bar)
                } else {
                    app.record_area(choice, lease)
                };
                if let Err(error) = result {
                    w.show();
                    return Err(error);
                }
                self.restore_bar = None;
                self.completed = true;
                w.close()
            }
        }
        Ok(())
    }
    fn switch_mode(&mut self, w: &mut Window, mode: Mode, app: &mut App) -> Result<()> {
        if mode == self.mode || self.long.is_some() {
            return Ok(());
        }
        if mode != Mode::Recording && !self.prefs.screenshot {
            return Ok(());
        }
        ensure!(mode != Mode::Recording || !app.recording_busy(), "正在录屏，请先停止录制。");
        if self.doc.as_ref().is_some_and(Document::redacted)
            && !platform::confirm(
                w.hwnd,
                "隐私打码",
                "切换模式会重新采集屏幕，当前打码不会保留。确定继续吗？",
            )
        {
            return Ok(());
        }
        self.mode = mode;
        if let Some(target) = self.target {
            self.accept(w, target, app)?
        } else if let Some(bg) = &mut self.frozen {
            bg.snap = Snap::default();
            bg.update(self.pointer, 0, mode)
        }
        w.repaint();
        Ok(())
    }
    fn exit(&mut self, w: &mut Window) {
        if self.busy {
            return;
        }
        if self.long.is_some()
            && !platform::confirm(
                w.hwnd,
                "关闭长截图",
                "长截图尚未输出，关闭将丢弃本次截图和编辑。确定丢弃吗？",
            )
        {
            return;
        }
        w.close()
    }
}
impl Panel for Editor {
    fn draw(&mut self, c: &Canvas, u: &mut Controls, _app: &App) {
        self.draw_editor(c, u)
    }
    fn before(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<bool> {
        self.filter(w, e, app)
    }
    fn event(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()> {
        if let Err(e) = self.handle(w, e, app) {
            self.set_message(w, format!("{e:#}"))
        }
        Ok(())
    }
    fn busy(&self) -> bool {
        self.busy
    }
    fn close(&mut self, _: &mut Window, app: &mut App) {
        if let Some(c) = self.cancel_ocr.take() {
            c.store(true, Ordering::Relaxed)
        }
        if let Some(v) = self.long.take() {
            app.close_panel(v.parent)
        }
        if !app.exiting {
            if let Some(h) = self.restore_bar.take().filter(|&h| platform::valid_window(h)) {
                app.restore_recorder(h)
            } else if !self.completed {
                self.restore_home.restore(&app.root)
            }
        }
    }
}
impl App {
    fn capture_pixels(&self, desktop: Rect) -> Result<Pixels> {
        #[cfg(feature = "qa")]
        if self.delivery.dry_run {
            return crate::qa::picker::screen_pixels(self.root.hwnd, desktop);
        }
        capture::read_area(desktop)
    }

    pub fn select(&mut self, mode: Mode, archive: Option<Archive>) -> Result<()> {
        if mode != Mode::Recording && !self.prefs.screenshot {
            return Ok(());
        }
        if self.scroll_busy() {
            bail!("请先完成或取消当前长截图。")
        }
        for h in self.panels.all::<Editor>() {
            let Some(p) = self.panels.get::<Editor>(h) else { continue };
            if p.long.is_none() || mode == Mode::Long {
                if !p.busy {
                    win::show(h, true)
                }
                return Ok(());
            }
        }
        if !self.capture_allowed(mode)? {
            return Ok(());
        }
        let front = win::foreground();
        // 验收桌面不是系统输入桌面，前台只取验收线程自己的活动窗口。
        #[cfg(feature = "qa")]
        let front = if self.delivery.dry_run { unsafe { GetActiveWindow() } } else { front };
        let hide = mode != Mode::Screenshot || self.prefs.hide_moying;
        let restore_home = HomeRestore::remember(self.root.hwnd, front, hide);
        let restore_bar = if hide { self.hide_before_capture() } else { None };
        win::flush();
        let (frozen, mut w) = match Frozen::take(self, front, mode).and_then(|f| {
            let win = Window::popup("墨影 · 选择范围", f.windows.desktop, true)?;
            Ok((f, win))
        }) {
            Ok(v) => v,
            Err(e) => {
                if let Some(h) = restore_bar {
                    self.restore_recorder(h)
                } else {
                    restore_home.restore(&self.root)
                }
                return Err(e);
            }
        };
        w.physical = true;
        w.rounded(false);
        let mut editor = Editor::new(&self.prefs, mode, Some(frozen), archive);
        editor.restore_bar = restore_bar;
        editor.restore_home = restore_home;
        self.panel(w, editor, true);
        Ok(())
    }
}
