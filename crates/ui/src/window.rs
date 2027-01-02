//! Win32 只在回调内取得临时消息数据。所有窗口状态由外层循环独占，防止模态窗口、
//! 剪贴板、系统拖动等嵌套消息回调再次可变借用应用状态。
// 本模块对外仅接收 HWND、HMONITOR 等系统句柄和数值光标资源，不能传入任意字符串地址。
#![allow(clippy::not_unsafe_ptr_arg_deref)]
use crate::{widgets::Controls, Canvas, Factory, Point, Rect, Surface};
use anyhow::{ensure, Result};
use platform::{instance, last_error, wide};
use std::{
    cell::RefCell,
    collections::VecDeque,
    ptr::{null, null_mut},
};
use windows_sys::Win32::{
    Foundation::*,
    Graphics::{Dwm::*, Gdi::*},
    UI::{Controls::WM_MOUSELEAVE, HiDpi::*, Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
};

pub const TRAY: u32 = WM_APP + 1;
pub const WAKE: u32 = WM_APP + 2;
pub const ACTION: u32 = WM_APP + 3;
pub const EDIT_KEY: u32 = WM_APP + 4;
pub const RESTORE: u32 = WM_APP + 5;
pub const TASKBAR: u32 = WM_APP + 6;
pub const CAPTION_DOWN: u32 = WM_APP + 7;
pub const LEAVE: u32 = WM_MOUSELEAVE;
pub const KEY: u32 = WM_KEYDOWN;
pub const SYS_KEY: u32 = WM_SYSKEYDOWN;
const CLASS: &str = "Moying.Native.Window.2";

#[derive(Clone, Copy, Debug)]
pub struct Event {
    pub hwnd: HWND,
    pub msg: u32,
    pub w: usize,
    pub l: isize,
    pub pt: Point,
    pub screen: Point,
    pub mods: u32,
    pub time: u32,
    pub suggested: Option<Rect>,
}
impl Event {
    pub fn action(self, id: u32) -> Self {
        Self { msg: ACTION, w: id as usize, ..self }
    }
    pub fn id(self) -> u32 {
        self.w as u32
    }
    pub fn wheel(self) -> i32 {
        (self.w >> 16) as i16 as i32
    }
    pub fn ctrl(self) -> bool {
        self.mods & MOD_CONTROL != 0
    }
    pub fn shift(self) -> bool {
        self.mods & MOD_SHIFT != 0
    }
    pub fn alt(self) -> bool {
        self.mods & MOD_ALT != 0
    }
}
thread_local! {
    static QUEUE:RefCell<VecDeque<Event>>=const{RefCell::new(VecDeque::new())};
    static TASKBAR_ID:std::cell::Cell<u32>=const{std::cell::Cell::new(0)};
    static ACTIVE_CURSOR:std::cell::Cell<(HWND,usize)>=const{std::cell::Cell::new((null_mut(),0))};
}
pub fn modifiers() -> u32 {
    let mut flags = 0;
    unsafe {
        for (v, m) in [
            (VK_CONTROL, MOD_CONTROL),
            (VK_SHIFT, MOD_SHIFT),
            (VK_MENU, MOD_ALT),
            (VK_LWIN, MOD_WIN),
            (VK_RWIN, MOD_WIN),
        ] {
            if GetKeyState(v as i32) < 0 {
                flags |= m
            }
        }
    }
    flags
}
pub fn next() -> Option<Event> {
    QUEUE.with_borrow_mut(|q| q.pop_front())
}
pub fn cursor() -> Point {
    let mut pt = POINT::default();
    unsafe {
        GetCursorPos(&mut pt);
    }
    platform::geometry::point(pt)
}
pub fn client_point(hwnd: HWND, pt: Point) -> Point {
    let mut pt = platform::geometry::native(pt);
    unsafe {
        ScreenToClient(hwnd, &mut pt);
    }
    platform::geometry::point(pt)
}
pub fn screen_point(hwnd: HWND, pt: Point) -> Point {
    let mut pt = platform::geometry::native(pt);
    unsafe {
        ClientToScreen(hwnd, &mut pt);
    }
    platform::geometry::point(pt)
}
pub fn rect(hwnd: HWND) -> Rect {
    let mut r = RECT::default();
    unsafe {
        GetWindowRect(hwnd, &mut r);
    }
    platform::geometry::rect(r)
}
pub fn client(hwnd: HWND) -> Rect {
    let mut r = RECT::default();
    unsafe {
        GetClientRect(hwnd, &mut r);
    }
    platform::geometry::rect(r)
}
pub fn desktop() -> Rect {
    unsafe {
        Rect::new(
            GetSystemMetrics(SM_XVIRTUALSCREEN),
            GetSystemMetrics(SM_YVIRTUALSCREEN),
            GetSystemMetrics(SM_CXVIRTUALSCREEN),
            GetSystemMetrics(SM_CYVIRTUALSCREEN),
        )
    }
}
pub fn monitor(p: Point) -> HMONITOR {
    unsafe { MonitorFromPoint(platform::geometry::native(p), MONITOR_DEFAULTTONEAREST) }
}
pub fn monitor_info(h: HMONITOR) -> MONITORINFOEXW {
    unsafe {
        let mut info = MONITORINFOEXW::default();
        info.monitorInfo.cbSize = size_of::<MONITORINFOEXW>() as _;
        GetMonitorInfoW(h, &mut info.monitorInfo);
        info
    }
}
pub fn work(p: Point) -> Rect {
    platform::geometry::rect(monitor_info(monitor(p)).monitorInfo.rcWork)
}
pub fn display(p: Point) -> Rect {
    platform::geometry::rect(monitor_info(monitor(p)).monitorInfo.rcMonitor)
}
pub fn dpi_at(p: Point) -> f32 {
    let (mut x, mut y) = (96, 96);
    unsafe {
        GetDpiForMonitor(monitor(p), MDT_EFFECTIVE_DPI, &mut x, &mut y);
    }
    x.max(96) as f32 / 96.
}
pub fn centered(w: i32, h: i32, at: Point) -> Rect {
    let s = dpi_at(at);
    let r = Rect::size(w, h).scaled(s);
    let bounds = work(at).inflate(-8);
    let center = bounds.center();
    r.at(center.x - r.w / 2, center.y - r.h / 2).fitted(bounds)
}
pub fn set_bounds(hwnd: HWND, r: Rect) {
    if rect(hwnd) != r {
        unsafe {
            SetWindowPos(
                hwnd,
                null_mut(),
                r.x,
                r.y,
                r.w,
                r.h,
                SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOOWNERZORDER,
            );
        }
    }
}
pub fn invalidate(hwnd: HWND) {
    if hwnd.is_null() {
        return;
    }
    unsafe {
        InvalidateRect(hwnd, null(), 0);
    }
}
pub fn post(hwnd: HWND, msg: u32, w: usize, l: isize) {
    unsafe {
        PostMessageW(hwnd, msg, w, l);
    }
}
pub fn show(hwnd: HWND, activate: bool) {
    unsafe {
        let how = if !activate {
            SW_SHOWNOACTIVATE
        } else if IsIconic(hwnd) != 0 {
            SW_RESTORE
        } else {
            SW_SHOW
        };
        ShowWindow(hwnd, how);
        // 开机隐藏启动时第一次 ShowWindow 可能被系统改写。
        if IsWindowVisible(hwnd) == 0 {
            ShowWindow(hwnd, how);
        }
        if activate {
            SetForegroundWindow(hwnd);
        }
    }
}
pub fn hide(hwnd: HWND) {
    unsafe {
        ShowWindow(hwnd, SW_HIDE);
    }
}
pub fn visible(hwnd: HWND) -> bool {
    unsafe { IsWindowVisible(hwnd) != 0 }
}
pub fn foreground() -> HWND {
    unsafe { GetForegroundWindow() }
}
pub fn drag(hwnd: HWND) {
    unsafe {
        ReleaseCapture();
        SendMessageW(hwnd, WM_NCLBUTTONDOWN, HTCAPTION as usize, 0);
    }
}
pub fn timer(hwnd: HWND, id: usize, ms: u32) {
    unsafe {
        SetTimer(hwnd, id, ms, None);
    }
}
pub fn cancel_timer(hwnd: HWND, id: usize) {
    unsafe {
        KillTimer(hwnd, id);
    }
}
pub fn mouse_capture(hwnd: HWND, on: bool) {
    unsafe {
        if on {
            SetCapture(hwnd);
        } else if GetCapture() == hwnd {
            ReleaseCapture();
        }
    }
}
pub fn flush() {
    unsafe {
        DwmFlush();
    }
}
pub fn set_cursor(hwnd: HWND, kind: *const u16) {
    if kind as usize > u16::MAX as usize {
        return;
    }
    ACTIVE_CURSOR.set((hwnd, kind as usize));
    unsafe {
        SetCursor(LoadCursorW(null_mut(), kind));
    }
}
pub fn app_icon() -> HICON {
    unsafe {
        let icon = LoadIconW(instance(), 101usize as _);
        if icon.is_null() {
            LoadIconW(null_mut(), IDI_APPLICATION)
        } else {
            icon
        }
    }
}
pub fn register() -> Result<()> {
    unsafe {
        TASKBAR_ID.set(RegisterWindowMessageW(wide("TaskbarCreated").as_ptr()));
        let name = wide(CLASS);
        let wc = WNDCLASSEXW {
            cbSize: size_of::<WNDCLASSEXW>() as _,
            style: CS_DBLCLKS | CS_HREDRAW | CS_VREDRAW,
            lpfnWndProc: Some(procedure),
            hInstance: instance(),
            hIcon: app_icon(),
            hIconSm: app_icon(),
            hCursor: LoadCursorW(null_mut(), IDC_ARROW),
            lpszClassName: name.as_ptr(),
            ..Default::default()
        };
        if RegisterClassExW(&wc) == 0 && GetLastError() != ERROR_CLASS_ALREADY_EXISTS {
            return Err(last_error().into());
        }
    }
    Ok(())
}
unsafe extern "system" fn procedure(hwnd: HWND, msg: u32, w: usize, l: isize) -> isize {
    if msg == WM_ERASEBKGND {
        return 1;
    }
    if matches!(msg, WM_CTLCOLORSTATIC | WM_CTLCOLOREDIT) {
        SetBkColor(w as HDC, 0xffffff);
        SetTextColor(w as HDC, 0x352d25);
        return GetStockObject(WHITE_BRUSH) as isize;
    }
    if msg == WM_SETCURSOR && l as u16 == HTCLIENT as u16 {
        let (active, id) = ACTIVE_CURSOR.get();
        if hwnd == active && id != 0 {
            SetCursor(LoadCursorW(null_mut(), id as _));
            return 1;
        }
    }
    if msg == WM_GETMINMAXINFO {
        let info = &mut *(l as *mut MINMAXINFO);
        info.ptMinTrackSize = if GetWindowLongW(hwnd, GWL_STYLE) as u32 & WS_THICKFRAME != 0 {
            let scale = GetDpiForWindow(hwnd).max(96) as f32 / 96.;
            let size = Rect::size(604, 365).scaled(scale);
            let area = work(rect(hwnd).center());
            POINT { x: size.w.min(area.w.max(1)), y: size.h.min(area.h.max(1)) }
        } else {
            POINT { x: 1, y: 1 }
        };
        let desk = desktop();
        info.ptMaxTrackSize = POINT { x: desk.w.max(32767), y: desk.h.max(32767) };
        return 0;
    }
    let taskbar = msg >= 0xc000 && msg == TASKBAR_ID.get();
    let forward = matches!(
        msg,
        WM_SIZE
            | WM_MOVE
            | WM_SETFOCUS
            | WM_KILLFOCUS
            | WM_SHOWWINDOW
            | WM_DESTROY
            | WM_ACTIVATE
            | WM_ENTERSIZEMOVE
            | WM_EXITSIZEMOVE
            | WM_DISPLAYCHANGE
            | WM_CAPTURECHANGED
            | WM_CANCELMODE
            | WM_ENDSESSION
            | WM_SETTINGCHANGE
    );
    if taskbar
        || forward
        || matches!(
            msg,
            WM_CLOSE
                | WM_COMMAND
                | WM_MOUSEMOVE
                | WM_LBUTTONDOWN
                | WM_LBUTTONUP
                | WM_LBUTTONDBLCLK
                | WM_RBUTTONUP
                | WM_RBUTTONDOWN
                | WM_MBUTTONDOWN
                | WM_MBUTTONUP
                | WM_MOUSEWHEEL
                | WM_MOUSEHWHEEL
                | LEAVE
                | WM_KEYDOWN
                | WM_KEYUP
                | WM_SYSKEYDOWN
                | WM_SYSKEYUP
                | WM_TIMER
                | WM_HOTKEY
                | WM_PAINT
                | WM_DPICHANGED
                | TRAY
                | WAKE
                | ACTION
                | EDIT_KEY
                | CAPTION_DOWN
                | RESTORE
                | WM_CONTEXTMENU
        )
    {
        if msg == WM_SYSKEYDOWN && w == VK_F4 as usize {
            return DefWindowProcW(hwnd, msg, w, l);
        }
        if msg == WM_PAINT {
            let mut ps = PAINTSTRUCT::default();
            BeginPaint(hwnd, &mut ps);
            EndPaint(hwnd, &ps);
        }
        if msg == WM_MOUSEMOVE {
            let mut track = TRACKMOUSEEVENT {
                cbSize: size_of::<TRACKMOUSEEVENT>() as _,
                dwFlags: TME_LEAVE,
                hwndTrack: hwnd,
                dwHoverTime: 0,
            };
            TrackMouseEvent(&mut track);
        }
        let (pt, screen) = if matches!(
            msg,
            WM_MOUSEMOVE
                | WM_LBUTTONDOWN
                | WM_LBUTTONUP
                | WM_LBUTTONDBLCLK
                | WM_RBUTTONUP
                | WM_RBUTTONDOWN
                | WM_MBUTTONDOWN
                | WM_MBUTTONUP
        ) {
            let p = platform::geometry::mouse(l);
            (p, screen_point(hwnd, p))
        } else if msg == CAPTION_DOWN {
            let s = screen_point(w as HWND, platform::geometry::mouse(l));
            (client_point(hwnd, s), s)
        } else {
            let s = if matches!(msg, WM_MOUSEWHEEL | WM_MOUSEHWHEEL) {
                platform::geometry::mouse(l)
            } else {
                cursor()
            };
            (client_point(hwnd, s), s)
        };
        let suggested =
            (msg == WM_DPICHANGED && l != 0).then(|| platform::geometry::rect(*(l as *const RECT)));
        let e = Event {
            hwnd,
            msg: if taskbar { TASKBAR } else { msg },
            w,
            l: if msg == WM_DPICHANGED { 0 } else { l },
            pt,
            screen,
            mods: modifiers(),
            time: GetMessageTime() as u32,
            suggested,
        };
        QUEUE.with_borrow_mut(|q| {
            if matches!(msg, WM_PAINT | WM_SIZE | WM_MOVE | WM_TIMER | WAKE)
                && q.back().is_some_and(|p| p.hwnd == hwnd && p.msg == msg && p.w == w)
            {
                q.pop_back();
            }
            q.push_back(e);
        });
        if !forward {
            return 0;
        }
    }
    DefWindowProcW(hwnd, msg, w, l)
}

pub struct Window {
    pub hwnd: HWND,
    pub scale: f32,
    pub controls: Controls,
    pub closed: bool,
    #[cfg(feature = "qa")]
    pub simulate_loss: bool,
    surface: Option<Surface>,
    software: bool,
    pub physical: bool,
}
impl Window {
    pub fn create(title: &str, rect: Rect, style: u32, ex: u32, owner: HWND) -> Result<Self> {
        let h = unsafe {
            CreateWindowExW(
                ex,
                wide(CLASS).as_ptr(),
                wide(title).as_ptr(),
                style | WS_CLIPCHILDREN,
                rect.x,
                rect.y,
                rect.w,
                rect.h,
                owner,
                null_mut(),
                instance(),
                null(),
            )
        };
        ensure!(!h.is_null(), "窗口创建失败，{}", last_error());
        let scale = dpi_at(rect.center());
        Ok(Self {
            #[cfg(feature = "qa")]
            simulate_loss: false,
            hwnd: h,
            scale,
            controls: Controls::new(h),
            closed: false,
            surface: None,
            software: false,
            physical: false,
        })
    }
    pub fn popup(title: &str, rect: Rect, topmost: bool) -> Result<Self> {
        Self::create(
            title,
            rect,
            WS_POPUP,
            WS_EX_TOOLWINDOW | if topmost { WS_EX_TOPMOST } else { 0 },
            null_mut(),
        )
    }
    pub fn rounded(&self, value: bool) {
        let pref = if value { 2u32 } else { 1 };
        unsafe {
            DwmSetWindowAttribute(self.hwnd, 33, (&pref as *const u32).cast(), 4);
        }
    }
    #[cfg(feature = "qa")]
    pub fn painted(&self) -> Option<bool> {
        self.surface.as_ref().map(|_| self.software)
    }
    pub fn paint(&mut self, f: &Factory, draw: impl FnOnce(&Canvas, &mut Controls)) -> Result<()> {
        let rect = client(self.hwnd);
        if rect.empty() {
            return Ok(());
        }
        if self.surface.is_none() {
            self.surface = Some(
                f.surface(self.hwnd, rect.w, rect.h, self.software)
                    .or_else(|_| f.surface(self.hwnd, rect.w, rect.h, true))?,
            );
        }
        let scale = if self.physical { 1. } else { self.scale };
        self.controls.begin(rect, scale);
        let result = self
            .surface
            .as_mut()
            .unwrap()
            .paint(rect.w, rect.h, |c| c.transform(scale, 0., 0., || draw(c, &mut self.controls)));
        self.controls.end();
        if !self.physical {
            self.controls.sync_tips()
        }
        #[cfg(feature = "qa")]
        let result = if std::mem::take(&mut self.simulate_loss) {
            Err(anyhow::anyhow!("测试图形设备重建"))
        } else {
            result
        };
        // 资源丢失只销毁显示缓存，不改文档和选区。下一帧使用软件目标重建。
        if let Err(err) = result {
            self.surface = None;
            if self.software {
                return Err(err);
            }
            self.software = true;
            self.repaint();
        }
        Ok(())
    }
    pub fn repaint(&self) {
        invalidate(self.hwnd)
    }
    pub fn show(&self) {
        show(self.hwnd, true)
    }
    pub fn hide(&mut self) {
        hide(self.hwnd);
        self.surface = None;
    }
    pub fn close(&mut self) {
        self.closed = true;
    }
    pub fn logical(&self, p: Point) -> Point {
        if self.physical {
            p
        } else {
            Point::new((p.x as f32 / self.scale).floor() as _, (p.y as f32 / self.scale).floor() as _)
        }
    }
    pub fn bounds(&self) -> Rect {
        rect(self.hwnd)
    }
    pub fn focus(&self) {
        unsafe {
            SetFocus(self.hwnd);
        }
    }
    pub fn handle_dpi(&mut self, e: Event) {
        self.scale = ((e.w & 65535) as f32 / 96.).max(1.);
        self.surface = None;
        if !self.physical {
            if let Some(r) = e.suggested {
                set_bounds(self.hwnd, r)
            }
        }
        self.repaint();
    }
}
impl Drop for Window {
    fn drop(&mut self) {
        self.surface = None;
        self.controls.clear();
        unsafe {
            if IsWindow(self.hwnd) != 0 {
                DestroyWindow(self.hwnd);
            }
        }
    }
}
