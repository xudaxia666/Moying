//! 录屏工具条只根据实际录制进程反馈切换状态。保存成功之后才执行复制和播放。
use crate::{app::App, home::Page, panels::Panel};
use anyhow::{bail, ensure, Context, Result};
use capture::{Kind, Mode, Target, WindowLease};
use document::{Stroke, Tool};
use platform::{clipboard::Content, shell, Rect};
use recording::{Control, Recorder, Source, Spec, Status};
use settings::Style;
use std::{
    path::PathBuf,
    ptr::null_mut,
    time::{Duration, Instant},
};
use ui::{
    widgets::Controls,
    window::{self as win, Event, Window},
    *,
};
use windows_sys::Win32::{
    Foundation::HWND,
    Graphics::Gdi::*,
    UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
};

const RANGE: u32 = 1;
const SPEAKER: u32 = 2;
const MIC: u32 = 3;
const MORE: u32 = 4;
const PAUSE: u32 = 5;
const INK_MENU: u32 = 6;
const RECORD: u32 = 7;
const CLOSE: u32 = 8;
const COPY: u32 = 9;
const PLAY: u32 = 10;
const GIF: u32 = 11;
const FOLDER: u32 = 12;
const AGAIN: u32 = 13;
#[derive(Debug, PartialEq, Eq, Clone, Copy)]
enum Phase {
    Ready,
    Starting,
    Recording,
    Paused,
    Saving,
    Finished,
    Exporting,
}
pub struct Bar {
    phase: Phase,
    target: Target,
    lease: Option<WindowLease>,
    recorder: Option<Recorder>,
    started: Option<Instant>,
    elapsed: Duration,
    frame: HWND,
    ink: HWND,
    file: Option<PathBuf>,
    copying: bool,
    notice: Option<String>,
    sequence: u64,
}
struct Outline;
impl Panel for Outline {
    fn draw(&mut self, c: &Canvas, _: &mut Controls, _: &App) {
        c.clear(0x1396fd)
    }
    fn event(&mut self, _: &mut Window, _: Event, _: &mut App) -> Result<()> {
        Ok(())
    }
}
struct Ink {
    strokes: Vec<Stroke>,
    current: Option<Stroke>,
    tool: Tool,
    overlay: HWND,
}
struct Input {
    ink: HWND,
}
impl Panel for Ink {
    fn draw(&mut self, c: &Canvas, _: &mut Controls, _: &App) {
        c.clear(0xff00ff);
        for s in self.strokes.iter().chain(self.current.iter()) {
            s.draw(c)
        }
    }
    fn event(&mut self, w: &mut Window, e: Event, _: &mut App) -> Result<()> {
        if e.msg == WM_CLOSE {
            w.close()
        }
        Ok(())
    }
    fn close(&mut self, _: &mut Window, a: &mut App) {
        if !self.overlay.is_null() {
            a.close_panel(self.overlay)
        }
    }
}
impl Ink {
    fn end(&mut self) {
        if let Some(s) = self.current.take().filter(Stroke::valid) {
            self.strokes.push(s)
        }
    }
    fn undo(&mut self) {
        if self.current.take().is_none() {
            self.strokes.pop();
        }
    }
}
impl Panel for Input {
    fn draw(&mut self, c: &Canvas, _: &mut Controls, _: &App) {
        c.clear(BLACK)
    }
    fn event(&mut self, w: &mut Window, e: Event, a: &mut App) -> Result<()> {
        if e.msg == WM_CLOSE || e.msg == WM_RBUTTONDOWN || e.msg == WM_KEYDOWN && e.w == VK_ESCAPE as usize {
            w.close();
            return Ok(());
        }
        a.with::<Ink, _>(self.ink, |ink, overlay, _| {
            match e.msg {
                WM_LBUTTONDOWN | WM_LBUTTONDBLCLK => {
                    ink.end();
                    let width = (w.scale * 4.).round().max(3.) as i32;
                    let style = Style { ink: 0xff4036, stroke: width, shape: width, ..Default::default() };
                    ink.current = Some(Stroke::new(ink.tool, e.pt, &style, false));
                    win::mouse_capture(w.hwnd, true);
                }
                WM_MOUSEMOVE => {
                    win::set_cursor(w.hwnd, IDC_CROSS);
                    if let Some(s) = &mut ink.current {
                        s.extend(e.pt)
                    } else {
                        return;
                    }
                }
                WM_LBUTTONUP | WM_CAPTURECHANGED => {
                    if e.msg == WM_LBUTTONUP {
                        if let Some(s) = &mut ink.current {
                            s.extend(e.pt)
                        }
                    }
                    ink.end();
                    win::mouse_capture(w.hwnd, false)
                }
                WM_KEYDOWN if e.ctrl() && e.w == VK_Z as usize => ink.undo(),
                _ => return,
            }
            overlay.repaint();
        });
        Ok(())
    }
    fn close(&mut self, _: &mut Window, app: &mut App) {
        app.with::<Ink, _>(self.ink, |ink, w, _| {
            ink.end();
            ink.overlay = null_mut();
            w.repaint()
        });
    }
}

impl App {
    pub fn record_area(&mut self, target: Target, lease: Option<WindowLease>) -> Result<()> {
        ensure!(!self.recording_busy(), "请先停止当前录制。");
        self.dismiss::<Bar>();
        let w = Window::popup("墨影 · 录屏工具条", Bar::bounds(target.bounds, Phase::Ready), true)?;
        w.rounded(true);
        let mut state = Bar {
            target,
            lease,
            phase: Phase::Ready,
            recorder: None,
            started: None,
            elapsed: Duration::ZERO,
            frame: null_mut(),
            ink: null_mut(),
            file: None,
            copying: false,
            notice: None,
            sequence: 0,
        };
        state.frame(self)?;
        self.panel(w, state, true);
        Ok(())
    }
    pub fn recording_busy(&self) -> bool {
        self.panels.find::<Bar>().and_then(|h| self.panels.get::<Bar>(h)).is_some_and(Panel::busy)
    }
    pub fn recording_status(&self) -> Option<&'static str> {
        match self.panels.get::<Bar>(self.panels.find::<Bar>()?)?.phase {
            Phase::Recording => Some("正在录屏"),
            Phase::Paused => Some("录屏已暂停"),
            Phase::Starting => Some("正在启动录屏"),
            Phase::Saving => Some("正在保存录屏"),
            Phase::Exporting => Some("正在导出 GIF"),
            _ => None,
        }
    }
    pub fn record_shortcut(&mut self, pause: bool) -> Result<()> {
        if let Some(h) = self.panels.find::<Bar>() {
            let mut next = false;
            self.with::<Bar, _>(h, |bar, w, a| {
                if pause {
                    return bar.pause();
                }
                if bar.phase == Phase::Finished || !win::visible(h) && !bar.busy() {
                    next = true;
                    return Ok(());
                }
                bar.toggle(w, a)
            })
            .transpose()?;
            if !next {
                return Ok(());
            }
        }
        if !pause {
            self.select(Mode::Recording, None)
        } else {
            Ok(())
        }
    }
    pub fn suspend_recorder(&mut self) -> Option<HWND> {
        let h = self.panels.find::<Bar>()?;
        if !win::visible(h) || self.recording_busy() {
            return None;
        }
        self.with::<Bar, _>(h, |b, w, a| {
            w.hide();
            a.close_panel(b.frame);
            b.frame = null_mut();
        });
        Some(h)
    }
    pub fn restore_recorder(&mut self, h: HWND) {
        self.with::<Bar, _>(h, |b, w, a| {
            let _ = b.frame(a);
            win::show(h, false);
            w.repaint()
        });
    }
}
impl Bar {
    fn bounds(target: Rect, phase: Phase) -> Rect {
        let area = win::work(target.center()).inflate(-5);
        let d = win::dpi_at(target.center());
        let width = match phase {
            Phase::Ready => 598,
            Phase::Finished => 601,
            Phase::Recording | Phase::Paused => 493,
            _ => 302,
        };
        let size = Rect::size(width, 44).scaled(d);
        let gap = (8. * d) as i32;
        let y = if target.bottom() + size.h + gap <= area.bottom() {
            target.bottom() + gap
        } else if target.y - size.h - gap >= area.y {
            target.y - size.h - gap
        } else {
            target.bottom().min(area.bottom()) - size.h - gap
        };
        size.at(target.right() - size.w, y).fitted(area)
    }
    fn phase(&mut self, w: &Window, value: Phase) {
        self.phase = value;
        self.notice = None;
        let r = w.bounds();
        let size = Self::bounds(self.target.bounds, value);
        win::set_bounds(w.hwnd, size.at(r.right() - size.w, r.y).fitted(win::work(r.center())));
        w.repaint()
    }
    fn frame(&mut self, a: &mut App) -> Result<()> {
        if !self.frame.is_null() {
            a.close_panel(self.frame);
            self.frame = null_mut()
        }
        if self.target.kind != Kind::Area || self.file.is_some() {
            return Ok(());
        }
        let r = self.target.bounds;
        let thick = 2;
        let frame = Window::create(
            "墨影 · 录制范围",
            r.inflate(thick),
            WS_POPUP,
            WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOPMOST,
            null_mut(),
        )?;
        unsafe {
            let outside = CreateRectRgn(0, 0, r.w + 2 * thick, r.h + 2 * thick);
            let hole = CreateRectRgn(thick, thick, r.w + thick, r.h + thick);
            let good = CombineRgn(outside, outside, hole, RGN_DIFF) != 0
                && SetWindowRgn(frame.hwnd, outside, 1) != 0;
            DeleteObject(hole);
            if !good {
                DeleteObject(outside);
                bail!("无法显示录制范围。")
            }
        }
        capture::exclude(frame.hwnd);
        self.frame = a.panel(frame, Outline, false);
        Ok(())
    }
    fn running(&self) -> bool {
        matches!(self.phase, Phase::Recording | Phase::Paused)
    }
    fn guide(&mut self, w: &Window, msg: &str) {
        self.notice = Some(msg.into());
        win::timer(w.hwnd, 2, 2400);
        w.repaint()
    }
    fn clock(&self) -> String {
        let secs = (self.elapsed + self.started.map_or(Duration::ZERO, |t| t.elapsed())).as_secs();
        let prefix = if self.phase == Phase::Paused {
            "已暂停 "
        } else if self.phase == Phase::Recording {
            "●  "
        } else {
            ""
        };
        format!("{prefix}{:02}:{:02}:{:02}", secs / 3600, secs / 60 % 60, secs % 60)
    }
    fn pause(&mut self) -> Result<()> {
        if self.running() {
            self.recorder.as_mut().context("录屏进程不可用")?.control(if self.phase == Phase::Paused {
                Control::Resume
            } else {
                Control::Pause
            })?
        }
        Ok(())
    }
    fn toggle(&mut self, w: &mut Window, app: &mut App) -> Result<()> {
        if self.running() {
            self.recorder.as_mut().context("录屏进程不可用")?.control(Control::Stop)?;
            self.phase(w, Phase::Saving);
            return Ok(());
        }
        if self.phase != Phase::Ready {
            return Ok(());
        }
        let target = self.target;
        if let Some(expected) = option_env!("MOYING_RECORDER_HASH") {
            let actual = platform::storage::sha256(&platform::exe_dir().join("Moying.Recorder.exe"))?;
            ensure!(platform::storage::hex(&actual) == expected, "录屏组件与当前版本不匹配，请重新解压。");
        }
        let source = match target.kind {
            Kind::Display => Source::Display,
            Kind::Area => Source::Area,
            Kind::Window => {
                ensure!(target.valid_window(), "所选窗口已关闭或最小化，请重新选择。");
                Source::Window { hwnd: target.hwnd, pid: target.pid }
            }
            _ => bail!("请重新选择录制范围。"),
        };
        let point = target.bounds.center();
        let display = win::display(point);
        let p = &app.prefs.recording;
        let spec = Spec {
            bounds: target.bounds,
            display,
            device: platform::string(&win::monitor_info(win::monitor(point)).szDevice),
            source,
            fps: p.fps,
            fixed: p.fixed(target.kind == Kind::Window),
            folder: p.folder.clone().into(),
            speaker: p.speaker,
            mic: p.mic,
            cursor: p.cursor,
            clicks: p.clicks,
        };
        let h = w.hwnd as isize;
        let bus = app.bus.clone();
        self.sequence += 1;
        let seq = self.sequence;
        let excl = capture::exclude(w.hwnd);
        if !excl && self.target.kind != Kind::Window && !w.bounds().intersect(target.bounds).empty() {
            ensure!(
                platform::confirm(
                    w.hwnd,
                    "屏幕录制",
                    "系统无法排除工具条，工具条可能出现在录屏中。继续录制吗？"
                ),
                "录屏已取消。"
            );
        }
        let child = Recorder::start(spec, move |event| {
            bus.post(move |a| {
                a.with::<Self, _>(h as HWND, move |bar, w, a| {
                    if bar.sequence == seq {
                        bar.feedback(w, a, event)
                    }
                });
                a.root.repaint();
            })
        });
        match child {
            Ok(rec) => {
                self.recorder = Some(rec);
                self.elapsed = Duration::ZERO;
                self.phase(w, Phase::Starting)
            }
            Err(e) => {
                unsafe {
                    SetWindowDisplayAffinity(w.hwnd, 0);
                }
                return Err(e);
            }
        }
        Ok(())
    }

    fn feedback(&mut self, w: &mut Window, app: &mut App, event: Status) {
        match event {
            Status::Started | Status::Resumed if self.phase != Phase::Saving => {
                self.started = Some(Instant::now());
                self.phase(w, Phase::Recording);
                win::timer(w.hwnd, 1, 200)
            }
            Status::Paused if self.phase != Phase::Saving => {
                if let Some(t) = self.started.take() {
                    self.elapsed += t.elapsed()
                }
                self.phase(w, Phase::Paused);
            }
            Status::Finishing => self.phase(w, Phase::Saving),
            Status::Failed(_) | Status::Saved(_) => {
                self.started = None;
                self.recorder = None;
                self.lease.take();
                app.close_panel(self.ink);
                self.ink = null_mut();
                unsafe {
                    SetWindowDisplayAffinity(w.hwnd, 0);
                }
                win::cancel_timer(w.hwnd, 1);
                if let Status::Saved(file) = event {
                    self.file = Some(file);
                    app.close_panel(self.frame);
                    self.frame = null_mut();
                    self.phase(w, Phase::Finished);
                    if app.prefs.recording.auto_copy {
                        if let Err(e) = self.copy(w, app) {
                            self.guide(w, &e.to_string())
                        }
                    }
                } else if let Status::Failed(error) = event {
                    self.phase(w, Phase::Ready);
                    platform::warn(w.hwnd, "录屏", &error)
                }
            }
            _ => {}
        }
    }
    fn copy(&mut self, w: &Window, app: &mut App) -> Result<()> {
        if self.copying {
            return Ok(());
        }
        let Some(file) = self.file.clone() else { return Ok(()) };
        ensure!(recording::is_recording(&file), "录制文件不存在。");
        self.copying = true;
        let h = w.hwnd;
        app.submit_clip(
            h,
            move || Content::file(&file),
            move |a, r| {
                a.with::<Self, _>(h, |b, w, a| {
                    b.copying = false;
                    if r.is_ok() {
                        if a.prefs.recording.hide_after_copy {
                            w.hide()
                        } else {
                            b.guide(w, "已复制")
                        }
                    } else {
                        b.guide(w, "未复制");
                        a.balloon("录屏文件已保存", "剪贴板暂时被占用，请再点一次「复制视频」。")
                    }
                });
            },
        );
        Ok(())
    }
    fn export(&mut self, w: &mut Window, app: &mut App) -> Result<()> {
        let Some(file) = self.file.clone() else { return Ok(()) };
        let initial = file.with_extension("gif");
        let Some(dest) =
            shell::file(w.hwnd, true, "导出录屏为 GIF", &initial.to_string_lossy(), "gif", "GIF 动图|*.gif")?
        else {
            return Ok(());
        };
        ensure!(
            file != dest && dest.extension().is_some_and(|s| s.eq_ignore_ascii_case("gif")),
            "请选择新的 GIF 文件名。"
        );
        self.phase(w, Phase::Exporting);
        let h = w.hwnd as isize;
        let bus = app.bus.clone();
        std::thread::spawn(move || {
            let result = recording::gif::export(&file, &dest);
            bus.post(move |app| {
                app.with::<Self, _>(h as HWND, |bar, w, _| {
                    bar.phase(w, Phase::Finished);
                    match result {
                        Ok(()) => bar.guide(w, "GIF 已保存"),
                        Err(e) => platform::warn(w.hwnd, "导出 GIF", &format!("{e:#}")),
                    }
                });
            });
        });
        Ok(())
    }
    fn change(&self, w: &Window, app: &mut App, cmd: usize) -> Result<()> {
        if self.phase != Phase::Ready {
            return Ok(());
        }
        let mut next = app.prefs.clone();
        let p = &mut next.recording;
        match cmd {
            0..=2 => p.fps = [15, 30, 60][cmd],
            4 => p.cursor ^= true,
            5 => p.clicks ^= true,
            7 => {
                app.open_home(Page::Settings);
                return Ok(());
            }
            8 => p.speaker ^= true,
            9 => p.mic ^= true,
            _ => return Ok(()),
        }
        let changed = app.config.save(&app.prefs, &next)?;
        app.prefs.recording = changed.recording;
        w.repaint();
        Ok(())
    }
    fn draw_menu(&mut self, w: &Window, app: &mut App) -> Result<()> {
        let mut m = shell::Menu::default();
        m.add("画笔").add("箭头").add("矩形").sep().add("撤销上一笔").add("清空标注");
        let Some(i) = m.show(w.hwnd, w.controls.anchor(INK_MENU)) else { return Ok(()) };
        if i > 2 {
            app.with::<Ink, _>(self.ink, |ink, w, _| {
                if i == 4 {
                    ink.undo()
                } else {
                    ink.strokes.clear();
                    ink.current = None
                }
                w.repaint()
            });
            return Ok(());
        }
        let tool = [Tool::Pen, Tool::Arrow, Tool::Rectangle][i];
        let area = self.target.bounds;
        if !app.panels.has(self.ink) {
            let mut layer = Window::create(
                "墨影 · 录屏标注",
                area,
                WS_POPUP,
                WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT,
                null_mut(),
            )?;
            layer.physical = true;
            layer.rounded(false);
            ensure!(
                unsafe { SetLayeredWindowAttributes(layer.hwnd, 0xff00ff, 255, LWA_COLORKEY) } != 0,
                "无法创建透明标注层。"
            );
            self.ink =
                app.panel(layer, Ink { strokes: vec![], current: None, tool, overlay: null_mut() }, false);
        }
        app.with::<Ink, _>(self.ink, |ink, _, app| {
            ink.tool = tool;
            if !app.panels.has(ink.overlay) {
                let mut input = Window::create(
                    "墨影 · 绘制录屏标注",
                    area,
                    WS_POPUP,
                    WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_LAYERED,
                    null_mut(),
                )?;
                input.physical = true;
                input.rounded(false);
                ensure!(
                    unsafe { SetLayeredWindowAttributes(input.hwnd, 0, 2, LWA_ALPHA) } != 0,
                    "无法创建输入层。"
                );
                ink.overlay = app.panel(input, Input { ink: self.ink }, true)
            } else {
                win::show(ink.overlay, true)
            }
            Ok::<_, anyhow::Error>(())
        })
        .transpose()?;
        unsafe {
            SetWindowPos(w.hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        Ok(())
    }
    fn act(&mut self, w: &mut Window, id: u32, app: &mut App) -> Result<()> {
        let at = w.controls.anchor(id);
        match id {
            RANGE if self.phase == Phase::Ready => {
                match shell::choices(w.hwnd, at, &["重新框选或点选窗口", "录制整个屏幕"], None)
                {
                    Some(0) => Self::reselect(app),
                    Some(1) => {
                        self.target = Target::display(win::display(self.target.bounds.center()));
                        self.frame(app)?;
                        win::set_bounds(w.hwnd, Self::bounds(self.target.bounds, self.phase));
                        w.repaint();
                    }
                    _ => {}
                }
            }
            SPEAKER | MIC => self.change(w, app, if id == SPEAKER { 8 } else { 9 })?,
            MORE => {
                let mut m = shell::Menu::default();
                let s = &app.prefs.recording;
                for f in [15, 30, 60] {
                    m.choice(format!("{f} 帧/秒"), s.fps == f, true);
                }
                m.sep()
                    .choice("录入鼠标光标", s.cursor, true)
                    .choice("突出鼠标点击", s.clicks, true)
                    .sep()
                    .add("通用设置…");
                if let Some(i) = m.show(w.hwnd, at) {
                    self.change(w, app, i)?
                }
            }
            RECORD => self.toggle(w, app)?,
            PAUSE => self.pause()?,
            INK_MENU if self.running() && self.target.kind != Kind::Window => self.draw_menu(w, app)?,
            COPY => self.copy(w, app)?,
            PLAY | FOLDER => {
                if let Some(path) = &self.file {
                    let target = if id == PLAY { path.as_path() } else { path.parent().unwrap() };
                    ensure!(target.exists(), "文件或目录不存在。");
                    shell::open(w.hwnd, target)?
                }
            }
            GIF if self.phase == Phase::Finished => self.export(w, app)?,
            AGAIN => Self::reselect(app),
            CLOSE => {
                ensure!(!self.busy(), "请先停止录制或等待文件保存完成。");
                w.close()
            }
            _ => {}
        }
        Ok(())
    }
    fn reselect(app: &App) {
        app.bus.post(|app| {
            if let Err(err) = app.select(Mode::Recording, None) {
                app.balloon("录制范围", &err.to_string())
            }
        })
    }
}
impl Panel for Bar {
    fn draw(&mut self, c: &Canvas, u: &mut Controls, app: &App) {
        c.clear(0x26282c);
        let p = &app.prefs.recording;
        let px = (app.prefs.font - 2).clamp(12, 14);
        c.icon(0xe76f, Rect::new(4, 4, 22, 36), 14, 0xb0b0b0);
        let status = self.notice.clone().unwrap_or_else(|| match self.phase {
            Phase::Starting => "启动中…".into(),
            Phase::Saving => "正在保存…".into(),
            Phase::Exporting => "正在导出 GIF…".into(),
            Phase::Finished => "已保存".into(),
            _ => self.clock(),
        });
        let mut x = match self.phase {
            Phase::Ready => 100,
            Phase::Finished => 102,
            Phase::Paused | Phase::Recording => 165,
            _ => 240,
        };
        c.center(&status, Rect::new(22, 0, x - 24, 44), px, if self.running() { 0xffb1a8 } else { WHITE });
        let mut btn = |id, label: &str, glyph: u32, width: i32, fill: u32| {
            let b = Rect::new(x, 6, width - 4, 32);
            c.round(
                b,
                5.,
                if u.hot(b) {
                    if fill == 0x363940 {
                        0x4c5056
                    } else {
                        fill | 0x142222
                    }
                } else {
                    fill
                },
            );
            if !label.is_empty() && glyph != 0 && c.measure(label, Font::body(px), 500).0 + 26 < b.w {
                c.icon(glyph, Rect::new(x + 4, 6, 22, 32), 15, WHITE);
                c.center(label, Rect::new(x + 25, 6, b.w - 28, 32), px, WHITE)
            } else if glyph != 0 && label.is_empty() {
                c.icon(glyph, b, 16, WHITE)
            } else {
                c.center(label, b, px, WHITE)
            }
            let tip = match id {
                RANGE => "重新选择录制范围",
                SPEAKER if p.speaker => "系统声音已开，点击关闭",
                SPEAKER => "系统声音已关，点击开启",
                MIC if p.mic => "麦克风已开，点击关闭",
                MIC => "麦克风已关，点击开启",
                MORE => "帧率、鼠标和录制设置",
                RECORD if self.phase == Phase::Ready => "开始录制 · Enter",
                RECORD => "停止录制并保存",
                INK_MENU => "录屏标注",
                COPY => "复制视频文件 · Ctrl+C",
                FOLDER => "打开保存目录",
                _ => label,
            };
            u.tip(id, b, tip);
            x += width
        };
        let normal = 0x363940;
        match self.phase {
            Phase::Ready => {
                let r = self.target.bounds;
                btn(RANGE, &format!("{}  {} × {} ▾", self.target.caption(), r.w, r.h), 0xe91b, 161, normal);
                btn(
                    SPEAKER,
                    "系统声",
                    if p.speaker { 0xe767 } else { 0xe74f },
                    79,
                    if p.speaker { 0x0c7a77 } else { normal },
                );
                btn(
                    MIC,
                    "麦克风",
                    if p.mic { 0xe720 } else { 0xec54 },
                    79,
                    if p.mic { 0x0c7a77 } else { normal },
                );
                btn(MORE, "", 0xe712, 38, normal);
                btn(RECORD, "开始录制", 0xe7c8, 98, 0xc83831)
            }
            Phase::Recording | Phase::Paused => {
                btn(
                    PAUSE,
                    if self.phase == Phase::Recording { "暂停" } else { "继续" },
                    if self.phase == Phase::Recording { 0xe769 } else { 0xe768 },
                    80,
                    normal,
                );
                if self.target.kind != Kind::Window {
                    btn(INK_MENU, "标注 ▾", 0xed63, 86, normal)
                }
                btn(RECORD, "停止保存", 0xe71a, 110, 0xc83831)
            }
            Phase::Finished => {
                btn(COPY, "复制视频", 0xe8c8, 99, 0x1768ed);
                btn(PLAY, "播放", 0xe768, 68, normal);
                btn(GIF, "导出 GIF", 0xe896, 96, normal);
                btn(FOLDER, "文件夹", 0xe8b7, 77, normal);
                btn(AGAIN, "再录一次", 0xe72c, 105, normal)
            }
            _ => {}
        }
        let close = Rect::new(u.area.w - 40, 6, 34, 32);
        if u.hot(close) {
            c.round(close, 5., 0xb7312f)
        }
        c.icon(0xe711, close, 13, WHITE);
        u.tip(CLOSE, close, "关闭工具条");
        u.focus_ring(c)
    }
    fn event(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()> {
        match e.msg {
            win::ACTION => self.act(w, e.id(), app)?,
            WM_CLOSE => self.act(w, CLOSE, app)?,
            WM_LBUTTONDOWN => win::drag(w.hwnd),
            WM_KEYDOWN if e.ctrl() && e.w == VK_C as usize && self.phase == Phase::Finished => {
                self.copy(w, app)?
            }
            WM_KEYDOWN if e.w == VK_RETURN as usize && self.phase == Phase::Ready => self.toggle(w, app)?,
            WM_KEYDOWN if e.w == VK_ESCAPE as usize && !self.busy() => w.close(),
            WM_TIMER if e.w == 1 => w.repaint(),
            WM_TIMER if e.w == 2 => {
                self.notice = None;
                win::cancel_timer(w.hwnd, 2);
                w.repaint()
            }
            _ => {}
        }
        Ok(())
    }
    fn close(&mut self, _: &mut Window, app: &mut App) {
        app.close_panel(self.ink);
        app.close_panel(self.frame);
        self.lease.take();
    }
    fn busy(&self) -> bool {
        self.copying || !matches!(self.phase, Phase::Ready | Phase::Finished)
    }
}

#[cfg(feature = "qa")]
pub fn verify(
    app: &mut App,
    out: &std::path::Path,
    f: &ui::Factory,
    sample: std::path::PathBuf,
) -> Result<()> {
    use crate::qa::{click, render, settle};
    use platform::clipboard::Content;
    use std::fs;
    ensure!(
        sample.extension().is_some_and(|e| e.eq_ignore_ascii_case("mp4")) && sample.is_file(),
        "缺少合成录像"
    );
    app.prefs = app.config.read()?;
    let path = app.data.join("录屏_验收.mp4");
    fs::copy(sample, &path)?;
    app.record_area(Target::area(Rect::new(128, 120, 640, 360)), None)?;
    let h = app.panels.find::<Bar>().context("录屏工具条未创建")?;
    let draw = |a: &mut App, name: &str| -> Result<()> {
        render::<Bar>(a, h, f, Some(&out.join(name)))?;
        let good = a.with::<Bar, _>(h, |_, w, _| {
            w.controls
                .hits
                .iter()
                .all(|b| w.controls.area.encloses(b.r) && w.controls.at(b.r.center()) == b.id)
        });
        ensure!(good == Some(true), "工具条按钮重叠");
        Ok(())
    };
    draw(app, "ready.png")?;
    let prior = app.prefs.recording.clone();
    click::<Bar>(app, h, MIC)?;
    click::<Bar>(app, h, SPEAKER)?;
    ensure!(
        app.config.read()?.recording.mic != prior.mic
            && app.config.read()?.recording.speaker != prior.speaker,
        "未保存声音选择"
    );
    // 只回放工作进程的反馈，不打开任何声音设备。窗口录制由 recorder 独立验收。
    let feedback = |a: &mut App, status| a.with::<Bar, _>(h, |b, w, a| b.feedback(w, a, status)).unwrap();
    feedback(app, Status::Started);
    draw(app, "active.png")?;
    ensure!(app.recording_busy() && app.home.recording_status == Some("正在录屏"), "未显示录制状态");
    feedback(app, Status::Paused);
    draw(app, "paused.png")?;
    ensure!(app.home.recording_status == Some("录屏已暂停"), "暂停状态未同步");
    feedback(app, Status::Resumed);
    feedback(app, Status::Finishing);
    draw(app, "saving.png")?;
    ensure!(
        app.delivery.copied.is_empty() && app.home.recording_status == Some("正在保存录屏"),
        "文件未完成就尝试复制"
    );
    app.prefs.recording.auto_copy = true;
    app.prefs.recording.hide_after_copy = false;
    feedback(app, Status::Saved(path.clone()));
    settle(app)?;
    draw(app, "finished.png")?;
    let desired = Content::file(&path)?;
    ensure!(
        !app.recording_busy()
            && app.home.recording_status.is_none()
            && app.delivery.copied.len() == 1
            && app.delivery.copied[0].formats().eq(desired.formats()),
        "未复制刚完成的视频"
    );
    click::<Bar>(app, h, COPY)?;
    settle(app)?;
    ensure!(app.delivery.copied.len() == 2, "重复手动复制视频无效");
    click::<Bar>(app, h, CLOSE)?;
    ensure!(!app.panels.has(h), "完成态工具条未关闭");
    Ok(())
}
