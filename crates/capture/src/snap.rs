use platform::{Point, Rect};
use std::{
    collections::HashMap,
    ptr::{null, null_mut},
};
use ui::window as win;
use windows_sys::Win32::{
    Foundation::*,
    Graphics::{Dwm::*, Gdi::*},
    UI::WindowsAndMessaging::*,
};

#[derive(Debug, Clone, Copy, Eq, PartialEq)]
pub enum Mode {
    Screenshot,
    Recording,
    Long,
}
#[derive(Debug, Clone, Copy, Eq, PartialEq)]
pub enum Kind {
    Window,
    Area,
    Display,
    Child,
    Caption,
}
#[derive(Debug, Clone, Copy, Eq, PartialEq)]
pub struct Target {
    pub kind: Kind,
    pub bounds: Rect,
    pub hwnd: isize,
    pub pid: u32,
}
impl Target {
    pub fn area(bounds: Rect) -> Self {
        Self { kind: Kind::Area, bounds, hwnd: 0, pid: 0 }
    }
    pub fn display(bounds: Rect) -> Self {
        Self { kind: Kind::Display, ..Self::area(bounds) }
    }
    pub fn valid_window(self) -> bool {
        self.pid != 0
            && self.hwnd != 0
            && owner(self.hwnd as HWND) == self.pid
            && unsafe { IsIconic(self.hwnd as HWND) == 0 }
    }
    pub fn caption(self) -> &'static str {
        match self.kind {
            Kind::Window => "窗口",
            Kind::Area => "区域",
            Kind::Display => "整屏",
            Kind::Child => "子窗体",
            Kind::Caption => "标题栏",
        }
    }
}
#[allow(clippy::not_unsafe_ptr_arg_deref)] // 查询系统句柄对应的进程。
pub fn owner(hwnd: HWND) -> u32 {
    let mut pid = 0;
    unsafe {
        if !hwnd.is_null() {
            GetWindowThreadProcessId(hwnd, &mut pid);
        }
    }
    pid
}
fn class(hwnd: HWND) -> String {
    let mut buf = [0; 160];
    unsafe {
        GetClassNameW(hwnd, buf.as_mut_ptr(), buf.len() as i32);
    }
    platform::string(&buf)
}
fn is_shell(h: HWND) -> bool {
    matches!(
        class(h).as_str(),
        "" | "Progman"
            | "WorkerW"
            | "Shell_TrayWnd"
            | "Shell_SecondaryTrayWnd"
            | "tooltips_class32"
            | "SysShadow"
    )
}
pub struct WindowLease {
    hwnd: HWND,
    pid: u32,
    maximized: bool,
    pub hidden: bool,
}
impl WindowLease {
    fn on_screen(h: HWND) -> bool {
        win::visible(h) && unsafe { IsIconic(h) == 0 }
    }
    pub fn take(h: HWND) -> Self {
        Self::for_capture(h, null_mut())
    }
    pub fn for_capture(h: HWND, home: HWND) -> Self {
        let pid = owner(h);
        // 只允许本次截图仍可见的主窗（含设置页）。不能借用同进程的截图层、录屏条等窗口。
        let allowed = pid != 0
            && (pid != std::process::id() || h == home)
            && Self::on_screen(h)
            && !is_shell(h)
            && unsafe { h != GetShellWindow() && h != GetDesktopWindow() };
        Self { hwnd: h, pid: if allowed { pid } else { 0 }, maximized: false, hidden: false }
    }
    pub fn available(&self) -> bool {
        self.pid != 0 && owner(self.hwnd) == self.pid
    }
    /// ShowWindowAsync 只表示请求已发出，重新采集前以窗口的实际状态校正勾选。
    pub fn confirm(&mut self) -> bool {
        let expected = self.hidden;
        let valid = self.available();
        self.hidden = valid && !Self::on_screen(self.hwnd);
        valid && self.hidden == expected
    }
    pub fn set(&mut self, hide: bool) {
        if self.hidden == hide || !self.available() {
            return;
        }
        unsafe {
            if hide {
                if !Self::on_screen(self.hwnd) {
                    return;
                }
                self.maximized = IsZoomed(self.hwnd) != 0;
                self.hidden = ShowWindowAsync(self.hwnd, SW_MINIMIZE) != 0;
            } else {
                let how = if self.maximized { SW_SHOWMAXIMIZED } else { SW_SHOWNOACTIVATE };
                if ShowWindowAsync(self.hwnd, how) != 0 {
                    self.hidden = false;
                }
            }
        }
    }
}
impl Drop for WindowLease {
    fn drop(&mut self) {
        self.set(false)
    }
}

#[derive(Debug, Clone)]
pub struct Displays(pub Vec<Rect>);
impl Displays {
    pub fn get() -> Self {
        unsafe extern "system" fn visit(h: HMONITOR, _: HDC, _: *mut RECT, data: LPARAM) -> i32 {
            let list = &mut *(data as *mut Vec<Rect>);
            list.push(platform::geometry::rect(win::monitor_info(h).monitorInfo.rcMonitor));
            1
        }
        let mut v: Vec<Rect> = vec![];
        unsafe {
            EnumDisplayMonitors(null_mut(), null(), Some(visit), (&mut v as *mut Vec<Rect>) as _);
        }
        if v.is_empty() {
            v.push(win::desktop())
        }
        Self(v)
    }
    pub fn single(&self, r: Rect) -> bool {
        self.0.iter().any(|m| m.encloses(r))
    }
    pub fn at(&self, p: Point) -> Rect {
        self.0.iter().copied().find(|r| r.contains(p)).unwrap_or_else(|| win::display(p))
    }
}

#[derive(Clone, Debug)]
struct Part {
    target: Target,
    client: Rect,
    caption: Option<Rect>,
    children: Vec<usize>,
}
fn part(hwnd: HWND, target: Target) -> Option<Part> {
    unsafe {
        let mut info = WINDOWINFO { cbSize: size_of::<WINDOWINFO>() as _, ..Default::default() };
        if GetWindowInfo(hwnd, &mut info) == 0 {
            return None;
        }
        let mut actual = target;
        if target.kind == Kind::Child {
            if info.dwStyle & WS_VISIBLE == 0 || info.dwExStyle & WS_EX_TRANSPARENT != 0 {
                return None;
            }
            actual.bounds = target.bounds.intersect(platform::geometry::rect(info.rcWindow));
            if actual.bounds.w < 3 || actual.bounds.h < 3 {
                return None;
            }
        }
        let r = actual.bounds;
        let mut t = TITLEBARINFO { cbSize: size_of::<TITLEBARINFO>() as _, ..Default::default() };
        let caption = if info.dwStyle & WS_CAPTION == WS_CAPTION
            && GetTitleBarInfo(hwnd, &mut t) != 0
            && t.rgstate[0] & 0x18000 == 0
            && t.rcTitleBar.right > t.rcTitleBar.left
            && t.rcTitleBar.bottom > t.rcTitleBar.top
            && t.rcTitleBar.bottom > r.y
            && t.rcTitleBar.bottom < r.bottom()
        {
            Some(Rect::edges(r.x, r.y, r.right(), t.rcTitleBar.bottom))
        } else {
            None
        };
        Some(Part {
            target: actual,
            caption,
            client: r.intersect(platform::geometry::rect(info.rcClient)),
            children: vec![],
        })
    }
}
#[derive(Clone, Debug)]
struct Root {
    parts: Vec<Part>,
}
impl Root {
    fn read(target: Target) -> Self {
        struct Walker {
            nodes: Vec<Part>,
            ids: HashMap<HWND, usize>,
        }
        unsafe extern "system" fn visit(h: HWND, data: LPARAM) -> i32 {
            let state = &mut *(data as *mut Walker);
            if let Some(&parent) = state.ids.get(&GetAncestor(h, GA_PARENT)) {
                let target = Target { kind: Kind::Child, ..Target::area(state.nodes[parent].client) };
                if let Some(child) = part(h, target) {
                    let id = state.nodes.len();
                    state.nodes.push(child);
                    state.nodes[parent].children.push(id);
                    state.ids.insert(h, id);
                }
            }
            1
        }
        let h = target.hwnd as HWND;
        let node = part(h, target).unwrap_or(Part {
            target,
            client: target.bounds,
            caption: None,
            children: vec![],
        });
        let mut state = Walker { nodes: vec![node], ids: HashMap::from([(h, 0)]) };
        unsafe {
            EnumChildWindows(h, Some(visit), (&mut state as *mut Walker) as _);
        }
        Self { parts: state.nodes }
    }
    fn path(&self, p: Point, fine: bool) -> Vec<(usize, Target)> {
        let mut result = vec![];
        let mut id = 0;
        loop {
            let n = &self.parts[id];
            if result.last().is_none_or(|(_, t): &(usize, Target)| t.bounds != n.target.bounds) {
                result.push((id * 2, n.target));
            }
            if !fine {
                break;
            }
            if let Some(r) = n.caption.filter(|r| r.contains(p)) {
                result.push((id * 2 + 1, Target { kind: Kind::Caption, ..Target::area(r) }));
                break;
            }
            // 每层只进入最上面的子窗体，避免选到被遮住的兄弟窗口。
            let Some(next) = n.children.iter().find(|&&i| self.parts[i].target.bounds.contains(p)) else {
                break;
            };
            id = *next;
        }
        result
    }
}
#[derive(Clone, Debug)]
pub struct Snapshot {
    pub desktop: Rect,
    pub displays: Displays,
    roots: Vec<Root>,
    external: Vec<Target>,
}
impl Snapshot {
    pub fn read() -> Self {
        unsafe extern "system" fn visit(hwnd: HWND, data: LPARAM) -> i32 {
            let s = &mut *(data as *mut Snapshot);
            let pid = owner(hwnd);
            if pid == 0 || IsWindowVisible(hwnd) == 0 || IsIconic(hwnd) != 0 || is_shell(hwnd) {
                return 1;
            }
            let mut cloak = 0u32;
            if DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED as _, (&mut cloak as *mut u32).cast(), 4) == 0
                && cloak != 0
            {
                return 1;
            }
            let ex = GetWindowLongW(hwnd, GWL_EXSTYLE) as u32;
            if ex & WS_EX_LAYERED != 0 {
                let (mut alpha, mut flags) = (0u8, 0u32);
                if ex & WS_EX_TRANSPARENT != 0
                    || (GetLayeredWindowAttributes(hwnd, null_mut(), &mut alpha, &mut flags) != 0
                        && flags & LWA_ALPHA != 0
                        && alpha == 0)
                {
                    return 1;
                }
            }
            let mut frame = RECT::default();
            let mut r = if DwmGetWindowAttribute(
                hwnd,
                DWMWA_EXTENDED_FRAME_BOUNDS as _,
                (&mut frame as *mut RECT).cast(),
                size_of::<RECT>() as _,
            ) == 0
            {
                platform::geometry::rect(frame)
            } else {
                Rect::default()
            };
            if r.empty() {
                r = win::rect(hwnd)
            }
            if r.w < 16 || r.h < 16 {
                return 1;
            }
            let target = Target { kind: Kind::Window, bounds: r, hwnd: hwnd as isize, pid };
            if pid != std::process::id() && GetWindowTextLengthW(hwnd) > 0 && ex & WS_EX_TOOLWINDOW == 0 {
                s.external.push(target)
            }
            let bounds = r.intersect(s.desktop);
            if !bounds.empty() {
                s.roots.push(Root::read(Target { bounds, ..target }))
            }
            1
        }
        let mut out = Self::empty(win::desktop(), Displays::get());
        unsafe {
            EnumWindows(Some(visit), (&mut out as *mut Snapshot) as _);
        }
        out
    }
    pub fn empty(desktop: Rect, displays: Displays) -> Self {
        Self { desktop, displays, roots: vec![], external: vec![] }
    }
    pub fn record_target(&self, t: Target) -> Target {
        if t.kind == Kind::Display || self.external.contains(&t) {
            t
        } else {
            Target::area(t.bounds)
        }
    }
    fn at(&self, p: Point, fine: bool, mode: Mode) -> (usize, Vec<(usize, Target)>) {
        if mode == Mode::Screenshot {
            for (i, node) in self.roots.iter().enumerate() {
                if node.parts[0].target.bounds.contains(p) {
                    return (i, node.path(p, fine));
                }
            }
            let t = if self.displays.0.len() == 1 {
                Target::display(self.desktop)
            } else {
                Target::area(self.desktop)
            };
            (usize::MAX, vec![(0, t)])
        } else {
            let t = self
                .external
                .iter()
                .copied()
                .find(|t| t.bounds.contains(p))
                .unwrap_or_else(|| Target::display(self.displays.at(p)));
            (usize::MAX, vec![(0, t)])
        }
    }
}

/// 锁定使用快照中的对象身份，几何相同的两个重叠弹窗不能互换。
#[derive(Default, Debug)]
pub struct Snap {
    root: usize,
    path: Vec<(usize, Target)>,
    index: usize,
    delta: i32,
    chosen: bool,
    fine: bool,
}
impl Snap {
    pub fn update(&mut self, s: &Snapshot, p: Point, fine: bool, wheel: i32, mode: Mode) -> Target {
        let fine = fine && mode == Mode::Screenshot;
        if fine != self.fine {
            self.delta = 0;
            self.fine = fine
        }
        let (root, mut path) = s.at(p, fine || self.chosen, mode);
        if self.chosen && !fine {
            if root == self.root && path.get(self.index) == self.path.get(self.index) {
                return self.path[self.index].1;
            }
            self.chosen = false;
            path.truncate(1);
        }
        if self.root != root || self.path.last() != path.last() {
            self.chosen = false;
            self.delta = 0;
            self.index = path.len() - 1;
        }
        self.path = path;
        self.root = root;
        if fine && wheel != 0 {
            if wheel.signum() != self.delta.signum() {
                self.delta = 0
            }
            self.delta += wheel;
            let next = (self.index as i32 - self.delta / 120).clamp(0, self.path.len() as i32 - 1) as usize;
            self.delta %= 120;
            if next != self.index {
                self.chosen = true;
                self.index = next;
            }
        }
        self.index = self.index.min(self.path.len() - 1);
        self.path[self.index].1
    }
    pub fn level(&self) -> Option<(usize, usize)> {
        (self.path.len() > 1 && (self.fine || self.chosen)).then_some((self.index + 1, self.path.len()))
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    fn fixture() -> Snapshot {
        let root = Rect::new(-200, 0, 300, 300);
        let child = Rect::new(-160, 50, 220, 200);
        let mut s = Snapshot::empty(
            Rect::new(-1024, 0, 2048, 1024),
            Displays(vec![Rect::new(-1024, 0, 1024, 1024), Rect::size(1024, 1024)]),
        );
        let node = |r, children| Part { target: Target::area(r), client: r, caption: None, children };
        let mut top = node(root, vec![1]);
        top.caption = Some(Rect::new(-200, 0, 300, 30));
        s.roots.push(Root {
            parts: vec![
                top,
                node(child, vec![2, 3]),
                node(Rect::new(-130, 60, 55, 110), vec![]),
                node(Rect::new(-60, 60, 55, 110), vec![]),
            ],
        });
        s
    }
    #[test]
    fn fine_latch_and_fallback() {
        let s = fixture();
        let mut hit = Snap::default();
        let p = Point::new(-100, 90);
        let mut go = |p, f, w| hit.update(&s, p, f, w, Mode::Screenshot);
        assert_eq!(go(p, false, 0).bounds.w, 300);
        assert_eq!(go(p, true, 0).bounds.w, 55);
        assert_eq!(go(p, false, 0).bounds.w, 300);
        assert_eq!(go(p, true, 60).bounds.w, 55);
        assert_eq!(go(p, true, 60).bounds.w, 220);
        assert_eq!(go(Point::new(-30, 80), false, 0).bounds.w, 220);
        assert_eq!(go(Point::new(70, 60), false, 0).bounds.w, 300);
        assert_eq!(go(Point::new(-15, 10), true, 0).kind, Kind::Caption);
        assert_eq!(go(Point::new(-300, 30), false, 0).bounds, s.desktop);
    }
}
