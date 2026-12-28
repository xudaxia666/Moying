use crate::{hotkeys::Registry, startup::Startup};
use anyhow::{bail, ensure, Result};
use platform::{shell, Point, Rect};
use settings::{FrameRate, Grouping, HistoryLayout, Key, Preset, Settings, TimeDisplay};
use ui::{
    widgets::{Controls, EditOptions},
    window::{self as win, Event, Window},
    *,
};
use windows_sys::Win32::UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*};

pub const ABOUT: u32 = 1;
pub const BACK: u32 = 2;
pub const MINI: u32 = 3;
pub const CLOSE: u32 = 4;
pub const SHOT: u32 = 5;
pub const RECORD: u32 = 6;
pub const HISTORY: u32 = 7;
pub const SEARCH: u32 = 8;
pub const FOLDER: u32 = 9;
pub const SETTINGS: u32 = 10;
const SAVE: u32 = 11;
const CANCEL: u32 = 12;
const AUTHOR: u32 = 13;
const REPO: u32 = 14;
const FONT: u32 = 20;
const TAB: u32 = 30;
const HOTKEYS: u32 = 40;
const ADMIN: u32 = 41;
const GRANT: u32 = 42;
const REVOKE: u32 = 43;
const SHOT_KEY: u32 = 50;
const REC_KEY: u32 = 51;
const PAUSE_KEY: u32 = 52;
const SEARCH_KEY: u32 = 53;
const COLOR_KEY: u32 = 54;
const SAVE_KEY: u32 = 55;
const HIST_KEY: u32 = 56;
const PRESET: u32 = 60;
const ADD: u32 = 61;
const REMOVE: u32 = 62;
const NAME: u32 = 63;
const DIR: u32 = 64;
const CHOOSE: u32 = 65;
const GROUP: u32 = 66;
const LAYOUT: u32 = 67;
const TIME: u32 = 68;
const LOUPE: u32 = 69;
const HIDE: u32 = 70;
const DBL: u32 = 71;
const PIN: u32 = 72;
const ZOOM: u32 = 73;
const RESET: u32 = 74;
const REC_PATH: u32 = 80;
const REC_CHOOSE: u32 = 81;
const FPS: u32 = 82;
const RATE: u32 = 83;
const SOUND: u32 = 84;
const MIC: u32 = 85;
const CURSOR: u32 = 86;
const CLICKS: u32 = 87;
const COPY: u32 = 88;
const HIDE_TOOLS: u32 = 89;
const START: u32 = 90;
const CLICK_TRAY: u32 = 91;
const TIP: u32 = 92;
const USE_SHOT: u32 = 93;
const USE_SEARCH: u32 = 94;
const CLEAR: u32 = 100;
const SIZES: [i32; 4] = [13, 14, 16, 18];
const FPS_OPTIONS: [&str; 3] = ["15 帧/秒", "30 帧/秒", "60 帧/秒"];
pub const RATES: [&str; 3] = ["自动（有声优先同步）", "固定帧率", "可变帧率"];
const TIMES: [&str; 3] = ["仅往日常驻", "全部常驻", "仅悬停显示"];
const LAYOUTS: [&str; 2] = ["纵向", "横向"];
const REPOSITORY: &str = env!("CARGO_PKG_REPOSITORY");
const AUTHOR_URL: &str = "https://github.com/xudaxia666";

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Page {
    Home,
    Settings,
    About,
}
#[derive(Debug)]
pub enum Intent {
    None,
    Settings,
    Shot,
    Record,
    History,
    Search,
    Folder,
    Save,
    Clear,
    Authorize,
    Revoke,
    CacheSize,
}
#[derive(Default)]
pub struct Art {
    home: Option<Pixels>,
    mountains: Option<Pixels>,
    logo: Option<Pixels>,
}
impl Art {
    pub fn ensure(&mut self, page: Page) -> Result<()> {
        if self.logo.is_none() {
            self.logo = Some(platform::pixels::decode(include_bytes!("../../../assets/moying.ico"), 144)?)
        }
        if page == Page::Home {
            if self.home.is_none() {
                self.home =
                    Some(platform::pixels::decode(include_bytes!("../../../assets/ink-home.png"), 1066)?)
            }
        } else if self.mountains.is_none() {
            self.mountains =
                Some(platform::pixels::decode(include_bytes!("../../../assets/ink-settings.png"), 1100)?)
        }
        Ok(())
    }
    pub fn header(&self, c: &Canvas, u: &mut Controls, page: Page, h: i32, font: i32, title: &str) {
        let general = page != Page::Home;
        let w = u.area.w;
        let area = Rect::size(w, h);
        c.fill(area, WHITE);
        if let Some(bg) = if general { &self.mountains } else { &self.home } {
            let width =
                if general { (w as f32 * 0.65).min(h as f32 * 5.3) } else { (w as f32).min(h as f32 * 2.65) };
            let height = (width * bg.height() as f32 / bg.width() as f32).round() as i32;
            let x = if general {
                (w as f32 * 0.655 - width / 2.).round() as i32
            } else {
                w - width.round() as i32
            };
            c.clip(area, || c.image(bg, Rect::new(x, h - height, width.round() as i32, height)));
        }
        if !general {
            if let Some(logo) = &self.logo {
                let side = 54.min(h / 2);
                c.image(logo, Rect::new(20, (h - side) / 2, side, side))
            }
        } else {
            head_button(c, u, BACK, Rect::new(9, 0, 41, h), 0xe72b, 19, "返回")
        }
        c.text(
            title,
            Rect::new(if general { 60 } else { 81 }, 0, w - 152, h),
            Font::body(font + if general { 4 } else { 12 }).bold(),
            INK,
        );
        head_button(c, u, MINI, Rect::new(w - 79, 0, 36, 41), 0xe738, 12, "最小化");
        head_button(c, u, CLOSE, Rect::new(w - 43, 0, 36, 41), 0xe711, 12, "关闭到托盘");
        c.fill(Rect::new(0, h - 1, w, 1), DIVIDER);
    }
}
fn head_button(c: &Canvas, u: &mut Controls, id: u32, r: Rect, glyph: u32, px: i32, title: &str) {
    if u.hot(r) {
        c.round(Rect::new(r.x + 2, r.center().y - 15, r.w - 4, 30), 5., if id == CLOSE { RED } else { HOVER })
    }
    c.icon(glyph, r, px, if id == CLOSE && u.hot(r) { WHITE } else { INK });
    u.tip(id, r, title)
}
pub fn keys(c: &Canvas, r: Rect, s: &str, font: i32, right: bool, active: bool, error: bool) {
    let style = Font::body(font).family("Segoe UI");
    let parts = s
        .split('+')
        .enumerate()
        .map(|(i, label)| {
            let width = (c.measure(label, style, 1000).0 + 18).max(match i {
                0 => 48,
                1 => 44,
                _ => 32,
            });
            (label, width)
        })
        .collect::<Vec<_>>();
    let total = parts.iter().map(|v| v.1 + 9).sum::<i32>() - 9;
    let valid = Key::parse(s, false).is_some() || Key::parse(s, true).is_some();
    if s.is_empty() || !valid || total > r.w {
        let desc = if s.is_empty() {
            if active {
                "请按组合键"
            } else {
                "按下快捷键"
            }
        } else {
            s
        };
        let f = Font::body(font - 1);
        c.text(desc, r, if right { f.right() } else { f }, if active || error { RED } else { MUTED });
        return;
    }
    let mut x = if right { r.right() - total } else { r.x };
    let h = 24.max(font + 9).min(r.h);
    for (label, width) in parts {
        let b = Rect::new(x, r.center().y - h / 2, width, h);
        c.round(b, 4., 0xfefdfb);
        c.round_border(b, 4., if active || error { RED } else { EDGE }, 1.);
        c.text(label, b, style.center(), if error { RED } else { INK });
        x += width + 9;
    }
}

pub struct Home {
    pub page: Page,
    pub art: Art,
    pub draft: Settings,
    pub original: Settings,
    pub startup: Startup,
    pub section: u32,
    pub preset: usize,
    pub feedback: String,
    pub cache_size: String,
    pub grant: bool,
    pub recording_status: Option<&'static str>,
    pub grant_busy: bool,
    editing: u32,
    key_error: u32,
    scroll: i32,
    scroll_max: i32,
    edited: Vec<(u32, String)>,
    pub preview: bool,
}
impl Home {
    pub fn new(p: &Settings, preview: bool) -> Self {
        Self {
            page: Page::Home,
            art: Default::default(),
            draft: p.clone(),
            original: p.clone(),
            startup: Startup::default(),
            section: 0,
            preset: 0,
            feedback: String::new(),
            cache_size: "正在统计…".into(),
            grant: false,
            grant_busy: false,
            recording_status: None,
            editing: 0,
            key_error: 0,
            scroll: 0,
            scroll_max: 0,
            edited: vec![],
            preview,
        }
    }
    pub fn reset(&mut self, p: &Settings) {
        self.draft = p.clone();
        self.original = p.clone();
        self.startup = Startup::load(self.preview);
        if self.startup.editable {
            self.draft.auto_run = self.startup.current
        }
        self.preset = self.preset.min(p.presets.len() - 1);
        self.feedback.clear();
        self.editing = 0;
        self.key_error = 0;
        self.edited.clear();
    }
    pub fn layout(&self, root: &Window, warning: bool) {
        let (w, h) = match self.page {
            Page::Home => (428, 450 + if warning { 32 } else { 0 }),
            Page::Settings => (672, 622),
            Page::About => (504, 306),
        };
        let r = root.bounds();
        let b = win::work(r.center()).inflate(-8);
        let sz = Rect::size(w, h).scaled(root.scale);
        win::set_bounds(root.hwnd, sz.at(r.center().x - sz.w / 2, r.center().y - sz.h / 2).fitted(b));
        root.repaint();
    }
    pub fn switch(&mut self, root: &mut Window, page: Page, p: &Settings, warning: bool) {
        if page == Page::Settings && (self.page == Page::Home || !win::visible(root.hwnd)) {
            self.reset(p);
            self.section = 0;
            self.scroll = 0
        }
        self.editing = 0;
        self.page = page;
        root.controls.clear();
        self.layout(root, warning);
        root.show();
        root.focus();
    }
    pub fn paint(&mut self, c: &Canvas, u: &mut Controls, p: &Settings, hk: &Registry) {
        c.clear(PAPER);
        let px = if self.page == Page::Home { p.font } else { self.draft.font };
        let _ = self.art.ensure(self.page);
        match self.page {
            Page::Home => self.home(c, u, p, hk),
            Page::Settings => {
                self.art.header(c, u, self.page, 62, px, "通用设置");
                self.settings(c, u, px)
            }
            Page::About => {
                self.art.header(c, u, self.page, 62, px, "关于墨影");
                if let Some(logo) = &self.art.logo {
                    c.image(logo, Rect::new(30, 89, 58, 58))
                }
                c.text("墨影", Rect::new(104, 83, 120, 38), Font::body(px + 7).bold(), INK);
                c.label("截图与录屏", Rect::new(104, 119, 140, 30), px - 1, MUTED);
                c.text(
                    concat!("v", env!("CARGO_PKG_VERSION")),
                    Rect::new(240, 88, u.area.w - 272, 58),
                    Font::body(px).right(),
                    MUTED,
                );
                for (i, (id, label, value)) in
                    [(AUTHOR, "原作者", "xudaxia666"), (REPO, "项目仓库", REPOSITORY)].into_iter().enumerate()
                {
                    let r = Rect::new(20, 172 + i as i32 * 56, u.area.w - 40, 56);
                    if u.hot(r) {
                        c.fill(r, HOVER)
                    }
                    c.fill(Rect::new(r.x, r.y, r.w, 1), DIVIDER);
                    c.label(label, Rect::new(32, r.y, 96, 56), px, INK);
                    c.text(
                        value,
                        Rect::new(120, r.y, r.w - 140, 56),
                        Font::body(px - 1).right(),
                        if u.hot(r) { RED } else { INK },
                    );
                    c.icon(0xe8a7, Rect::new(r.right() - 31, r.y, 27, 56), 12, MUTED);
                    u.tip(id, r, value)
                }
                c.fill(Rect::new(20, 284, u.area.w - 40, 1), DIVIDER);
            }
        }
        u.focus_ring(c)
    }

    fn home(&self, c: &Canvas, u: &mut Controls, p: &Settings, hk: &Registry) {
        let (w, h, px) = (u.area.w, u.area.h, p.font);
        let warn = if hk.warning.is_empty() { 0 } else { 32 };
        let top = (h - 316 - warn).clamp(60, 134);
        self.art.header(c, u, self.page, top, px, "墨影");
        let tail = h - top;
        let footer = 48.min(tail / 5);
        let folder = 52.min(tail / 5);
        let tools = 80.min(tail / 4);
        let row = ((tail - footer - folder - tools - warn) / 2).max(1);
        let key = |k: &str| {
            if !p.hotkeys || k.is_empty() {
                "未设快捷键".into()
            } else if !hk.active(k) {
                "快捷键未启用".into()
            } else {
                k.to_owned()
            }
        };
        let extra = p.presets.iter().filter(|a| hk.active(&a.auto_save_key)).collect::<Vec<_>>();
        for (i, (id, label, detail)) in [
            (SHOT, "屏幕截图", key(&p.shot_key)),
            (RECORD, self.recording_status.unwrap_or("屏幕录制"), key(&p.record_key)),
        ]
        .into_iter()
        .enumerate()
        {
            let active = id != SHOT || p.screenshot;
            let r = Rect::new(0, top + i as i32 * row, w, row);
            let cy = r.center().y;
            let ink = if active { INK } else { MUTED };
            if active && u.hot(r) {
                c.fill(r, HOVER)
            }
            if id == SHOT {
                for (dx, dy) in [(1, 1), (1, -1), (-1, -1), (-1, 1)] {
                    c.polyline(
                        &[
                            Point::new(34 + dx * 5, cy + dy * 11),
                            Point::new(34 + dx * 11, cy + dy * 11),
                            Point::new(34 + dx * 11, cy + dy * 5),
                        ],
                        ink,
                        2.7,
                    );
                }
            } else {
                c.oval(Rect::new(22, cy - 12, 24, 24), RED, 1.8);
                c.dot(34., cy as f32, 5.4, RED)
            }
            let caption = id == SHOT && !extra.is_empty() && row >= 54;
            c.text(
                label,
                Rect::new(60, r.y - if caption { 10 } else { 0 }, 150, r.h),
                Font::body(px + 3).bold(),
                ink,
            );
            if caption {
                let line = if extra.len() == 1 {
                    format!("截图并保存   {}", extra[0].auto_save_key)
                } else {
                    format!("截图并保存   {} 组预设", extra.len())
                };
                c.label(&line, Rect::new(60, cy + 1, w - 243, 25), px - 2, MUTED)
            }
            keys(
                c,
                Rect::new(64 + (px + 3) * 4 + 12, r.y, w - 95 - (px + 3) * 4, row),
                &detail,
                px,
                true,
                false,
                false,
            );
            let margin = if id == SHOT { 20 } else { 0 };
            c.fill(Rect::new(margin, r.bottom() - 1, w - margin * 2, 1), DIVIDER);
            if active {
                u.tip(id, r, &detail)
            }
        }
        let hist = match p
            .presets
            .iter()
            .filter(|a| !a.empty() && !a.folder.is_empty() && !a.auto_save_key.is_empty())
            .collect::<Vec<_>>()
            .as_slice()
        {
            [] => "设置图片组".to_owned(),
            [one] => {
                if one.history_key.is_empty() {
                    one.display(0)
                } else {
                    one.history_key.clone()
                }
            }
            many => format!("选择图片组（{}）", many.len()),
        };
        let y = h - footer - folder - warn - tools;
        for (i, (id, label, glyph, caption)) in [
            (HISTORY, "历史图片组", 0xe91b, hist),
            (SEARCH, "文件搜索", 0xe721, if p.search { key(&p.search_key) } else { "已停用".to_string() }),
        ]
        .into_iter()
        .enumerate()
        {
            let r = Rect::new(i as i32 * w / 2, y, w / 2, tools);
            let active = id != SEARCH || p.search;
            let ink = if active { INK } else { MUTED };
            if active && u.hot(r) {
                c.fill(r, HOVER)
            }
            c.icon(glyph, Rect::new(r.x + 18, y, 31, tools), 21, ink);
            c.text(
                label,
                Rect::new(r.x + 57, r.center().y - 26, r.w - 63, 29),
                Font::body(px + 1).bold(),
                ink,
            );
            c.label(&caption, Rect::new(r.x + 57, r.center().y + 1, r.w - 63, 22), px - 2, MUTED);
            if active {
                u.tip(id, r, &caption)
            }
        }
        c.fill(Rect::new(w / 2 - 1, y + 16, 1, tools - 32), DIVIDER);
        c.fill(Rect::new(0, y + tools - 1, w, 1), DIVIDER);
        if warn > 0 {
            c.center(&hk.warning, Rect::new(10, y + tools, w - 20, warn), px - 1, RED)
        }
        let path = Rect::new(0, h - footer - folder, w, folder);
        if u.hot(path) {
            c.fill(path, HOVER)
        }
        c.icon(0xe8b7, Rect::new(18, path.y, 32, folder), 21, INK);
        c.label("录屏目录", Rect::new(60, path.y, px * 4 + 6, folder), px, INK);
        let x = 76 + 4 * px;
        c.label(&p.recording.folder, Rect::new(x, path.y, w - x - 84, folder), px - 1, MUTED);
        c.label("打开", Rect::new(w - 66, path.y, 42, folder), px, INK);
        c.rotate(-45., (w - 26) as f32, path.center().y as f32, || {
            c.icon(0xe72a, Rect::new(w - 40, path.y, 28, folder), 16, INK)
        });
        u.tip(FOLDER, path, &p.recording.folder);
        let foot = Rect::new(0, h - footer, w, footer);
        c.fill(foot, if u.hot(foot) { 0x383636 } else { DARK });
        c.icon(0xe713, Rect::new(18, foot.y, 32, footer), 22, WHITE);
        c.label("通用设置", Rect::new(60, foot.y, 130, footer), px, WHITE);
        c.icon(0xe76c, Rect::new(w - 42, foot.y, 34, footer), 15, WHITE);
        u.hit(SETTINGS, foot)
    }
    fn settings(&mut self, c: &Canvas, u: &mut Controls, px: i32) {
        let w = u.area.w;
        let bottom = u.area.h - 82;
        let compact = bottom - 62 < 334;
        let x = if w >= 640 { 208 } else { 174 };
        let extent = if compact { [477, 540, 422, 386, 458][self.section.min(4) as usize] } else { 540 };
        self.scroll_max = (extent - bottom).max(0);
        self.scroll = self.scroll.clamp(0, self.scroll_max);
        let top = 62 - self.scroll;
        let region = Rect::new(0, 62, w, bottom - 62);
        let pinned = u.hits.len();
        c.clip(region, || {
            let title = if compact { x } else { 74 };
            if !compact {
                c.label("Aa", Rect::new(34, top, 40, 58), 18, INK);
            }
            c.text("界面字号", Rect::new(title, top, 95, 58), Font::body(16).bold(), INK);
            c.label(&format!("{} px", px), Rect::new(title + 75, top, 68, 58), 14, MUTED);
            c.round(Rect::new(w - 264, top + 10, 243, 39), 8., HOVER);
            for (i, name) in ["小号", "标准", "大号", "特大"].iter().enumerate() {
                let r = Rect::new(w - 260 + 59 * i as i32, top + 14, 57, 31);
                let on = SIZES[i] == px;
                if on || u.hot(r) {
                    c.round(r, 6., WHITE)
                }
                let f = Font::body(14).center();
                c.text(name, r, if on { f.bold() } else { f }, if on { RED } else { INK });
                u.hit(FONT + i as u32, r);
            }
            let line_left = if compact { x } else { 20 };
            c.fill(Rect::new(line_left, top + 58, w - line_left - 20, 1), DIVIDER);
            let y = top + 74;
            // 小屏高缩放时固定导航及底栏，仅右侧设置随滚轮移动。
            let nav_y = if compact { 66 } else { y };
            let nav_step = if compact { ((region.h - 8) / 5).clamp(24, 50) } else { 50 };
            for (i, (label, icon)) in [
                ("快捷键", 0xe765),
                ("截图与历史", 0xe91b),
                ("录制默认值", 0xe714),
                ("启动与托盘", 0xe7e8),
                ("缓存清理", 0xeda2),
            ]
            .into_iter()
            .enumerate()
            {
                let r = Rect::new(16, nav_y + nav_step * i as i32, x - 60, nav_step - 6);
                let on = self.section == i as u32;
                if on || u.hot(r) {
                    c.round(r, 8., if on { 0xfaeae4 } else { HOVER })
                }
                let tone = if on { RED } else { INK };
                c.icon(icon, Rect::new(25, r.y, 28, r.h), 18, tone);
                let font = Font::body(px.min(((r.w - 43) / 5).max(12)));
                c.text(label, Rect::new(58, r.y, r.w - 42, r.h), if on { font.bold() } else { font }, tone);
                u.hit(TAB + i as u32, r)
            }
            c.fill(Rect::new(x - 28, nav_y, 1, if compact { region.h - 8 } else { 389 }), DIVIDER);
            let width = w - x - 20;
            match self.section {
                0 => self.shortcuts(c, u, x, y, width, px),
                1 => self.archive(c, u, x, y, width, px),
                2 => self.recording(c, u, x, y, width, px),
                3 => self.tray(c, u, x, y, width, px),
                _ => self.cache(c, u, x, y, width, px),
            }
        });
        u.clip_content(pinned, region);
        if self.scroll_max > 0 {
            let thumb = (region.h * region.h / (extent - 62)).max(20);
            c.round(
                Rect::new(w - 6, 62 + (region.h - thumb) * self.scroll / self.scroll_max, 4, thumb),
                2.,
                EDGE,
            )
        }
        c.fill(Rect::new(20, bottom, w - 40, 1), DIVIDER);
        let b = Rect::new(20, bottom + if self.feedback.is_empty() { 25 } else { 6 }, 110, 30);
        let color = if u.hot(b) { RED } else { MUTED };
        c.icon(0xe946, Rect::new(20, b.y, 20, b.h), 14, color);
        c.label("关于墨影", Rect::new(44, b.y, 90, b.h), px - 1, color);
        u.hit(ABOUT, b);
        c.text(
            &self.feedback,
            Rect::new(20, bottom + 36, w - 247, 44),
            Font::body((px - 2).min(14)).wrap(),
            if self.feedback == "设置已保存" { 0x168579 } else { RED },
        );
        u.button(c, CANCEL, Rect::new(w - 217, bottom + 23, 75, 36), "取消", px, false);
        u.button(c, SAVE, Rect::new(w - 132, bottom + 23, 112, 36), "保存设置", px, true)
    }

    fn key_value(&self, id: u32) -> &str {
        let p = &self.draft;
        match id {
            SHOT_KEY => &p.shot_key,
            REC_KEY => &p.record_key,
            PAUSE_KEY => &p.pause_key,
            SEARCH_KEY => &p.search_key,
            COLOR_KEY => &p.color_key,
            SAVE_KEY => &p.presets[self.preset].auto_save_key,
            HIST_KEY => &p.presets[self.preset].history_key,
            _ => "",
        }
    }
    fn key_row(&self, c: &Canvas, u: &mut Controls, id: u32, label: &str, r: Rect, enabled: bool) {
        let px = self.draft.font;
        let x = 165.min(r.w - 148);
        let area = Rect::new(r.x + x, r.y, r.w - x, r.h);
        c.label(
            label,
            Rect::new(r.x + 2, r.y, x - 4, r.h),
            if id == HIST_KEY { px.min(16) } else { px },
            if !enabled {
                MUTED
            } else if self.key_error == id {
                RED
            } else {
                INK
            },
        );
        if self.editing == id {
            c.round_border(area, 4., RED, 1.)
        }
        let key = self.key_value(id);
        keys(
            c,
            Rect::new(area.x + 7, r.y, area.w - 10, r.h),
            key,
            px,
            false,
            self.editing == id,
            self.key_error == id,
        );
        if enabled {
            u.tip(id, area, if key.is_empty() { "按下组合键，Backspace 清除" } else { key })
        }
    }
    fn shortcuts(&self, c: &Canvas, u: &mut Controls, x: i32, y: i32, w: i32, px: i32) {
        let p = &self.draft;
        u.toggle(c, HOTKEYS, Rect::new(x, y + 3, w, 39), "启用全局快捷键", p.hotkeys, px);
        let active = !self.preview && p.hotkeys && p.screenshot && !p.shot_key.is_empty();
        u.toggle(
            c,
            if active && !self.grant_busy { ADMIN } else { 0 },
            Rect::new(x, y + 42, w, 38),
            "自动启用管理员窗口截图快捷键",
            p.auto_elevate,
            px - 1,
        );
        let grant_text = if self.preview {
            "预览副本不更改管理员授权。"
        } else if self.grant_busy {
            "正在更新授权…"
        } else if !p.hotkeys {
            "请先启用全局快捷键。"
        } else if !p.screenshot {
            "请先启用截图。"
        } else if p.shot_key.is_empty() {
            "请先设置截图快捷键。"
        } else if self.grant {
            if p.auto_elevate {
                "已授权，启动后自动恢复。"
            } else {
                "已暂停自动启用，保留本机授权。"
            }
        } else if p.auto_elevate {
            "首次授权需要管理员确认。"
        } else {
            "可在管理员窗口中使用截图快捷键。"
        };
        let can_grant = active && p.auto_elevate && self.original.auto_elevate && !self.grant;
        let button = self.grant || can_grant;
        c.label(grant_text, Rect::new(x + 2, y + 80, w - if button { 98 } else { 0 }, 32), px - 2, MUTED);
        if button {
            u.button(
                c,
                if self.grant_busy {
                    0
                } else if self.grant {
                    REVOKE
                } else {
                    GRANT
                },
                Rect::new(x + w - 90, y + 80, 90, 30),
                if self.grant { "撤销授权" } else { "立即授权" },
                px - 2,
                false,
            );
        }
        for (i, (id, title, on)) in [
            (SHOT_KEY, "截图", true),
            (REC_KEY, "录屏 / 停止", true),
            (PAUSE_KEY, "暂停 / 继续", true),
            (SEARCH_KEY, "文件搜索", p.search),
            (COLOR_KEY, "选区复制色值", p.loupe),
        ]
        .into_iter()
        .enumerate()
        {
            self.key_row(c, u, id, title, Rect::new(x, y + 118 + i as i32 * 38, w, 36), on)
        }
    }
    fn archive(&self, c: &Canvas, u: &mut Controls, x: i32, y: i32, w: i32, px: i32) {
        let p = &self.draft;
        let v = &p.presets[self.preset];
        let sm = px - 1;
        let title = v.display(self.preset);
        let label =
            if v.auto_save_key.is_empty() { title } else { format!("{title}  ·  {}", v.auto_save_key) };
        let clear = if p.presets.len() == 1 { "清空存储设置" } else { "移除预设" };
        let b = if px > 16 { 112 } else { 103 };
        u.select_box(c, PRESET, Rect::new(x + 1, y + 1, w - b - 115, 32), &label, sm);
        u.button(c, ADD, Rect::new(x + w - b - 106, y + 1, 94, 32), "新增预设", sm, false);
        u.button(c, REMOVE, Rect::new(x + w - b, y + 1, b, 32), clear, sm, false);
        c.label("预设名称", Rect::new(x + 2, y + 37, 90, 33), px, INK);
        self.edit(c, u, NAME, Rect::new(x + 93, y + 39, w - 93, 30), &v.name, sm);
        self.key_row(c, u, SAVE_KEY, "截图并保存", Rect::new(x, y + 70, w, 34), true);
        let incomplete = v.folder.is_empty() != v.auto_save_key.is_empty();
        let hint = if incomplete {
            if v.folder.is_empty() {
                "还需选择截图目录，保存后才能生效。"
            } else {
                "还需设置「截图并保存」快捷键。"
            }
        } else if v.empty() {
            "快捷键与目录同时设置，可与普通截图使用同一键。"
        } else if !p.hotkeys {
            "启用全局快捷键后，保存键和历史键生效。"
        } else if !p.screenshot {
            "截图已停用，仍可浏览历史图片组。"
        } else {
            "完成截图后自动保存，取消截图不写入文件。"
        };
        c.label(hint, Rect::new(x + 2, y + 104, w, 20), px - 2, if incomplete { RED } else { MUTED });
        c.label("截图目录", Rect::new(x + 2, y + 125, 89, 34), px, INK);
        self.edit(c, u, DIR, Rect::new(x + 93, y + 127, w - 180, 30), &v.folder, sm);
        u.button(c, CHOOSE, Rect::new(x + w - 78, y + 127, 78, 30), "浏览…", sm, false);
        let now = chrono::Local::now().naive_local();
        c.label("文件分类", Rect::new(x + 2, y + 161, 90, 34), px, INK);
        u.select_box(
            c,
            GROUP,
            Rect::new(x + 93, y + 163, w - 93, 32),
            &library::category_label(v.grouping, now),
            sm,
        );
        c.label(
            &format!("示例   {}", library::relative(v.grouping, now).display()),
            Rect::new(x + 2, y + 192, w, 22),
            px - 2,
            MUTED,
        );
        self.key_row(c, u, HIST_KEY, "历史图片组（可选）", Rect::new(x, y + 214, w, 34), true);
        c.fill(Rect::new(x, y + 249, w, 1), DIVIDER);
        let mid = x + w / 2;
        c.label("图片排版", Rect::new(x + 2, y + 251, 90, 36), px, INK);
        u.select_box(
            c,
            LAYOUT,
            Rect::new(x + 93, y + 255, w / 2 - 118, 30),
            LAYOUTS[p.layout.code() as usize],
            sm,
        );
        c.label("截图时间", Rect::new(mid - 12, y + 251, 92, 36), px, INK);
        u.select_box(
            c,
            TIME,
            Rect::new(mid + 78, y + 255, w / 2 - 78, 30),
            TIMES[p.time.code() as usize],
            sm.min(15),
        );
        c.fill(Rect::new(x, y + 290, w, 1), DIVIDER);
        let half = (w - 30) / 2;
        for (id, label, on, dx, dy) in [
            (LOUPE, "选区取色放大镜", p.loupe, 0, 294),
            (HIDE, "截图时隐藏墨影", p.hide_moying, w - half, 294),
            (DBL, "双击选区完成", p.double_click, 0, 325),
            (PIN, "贴图滚轮缩放", p.pin_zoom, w - half, 325),
        ] {
            u.toggle(
                c,
                id,
                Rect::new(x + 2 + dx, y + dy, half - 2, 31),
                label,
                on,
                px.min(((half - 51) / 7).max(11)),
            )
        }
        c.label("缩放速度", Rect::new(x + 2, y + 356, 90, 32), px, INK);
        u.slider(c, ZOOM, Rect::new(x + 92, y + 357, w - 246, 31), (p.zoom_step - 1) as f32 / 29., false);
        c.center(&format!("{}%", p.zoom_step), Rect::new(x + w - 154, y + 356, 60, 32), px, RED);
        u.button(c, RESET, Rect::new(x + w - 92, y + 357, 92, 30), "默认 8%", sm, false)
    }
    fn edit(&self, c: &Canvas, u: &mut Controls, id: u32, r: Rect, value: &str, px: i32) {
        u.edit(c, id, r, value, px, EditOptions::default())
    }
    fn recording(&self, c: &Canvas, u: &mut Controls, x: i32, y: i32, w: i32, px: i32) {
        let v = &self.draft.recording;
        c.label("保存目录", Rect::new(x, y, 79, 34), px, INK);
        self.edit(c, u, REC_PATH, Rect::new(x + 79, y + 1, w - 157, 32), &v.folder, px - 1);
        u.button(c, REC_CHOOSE, Rect::new(x + w - 70, y + 1, 70, 32), "浏览…", px - 1, false);
        c.label("帧率", Rect::new(x, y + 40, 132, 34), px, INK);
        u.select_box(
            c,
            FPS,
            Rect::new(x + w - 118, y + 41, 118, 32),
            FPS_OPTIONS[match v.fps {
                15 => 0,
                60 => 2,
                _ => 1,
            }],
            px - 1,
        );
        c.label("窗口帧率模式", Rect::new(x, y + 80, 132, 34), px, INK);
        u.select_box(c, RATE, Rect::new(x + w - 216, y + 81, 216, 32), RATES[v.rate.code() as usize], px - 1);
        let half = (w - 32) / 2;
        for (id, label, on, dx, dy) in [
            (SOUND, "系统声音", v.speaker, 0, 120),
            (MIC, "麦克风", v.mic, w - half, 120),
            (CURSOR, "录入光标", v.cursor, 0, 158),
            (CLICKS, "突出鼠标点击", v.clicks, w - half, 158),
        ] {
            u.toggle(c, id, Rect::new(x + dx, y + dy, half, 38), label, on, px)
        }
        u.toggle(c, COPY, Rect::new(x, y + 196, w, 38), "录制完成后自动复制视频", v.auto_copy, px);
        u.toggle(
            c,
            HIDE_TOOLS,
            Rect::new(x, y + 234, w, 38),
            "复制成功后自动收起工具条",
            v.hide_after_copy,
            px,
        );
    }
    fn tray(&self, c: &Canvas, u: &mut Controls, x: i32, y: i32, w: i32, px: i32) {
        let p = &self.draft;
        u.toggle(
            c,
            if self.startup.editable { START } else { 0 },
            Rect::new(x, y, w, 39),
            "开机时在托盘启动",
            p.auto_run,
            px,
        );
        c.label(&self.startup.hint, Rect::new(x, y + 39, w, 36), px - 2, MUTED);
        let start = y + if self.startup.hint.is_empty() { 44 } else { 75 };
        for (i, (id, label, on)) in [
            (CLICK_TRAY, "单击托盘直接截图", p.tray_shot),
            (TIP, "启动时提示", p.run_tip),
            (USE_SHOT, "启用截图", p.screenshot),
            (USE_SEARCH, "启用文件搜索", p.search),
        ]
        .into_iter()
        .enumerate()
        {
            u.toggle(c, id, Rect::new(x, start + i as i32 * 39, w, 39), label, on, px)
        }
    }
    fn cache(&self, c: &Canvas, u: &mut Controls, x: i32, y: i32, w: i32, px: i32) {
        c.text("文件搜索索引", Rect::new(x + 2, y, w, 36), Font::body(px + 2).bold(), INK);
        c.text(&self.cache_size, Rect::new(x + 150, y, w - 152, 36), Font::body(px).right(), INK);
        c.text("历史图片缩略图", Rect::new(x + 2, y + 108, w, 36), Font::body(px + 2).bold(), INK);
        for (offset, label) in [
            (54, "清理将关闭搜索窗口并释放索引。下次打开搜索或启动墨影时重新建库。"),
            (156, "缩略图只保存在内存中，关闭历史图片组后自动释放。"),
            (226, "保留截图、录屏、个人设置、搜索范围和离线模型。"),
        ] {
            c.text(label, Rect::new(x + 2, y + offset, w - 4, 56), Font::body(px - 2).wrap(), MUTED)
        }
        u.button(c, CLEAR, Rect::new(x + 1, y + 271, 122, 36), "清理缓存", px, false);
    }

    fn read_fields(&mut self, u: &Controls) {
        if self.page != Page::Settings {
            return;
        }
        if self.section == 1 {
            let p = &mut self.draft.presets[self.preset];
            if let Some(s) = u.input(NAME) {
                p.name = s.trim().into()
            }
            if let Some(s) = u.input(DIR) {
                p.folder = s.trim().into()
            }
        }
        if self.section == 2 {
            if let Some(s) = u.input(REC_PATH) {
                self.draft.recording.folder = s.trim().into()
            }
        }
    }
    fn choose_preset(&mut self, w: &mut Window, index: usize) {
        self.preset = index;
        w.controls.clear();
        self.editing = 0;
        self.key_error = 0;
        w.repaint();
    }
    fn validate(&mut self, w: &mut Window, keys: &Registry, saving: bool) -> Result<()> {
        self.key_error = 0;
        let p = &self.draft;
        let mut fields = vec![
            (SHOT_KEY, 0, "截图", &p.shot_key),
            (REC_KEY, 0, "录屏", &p.record_key),
            (PAUSE_KEY, 0, "暂停", &p.pause_key),
        ];
        if p.search {
            fields.push((SEARCH_KEY, 0, "文件搜索", &p.search_key))
        }
        if p.loupe {
            fields.push((COLOR_KEY, 0, "选区复制色值", &p.color_key))
        }
        for (i, preset) in p.presets.iter().enumerate() {
            fields.push((SAVE_KEY, i, "截图并保存", &preset.auto_save_key));
            fields.push((HIST_KEY, i, "历史图片组", &preset.history_key));
        }
        let mut problem = None;
        for &(id, i, title, raw) in fields.iter().filter(|f| !f.3.is_empty()) {
            let result = (|| -> Result<()> {
                let Some(key) = Key::parse(raw, id == COLOR_KEY) else {
                    bail!("请输入有效组合键，或用 Backspace / Delete 清除。")
                };
                for &(peer, j, other, value) in &fields {
                    if (id, i) == (peer, j)
                        || matches!((id, peer), (SAVE_KEY, SHOT_KEY) | (SHOT_KEY, SAVE_KEY))
                    {
                        continue;
                    }
                    if (id == COLOR_KEY || peer == COLOR_KEY)
                        && (!p.hotkeys
                            || !p.screenshot
                                && (matches!(peer, SHOT_KEY | SAVE_KEY) || matches!(id, SHOT_KEY | SAVE_KEY)))
                    {
                        continue;
                    }
                    if Key::parse(value, peer == COLOR_KEY) == Some(key) {
                        bail!("{title} 与「{other}」的快捷键 {key} 相同，请换键。")
                    }
                }
                if key.valid(false) && self.edited.iter().any(|(key_id, v)| *key_id == id && v == raw) {
                    keys.check(key)?
                }
                Ok(())
            })();
            if let Err(e) = result {
                problem = Some((id, i, e));
                break;
            }
        }
        if let Some((id, i, e)) = problem {
            if saving {
                self.section = if id >= SAVE_KEY { 1 } else { 0 };
                if self.section == 1 {
                    self.choose_preset(w, i)
                }
                self.scroll = if matches!(id, HIST_KEY | COLOR_KEY) { self.scroll_max } else { 0 };
                w.controls.focus = id;
            }
            self.key_error = id;
            return Err(e);
        }
        if saving {
            if !std::path::Path::new(&p.recording.folder).is_absolute() {
                self.section = 2;
                self.scroll = 0;
                w.controls.focus_field(REC_PATH);
                bail!("请选择完整的保存目录。")
            }
            let issue = p
                .presets
                .iter()
                .enumerate()
                .find_map(|(i, g)| g.issue().map(|msg| (i, g.auto_save_key.is_empty(), msg)));
            if let Some((i, empty, msg)) = issue {
                self.section = 1;
                self.scroll = 0;
                self.choose_preset(w, i);
                w.controls.focus_field(if empty { SAVE_KEY } else { DIR });
                bail!("{msg}")
            }
        }
        Ok(())
    }
    pub fn normalized(&self) -> Settings {
        let mut p = self.draft.clone();
        for entry in &mut p.presets {
            entry.normalize()
        }
        if p.presets.iter().any(|e| !e.empty()) {
            p.presets.retain(|e| !e.empty())
        } else {
            p.presets.truncate(1)
        }
        if !self.startup.editable {
            p.auto_run = self.original.auto_run
        }
        p
    }
    // 系统注册的组合键可能只投递 WM_HOTKEY，录入时要走和按键消息一样的校验。
    pub fn capture_registered(&mut self, w: &mut Window, key: Key, hk: &Registry) -> bool {
        if self.page != Page::Settings || self.editing == 0 {
            return false;
        }
        if let Err(err) = self.assign(w, key, hk) {
            self.feedback = format!("{err:#}");
            w.repaint()
        }
        true
    }
    fn assign(&mut self, w: &mut Window, key: Key, hk: &Registry) -> Result<()> {
        let id = self.editing;
        let vk = key.vk as u16;
        if matches!(
            vk,
            VK_SHIFT
                | VK_CONTROL
                | VK_MENU
                | VK_RSHIFT
                | VK_LSHIFT
                | VK_LMENU
                | VK_RMENU
                | VK_LWIN
                | VK_RWIN
                | VK_RCONTROL
                | VK_LCONTROL
        ) {
            return Ok(());
        }
        self.editing = 0;
        w.repaint();
        if vk == VK_ESCAPE {
            return Ok(());
        }
        let value = if key.mods == 0 && matches!(vk, VK_BACK | VK_DELETE) {
            String::new()
        } else {
            ensure!(key.valid(id == COLOR_KEY), "请输入有效组合键，或用 Backspace / Delete 清除。");
            key.to_string()
        };
        self.edited.push((id, value.clone()));
        let p = &mut self.draft;
        match id {
            SHOT_KEY => p.shot_key = value,
            REC_KEY => p.record_key = value,
            PAUSE_KEY => p.pause_key = value,
            SEARCH_KEY => p.search_key = value,
            COLOR_KEY => p.color_key = value,
            SAVE_KEY => p.presets[self.preset].auto_save_key = value,
            HIST_KEY => p.presets[self.preset].history_key = value,
            _ => {}
        }
        self.feedback.clear();
        self.validate(w, hk, false)
    }
    pub fn event(&mut self, w: &mut Window, e: Event, p: &Settings, hk: &Registry) -> Result<Intent> {
        let hwnd = w.hwnd;
        let point = w.logical(e.pt);
        if e.msg == WM_CLOSE {
            w.controls.clear();
            w.hide();
            self.editing = 0;
            return Ok(Intent::None);
        }
        if e.msg == WM_COMMAND && (e.w >> 16) as u32 == EN_CHANGE {
            self.read_fields(&w.controls);
            self.feedback.clear();
            w.repaint();
            return Ok(Intent::None);
        }
        if e.msg == WM_LBUTTONDOWN {
            self.editing = 0;
            if point.y < if self.page == Page::Home { 134 } else { 62 } {
                win::drag(hwnd)
            }
            w.repaint()
        }
        if self.page == Page::Settings && self.scroll_max != 0 {
            let delta = if e.msg == WM_MOUSEWHEEL {
                -e.wheel() / 2
            } else if e.msg == WM_KEYDOWN && self.editing == 0 {
                let page = (w.controls.area.h - 180).max(40);
                match e.w as u16 {
                    VK_NEXT => page,
                    VK_PRIOR => -page,
                    VK_HOME => -self.scroll_max,
                    VK_END => self.scroll_max,
                    _ => 0,
                }
            } else {
                0
            };
            if delta != 0 {
                self.read_fields(&w.controls);
                self.scroll = (self.scroll + delta).clamp(0, self.scroll_max);
                w.repaint()
            }
        }
        if e.msg == WM_MOUSEMOVE {
            if w.controls.pressed == ZOOM {
                self.draft.zoom_step = w.controls.slider_value(ZOOM, point, 1, 30);
                self.feedback.clear();
            }
            w.repaint()
        }
        if e.msg == WM_KILLFOCUS {
            self.editing = 0;
        }
        if matches!(e.msg, WM_KEYDOWN | WM_SYSKEYDOWN) && self.editing != 0 {
            self.assign(w, Key { mods: e.mods, vk: e.w as u32 }, hk)?;
            return Ok(Intent::None);
        }
        let mut action = 0;
        if e.msg == win::ACTION {
            action = e.id()
        } else if e.msg == WM_KEYDOWN && w.controls.focus == ZOOM && matches!(e.w as u16, VK_LEFT | VK_RIGHT)
        {
            self.draft.zoom_step =
                (self.draft.zoom_step + if e.w as u16 == VK_LEFT { -1 } else { 1 }).clamp(1, 30);
            w.repaint()
        } else if (e.msg == WM_KEYDOWN && e.w as u16 == VK_ESCAPE)
            || (e.msg == win::EDIT_KEY && e.l as u16 == VK_ESCAPE)
        {
            if self.page == Page::Home {
                w.hide();
                return Ok(Intent::None);
            }
            action = BACK;
        }
        if action == 0 {
            return Ok(Intent::None);
        }
        self.read_fields(&w.controls);
        if self.feedback == "设置已保存" {
            self.feedback.clear()
        }
        self.editing = 0;
        let anchor = w.controls.anchor(action);
        let warning = !hk.warning.is_empty();
        w.repaint();
        match action {
            CLOSE => {
                w.controls.clear();
                w.hide()
            }
            MINI => unsafe {
                ShowWindow(hwnd, SW_MINIMIZE);
            },
            BACK | CANCEL => {
                self.switch(w, if self.page == Page::About { Page::Settings } else { Page::Home }, p, warning)
            }
            SETTINGS => return Ok(Intent::Settings),
            ABOUT => self.switch(w, Page::About, p, warning),
            AUTHOR => shell::open(hwnd, AUTHOR_URL)?,
            REPO => shell::open(hwnd, REPOSITORY)?,
            SHOT => return Ok(Intent::Shot),
            RECORD => return Ok(Intent::Record),
            HISTORY => return Ok(Intent::History),
            SEARCH => return Ok(Intent::Search),
            FOLDER => return Ok(Intent::Folder),
            SAVE => {
                self.validate(w, hk, true)?;
                return Ok(Intent::Save);
            }
            GRANT => return Ok(Intent::Authorize),
            REVOKE => return Ok(Intent::Revoke),
            CLEAR => return Ok(Intent::Clear),
            20..=23 => self.draft.font = SIZES[(action - FONT) as usize],
            30..=34 => {
                self.section = action - TAB;
                w.controls.clear();
                self.scroll = 0;
                if self.section == 4 {
                    return Ok(Intent::CacheSize);
                }
            }
            HOTKEYS => self.draft.hotkeys ^= true,
            ADMIN => self.draft.auto_elevate ^= true,
            SHOT_KEY..=HIST_KEY => {
                self.editing = action;
                self.feedback.clear();
                w.focus()
            }
            PRESET => {
                let choices = self
                    .draft
                    .presets
                    .iter()
                    .enumerate()
                    .map(|(i, g)| {
                        let title = g.display(i);
                        if g.auto_save_key.is_empty() {
                            title
                        } else {
                            format!("{title}  ·  {}", g.auto_save_key)
                        }
                    })
                    .collect::<Vec<_>>();
                if let Some(i) = shell::choices(hwnd, anchor, &choices, Some(self.preset)) {
                    self.choose_preset(w, i)
                }
            }
            ADD => {
                self.draft.presets.push(Preset::default());
                self.choose_preset(w, self.draft.presets.len() - 1);
                w.controls.focus = SAVE_KEY;
            }
            REMOVE => {
                if self.draft.presets.len() > 1 {
                    self.draft.presets.remove(self.preset);
                } else {
                    self.draft.presets[0] = Preset::default();
                    self.draft.layout = HistoryLayout::Vertical;
                    self.draft.time = TimeDisplay::PastDays;
                }
                self.choose_preset(w, self.preset.min(self.draft.presets.len() - 1))
            }
            CHOOSE | REC_CHOOSE => {
                let (id, field) = if action == CHOOSE {
                    (DIR, &mut self.draft.presets[self.preset].folder)
                } else {
                    (REC_PATH, &mut self.draft.recording.folder)
                };
                if let Some(path) = shell::folder(hwnd, field)? {
                    *field = path.to_string_lossy().into();
                    w.controls.set_text(id, field);
                }
            }
            GROUP => {
                let now = chrono::Local::now().naive_local();
                let labels =
                    Grouping::ALL.iter().map(|v| library::category_label(*v, now)).collect::<Vec<_>>();
                let group = &mut self.draft.presets[self.preset].grouping;
                if let Some(i) = shell::choices(hwnd, anchor, &labels, Some(group.code() as _)) {
                    *group = Grouping::ALL[i]
                }
            }
            LAYOUT => {
                if let Some(i) = shell::choices(hwnd, anchor, &LAYOUTS, Some(self.draft.layout.code() as _)) {
                    self.draft.layout = HistoryLayout::ALL[i]
                }
            }
            TIME => {
                if let Some(i) = shell::choices(hwnd, anchor, &TIMES, Some(self.draft.time.code() as _)) {
                    self.draft.time = TimeDisplay::ALL[i]
                }
            }
            LOUPE => self.draft.loupe ^= true,
            HIDE => self.draft.hide_moying ^= true,
            DBL => self.draft.double_click ^= true,
            PIN => self.draft.pin_zoom ^= true,
            ZOOM => {
                w.controls.focus = ZOOM;
                self.draft.zoom_step = w.controls.slider_value(ZOOM, point, 1, 30)
            }
            RESET => self.draft.zoom_step = 8,
            FPS => {
                if let Some(i) = shell::choices(
                    hwnd,
                    anchor,
                    &FPS_OPTIONS,
                    [15, 30, 60].iter().position(|v| *v == self.draft.recording.fps),
                ) {
                    self.draft.recording.fps = [15, 30, 60][i]
                }
            }
            RATE => {
                if let Some(i) =
                    shell::choices(hwnd, anchor, &RATES, Some(self.draft.recording.rate.code() as _))
                {
                    self.draft.recording.rate = FrameRate::ALL[i]
                }
            }
            SOUND => self.draft.recording.speaker ^= true,
            MIC => self.draft.recording.mic ^= true,
            CURSOR => self.draft.recording.cursor ^= true,
            CLICKS => self.draft.recording.clicks ^= true,
            COPY => self.draft.recording.auto_copy ^= true,
            HIDE_TOOLS => self.draft.recording.hide_after_copy ^= true,
            START => self.draft.auto_run ^= true,
            CLICK_TRAY => self.draft.tray_shot ^= true,
            TIP => self.draft.run_tip ^= true,
            USE_SHOT => self.draft.screenshot ^= true,
            USE_SEARCH => self.draft.search ^= true,
            _ => {}
        }
        Ok(Intent::None)
    }
}

#[cfg(feature = "qa")]
pub fn verify(app: &mut crate::app::App, out: &std::path::Path, f: &ui::Factory) -> Result<()> {
    let mut matrix = String::from("screen,dpi,font,tab,scroll,width,height,hits\n");
    let home = &mut app.home;
    home.art.ensure(Page::Settings)?;
    let mut n = 0;
    for (w, h, percent) in
        [(1366, 768, 100), (1920, 1080, 125), (1920, 1080, 150), (3840, 2160, 200), (1366, 768, 200)]
    {
        let s = percent as f32 / 100.;
        let size = Rect::size(672, 622).scaled(s).fitted(Rect::size(w - 16, h - 16 - (48. * s) as i32));
        let mut win = Window::popup("多尺寸验收", size, false)?;
        win.scale = s;
        for px in SIZES {
            home.draft.font = px;
            home.page = Page::Settings;
            for tab in 0..=4 {
                home.section = tab;
                win.controls.clear();
                let mut hit = std::collections::BTreeSet::new();
                for edge in 0..3 {
                    home.scroll = match edge {
                        0 => 0,
                        1 => home.scroll_max / 2,
                        _ => home.scroll_max,
                    };
                    if edge == 1 && home.scroll_max == 0 {
                        break;
                    }
                    let start = std::time::Instant::now();
                    let frame = f.image(size, |c| {
                        win.controls.begin(size, s);
                        c.transform(s, 0., 0., || home.paint(c, &mut win.controls, &app.prefs, &app.keys));
                        win.controls.end();
                    })?;
                    crate::qa::record_frame("settings", size, start);
                    let bounds = win.controls.area;
                    for b in &win.controls.hits {
                        ensure!(
                            bounds.encloses(b.r) && !b.r.empty(),
                            "按钮 {} 超出窗口 {}×{} @{}% {} 页签 {tab} {:?}",
                            b.id,
                            w,
                            h,
                            percent,
                            px,
                            b.r
                        );
                        if b.id >= FONT {
                            ensure!(
                                b.r.y >= 62 && b.r.bottom() <= bounds.h - 82,
                                "滚动区域覆盖了固定栏 {}",
                                b.id
                            )
                        }
                        hit.insert(b.id);
                    }
                    if h == 768 && percent == 200 {
                        for id in TAB..TAB + 5 {
                            ensure!(!win.controls.rect(id).empty(), "紧凑布局导航 {id} 不可用")
                        }
                    }
                    for id in [SAVE, CANCEL, ABOUT, MINI, BACK, CLOSE] {
                        let r = win.controls.rect(id);
                        ensure!(
                            !r.empty() && win.controls.at(r.center()) == id,
                            "固定按钮 {id} 被截断或遮盖"
                        );
                    }
                    if px == 18 && (tab == 1 || tab == 2 && h == 768 && percent == 200) {
                        let capture = crate::qa::with_fields(frame, &win)?;
                        std::fs::write(
                            out.join(format!("settings-{w}-{percent}-{tab}-{edge}.png")),
                            document::output::encode(&capture)?,
                        )?;
                    }
                    matrix.push_str(&format!(
                        "{w}x{h},{percent},{px},{tab},{},{},{},{}\n",
                        home.scroll,
                        size.w,
                        size.h,
                        win.controls.hits.len()
                    ));
                    n += 1;
                }
                for id in TAB..TAB + 5 {
                    ensure!(hit.contains(&id), "缺少导航 {id}")
                }
                let mandatory: &[u32] = match tab {
                    0 => &[HOTKEYS, SHOT_KEY, REC_KEY, COLOR_KEY],
                    1 => &[NAME, ADD, DIR, CHOOSE, HIST_KEY, LOUPE, DBL, PIN],
                    2 => &[REC_PATH, FPS, RATE, MIC, SOUND, COPY],
                    4 => &[CLEAR],
                    _ => &[],
                };
                for id in mandatory {
                    ensure!(hit.contains(id), "入口 {id} 在 {w}×{h} @{percent}% {px}px 下不可达")
                }
            }
        }
    }
    ensure!(n >= 100, "缩放矩阵未完整运行");
    std::fs::write(out.join("sizes.csv"), matrix)?;
    Ok(())
}
