use super::*;
use crate::window::{self, Event};
use platform::{instance, wide};
use std::{
    collections::HashMap,
    ptr::{null, null_mut},
};
use windows_sys::Win32::{
    Foundation::*,
    Graphics::Gdi::*,
    UI::{
        Controls::*,
        Input::{Ime::*, KeyboardAndMouse::*},
        Shell::{DefSubclassProc, SetWindowSubclass},
        WindowsAndMessaging::*,
    },
};

#[derive(Clone, Copy, Debug, Default)]
pub struct EditOptions {
    pub multiline: bool,
    pub password: bool,
    pub readonly: bool,
    /// 标注输入框用 Enter 提交，Shift+Enter 换行。普通多行正文始终允许换行。
    pub confirm: bool,
    pub caption: bool,
}

struct Field {
    hwnd: HWND,
    font: HFONT,
    height: i32,
    bounds: Rect,
    clip: Option<Rect>,
    seen: bool,
    options: EditOptions,
}
impl Drop for Field {
    fn drop(&mut self) {
        unsafe {
            if IsWindow(self.hwnd) != 0 {
                DestroyWindow(self.hwnd);
            }
            if !self.font.is_null() {
                DeleteObject(self.font);
            }
        }
    }
}
unsafe fn composing(h: HWND) -> bool {
    let himc = ImmGetContext(h);
    if himc.is_null() {
        return false;
    }
    let active = ImmGetCompositionStringW(himc, GCS_COMPSTR, null_mut(), 0) > 0;
    ImmReleaseContext(h, himc);
    active
}
unsafe extern "system" fn edit_proc(h: HWND, msg: u32, w: usize, l: isize, id: usize, data: usize) -> isize {
    if msg == WM_NCDESTROY {
        CAPTIONS.with_borrow_mut(|v| v.remove(&h));
    }
    // 画布第一次按下会在原位置创建标注输入框，第二次按下可能落到子窗口。
    // 仅通知空白标注框的点击，已有文字的选词和输入法仍完全交给原生 EDIT。
    if data == 2
        && matches!(msg, WM_LBUTTONDOWN | WM_LBUTTONDBLCLK)
        && GetWindowTextLengthW(h) == 0
        && !composing(h)
    {
        SendMessageW(GetParent(h), window::CAPTION_DOWN, h as usize, l);
    }
    if matches!(msg, WM_PAINT | WM_PRINT | WM_PRINTCLIENT | WM_ERASEBKGND) {
        let pixels = CAPTIONS.with_borrow(|v| v.get(&h).map(|(_, image)| image.clone()));
        if let Some(image) = pixels {
            if msg == WM_ERASEBKGND {
                return 1;
            }
            let mut ps = PAINTSTRUCT::default();
            let dc = if msg == WM_PAINT { BeginPaint(h, &mut ps) } else { w as HDC };
            if !dc.is_null() {
                let info = BITMAPINFO {
                    bmiHeader: BITMAPINFOHEADER {
                        biSize: size_of::<BITMAPINFOHEADER>() as _,
                        biWidth: image.width(),
                        biHeight: -image.height(),
                        biPlanes: 1,
                        biBitCount: 32,
                        biCompression: BI_RGB,
                        ..Default::default()
                    },
                    ..Default::default()
                };
                SetDIBitsToDevice(
                    dc,
                    0,
                    0,
                    image.width() as _,
                    image.height() as _,
                    0,
                    0,
                    0,
                    image.height() as _,
                    image.bytes().as_ptr().cast(),
                    &info,
                    DIB_RGB_COLORS,
                );
            }
            if msg == WM_PAINT {
                EndPaint(h, &ps);
            }
            return 0;
        }
    }
    if (matches!(
        msg,
        WM_KEYUP
            | WM_LBUTTONDOWN
            | WM_LBUTTONUP
            | WM_MOUSEWHEEL
            | WM_HSCROLL
            | WM_VSCROLL
            | EM_SETSEL
            | WM_IME_ENDCOMPOSITION
    ) || msg == WM_MOUSEMOVE && w & 1 != 0)
        && CAPTIONS.with_borrow(|v| v.contains_key(&h))
    {
        window::invalidate(GetParent(h))
    }
    if msg == WM_KEYDOWN || msg == WM_CHAR {
        let vk = w as u16;
        let ctrl = GetKeyState(VK_CONTROL as i32) < 0;
        let shift = GetKeyState(VK_SHIFT as i32) < 0;
        if matches!(vk, VK_RETURN | VK_ESCAPE | VK_TAB) && composing(h) {
            return DefSubclassProc(h, msg, w, l);
        }
        if msg == WM_KEYDOWN && ctrl && vk == VK_A {
            SendMessageW(h, EM_SETSEL, 0, -1);
            return 0;
        }
        if vk == VK_ESCAPE
            || vk == VK_TAB
            || (vk == VK_RETURN && data != 1 && !(shift && GetWindowLongW(h, GWL_STYLE) & ES_MULTILINE != 0))
            || (msg == WM_KEYDOWN
                && data == 0
                && (matches!(vk, VK_DOWN | VK_UP | VK_NEXT | VK_PRIOR) || ctrl && shift && vk == VK_C))
        {
            if msg == WM_KEYDOWN {
                PostMessageW(
                    GetParent(h),
                    window::EDIT_KEY,
                    id,
                    (w | ((window::modifiers() as usize) << 16)) as isize,
                );
            }
            return 0;
        }
    }
    DefSubclassProc(h, msg, w, l)
}

#[allow(clippy::not_unsafe_ptr_arg_deref)] // HWND 是系统窗口句柄。
pub fn edit_text(h: HWND) -> String {
    unsafe {
        let n = GetWindowTextLengthW(h);
        if n <= 0 {
            return String::new();
        }
        let mut v = vec![0; n as usize + 1];
        let len = GetWindowTextW(h, v.as_mut_ptr(), n + 1);
        String::from_utf16_lossy(&v[..len as usize])
    }
}
#[derive(Clone)]
pub struct Hit {
    pub id: u32,
    pub r: Rect,
    pub tip: String,
}
/// 命中区随当帧布局重新生成。消失的浮层不可拦截原位置的点击。
pub struct Controls {
    pub hwnd: HWND,
    pub area: Rect,
    pub scale: f32,
    pub mouse: Point,
    pub pressed: u32,
    pub focus: u32,
    pub hits: Vec<Hit>,
    edits: HashMap<u32, Field>,
    focus_request: Option<u32>,
    tips: Option<Tips>,
    pub native_tips: bool,
    pub custom_colors: [u32; 16],
}
impl Controls {
    pub fn new(hwnd: HWND) -> Self {
        Self {
            hwnd,
            area: Rect::default(),
            scale: 1.,
            mouse: Point::new(-999, -999),
            pressed: 0,
            focus: 0,
            hits: vec![],
            edits: HashMap::new(),
            focus_request: None,
            tips: None,
            native_tips: true,
            custom_colors: [0xffffff; 16],
        }
    }
    pub fn begin(&mut self, area: Rect, scale: f32) {
        self.scale = scale;
        self.area = area.scaled(1. / scale);
        self.hits.clear();
        for f in self.edits.values_mut() {
            f.seen = false
        }
    }
    pub fn end(&mut self) {
        self.edits.retain(|_, v| v.seen);
        if let Some(id) = self.focus_request.take() {
            self.select(id)
        }
    }
    pub fn clear(&mut self) {
        self.tips.take();
        self.focus_request = None;
        self.edits.clear();
        self.hits.clear();
        self.pressed = 0;
        self.focus = 0;
    }
    pub fn hit(&mut self, id: u32, r: Rect) {
        self.tip(id, r, "")
    }
    pub fn tip(&mut self, id: u32, r: Rect, tip: &str) {
        if id != 0 && !r.empty() {
            self.hits.push(Hit { id, r, tip: tip.into() })
        }
    }
    pub fn rect(&self, id: u32) -> Rect {
        self.hits.iter().find(|v| v.id == id).map(|v| v.r).unwrap_or_default()
    }
    pub fn at(&self, p: Point) -> u32 {
        self.hits.iter().rev().find(|h| h.r.contains(p)).map_or(0, |h| h.id)
    }
    pub fn hot(&self, r: Rect) -> bool {
        r.contains(self.mouse)
    }
    pub fn anchor(&self, id: u32) -> Point {
        let r = self.rect(id).scaled(self.scale);
        window::screen_point(self.hwnd, Point::new(r.x, r.bottom()))
    }
    pub fn keep_hidden(&mut self, id: u32) {
        if let Some(field) = self.edits.get_mut(&id) {
            field.seen = true;
            unsafe {
                if GetWindowLongW(field.hwnd, GWL_STYLE) as u32 & WS_VISIBLE != 0 {
                    ShowWindow(field.hwnd, SW_HIDE);
                }
            }
        }
    }
    pub fn field(&self, id: u32) -> HWND {
        self.edits.get(&id).map(|e| e.hwnd).unwrap_or(null_mut())
    }
    pub fn input(&self, id: u32) -> Option<String> {
        self.edits.get(&id).map(|e| edit_text(e.hwnd))
    }
    pub fn set_text(&self, id: u32, s: &str) {
        if let Some(e) = self.edits.get(&id) {
            if edit_text(e.hwnd) != s {
                unsafe {
                    SetWindowTextW(e.hwnd, wide(s).as_ptr());
                }
            }
        }
    }
    pub fn focus_field(&mut self, id: u32) {
        self.focus_request = Some(id);
        window::invalidate(self.hwnd)
    }
    pub fn select(&mut self, id: u32) {
        let h = self.field(id);
        self.focus = id;
        unsafe {
            if !h.is_null() {
                SetFocus(h);
                SendMessageW(h, EM_SETSEL, 0, -1);
            } else {
                SetFocus(self.hwnd);
            }
        }
    }
    pub fn edit(&mut self, c: &Canvas, id: u32, r: Rect, value: &str, size: i32, opt: EditOptions) {
        if r.empty() {
            return;
        }
        let old = self.field(id);
        let focused = !old.is_null() && unsafe { GetFocus() == old };
        if !opt.caption {
            c.round(r, 5., WHITE);
            c.round_border(r, 5., if focused { RED } else { EDGE }, 1.);
        }
        self.hit(id, r);
        let h = if opt.multiline { r.h - 12 } else { (size + 7).min(r.h - 4) };
        let pos = if opt.caption { r } else { Rect::new(r.x + 8, r.y + (r.h - h) / 2, r.w - 16, h) }
            .scaled(self.scale);
        if pos.empty() {
            return;
        }
        let height = (size as f32 * self.scale).round() as i32;
        unsafe {
            if self.edits.get(&id).is_some_and(|f| {
                f.options.multiline != opt.multiline
                    || f.options.password != opt.password
                    || f.options.readonly != opt.readonly
                    || f.options.confirm != opt.confirm
                    || f.options.caption != opt.caption
            }) {
                self.edits.remove(&id);
            }
            let field = self.edits.entry(id).or_insert_with(|| {
                let style = WS_CHILD
                    | WS_TABSTOP
                    | if opt.caption {
                        (ES_MULTILINE | ES_AUTOVSCROLL | ES_WANTRETURN | ES_AUTOHSCROLL) as u32
                    } else if opt.multiline {
                        (ES_MULTILINE | ES_AUTOVSCROLL | ES_WANTRETURN) as u32 | WS_VSCROLL
                    } else {
                        ES_AUTOHSCROLL as _
                    }
                    | if opt.password { ES_PASSWORD as _ } else { 0 }
                    | if opt.readonly { ES_READONLY as _ } else { 0 };
                let h = CreateWindowExW(
                    0,
                    wide("EDIT").as_ptr(),
                    wide(value).as_ptr(),
                    style,
                    pos.x,
                    pos.y,
                    pos.w,
                    pos.h,
                    self.hwnd,
                    id as usize as HMENU,
                    instance(),
                    null(),
                );
                if !h.is_null() {
                    SetWindowSubclass(
                        h,
                        Some(edit_proc),
                        id as usize,
                        if opt.caption { 2 } else { usize::from(opt.multiline && !opt.confirm) },
                    );
                    SendMessageW(
                        h,
                        EM_SETLIMITTEXT,
                        if opt.caption {
                            4096
                        } else if opt.multiline {
                            2_000_000
                        } else {
                            32767
                        },
                        0,
                    );
                    ShowWindow(h, SW_SHOWNOACTIVATE);
                }
                Field {
                    hwnd: h,
                    font: null_mut(),
                    height: 0,
                    bounds: pos,
                    clip: None,
                    seen: true,
                    options: opt,
                }
            });
            field.seen = true;
            if field.hwnd.is_null() {
                return;
            }
            if GetWindowLongW(field.hwnd, GWL_STYLE) as u32 & WS_VISIBLE == 0 {
                ShowWindow(field.hwnd, SW_SHOWNOACTIVATE);
            }
            if field.height != height {
                let font = CreateFontW(
                    -height,
                    0,
                    0,
                    0,
                    FW_NORMAL as _,
                    0,
                    0,
                    0,
                    DEFAULT_CHARSET as _,
                    0,
                    0,
                    CLEARTYPE_QUALITY as _,
                    0,
                    wide("Microsoft YaHei UI").as_ptr(),
                );
                SendMessageW(field.hwnd, WM_SETFONT, font as usize, 1);
                if opt.caption {
                    SendMessageW(field.hwnd, EM_SETMARGINS, 3, 0);
                }
                if !field.font.is_null() {
                    DeleteObject(field.font);
                }
                field.font = font;
                field.height = height;
            }
            if field.bounds != pos {
                field.bounds = pos;
                SetWindowPos(
                    field.hwnd,
                    null_mut(),
                    pos.x,
                    pos.y,
                    pos.w,
                    pos.h,
                    SWP_NOACTIVATE | SWP_NOZORDER,
                );
            }
        }
    }
    /// D2D 的裁剪区域不影响 Win32 子窗口。为可滚动设置页同步裁剪可点击区域和编辑框。
    pub fn clip_content(&mut self, start: usize, area: Rect) {
        for hit in &mut self.hits[start..] {
            hit.r = hit.r.intersect(area)
        }
        self.hits.retain(|h| !h.r.empty());
        let area = area.scaled(self.scale);
        for field in self.edits.values_mut().filter(|v| v.seen && !v.hwnd.is_null()) {
            let pos = field.bounds;
            let clip = (!area.encloses(pos)).then(|| area.intersect(pos).shift(-pos.x, -pos.y));
            if field.clip == clip {
                continue;
            }
            unsafe {
                let region = if let Some(r) = clip {
                    let h = CreateRectRgn(r.x, r.y, r.x + r.w.max(0), r.y + r.h.max(0));
                    if h.is_null() {
                        continue;
                    }
                    h
                } else {
                    null_mut()
                };
                if SetWindowRgn(field.hwnd, region, 1) != 0 {
                    field.clip = clip
                } else if !region.is_null() {
                    DeleteObject(region);
                }
            }
        }
    }
    pub fn button(&mut self, c: &Canvas, id: u32, r: Rect, label: &str, size: i32, primary: bool) {
        let hot = id != 0 && self.hot(r);
        c.round(
            r,
            5.,
            if primary {
                if hot {
                    0x383636
                } else {
                    DARK
                }
            } else if hot {
                HOVER
            } else {
                PAPER
            },
        );
        if !primary {
            c.round_border(r, 5., if self.focus == id && id != 0 { RED } else { EDGE }, 1.)
        }
        c.center(
            label,
            r.inflate(-2),
            size,
            if id == 0 {
                MUTED
            } else if primary {
                WHITE
            } else {
                INK
            },
        );
        self.hit(id, r)
    }
    pub fn select_box(&mut self, c: &Canvas, id: u32, r: Rect, label: &str, size: i32) {
        c.round(r, 5., if id != 0 && self.hot(r) { HOVER } else { PAPER });
        c.round_border(r, 5., if id != 0 && self.focus == id { RED } else { EDGE }, 1.);
        c.label(label, Rect::new(r.x + 10, r.y, r.w - 34, r.h), size, if id == 0 { MUTED } else { INK });
        c.icon(0xe70d, Rect::new(r.right() - 26, r.y, 22, r.h), 12, INK);
        self.tip(id, r, label)
    }
    pub fn toggle(&mut self, c: &Canvas, id: u32, r: Rect, label: &str, value: bool, px: i32) {
        let t = Rect::new(r.right() - 45, r.center().y - 11, 44, 22);
        c.label(label, Rect::new(r.x, r.y, r.w - 49, r.h), px, if id == 0 { MUTED } else { INK });
        let hot = self.hot(r);
        let color = if id == 0 {
            DIVIDER
        } else if value {
            if hot {
                0xb22222
            } else {
                RED
            }
        } else if hot {
            MUTED
        } else {
            0x9e9b97
        };
        c.round(t, 11., color);
        c.oval(Rect::new(t.x + if value { 24 } else { 2 }, t.y + 2, 18, 18), WHITE, 0.);
        self.hit(id, r);
    }
    pub fn slider(&mut self, c: &Canvas, id: u32, r: Rect, position: f32, dark: bool) {
        let cy = r.center().y;
        let x = r.x + 7 + ((r.w - 14) as f32 * position.clamp(0., 1.)).round() as i32;
        let ink = if dark { BLUE } else { RED };
        c.round(Rect::new(r.x + 7, cy - 2, r.w - 14, 4), 2., if dark { 0x64676d } else { DIVIDER });
        c.round(Rect::new(r.x + 7, cy - 2, x - r.x - 7, 4), 2., ink);
        c.dot(x as _, cy as _, 7., ink);
        c.dot(x as _, cy as _, 5., WHITE);
        self.hit(id, r)
    }
    pub fn slider_value(&self, id: u32, p: Point, min: i32, max: i32) -> i32 {
        let r = self.rect(id);
        min + (((p.x - r.x - 7) as f32 / (r.w - 14).max(1) as f32).clamp(0., 1.) * (max - min) as f32).round()
            as i32
    }
    pub fn focus_ring(&self, c: &Canvas) {
        if self.focus != 0 && !self.edits.contains_key(&self.focus) {
            let r = self.rect(self.focus);
            if !r.empty() {
                c.round_border(r.inflate(-1), 4., RED, 1.)
            }
        }
    }
    pub fn tab(&mut self, back: bool) {
        if self.hits.is_empty() {
            return;
        }
        let pos = self.hits.iter().position(|h| h.id == self.focus);
        let n = self.hits.len();
        let i = if back { (pos.unwrap_or(0) + n - 1) % n } else { pos.map(|i| (i + 1) % n).unwrap_or(0) };
        self.select(self.hits[i].id);
        window::invalidate(self.hwnd);
    }
    /// 未命中控件的消息继续交给画布。鼠标按下和抬起必须在同一按钮，拖出后松手不触发。
    pub fn route(&mut self, e: Event) -> Option<Event> {
        let p =
            Point::new((e.pt.x as f32 / self.scale).floor() as _, (e.pt.y as f32 / self.scale).floor() as _);
        let hit = self.at(p);
        match e.msg {
            WM_MOUSEMOVE => {
                let old = self.at(self.mouse);
                self.mouse = p;
                if old != hit {
                    window::invalidate(self.hwnd)
                }
                if hit != 0 {
                    window::set_cursor(self.hwnd, IDC_HAND)
                } else if old != 0 {
                    window::set_cursor(self.hwnd, IDC_ARROW)
                }
            }
            window::LEAVE => {
                self.mouse = Point::new(-999, -999);
                window::invalidate(self.hwnd)
            }
            WM_LBUTTONDOWN | WM_LBUTTONDBLCLK => {
                self.mouse = p;
                self.pressed = hit;
                self.focus = 0;
                if hit != 0 {
                    if self.edits.contains_key(&hit) {
                        self.select(hit);
                        return None;
                    }
                    unsafe {
                        SetFocus(self.hwnd);
                    }
                    window::mouse_capture(self.hwnd, true);
                    window::invalidate(self.hwnd);
                    return None;
                }
            }
            WM_LBUTTONUP if self.pressed != 0 => {
                let down = std::mem::take(&mut self.pressed);
                window::mouse_capture(self.hwnd, false);
                window::invalidate(self.hwnd);
                return (down == hit).then(|| e.action(down));
            }
            WM_CANCELMODE | WM_CAPTURECHANGED => {
                self.pressed = 0;
            }
            WM_COMMAND if e.l != 0 && self.field(e.w as u16 as u32) != e.l as HWND => return None,
            WM_COMMAND if (e.w >> 16) as u32 == EN_SETFOCUS => {
                self.focus = e.w as u16 as _;
                window::invalidate(self.hwnd);
            }
            window::EDIT_KEY if e.l as u16 == VK_TAB && e.l >> 16 & 2 == 0 => {
                self.tab(e.l >> 16 & 4 != 0);
                return None;
            }
            WM_KEYDOWN if e.w as u16 == VK_TAB && !e.ctrl() => {
                self.tab(e.shift());
                return None;
            }
            WM_KEYDOWN
                if matches!(e.w as u16, VK_RETURN | VK_SPACE)
                    && self.focus != 0
                    && !self.edits.contains_key(&self.focus)
                    && !self.rect(self.focus).empty() =>
            {
                return Some(e.action(self.focus))
            }
            _ => {}
        }
        Some(e)
    }
}

/// 原生提示不抢焦点。只在可见窗口命中区域改变时更新，截图编辑器自绘提示。
struct Tips {
    hwnd: HWND,
    owner: HWND,
    items: Vec<(u32, Rect, Vec<u16>)>,
}
impl Tips {
    fn create(owner: HWND, scale: f32) -> Option<Self> {
        unsafe {
            let hwnd = CreateWindowExW(
                WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                TOOLTIPS_CLASSW,
                null(),
                WS_POPUP | TTS_NOPREFIX | TTS_ALWAYSTIP,
                CW_USEDEFAULT,
                CW_USEDEFAULT,
                CW_USEDEFAULT,
                CW_USEDEFAULT,
                owner,
                null_mut(),
                instance(),
                null(),
            );
            if hwnd.is_null() {
                return None;
            }
            SendMessageW(hwnd, TTM_SETMAXTIPWIDTH, 0, (370. * scale) as isize);
            SetWindowDisplayAffinity(hwnd, 0x11);
            Some(Self { hwnd, owner, items: Vec::new() })
        }
    }
    fn update(&mut self, next: Vec<(u32, Rect, Vec<u16>)>) {
        if next == self.items {
            return;
        }
        let mut info = TTTOOLINFOW {
            cbSize: size_of::<TTTOOLINFOW>() as _,
            hwnd: self.owner,
            uFlags: TTF_SUBCLASS,
            ..Default::default()
        };
        unsafe {
            for (id, _, _) in &self.items {
                info.uId = *id as usize;
                SendMessageW(self.hwnd, TTM_DELTOOLW, 0, (&info as *const TTTOOLINFOW) as isize);
            }
            self.items = next;
            for (id, r, tip) in &mut self.items {
                info.uId = *id as usize;
                info.rect = RECT { left: r.x, top: r.y, right: r.right(), bottom: r.bottom() };
                info.lpszText = tip.as_mut_ptr();
                SendMessageW(self.hwnd, TTM_ADDTOOLW, 0, (&info as *const TTTOOLINFOW) as isize);
            }
        }
    }
}
impl Drop for Tips {
    fn drop(&mut self) {
        unsafe {
            if IsWindow(self.hwnd) != 0 && GetWindow(self.hwnd, GW_OWNER) == self.owner {
                DestroyWindow(self.hwnd);
            }
        }
    }
}
impl Controls {
    pub(crate) fn sync_tips(&mut self) {
        if !self.native_tips {
            return;
        }
        let items = self
            .hits
            .iter()
            .filter(|h| !h.tip.is_empty())
            .map(|h| (h.id, h.r.scaled(self.scale), wide(&h.tip)))
            .collect::<Vec<_>>();
        if self.tips.is_none() && !items.is_empty() {
            self.tips = Tips::create(self.hwnd, self.scale)
        }
        if let Some(v) = self.tips.as_mut() {
            v.update(items)
        }
    }
}

thread_local! {
    static CAPTIONS:std::cell::RefCell<HashMap<HWND,(u64,Pixels)>>=std::cell::RefCell::new(HashMap::new());
}
impl Controls {
    pub fn remove_edit(&mut self, id: u32) {
        self.edits.remove(&id);
        if self.focus == id {
            self.focus = 0
        }
        if self.focus_request == Some(id) {
            self.focus_request = None
        }
    }
    /// 仍由原生 EDIT 处理输入法、光标、选择和复制粘贴，子窗口只展示已合成的局部画面。
    /// 上层提供文档版本和视图信息，用于使缓存失效。遮盖内容不可从原始屏幕重新取样。
    pub fn caption(
        &mut self,
        c: &Canvas,
        id: u32,
        r: Rect,
        (text, size): (&str, i32),
        view: impl std::hash::Hash,
        draw: impl FnOnce(&Canvas, std::ops::Range<u32>, Point),
    ) {
        use std::hash::{DefaultHasher, Hash, Hasher};
        if r.empty() {
            self.keep_hidden(id);
            return;
        }
        self.edit(
            c,
            id,
            r,
            text,
            size,
            EditOptions { caption: true, multiline: true, confirm: true, ..Default::default() },
        );
        let h = self.field(id);
        if h.is_null() {
            return;
        }
        let (mut left, mut right) = (0u32, 0u32);
        let first = unsafe {
            SendMessageW(h, EM_GETSEL, (&mut left as *mut u32) as usize, (&mut right as *mut u32) as isize);
            SendMessageW(h, EM_POSFROMCHAR, 0, 0)
        };
        let scroll = if first == -1 { Point::default() } else { platform::geometry::mouse(first) };
        let offset = Point::new(scroll.x.min(0), scroll.y.min(0));
        let mut key = DefaultHasher::new();
        (r, text, size, view, left, right, offset).hash(&mut key);
        let key = key.finish();
        if CAPTIONS.with_borrow(|v| v.get(&h).is_some_and(|v| v.0 == key)) {
            return;
        }
        let result = c.factory().image(r.at(0, 0), |s| draw(s, left..right, offset));
        CAPTIONS.with_borrow_mut(|v| {
            if let Ok(img) = result {
                v.insert(h, (key, img));
            } else {
                v.remove(&h);
            }
        });
        window::invalidate(h)
    }
}
