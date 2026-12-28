//! 分享仅把成图交给本机用户选择的客户端，绝不模拟粘贴、选择联系人或发送。
use crate::{app::App, panels::Panel};
use anyhow::{ensure, Result};
use platform::{security::owned, shell, Pixels, Point, Rect};
use std::{
    fs,
    io::Write,
    os::windows::io::AsRawHandle,
    path::{Path, PathBuf},
    ptr::null_mut,
    sync::Arc,
    time::{Duration, Instant},
};
use ui::{
    widgets::Controls,
    window::{self as win, Event, Window},
    Canvas, WHITE,
};
use windows_sys::Win32::{
    Foundation::*,
    System::{DataExchange::GetClipboardSequenceNumber, Threading::*},
    UI::{Shell::*, WindowsAndMessaging::*},
};
use winreg::{enums::*, RegKey};
pub struct Client {
    pub name: &'static str,
    executables: &'static [&'static str],
    paths: &'static [&'static str],
    keys: &'static [&'static str],
}
pub const CLIENTS: [Client; 5] = [
    Client {
        name: "微信",
        executables: &["Weixin", "WeChat"],
        paths: &[r"Tencent\Weixin", r"Tencent\WeChat"],
        keys: &["Weixin", "WeChat"],
    },
    Client {
        name: "QQ",
        executables: &["QQ"],
        paths: &[r"Tencent\QQNT", r"Tencent\QQ\Bin", "QQNT"],
        keys: &["QQ", "QQNT", "腾讯QQ"],
    },
    Client {
        name: "钉钉",
        executables: &["DingtalkLauncher", "DingTalk"],
        paths: &["DingDing", "DingTalk"],
        keys: &["DingTalk", "钉钉"],
    },
    Client {
        name: "飞书",
        executables: &["Feishu", "Lark"],
        paths: &["Feishu", "Lark"],
        keys: &["Feishu", "飞书", "Lark"],
    },
    Client {
        name: "企业微信",
        executables: &["WXWork"],
        paths: &["WXWork", r"Tencent\WXWork"],
        keys: &["企业微信", "WXWork", "WeCom"],
    },
];
fn local(path: &Path) -> bool {
    let s = path.as_os_str().as_encoded_bytes();
    path.is_absolute() && s.get(1) == Some(&b':') && s[0].is_ascii_alphabetic() && !s[2..].contains(&b':')
}
impl Client {
    fn executable_from_entry(&self, raw: &str) -> Option<PathBuf> {
        let text =
            raw.rsplit_once(',').filter(|(_, n)| n.trim().parse::<i32>().is_ok()).map_or(raw, |(s, _)| s);
        let path = Path::new(text.trim().trim_matches('"'));
        if local(path) && path.is_file() && self.matches(path) {
            Some(path.into())
        } else {
            None
        }
    }
    fn matches(&self, path: &Path) -> bool {
        path.file_name()
            .and_then(|s| s.to_str())
            .is_some_and(|s| self.executables.iter().any(|v| s.eq_ignore_ascii_case(&format!("{v}.exe"))))
    }
    fn directory(&self, path: &Path) -> Option<PathBuf> {
        if !local(path) {
            return None;
        }
        self.executables.iter().map(|e| path.join(format!("{e}.exe"))).find(|p| p.is_file())
    }
    fn find(&self) -> Option<PathBuf> {
        for flag in [KEY_WOW64_64KEY, KEY_WOW64_32KEY] {
            for hive in [HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE] {
                let root = RegKey::predef(hive);
                let read = |path: String, k: &str| {
                    root.open_subkey_with_flags(path, KEY_READ | flag).ok()?.get_value::<String, _>(k).ok()
                };
                for n in self.executables {
                    if let Some(p) =
                        read(format!(r"Software\Microsoft\Windows\CurrentVersion\App Paths\{n}.exe"), "")
                            .and_then(|s| self.executable_from_entry(&s))
                    {
                        return Some(p);
                    }
                    if let Some(p) = read(format!(r"Software\Tencent\{n}"), "InstallPath")
                        .and_then(|s| self.directory(Path::new(s.trim_matches('"'))))
                    {
                        return Some(p);
                    }
                }
                for n in self.keys {
                    let key = format!(r"Software\Microsoft\Windows\CurrentVersion\Uninstall\{n}");
                    if let Some(p) =
                        read(key.clone(), "DisplayIcon").and_then(|s| self.executable_from_entry(&s))
                    {
                        return Some(p);
                    }
                    if let Some(p) = read(key, "InstallLocation")
                        .and_then(|s| self.directory(Path::new(s.trim_matches('"'))))
                    {
                        return Some(p);
                    }
                }
            }
        }
        for id in [&FOLDERID_LocalAppData, &FOLDERID_ProgramFiles, &FOLDERID_ProgramFilesX86] {
            if let Some(dir) = platform::known_folder(id) {
                for p in self.paths {
                    if let Some(exe) = self.directory(&dir.join(p)) {
                        return Some(exe);
                    }
                }
            }
        }
        None
    }
    fn window(&self) -> HWND {
        struct Find<'a> {
            client: &'a Client,
            h: HWND,
        }
        unsafe extern "system" fn visit(h: HWND, l: isize) -> i32 {
            if IsWindowVisible(h) == 0 || !GetWindow(h, GW_OWNER).is_null() || GetWindowTextLengthW(h) == 0 {
                return 1;
            }
            let area = win::rect(h);
            if area.w < 100 || area.h < 24 {
                return 1;
            }
            let mut pid = 0;
            GetWindowThreadProcessId(h, &mut pid);
            let Ok(process) = owned(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid)) else { return 1 };
            let mut name = [0; 1024];
            let mut len = name.len() as u32;
            let state = &mut *(l as *mut Find<'_>);
            if QueryFullProcessImageNameW(process.as_raw_handle(), 0, name.as_mut_ptr(), &mut len) == 0
                || !state.client.matches(Path::new(&platform::os_string(&name[..len as usize])))
            {
                return 1;
            }
            let mut title = [0u16; 256];
            GetWindowTextW(h, title.as_mut_ptr(), title.len() as i32);
            let title = platform::string(&title);
            if title == state.client.name || state.client.keys.iter().any(|s| title.contains(s)) {
                state.h = h;
                return 0;
            }
            if state.h.is_null() {
                state.h = h
            }
            1
        }
        let mut state = Find { client: self, h: null_mut() };
        unsafe {
            EnumWindows(Some(visit), (&mut state as *mut Find<'_>) as _);
        }
        state.h
    }
}
pub fn availability() -> [bool; 5] {
    std::array::from_fn(|i| CLIENTS[i].find().is_some() || !CLIENTS[i].window().is_null())
}

pub struct Card {
    png: Arc<Vec<u8>>,
    image: Pixels,
    sequence: u32,
    title: String,
    born: Instant,
    press: Option<Point>,
}
#[derive(Default)]
pub struct Temps(Vec<(PathBuf, Instant)>);
impl Temps {
    pub fn sweep(&mut self) {
        self.0.retain(|(p, t)| {
            if t.elapsed() > Duration::from_secs(600) {
                fs::remove_file(p).is_err() && p.exists()
            } else {
                true
            }
        });
    }
}
impl Drop for Temps {
    fn drop(&mut self) {
        for (p, _) in &self.0 {
            let _ = fs::remove_file(p);
        }
    }
}
impl App {
    pub fn share(&mut self, id: usize, png: Arc<Vec<u8>>, sequence: u32) -> Result<()> {
        let client = &CLIENTS[id];
        let window = client.window();
        let visible = if !window.is_null() {
            unsafe {
                if IsIconic(window) != 0 {
                    ShowWindowAsync(window, SW_RESTORE);
                }
                SetForegroundWindow(window) != 0
            }
        } else {
            let path = client.find();
            ensure!(path.is_some(), "已复制图片，未找到{}客户端。", client.name);
            let path = path.unwrap();
            std::process::Command::new(&path)
                .current_dir(platform::child_dir(path.parent().unwrap()))
                .spawn()?;
            false
        };
        self.dismiss::<Card>();
        let p = win::cursor();
        let a = win::work(p);
        let size = Rect::size((self.prefs.font * 23 + 128).max(418), 82).scaled(win::dpi_at(p));
        let rect = size.at(a.right() - size.w - 16, a.y + 16).fitted(a);
        let w = Window::create(
            "墨影 · 分享截图",
            rect,
            WS_POPUP,
            WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            null_mut(),
        )?;
        w.rounded(true);
        let image = platform::pixels::decode(&png, 196)?;
        let title = if visible {
            format!("已打开{} · 图片已复制", client.name)
        } else {
            format!("请打开{}会话 · 图片已复制", client.name)
        };
        win::timer(w.hwnd, 1, 300);
        self.panel(w, Card { png, image, sequence, title, born: Instant::now(), press: None }, false);
        Ok(())
    }
}
impl Panel for Card {
    fn draw(&mut self, c: &Canvas, u: &mut Controls, app: &App) {
        c.clear(0x2e3034);
        let scale = (64. / self.image.width() as f32).min(58. / self.image.height() as f32);
        let size = self.image.size().scaled(scale);
        c.image(&self.image, size.at(44 - size.w / 2, 41 - size.h / 2));
        let same = unsafe { GetClipboardSequenceNumber() } == self.sequence;
        let px = app.prefs.font;
        c.label(
            if same { &self.title } else { "剪贴板已更新" },
            Rect::new(86, 10, u.area.w - 122, 30),
            px,
            WHITE,
        );
        c.label(
            if same {
                "选择会话后拖入缩略图，或按 Ctrl+V 粘贴"
            } else {
                "请将缩略图拖到目标会话"
            },
            Rect::new(86, 41, u.area.w - 94, 27),
            px - 1,
            0xc0c5cc,
        );
        let x = Rect::new(u.area.w - 32, 3, 28, 28);
        c.icon(0xe711, x, 13, WHITE);
        u.hit(1, x)
    }
    fn event(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()> {
        match e.msg {
            WM_CLOSE | win::ACTION => w.close(),
            WM_TIMER => {
                if self.born.elapsed() > Duration::from_secs(20) && !w.bounds().contains(win::cursor()) {
                    w.close()
                } else {
                    w.repaint()
                }
            }
            WM_LBUTTONDOWN => {
                self.press = Some(e.pt);
                win::mouse_capture(w.hwnd, true)
            }
            WM_LBUTTONUP | WM_CAPTURECHANGED => {
                self.press = None;
                win::mouse_capture(w.hwnd, false)
            }
            WM_MOUSEMOVE if self.press.is_some_and(|p| p.distance(e.pt) > 5.) => {
                self.press = None;
                win::mouse_capture(w.hwnd, false);
                let path = platform::storage::temporary(&std::env::temp_dir(), "png");
                let mut f = fs::OpenOptions::new().create_new(true).write(true).open(&path)?;
                let res = f.write_all(&self.png);
                drop(f);
                let result = res.map_err(Into::into).and_then(|_| shell::drag_file(w.hwnd, &path));
                if matches!(result, Ok(true)) {
                    app.shares.0.push((path, Instant::now()));
                    win::timer(app.root.hwnd, 101, 60000);
                    w.close()
                } else {
                    let _ = fs::remove_file(&path);
                }
                result?;
            }
            _ => {}
        }
        Ok(())
    }
}
