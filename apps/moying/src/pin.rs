use crate::{
    app::App,
    delivery::{Destination, Export},
    panels::Panel,
};
use anyhow::Result;
use document::{Document, Frame, Page};
use platform::{shell::Menu, Pixels, Point, Rect};
use std::time::{Duration, Instant};
use ui::{
    widgets::Controls,
    window::{self as win, Event, Window},
    Canvas, WHITE,
};
use windows_sys::Win32::{
    Foundation::HWND,
    UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
};

pub struct Zoom {
    pub ratio: f64,
    target: f64,
    changed: Option<Instant>,
    time: Instant,
}
impl Default for Zoom {
    fn default() -> Self {
        Self { ratio: 1., target: 1., changed: None, time: Instant::now() }
    }
}
impl Zoom {
    pub fn moving(&self) -> bool {
        self.ratio != self.target
    }
    pub fn wheel(&mut self, delta: i32, step: i32, max: f64) {
        let factor = (1. + step as f64 / 100.).powf(delta as f64 / 120.);
        let mut to = self.target * factor;
        if (to - self.ratio) * (delta as f64) < 0. {
            to = self.ratio * factor
        }
        let mut animate = 0i32;
        unsafe {
            SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION, 0, (&mut animate as *mut i32).cast(), 0);
        }
        if !self.moving() {
            self.time = Instant::now() - Duration::from_millis(if animate == 0 { 512 } else { 4 })
        }
        self.target = if (to - 1.).abs() < 0.000001 { 1. } else { to.clamp(0.25, max) };
        self.changed = Some(Instant::now());
    }
    pub fn tick(&mut self) -> bool {
        if !self.moving() {
            return false;
        }
        let dt = self.time.elapsed().as_secs_f64();
        self.time = Instant::now();
        self.changed = Some(self.time);
        let gap = (self.target / self.ratio).ln();
        self.ratio = if gap.abs() < 0.0005 || dt > 0.3 {
            self.target
        } else {
            self.ratio * (gap * (1. - (-dt / 0.032).exp())).clamp(-0.028, 0.028).exp()
        };
        true
    }
    pub fn stop(&mut self) {
        self.target = self.ratio
    }
    pub fn reset(&mut self) {
        *self = Self::default();
        self.changed = Some(Instant::now())
    }
    pub fn badge(&self, c: &Canvas, area: Rect, px: i32, sticky: bool) {
        if !(sticky && self.ratio > 1. || self.changed.is_some_and(|t| t.elapsed() < Duration::from_secs(1)))
        {
            return;
        }
        let text = format!("{:.0}%", self.ratio * 100.);
        let w = px * 3 + 20;
        let h = px * 2;
        let r = Rect::new(area.right() - w - 10, area.bottom() - h - 10, w, h).fitted(area);
        c.round(r, 7., 0xb8181716);
        c.center(&text, r, px, WHITE)
    }
}

pub struct Pin {
    image: Pixels,
    initial: Rect,
    zoom: Zoom,
    maximum: f64,
    enabled: bool,
    grab: Option<Point>,
    screen: Point,
    fraction: (f64, f64),
    visible: Rect,
    busy: bool,
}
impl App {
    pub fn pin(&mut self, image: Pixels, bounds: Option<Rect>) -> Result<HWND> {
        let initial = bounds.unwrap_or_else(|| fit(&image, win::cursor()));
        let mut win = Window::popup("墨影 · 截图贴图", initial, true)?;
        win.physical = true;
        win.rounded(false);
        let maximum = (32_000_000. / initial.w as f64 / initial.h as f64)
            .sqrt()
            .min(32760. / initial.w.max(initial.h) as f64)
            .clamp(1., 8.);
        let view = Pin {
            image,
            initial,
            zoom: Zoom::default(),
            maximum,
            enabled: self.prefs.pin_zoom,
            grab: None,
            screen: Point::default(),
            fraction: (0., 0.),
            visible: initial.at(0, 0),
            busy: false,
        };
        Ok(self.panel(win, view, true))
    }
}
pub fn fit(image: &Pixels, p: Point) -> Rect {
    let bounds = win::work(p);
    let ratio = 1f32.min(bounds.w as f32 / image.width() as f32).min(bounds.h as f32 / image.height() as f32);
    let s = image.size().scaled(ratio);
    Rect::new(p.x - s.w / 2, p.y - s.h / 2, s.w.max(1), s.h.max(1)).fitted(bounds)
}
impl Pin {
    fn anchor(&mut self, w: &Window, screen: Point) {
        let r = w.bounds();
        if self.screen != screen
            || (self.fraction.0 * r.w as f64).round() as i32 != screen.x - r.x
            || (self.fraction.1 * r.h as f64).round() as i32 != screen.y - r.y
        {
            self.screen = screen;
            self.fraction =
                ((screen.x - r.x) as f64 / r.w.max(1) as f64, (screen.y - r.y) as f64 / r.h.max(1) as f64);
        }
    }
    fn resize(&mut self, w: &mut Window) {
        let size = self.initial.at(0, 0).scaled(self.zoom.ratio as f32);
        let grab = Point::new(
            (self.fraction.0 * size.w as f64).round() as _,
            (self.fraction.1 * size.h as f64).round() as _,
        );
        let r = Rect::new(self.screen.x - grab.x, self.screen.y - grab.y, size.w.max(1), size.h.max(1));
        if self.grab.is_some() {
            self.grab = Some(grab)
        }
        win::set_bounds(w.hwnd, r);
        self.visible = win::work(self.screen).intersect(r).shift(-r.x, -r.y);
        w.repaint();
        win::timer(w.hwnd, 2, 1050);
    }
    fn output(&mut self, w: &Window, app: &mut App, save: bool) -> Result<()> {
        if self.busy {
            return Ok(());
        }
        let h = w.hwnd;
        let dest = if save {
            let Some(v) = Destination::pick(h)? else { return Ok(()) };
            Some(v)
        } else {
            None
        };
        self.busy = true;
        let job = Export {
            doc: Document::new(Page::single(self.image.clone())),
            frame: Frame::default(),
            save: dest,
            copy: !save,
            image: false,
            archive: None,
            share: false,
        };
        app.export(h, job, move |app, r| {
            app.with::<Self, _>(h, |pin, _, _| pin.busy = false);
            if let Err(e) = r {
                platform::warn(h, "截图贴图", &format!("{e:#}"))
            }
        });
        Ok(())
    }
}
impl Panel for Pin {
    fn settings(&mut self, w: &mut Window, app: &mut App) {
        if !app.prefs.pin_zoom && self.enabled {
            let center = self.visible.center();
            self.anchor(w, win::screen_point(w.hwnd, center));
            self.zoom = Zoom::default();
            self.resize(w)
        }
        self.enabled = app.prefs.pin_zoom;
    }
    fn draw(&mut self, c: &Canvas, u: &mut Controls, app: &App) {
        c.clear(0x272a31);
        c.image(&self.image, u.area);
        if self.enabled {
            self.zoom.badge(c, self.visible, (app.prefs.font - 1).max(11), true)
        }
    }
    fn busy(&self) -> bool {
        self.busy
    }
    fn event(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()> {
        match e.msg {
            WM_CLOSE => {
                if !self.busy {
                    w.close()
                }
            }
            WM_KEYDOWN if e.w as u16 == VK_ESCAPE && !self.busy => w.close(),
            WM_KEYDOWN if e.ctrl() && matches!(e.w as u16, VK_C | VK_S) => {
                self.output(w, app, e.w as u16 == VK_S)?
            }
            WM_LBUTTONDBLCLK if self.enabled => {
                self.grab = None;
                win::mouse_capture(w.hwnd, false);
                self.anchor(w, e.screen);
                self.zoom.reset();
                self.resize(w);
            }
            WM_LBUTTONDOWN | WM_LBUTTONDBLCLK => {
                self.zoom.stop();
                self.grab = Some(e.pt);
                win::mouse_capture(w.hwnd, true);
            }
            WM_MOUSEMOVE => {
                win::set_cursor(w.hwnd, IDC_SIZEALL);
                if let Some(grab) = self.grab {
                    self.screen = e.screen;
                    let r = w.bounds().at(e.screen.x - grab.x, e.screen.y - grab.y);
                    win::set_bounds(w.hwnd, r);
                    self.visible = win::work(e.screen).intersect(r).shift(-r.x, -r.y);
                    if self.zoom.ratio != 1. {
                        w.repaint()
                    }
                }
            }
            WM_LBUTTONUP | WM_CAPTURECHANGED => {
                self.grab = None;
                win::mouse_capture(w.hwnd, false)
            }
            WM_MOUSEWHEEL if self.enabled => {
                self.anchor(w, e.screen);
                self.zoom.wheel(e.wheel(), app.prefs.zoom_step, self.maximum);
                self.zoom.tick();
                self.resize(w);
                win::timer(w.hwnd, 1, 12)
            }
            WM_TIMER if e.w == 1 => {
                if self.zoom.tick() {
                    self.resize(w)
                } else {
                    win::cancel_timer(w.hwnd, 1)
                }
            }
            WM_TIMER if e.w == 2 => {
                win::cancel_timer(w.hwnd, 2);
                w.repaint()
            }
            WM_RBUTTONUP => {
                let mut menu = Menu::default();
                menu.add("复制图片").add("另存为…").sep().add("关闭贴图");
                match menu.show(w.hwnd, e.screen) {
                    Some(0) => self.output(w, app, false)?,
                    Some(1) => self.output(w, app, true)?,
                    Some(3) if !self.busy => w.close(),
                    _ => {}
                }
            }
            _ => {}
        }
        Ok(())
    }
}
#[cfg(feature = "qa")]
pub fn verify(app: &mut App, out: &std::path::Path, f: &ui::Factory) -> Result<()> {
    use crate::qa::{render, settle, until};
    use anyhow::ensure;
    let source = platform::pixels::decode(include_bytes!("../../../assets/ink-home.png"), 512)?;
    let bounds = source.size().at(230, 175);
    let h = app.pin(source.clone(), Some(bounds))?;
    let anchor = bounds.top_left().shift(115, 56);
    let send = |a: &mut App, msg, w, screen: Point, mods| {
        a.dispatch(Event {
            hwnd: h,
            msg,
            w,
            l: 0,
            pt: win::client_point(h, screen),
            screen,
            mods,
            time: 0,
            suggested: None,
        })
    };
    let wheel = |a: &mut App| send(a, WM_MOUSEWHEEL, 120 << 16, anchor, 0);
    wheel(app)?;
    ensure!(win::rect(h) == bounds, "默认不应缩放贴图");
    app.prefs.pin_zoom = true;
    app.update_panels();
    wheel(app)?;
    until(app, "贴图缩放", |a| a.panels.get::<Pin>(h).is_some_and(|p| !p.zoom.moving()))?;
    let resized = win::rect(h);
    ensure!(
        resized.w > bounds.w
            && ((anchor.x - resized.x) as f64 / resized.w as f64 - 115. / bounds.w as f64).abs() < 0.005,
        "贴图缩放锚点偏移"
    );
    render::<Pin>(app, h, f, Some(&out.join("pin.png")))?;
    send(app, WM_LBUTTONDBLCLK, 1, anchor, 0)?;
    ensure!(win::rect(h) == bounds, "双击复位偏移");
    send(app, WM_LBUTTONDOWN, 1, anchor, 0)?;
    send(app, WM_MOUSEMOVE, 1, anchor.shift(33, -21), 0)?;
    send(app, WM_LBUTTONUP, 0, anchor.shift(33, -21), 0)?;
    ensure!(win::rect(h) == bounds.shift(33, -21), "拖动未移动整个贴图窗口");
    wheel(app)?;
    send(app, WM_KEYDOWN, VK_C as usize, anchor, MOD_CONTROL)?;
    settle(app)?;
    let copy = app.delivery.copied.first().unwrap().formats().next().unwrap().1;
    let image = platform::pixels::decode(copy, 0)?;
    ensure!(image.size() == source.size() && image.bytes() == source.bytes(), "缩放后未复制原尺寸内容");
    send(app, WM_KEYDOWN, VK_ESCAPE as usize, anchor, 0)?;
    ensure!(!app.panels.has(h), "贴图未关闭");
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn reverse_and_reset() {
        let mut v = Zoom::default();
        v.wheel(120, 8, 8.);
        v.tick();
        assert!(v.ratio > 1.);
        v.wheel(-240, 8, 8.);
        v.tick();
        assert!(v.target <= v.ratio);
        v.reset();
        assert!(!v.moving() && v.ratio == 1.);
    }
}
