//! 托盘持有搜索会话。按 Esc 只释放查询，停用搜索才关闭监听和卷索引。
mod preferences;
use crate::{app::App, panels::Panel};
use anyhow::{bail, ensure, Context, Result};
use platform::{clipboard::Content, shell};
use search::{Kind, Row, Rows, Session, Storage, Volume, FILTERS};
use std::{
    ptr::null_mut,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc,
    },
    time::{Duration, Instant},
};
use ui::{
    widgets::{Controls, EditOptions},
    window::{self as win, Event, Window},
    *,
};
use windows_sys::Win32::{
    Foundation::HWND,
    UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
};
pub const VOLUMES: usize = 105;
const QUERY: u32 = 1;
const CLEAR: u32 = 2;
const PREFS: u32 = 3;
const OPEN: u32 = 4;
const LOCATE: u32 = 5;
const ADDRESS: u32 = 6;
const FILE: u32 = 7;
const FILTER: u32 = 10;
const ITEM: u32 = 100;
const REFRESH: usize = 1;
const TYPING: usize = 2;

pub struct Manager {
    pub session: Session,
    polling: bool,
    pub clearing: bool,
    generation: u64,
}
impl Manager {
    pub fn new(data: &std::path::Path) -> Self {
        Self {
            session: Session::new(Storage::new(data, &platform::exe_dir())),
            polling: false,
            clearing: false,
            generation: 0,
        }
    }
}
pub fn human_size(mut bytes: u64) -> String {
    for unit in ["B", "KiB", "MiB", "GiB"] {
        if bytes < 1024 || unit == "GiB" {
            return format!("{bytes} {unit}");
        }
        bytes /= 1024
    }
    unreachable!()
}
impl App {
    pub fn resume_search(&mut self) {
        if self.prefs.search && !self.search.clearing && self.search.session.storage.started() {
            self.poll_volumes()
        }
    }
    pub fn poll_volumes(&mut self) {
        if !self.prefs.search || self.search.clearing || self.search.polling {
            return;
        }
        self.search.polling = true;
        let g = self.search.generation;
        let bus = self.bus.clone();
        std::thread::spawn(move || {
            let drives = Volume::connected();
            bus.post(move |app| {
                if g != app.search.generation {
                    return;
                }
                app.search.polling = false;
                if !app.prefs.search || app.search.clearing {
                    return;
                }
                let session = &mut app.search.session;
                if !session.started() {
                    if let Err(e) = session.start(drives) {
                        app.balloon("文件搜索", &e.to_string());
                        return;
                    }
                    win::timer(app.root.hwnd, VOLUMES, 3000);
                } else {
                    session.poll(drives, false)
                }
                if let Some(h) = app.panels.find::<SearchPanel>() {
                    win::invalidate(h)
                }
            });
        });
    }
    pub fn disable_search(&mut self) {
        self.dismiss::<preferences::Preferences>();
        self.dismiss::<SearchPanel>();
        win::cancel_timer(self.root.hwnd, VOLUMES);
        self.search.generation += 1;
        self.search.polling = false;
        self.search.session.disable()
    }
    pub fn cache_size(&mut self) {
        let store = self.search.session.storage.clone();
        self.home.cache_size = "正在统计…".into();
        let bus = self.bus.clone();
        std::thread::spawn(move || {
            let value = store.cache_bytes(false).map(human_size).unwrap_or_else(|_| "不可用".into());
            bus.post(move |app| {
                app.home.cache_size = value;
                app.root.repaint()
            })
        });
    }
    pub fn clear_cache(&mut self) -> Result<()> {
        ensure!(!self.search.clearing, "正在清理缓存，请稍后再试。");
        if !platform::confirm(self.root.hwnd,"清理缓存","将关闭文件搜索和历史图片组，删除本安装目录对应的索引缓存并释放缩略图。\n截图、录屏、翻译模型、搜索设置和个人配置将保留。确定继续吗？"){return Ok(())}
        self.dismiss::<crate::history::History>();
        self.disable_search();
        self.search.clearing = true;
        self.home.cache_size = "正在清理…".into();
        let clear = self.search.session.stop_and_clear();
        let bus = self.bus.clone();
        std::thread::spawn(move || {
            let result = clear();
            bus.post(move |app| {
                app.search.clearing = false;
                app.home.feedback = match result {
                    Ok(n) => format!("已清理 {}", human_size(n)),
                    Err(e) => e.to_string(),
                };
                app.cache_size()
            })
        });
        Ok(())
    }
    pub fn open_search(&mut self) -> Result<()> {
        if !self.prefs.search
            || self
                .panels
                .all::<crate::editor::Editor>()
                .iter()
                .any(|&h| self.panels.get::<crate::editor::Editor>(h).is_some_and(|e| e.long.is_none()))
        {
            return Ok(());
        }
        ensure!(!self.search.clearing, "正在清理索引，请稍后再试。");
        if let Some(h) = self.panels.find::<preferences::Preferences>() {
            win::show(h, true);
            return Ok(());
        }
        if !self.search.session.started() {
            self.poll_volumes()
        }
        if let Some(h) = self.panels.find::<SearchPanel>() {
            self.with::<SearchPanel, _>(h, |s, w, a| {
                let was = win::visible(h);
                w.show();
                w.controls.focus_field(QUERY);
                if !was {
                    s.query(w, a, false)
                }
                win::timer(h, REFRESH, 250)
            });
            return Ok(());
        }
        let mut rect = win::centered(728, 566, win::cursor());
        let area = win::work(rect.center());
        rect.y = area.y + (area.h - rect.h) / 3;
        let mut w =
            Window::create("墨影 · 文件搜索", rect, WS_OVERLAPPEDWINDOW, WS_EX_APPWINDOW, null_mut())?;
        w.controls.focus_field(QUERY);
        let mut s = SearchPanel::new();
        s.query(&w, self, false);
        win::timer(w.hwnd, REFRESH, 250);
        self.panel(w, s, true);
        Ok(())
    }
}

struct SearchPanel {
    value: String,
    kind: Kind,
    rows: Option<Rows>,
    selected: u32,
    top: u32,
    visible: u32,
    line: i32,
    view: Rect,
    revision: u64,
    pending: bool,
    query_id: u64,
    cancel: Arc<AtomicBool>,
    note: Option<(String, Instant)>,
    drag: Option<(i32, u32)>,
    pressed: Option<(u32, std::path::PathBuf)>,
}
impl SearchPanel {
    fn new() -> Self {
        Self {
            value: String::new(),
            kind: Kind::All,
            rows: None,
            selected: 0,
            top: 0,
            visible: 5,
            line: 54,
            view: Rect::default(),
            revision: 0,
            pending: false,
            query_id: 0,
            cancel: Arc::new(false.into()),
            note: None,
            drag: None,
            pressed: None,
        }
    }
    fn selected_row(&self) -> Option<Row> {
        self.rows.as_ref()?.row(self.selected)
    }
    fn count(&self) -> u32 {
        self.rows.as_ref().map_or(0, |r| r.count)
    }
    fn note(&mut self, w: &Window, s: impl Into<String>) {
        self.note = Some((s.into(), Instant::now()));
        w.repaint()
    }
    fn stop(&mut self) {
        self.cancel.store(true, Ordering::Release);
        self.pending = false;
        self.query_id += 1;
    }
    fn hide(&mut self, w: &mut Window) {
        self.stop();
        self.rows = None;
        self.pressed = None;
        win::cancel_timer(w.hwnd, REFRESH);
        win::cancel_timer(w.hwnd, TYPING);
        w.hide()
    }
    fn query(&mut self, w: &Window, app: &App, keep: bool) {
        self.stop();
        if !keep {
            self.top = 0;
            self.selected = 0;
            self.rows = None
        }
        let selected =
            if keep { self.selected_row().map(|r| r.path().to_string_lossy().into_owned()) } else { None };
        let session = &app.search.session;
        self.revision = session.revision();
        let indexes = session.indexes();
        let id = self.query_id;
        let token = Arc::new(AtomicBool::new(false));
        self.cancel = token.clone();
        self.pending = true;
        let h = w.hwnd as isize;
        let bus = app.bus.clone();
        let kind = self.kind;
        let q = self.value.clone();
        let first = !keep && !q.is_empty() && !q.contains(['/', ':', '\\']) && session.count() > 150_000;
        std::thread::spawn(move || {
            for partial in if first { vec![true, false] } else { vec![false] } {
                if token.load(Ordering::Acquire) {
                    return;
                }
                let result = Rows::run(&indexes, &q, kind, partial, &token);
                if token.load(Ordering::Acquire) {
                    return;
                }
                let same = token.clone();
                let previous = selected.clone();
                bus.post(move |a| {
                    a.with::<Self, _>(h as HWND, move |view, w, _| {
                        if view.query_id != id
                            || !Arc::ptr_eq(&same, &view.cancel)
                            || same.load(Ordering::Acquire)
                        {
                            return;
                        }
                        if !partial {
                            view.pending = false;
                        }
                        match result {
                            Ok(rows) => {
                                if let Some(path) = previous {
                                    view.selected = rows.locate(&path).unwrap_or(view.selected)
                                }
                                view.selected = view.selected.min(rows.count.saturating_sub(1));
                                view.top = view.top.min(rows.count.saturating_sub(view.visible));
                                view.rows = Some(rows);
                            }
                            Err(e) => view.note(w, e.to_string()),
                        }
                        w.repaint()
                    });
                })
            }
        });
        w.repaint()
    }
    fn input(&mut self, w: &Window) {
        let Some(s) = w.controls.input(QUERY) else { return };
        if s == self.value {
            return;
        }
        self.stop();
        self.value = s;
        self.note = None;
        self.rows = None;
        self.pending = true;
        win::timer(w.hwnd, TYPING, 30);
        w.repaint()
    }
    fn navigate(&mut self, n: i32, w: &Window) {
        self.selected = self.selected.saturating_add_signed(n).min(self.count().saturating_sub(1));
        if self.selected < self.top {
            self.top = self.selected
        }
        if self.selected >= self.top + self.visible {
            self.top = self.selected + 1 - self.visible
        }
        w.repaint()
    }
    fn at(&self, p: Point) -> Option<u32> {
        if !self.view.contains(p) {
            return None;
        }
        let index = self.top + ((p.y - self.view.y) / self.line) as u32;
        (index < self.count()).then_some(index)
    }
    fn operate(&mut self, cmd: u32, w: &mut Window, app: &mut App, original: Option<Row>) -> Result<()> {
        let Some(row) = self.selected_row() else { return Ok(()) };
        let path = row.path();
        ensure!(
            original.is_none_or(|old| old.path() == path && old.is_dir == row.is_dir),
            "搜索结果已更新，请重新选择。"
        );
        app.search.session.check_path(&path)?;
        ensure!(path.is_dir() == row.is_dir, "文件类型已改变，请重新搜索。");
        match cmd {
            OPEN => {
                shell::open(w.hwnd, &path)?;
                self.hide(w)
            }
            LOCATE => {
                shell::locate(&path)?;
                self.hide(w)
            }
            FILE | ADDRESS => {
                let h = w.hwnd;
                let data =
                    if cmd == FILE { Content::file(&path)? } else { Content::text(&path.to_string_lossy()) };
                app.submit_clip(
                    h,
                    move || Ok(data),
                    move |a, r| {
                        a.with::<Self, _>(h, |v, w, _| {
                            v.note(
                                w,
                                match r {
                                    Ok(()) => if cmd == ADDRESS {
                                        "已复制完整路径"
                                    } else if row.is_dir {
                                        "已复制文件夹"
                                    } else {
                                        "已复制文件"
                                    }
                                    .into(),
                                    Err(e) => e.to_string(),
                                },
                            )
                        });
                    },
                )
            }
            _ => {}
        }
        Ok(())
    }
}

fn rows_status(session: &Session) -> String {
    if !session.started() {
        return "正在检查磁盘…".into();
    }
    if session.indexes().is_empty() {
        return "没有可搜索的磁盘".into();
    }
    for index in session.indexes() {
        let p = index.progress();
        if !p.warning.is_empty() {
            return format!("{}  {}", index.volume.root, p.warning);
        }
    }
    let method = if session.scanning() {
        "正在建索引"
    } else if session.indexes().iter().any(|a| a.progress().ntfs) {
        "NTFS 加速"
    } else {
        "本地索引"
    };
    format!("{method} · 已收录 {} 项", session.count())
}
fn matched(c: &Canvas, r: Rect, label: &str, px: i32, color: u32, query: &str) {
    let font = Font::body(px);
    let key = query.split_whitespace().next().unwrap_or("").trim_start_matches('*');
    if key.is_empty() || key.len() > 256 {
        c.label(label, r, px, color);
        return;
    }
    let q = label.to_ascii_lowercase();
    let Some(at) = q.find(&key.to_ascii_lowercase()) else {
        c.label(label, r, px, color);
        return;
    };
    let n = at + key.len();
    let width = c.measure(&label[..at], font, 60000).0;
    let entry = c.measure(&label[at..n], font, 60000).0;
    if width + entry > r.w - 1 {
        c.label(label, r, px, color);
        return;
    }
    c.label(&label[..at], Rect::new(r.x, r.y, width + 1, r.h), px, color);
    c.label(&label[at..n], Rect::new(r.x + width, r.y, entry + 1, r.h), px, RED);
    c.label(&label[n..], Rect::new(r.x + width + entry, r.y, r.w - width - entry, r.h), px, color)
}
fn draw_row(c: &Canvas, row: &Row, r: Rect, font: i32, selected: bool, hovered: bool, query: &str) {
    let cy = r.center().y;
    c.fill(
        r,
        if selected {
            0xfaeae4
        } else if hovered {
            HOVER
        } else {
            WHITE
        },
    );
    if selected {
        c.round(Rect::new(4, r.y + 8, 3, r.h - 16), 2., RED)
    }
    let ext = std::path::Path::new(&row.name)
        .extension()
        .and_then(|s| s.to_str())
        .unwrap_or("")
        .to_ascii_uppercase();
    let (symbol, color) = if row.is_dir {
        (0xe8b7, 0xb8850b)
    } else if Kind::Video.matches(&row.name) {
        (0xe714, RED)
    } else if Kind::Audio.matches(&row.name) {
        (0xe8d6, 0x008080)
    } else if Kind::Archive.matches(&row.name) {
        (0xe7b8, 0xb8850b)
    } else {
        (
            0,
            match ext.as_str() {
                "PDF" | "PPT" | "PPTX" => RED,
                "XLS" | "XLSX" | "CSV" => 0x2e8b57,
                "DOC" | "DOCX" => 0x4682b4,
                "PNG" | "JPG" | "JPEG" | "BMP" => 0x008080,
                _ => MUTED,
            },
        )
    };
    let glyph = Rect::new(18, cy - 16, 38, 32);
    if !row.is_dir {
        c.round(glyph, 7., alpha(color, 22))
    }
    if symbol != 0 {
        c.icon(symbol, glyph, if row.is_dir { 23 } else { 20 }, color)
    } else {
        c.center(
            &if ext.is_empty() { "文件".into() } else { ext.chars().take(3).collect::<String>() },
            glyph,
            font - 2,
            color,
        )
    }
    let narrow = r.w < 540;
    let date_width = (font - 1) * 11 + 13;
    let width = r.w - 89 - if narrow { 0 } else { date_width };
    matched(c, Rect::new(65, r.y + 6, width, font + 6), &row.name, font, INK, query);
    matched(c, Rect::new(65, r.y + font + 13, width, font + 4), &row.folder, font - 2, MUTED, query);
    let time = row.local_time();
    if narrow {
        c.label(
            &format!("修改日期  {time}"),
            Rect::new(65, r.bottom() - font - 9, width, font + 6),
            font - 2,
            MUTED,
        )
    } else {
        c.text(
            &time,
            Rect::new(r.right() - 22 - date_width, r.y, date_width, r.h),
            Font::body(font - 1).right(),
            MUTED,
        )
    }
}
impl Panel for SearchPanel {
    fn draw(&mut self, c: &Canvas, u: &mut Controls, app: &App) {
        let px = app.prefs.font;
        let (w, h) = (u.area.w, u.area.h);
        c.clear(PAPER);
        let right = w - 135;
        u.edit(c, QUERY, Rect::new(16, 14, right - 22, 40), &self.value, px + 2, EditOptions::default());
        if !self.value.is_empty() {
            let x = Rect::new(right - 2, 18, 26, 32);
            c.icon(0xe711, x, 12, if u.hot(x) { RED } else { MUTED });
            u.hit(CLEAR, x)
        }
        let settings = Rect::new(w - 110, 15, 96, 38);
        if u.hot(settings) {
            c.round(settings, 7., HOVER)
        }
        c.icon(0xe713, Rect::new(settings.x, 15, 26, 38), 16, INK);
        c.label("索引设置", Rect::new(settings.x + 30, 15, 66, 38), px.min(16) - 1, INK);
        u.hit(PREFS, settings);
        let tabpx = (px - 1).min(((w - 36) / 26).max(11));
        let width = (w - 28) / 8;
        for (i, name) in FILTERS.iter().enumerate() {
            let r = Rect::new(14 + i as i32 * width, 59, width, 41);
            let on = i == self.kind as usize;
            let f = Font::body(tabpx).center();
            c.text(name, r, if on { f.bold() } else { f }, if on || u.hot(r) { RED } else { MUTED });
            if on {
                c.round(Rect::new(r.center().x - 13, r.bottom() - 3, 26, 3), 1., RED)
            }
            u.hit(FILTER + i as u32, r)
        }
        self.line = 2 * px + 24 + if w < 540 { px + 8 } else { 0 };
        self.view = Rect::new(0, 100, w, (h - 154).max(1));
        self.visible = (self.view.h / self.line).max(1) as u32;
        self.top = self.top.min(self.count().saturating_sub(self.visible));
        c.fill(self.view, WHITE);
        let count = self.count();
        c.clip(self.view, || {
            for i in self.top..(self.top + self.visible + 1).min(count) {
                let Some(row) = self.rows.as_ref().and_then(|s| s.row(i)) else { continue };
                let rect = Rect::new(0, 100 + (i - self.top) as i32 * self.line, w, self.line);
                draw_row(c, &row, rect, px, self.selected == i, u.hot(rect), &self.value)
            }
            if count == 0 {
                c.center(
                    if self.pending || app.search.session.scanning() || !app.search.session.started() {
                        "正在搜索…"
                    } else {
                        "没有匹配的文件或文件夹"
                    },
                    self.view,
                    px,
                    MUTED,
                )
            } else if count > self.visible {
                let (view, total) = (self.view.h as f32, count as f32 * self.line as f32);
                let len = ((view / total * view).round() as i32).max(22);
                let y = self.view.y
                    + ((self.view.h - len) as i64 * self.top as i64 / (count - self.visible) as i64) as i32;
                c.round(Rect::new(w - 9, y, 5, len), 2.5, EDGE)
            }
        });
        let bottom = h - 54;
        c.fill(Rect::new(0, bottom, w, 1), DIVIDER);
        let active = self.count() != 0;
        let action = if w >= 598 {
            [("打开所在位置", LOCATE, 112), ("复制路径", ADDRESS, 94), ("打开", OPEN, 82)]
        } else {
            [("定位", LOCATE, 64), ("复制", ADDRESS, 64), ("打开", OPEN, 64)]
        };
        let mut x = w - 12;
        for (label, id, width) in action.into_iter().rev() {
            x -= width;
            u.button(
                c,
                if active { id } else { 0 },
                Rect::new(x, bottom + 9, width - 4, 36),
                label,
                px - 1,
                id == OPEN,
            );
        }
        let note = if let Some((msg, _)) = &self.note {
            msg.clone()
        } else if self.value.is_empty() && self.kind == Kind::All {
            rows_status(&app.search.session)
        } else {
            format!("{count} 项 · {}", rows_status(&app.search.session))
        };
        let status = Rect::new(15, bottom, x - 22, 54);
        c.label(&note, status, px - 2, MUTED);
        u.tip(ITEM, status, &note);
        u.focus_ring(c)
    }
    fn event(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()> {
        let p = w.logical(e.pt);
        let run = (|| -> Result<()> {
            match e.msg {
                WM_CLOSE => self.hide(w),
                WM_COMMAND if e.w as u16 as u32 == QUERY && (e.w >> 16) as u32 == EN_CHANGE => self.input(w),
                WM_KEYDOWN | win::EDIT_KEY => {
                    let (key, mods) = if e.msg == win::EDIT_KEY {
                        (e.l as u16, (e.l >> 16) as u32)
                    } else {
                        (e.w as u16, e.mods)
                    };
                    match key {
                        VK_ESCAPE => self.hide(w),
                        VK_RETURN => {
                            self.operate(if mods & MOD_CONTROL != 0 { LOCATE } else { OPEN }, w, app, None)?
                        }
                        VK_C if mods & MOD_CONTROL != 0 && mods & MOD_SHIFT != 0 => {
                            self.operate(ADDRESS, w, app, None)?
                        }
                        VK_UP => self.navigate(-1, w),
                        VK_DOWN => self.navigate(1, w),
                        VK_PRIOR => self.navigate(-(self.visible as i32), w),
                        VK_NEXT => self.navigate(self.visible as i32, w),
                        VK_HOME => self.navigate(-i32::MAX, w),
                        VK_END => self.navigate(i32::MAX, w),
                        _ => {}
                    }
                }
                WM_TIMER if e.w == REFRESH => {
                    if self.note.as_ref().is_some_and(|n| n.1.elapsed() > Duration::from_millis(2400)) {
                        self.note = None;
                        w.repaint()
                    }
                    if !self.pending && self.revision != app.search.session.revision() {
                        self.query(w, app, true)
                    }
                    if app.search.session.scanning() {
                        w.repaint()
                    }
                }
                WM_TIMER if e.w == TYPING => {
                    win::cancel_timer(w.hwnd, TYPING);
                    self.query(w, app, false)
                }
                WM_MOUSEWHEEL => {
                    self.top = self
                        .top
                        .saturating_add_signed(-e.wheel() / 40)
                        .min(self.count().saturating_sub(self.visible));
                    w.repaint()
                }
                WM_MOUSEMOVE => {
                    if let Some((y, start)) = self.drag {
                        self.top = (start as i64
                            + (p.y - y) as i64 * self.count() as i64 / self.view.h.max(1) as i64)
                            .clamp(0, self.count().saturating_sub(self.visible) as i64)
                            as u32;
                    }
                    if self.view.contains(p) || self.drag.is_some() {
                        w.repaint()
                    }
                }
                WM_LBUTTONUP | WM_CAPTURECHANGED => {
                    if self.drag.take().is_some() {
                        win::mouse_capture(w.hwnd, false)
                    }
                }
                WM_LBUTTONDOWN | WM_LBUTTONDBLCLK | WM_RBUTTONUP if self.view.contains(p) => {
                    if p.x > self.view.right() - 13 && self.visible < self.count() {
                        self.drag = Some((p.y, self.top));
                        win::mouse_capture(w.hwnd, true);
                        return Ok(());
                    }
                    if let Some(i) = self.at(p) {
                        self.selected = i;
                        w.repaint();
                        let hit = self.selected_row().context("搜索结果已变化")?;
                        if e.msg == WM_LBUTTONDBLCLK {
                            if self
                                .pressed
                                .as_ref()
                                .is_some_and(|(prev, path)| *prev == i && *path == hit.path())
                            {
                                self.operate(OPEN, w, app, Some(hit))?
                            }
                        } else if e.msg == WM_RBUTTONUP {
                            let mut menu = shell::Menu::default();
                            menu.add("打开所在位置\tCtrl+Enter")
                                .add(if hit.is_dir { "复制文件夹地址" } else { "复制文件地址" })
                                .add(if hit.is_dir { "复制文件夹" } else { "复制文件" });
                            if let Some(i) = menu.show(w.hwnd, e.screen) {
                                self.operate([LOCATE, ADDRESS, FILE][i], w, app, Some(hit))?
                            }
                        } else {
                            self.pressed = Some((i, hit.path()));
                            w.focus()
                        }
                    }
                }
                win::ACTION => match e.id() {
                    CLEAR => {
                        w.controls.set_text(QUERY, "");
                        self.input(w);
                        w.controls.select(QUERY);
                    }
                    PREFS => preferences::open(w, app)?,
                    FILTER..=17 => {
                        self.kind = Kind::try_from((e.id() - FILTER) as i32).unwrap();
                        self.note = None;
                        self.query(w, app, false);
                        unsafe {
                            SetFocus(w.controls.field(QUERY));
                        }
                    }
                    ITEM => {
                        platform::message(w.hwnd, "索引状态", &rows_status(&app.search.session), MB_OK);
                    }
                    OPEN | LOCATE | ADDRESS => self.operate(e.id(), w, app, None)?,
                    _ => {}
                },
                _ => {}
            }
            Ok(())
        })();
        if let Err(e) = run {
            self.note(w, e.to_string())
        }
        Ok(())
    }
    fn close(&mut self, _: &mut Window, _: &mut App) {
        self.stop()
    }
}

#[cfg(feature = "qa")]
pub fn verify(app: &mut App, out: &std::path::Path, f: &Factory) -> Result<()> {
    use crate::qa::{click, input, pump, render, send, until};
    use preferences::Preferences;
    use std::fs;
    let root = app.data.join("sample");
    let folder = root.join("山水项目");
    fs::create_dir_all(&folder)?;
    for name in ["山水项目.docx", "首页.pdf", "草稿.PNG", "演示.mp4", "现场.wav", "归档.zip"] {
        fs::write(folder.join(name), [0])?
    }
    for i in 0..37 {
        fs::write(root.join(format!("会议纪要 {i:02}.md")), [0])?
    }
    let volume = Volume {
        // 组合命令可能把两种路径分隔符混在一起。Win32 长路径必须验证规范化后的实际目录。
        root: root.to_string_lossy().replacen('\\', "/", 2),
        id: "a61c05bc04bd471c8be05dc9490104a3".into(),
        portable: false,
        ntfs: false,
    };
    let mut opt = search::Options::default();
    opt.set_paths(&[r"**\node_modules".into(), r"**\缓存".into()])?;
    app.search.session.storage.save(&opt)?;
    app.search.session.start(vec![volume.clone()])?;
    until(app, "测试索引", |a| !a.search.session.scanning() && a.search.session.count() == 44)?;
    app.open_search()?;
    let h = app.panels.find::<SearchPanel>().context("搜索未打开")?;
    let wait = |a: &mut App| {
        until(a, "搜索结果", |a| {
            a.panels.get::<SearchPanel>(h).is_some_and(|s| !s.pending && s.rows.is_some())
        })
    };
    wait(app)?;
    render::<SearchPanel>(app, h, f, None)?;
    input::<SearchPanel>(app, h, QUERY, "会议")?;
    input::<SearchPanel>(app, h, QUERY, "山水项目")?;
    wait(app)?;
    let p = app.panels.get::<SearchPanel>(h).unwrap();
    ensure!(p.count() == 7 && p.rows.as_ref().unwrap().names == 2, "路径补充或取消查询错误 {}", p.count());
    render::<SearchPanel>(app, h, f, Some(&out.join("search.png")))?;
    for (i, expected) in [7, 1, 2, 1, 1, 1, 1, 1].into_iter().enumerate() {
        click::<SearchPanel>(app, h, FILTER + i as u32)?;
        wait(app)?;
        render::<SearchPanel>(app, h, f, None)?;
        let p = app.panels.get::<SearchPanel>(h).unwrap();
        ensure!(p.count() == expected && p.kind as usize == i, "筛选 {i} 数量不符 {}", p.count());
    }
    click::<SearchPanel>(app, h, FILTER)?;
    wait(app)?;
    input::<SearchPanel>(app, h, QUERY, "会议 *.md")?;
    wait(app)?;
    render::<SearchPanel>(app, h, f, None)?;
    send(app, h, WM_KEYDOWN, VK_END as usize, Point::default())?;
    let p = app.panels.get::<SearchPanel>(h).unwrap();
    ensure!(
        p.selected == 36
            && p.top + p.visible == 37
            && p.selected_row().is_some_and(|row| row.name.ends_with("md")),
        "搜索结果翻页丢失选择"
    );
    send(app, h, WM_KEYDOWN, VK_PRIOR as usize, Point::default())?;
    let p = app.panels.get::<SearchPanel>(h).unwrap();
    ensure!(p.selected == 36 - p.visible, "向上翻页失败");
    // 虚拟卷的身份与实际磁盘不一致，真实操作必须被拒绝，且不会改写用户剪贴板。
    let rejected = app.with::<SearchPanel, _>(h, |s, w, a| s.operate(ADDRESS, w, a, None)).unwrap();
    ensure!(rejected.is_err() && app.delivery.copied.is_empty(), "卷标识变化未拦截");
    click::<SearchPanel>(app, h, PREFS)?;
    let panel = app.panels.find::<Preferences>().context("索引设置未打开")?;
    ensure!(app.panels.has_modal(), "设置打开后父窗口仍可接收快捷键");
    render::<Preferences>(app, panel, f, Some(&out.join("exclude.png")))?;
    input::<Preferences>(app, panel, 60, "缓存")?;
    render::<Preferences>(app, panel, f, Some(&out.join("exclude-filter.png")))?;
    click::<Preferences>(app, panel, 31)?;
    render::<Preferences>(app, panel, f, Some(&out.join("volumes.png")))?;
    click::<Preferences>(app, panel, 32)?;
    render::<Preferences>(app, panel, f, Some(&out.join("update-mode.png")))?;
    click::<Preferences>(app, panel, 66)?;
    pump(app)?;
    ensure!(!app.panels.has(panel) && !app.panels.has_modal(), "保存索引设置后未返回");
    wait(app)?;
    render::<SearchPanel>(app, h, f, None)?;
    click::<SearchPanel>(app, h, CLEAR)?;
    wait(app)?;
    ensure!(app.panels.get::<SearchPanel>(h).unwrap().count() == 44, "清除搜索后数量不正确");
    fs::rename(folder.join("首页.pdf"), folder.join("更新.pdf"))?;
    input::<SearchPanel>(app, h, QUERY, "更新.pdf")?;
    until(app, "目录实时更名", |a| {
        a.panels
            .get::<SearchPanel>(h)
            .is_some_and(|s| !s.pending && s.count() == 1 && s.selected_row().unwrap().name == "更新.pdf")
    })?;
    send(app, h, WM_KEYDOWN, VK_ESCAPE as usize, Point::default())?;
    ensure!(
        app.search.session.started() && app.panels.get::<SearchPanel>(h).is_some_and(|s| s.rows.is_none()),
        "Esc 应只释放查询"
    );
    app.disable_search();
    app.search.session.shutdown();
    ensure!(
        !app.panels.has(h)
            && !app.search.session.started()
            && app.search.session.storage.cache(&volume).is_file(),
        "关闭搜索错误清除快照或保留了窗口"
    );
    Ok(())
}
