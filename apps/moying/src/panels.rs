//! 每个面板拥有一个 HWND 和一份独立的交互状态。事件处理期间暂时取出面板，
//! 允许同一动作打开其他窗口、延迟回调或释放所属会话。
use crate::app::App;
use anyhow::{Context, Result};
use std::{any::Any, collections::HashMap};
use ui::{
    widgets::Controls,
    window::{self as win, Event, Window},
    Canvas, Factory,
};
use windows_sys::Win32::{Foundation::*, UI::WindowsAndMessaging::*};

pub trait Panel: Any {
    fn draw(&mut self, c: &Canvas, u: &mut Controls, app: &App);
    fn event(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()>;
    fn before(&mut self, _w: &mut Window, _e: Event, _app: &mut App) -> Result<bool> {
        Ok(false)
    }
    fn close(&mut self, _w: &mut Window, _app: &mut App) {}
    fn settings(&mut self, _w: &mut Window, _app: &mut App) {}
    fn busy(&self) -> bool {
        false
    }
}
pub struct Node {
    pub win: Window,
    pub panel: Box<dyn Panel>,
    pub serial: u64,
}
#[derive(Default)]
pub struct Panels {
    map: HashMap<HWND, Node>,
    serial: u64,
}
impl Panels {
    pub fn find<P: Panel>(&self) -> Option<HWND> {
        self.map.iter().find(|(_, n)| ((&*n.panel) as &dyn Any).is::<P>()).map(|(h, _)| *h)
    }
    pub fn get<P: Panel>(&self, h: HWND) -> Option<&P> {
        (self.map.get(&h)?.panel.as_ref() as &dyn Any).downcast_ref()
    }
    pub fn all<P: Panel>(&self) -> Vec<HWND> {
        self.map.keys().filter(|&&h| self.get::<P>(h).is_some()).copied().collect()
    }
    pub fn any_busy(&self) -> bool {
        self.map.values().any(|v| v.panel.busy())
    }
    pub fn any_visible(&self) -> bool {
        self.map.keys().any(|&h| win::visible(h))
    }
    pub fn has_modal(&self) -> bool {
        self.map
            .keys()
            .any(|&h| unsafe { windows_sys::Win32::UI::Input::KeyboardAndMouse::IsWindowEnabled(h) == 0 })
    }
    pub fn has(&self, h: HWND) -> bool {
        self.map.contains_key(&h)
    }
    pub fn token(&self, h: HWND) -> Option<u64> {
        self.map.get(&h).map(|v| v.serial)
    }
}
impl App {
    pub fn register_panel<P: Panel>(&mut self, w: Window, p: P) -> HWND {
        let h = w.hwnd;
        self.panels.serial += 1;
        self.panels.map.insert(h, Node { win: w, panel: Box::new(p), serial: self.panels.serial });
        h
    }
    pub fn panel<P: Panel>(&mut self, w: Window, p: P, activate: bool) -> HWND {
        let h = self.register_panel(w, p);
        #[cfg(feature = "qa")]
        if self.delivery.dry_run {
            return h;
        }
        win::show(h, activate);
        win::invalidate(h);
        h
    }
    fn with_node<T>(&mut self, h: HWND, cb: impl FnOnce(&mut Node, &mut App) -> T) -> Option<T> {
        let mut node = self.panels.map.remove(&h)?;
        let is_bar = (node.panel.as_ref() as &dyn Any).is::<crate::record::Bar>();
        let old = std::mem::replace(&mut self.current_serial, node.serial);
        let result = cb(&mut node, self);
        self.current_serial = old;
        if node.win.closed || !platform::valid_window(h) {
            node.panel.close(&mut node.win, self)
        } else {
            self.panels.map.insert(h, node);
        }
        if is_bar && self.recording_status() != self.home.recording_status {
            self.update_tray()
        }
        Some(result)
    }
    pub fn with<P: Panel, T>(
        &mut self,
        h: HWND,
        cb: impl FnOnce(&mut P, &mut Window, &mut App) -> T,
    ) -> Option<T> {
        self.with_node(h, |node, app| {
            let p = (node.panel.as_mut() as &mut dyn Any).downcast_mut::<P>()?;
            Some(cb(p, &mut node.win, app))
        })
        .flatten()
    }
    pub fn close_panel(&mut self, h: HWND) {
        self.with_node(h, |n, _| n.win.close());
    }
    pub fn dismiss<P: Panel>(&mut self) {
        for h in self.panels.all::<P>() {
            self.close_panel(h)
        }
    }
    pub fn update_panels(&mut self) {
        for h in self.panels.map.keys().copied().collect::<Vec<_>>() {
            self.with_node(h, |n, app| {
                n.panel.settings(&mut n.win, app);
                n.win.repaint()
            });
        }
    }
    pub fn shutdown_panels(&mut self) {
        for h in self.panels.map.keys().copied().collect::<Vec<_>>() {
            self.close_panel(h)
        }
    }
    pub fn panel_event(&mut self, e: Event) -> Result<()> {
        self.with_node(e.hwnd, |node, app| {
            let (p, w) = (&mut node.panel, &mut node.win);
            if e.msg == WM_PAINT {
                if win::visible(e.hwnd) && unsafe { IsIconic(e.hwnd) } == 0 {
                    if app.factory.is_none() {
                        app.factory = Some(Factory::new()?)
                    }
                    let f = app.factory.as_ref().context("绘制设备不可用")?;
                    w.paint(f, |c, u| p.draw(c, u, app))?
                }
                return Ok(());
            }
            if e.msg == WM_DPICHANGED {
                w.handle_dpi(e);
            }
            if e.msg == WM_DESTROY {
                w.close();
                return Ok(());
            }
            if p.before(w, e, app)? {
                return Ok(());
            }
            if let Some(event) = w.controls.route(e) {
                p.event(w, event, app)?
            }
            Ok(())
        })
        .unwrap_or(Ok(()))
    }
}

/// 仅阻塞所属窗口。对话框跟随截图层置顶，长图或设置页打开时不影响其他应用。
pub struct Modal {
    pub owner: HWND,
}
impl Modal {
    pub fn create(owner: HWND, title: &str, w: i32, h: i32) -> Result<(Window, Self)> {
        use windows_sys::Win32::UI::Input::KeyboardAndMouse::EnableWindow;
        let on_top = unsafe { GetWindowLongW(owner, GWL_EXSTYLE) as u32 & WS_EX_TOPMOST != 0 };
        let at =
            if win::rect(owner).contains(win::cursor()) { win::cursor() } else { win::rect(owner).center() };
        let window = Window::create(
            title,
            win::centered(w + 16, h + 39, at),
            WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU | WS_THICKFRAME,
            WS_EX_DLGMODALFRAME | if on_top { WS_EX_TOPMOST } else { 0 },
            owner,
        )?;
        unsafe {
            EnableWindow(owner, 0);
        }
        Ok((window, Self { owner }))
    }
}
impl Drop for Modal {
    fn drop(&mut self) {
        if platform::valid_window(self.owner) {
            unsafe {
                windows_sys::Win32::UI::Input::KeyboardAndMouse::EnableWindow(self.owner, 1);
                if win::visible(self.owner) {
                    SetForegroundWindow(self.owner);
                    win::invalidate(self.owner)
                }
            }
        }
    }
}
