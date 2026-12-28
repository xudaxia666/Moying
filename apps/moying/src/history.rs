//! 图片组浮窗。时间轴与内容各有滚动目标，鼠标离开缩略图后留出跨入大图的时间。
use crate::{app::App, home::Page, panels::Panel, pin::Zoom};
use anyhow::{ensure, Result};
use chrono::{Datelike, Local, NaiveDate};
use library::{Day, Entry};
use platform::{clipboard::Content, shell};
use settings::{HistoryLayout, HistorySelection, Preset, TimeDisplay};
use std::{
    collections::{HashMap, HashSet},
    path::Path,
    ptr::null_mut,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc,
    },
    time::{Duration, Instant},
};
use ui::{
    widgets::Controls,
    window::{self as win, Event, Window},
    *,
};
use windows_sys::Win32::{
    Foundation::HWND,
    UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
};

const GROUP: u32 = 1;
const VER: u32 = 2;
const HOR: u32 = 3;
const FOLDER: u32 = 4;
const CLOSE: u32 = 5;
const DAY: u32 = 100;
const CARD: u32 = 1_000_000;
const MOTION: usize = 1;
const PREVIEW: usize = 2;
const DISMISS: usize = 3;
const CHECK: usize = 4;

fn entries(prefs: &settings::Settings, valid: &[usize]) -> Vec<String> {
    let names: Vec<_> = valid.iter().map(|&i| prefs.presets[i].display(i)).collect();
    valid
        .iter()
        .enumerate()
        .map(|(i, &idx)| {
            let mut label = names[i].clone();
            if names.iter().filter(|v| **v == label).count() > 1 {
                label.push_str(&format!("  ·  预设 {}", idx + 1))
            }
            let key = &prefs.presets[idx].history_key;
            if !key.is_empty() {
                label.push_str(&format!("  ·  {key}"))
            }
            label
        })
        .collect()
}
impl App {
    pub fn choose_history(&mut self) -> Result<()> {
        let valid = self.prefs.valid_presets();
        if valid.is_empty() {
            self.open_home(Page::Settings);
            self.home.section = 1;
            self.root.repaint();
            return Ok(());
        }
        let selected = self
            .pending_history
            .as_ref()
            .or(self.prefs.last.as_ref())
            .and_then(|v| v.find(&self.prefs.presets));
        let i = if valid.len() == 1 {
            0
        } else {
            let labels = entries(&self.prefs, &valid);
            let Some(i) = shell::choices(
                self.root.hwnd,
                self.root.controls.anchor(crate::home::HISTORY),
                &labels,
                valid.iter().position(|&i| Some(i) == selected),
            ) else {
                return Ok(());
            };
            i
        };
        self.open_history(valid[i], "".into())
    }
    pub fn open_history(&mut self, bound: usize, entry: String) -> Result<()> {
        if self.scroll_busy()
            || self
                .panels
                .all::<crate::editor::Editor>()
                .into_iter()
                .any(|h| self.panels.get::<crate::editor::Editor>(h).is_some_and(|p| p.long.is_none()))
        {
            return Ok(());
        }
        let valid = self.prefs.valid_presets();
        ensure!(valid.contains(&bound), "当前图片组目录不可用，请检查通用设置。");
        if let Some(h) = self.panels.find::<History>() {
            self.with::<History, _>(h, |v, w, app| {
                if v.busy {
                    return;
                }
                if v.index == bound || !entry.is_empty() && v.entry == entry {
                    w.close()
                } else {
                    v.switch(w, app, bound);
                    v.entry = entry
                }
            });
            return Ok(());
        }
        let mut prefs = self.prefs.clone();
        if self.pending_history.is_some() {
            prefs.last = self.pending_history.clone()
        }
        let index = prefs.history_index(bound, &entry, &valid);
        let layout = prefs.layout;
        let mut w =
            Window::popup("墨影 · 历史图片组", place(win::work(win::cursor()).center(), layout), true)?;
        w.rounded(true);
        let mut history = History {
            index,
            valid,
            entry,
            preset: prefs.presets[index].clone(),
            layout,
            time: prefs.time,
            today: Local::now().date_naive(),
            dates: vec![],
            rows: vec![],
            cache: HashMap::new(),
            loading: HashSet::new(),
            cancel: Arc::new(false.into()),
            position: 0.,
            goal: 0.,
            timeline: None,
            date_goal: None,
            offset: 0,
            length: 0,
            limit: 0,
            rail: Rect::default(),
            view: Rect::default(),
            notice: String::new(),
            busy: false,
            hover: None,
            preview: null_mut(),
            preview_seq: 0,
            previewing: false,
            moment: Instant::now(),
            dismiss_at: None,
            pressed: None,
        };
        history.scan(&mut w, self, false);
        self.panel(w, history, true);
        Ok(())
    }
    fn remember(&mut self, preset: &Preset, entry: &str) {
        let last = HistorySelection::new(preset, entry);
        if last.find(&self.prefs.presets).is_none() || self.prefs.last.as_ref() == Some(&last) {
            return;
        }
        let mut p = self.prefs.clone();
        p.last = Some(last.clone());
        match self.config.save(&self.prefs, &p) {
            Ok(_) => {
                self.prefs.last = p.last;
                self.pending_history = None
            }
            Err(_) => {
                self.pending_history = Some(last);
                self.balloon("历史图片组", "本次选择仅在当前运行期间保留。")
            }
        }
    }
}
fn place(center: Point, layout: HistoryLayout) -> Rect {
    let d = win::dpi_at(center);
    let s = if layout == HistoryLayout::Horizontal { Rect::size(610, 232) } else { Rect::size(308, 506) }
        .scaled(d);
    s.at(center.x - s.w / 2, center.y - s.h / 2).fitted(win::work(center).inflate(-(8. * d) as i32))
}

struct DateGroup {
    day: NaiveDate,
    start: usize,
    slot: usize,
    count: usize,
    pending: Option<Day>,
    reading: bool,
    partial: bool,
}
struct Row {
    entry: Entry,
    day: usize,
}
pub struct History {
    index: usize,
    valid: Vec<usize>,
    entry: String,
    preset: Preset,
    layout: HistoryLayout,
    time: TimeDisplay,
    today: NaiveDate,
    dates: Vec<DateGroup>,
    rows: Vec<Row>,
    cache: HashMap<usize, Option<Pixels>>,
    loading: HashSet<usize>,
    cancel: Arc<AtomicBool>,
    position: f64,
    goal: f64,
    timeline: Option<f64>,
    date_goal: Option<f64>,
    offset: i32,
    length: i32,
    limit: i32,
    rail: Rect,
    view: Rect,
    notice: String,
    busy: bool,
    hover: Option<usize>,
    preview: HWND,
    preview_seq: u64,
    previewing: bool,
    moment: Instant,
    dismiss_at: Option<Instant>,
    pressed: Option<(usize, std::path::PathBuf)>,
}
impl History {
    fn horizontal(&self) -> bool {
        self.layout == HistoryLayout::Horizontal
    }
    fn row(&self) -> i32 {
        if self.horizontal() {
            193
        } else {
            126
        }
    }
    fn step(&self) -> i32 {
        if self.horizontal() {
            66
        } else {
            39
        }
    }
    fn top(&self, idx: usize) -> i32 {
        self.dates[idx].slot as i32 * self.row() + idx as i32 * 6
    }
    fn row_top(&self, i: usize) -> i32 {
        let day = self.rows[i].day;
        self.top(day) + (i - self.dates[day].start) as i32 * self.row() + 6
    }
    fn active(&self) -> usize {
        if self.dates.is_empty() {
            return 0;
        }
        let mut lo = 0;
        let mut hi = self.dates.len();
        while lo < hi {
            let mid = (lo + hi) / 2;
            if self.top(mid) <= self.offset + self.row() / 3 {
                lo = mid + 1
            } else {
                hi = mid
            }
        }
        lo.saturating_sub(1)
    }
    fn visible(&self) -> std::ops::Range<usize> {
        let boundary = |pos: i32| {
            let mut lo = 0;
            let mut hi = self.rows.len();
            while lo < hi {
                let mid = (lo + hi) / 2;
                if self.row_top(mid) < pos {
                    lo = mid + 1
                } else {
                    hi = mid
                }
            }
            lo
        };
        boundary(self.offset - self.row() + 1)..boundary(self.offset + self.length)
    }
    fn visible_dates(&self) -> std::ops::Range<usize> {
        let start = self.active().saturating_sub(1);
        start..(start + 4 + (self.length / self.row()) as usize).min(self.dates.len())
    }
    fn date_start(&self) -> f64 {
        let slots = (self.length / self.step()).max(1) as usize;
        self.timeline
            .unwrap_or(self.active().saturating_sub(slots / 2) as f64)
            .clamp(0., self.dates.len().saturating_sub(slots) as f64)
    }
    fn reset_preview(&mut self, w: &Window, app: &mut App) {
        self.preview_seq += 1;
        self.hover = None;
        self.dismiss_at = None;
        win::cancel_timer(w.hwnd, PREVIEW);
        if !self.preview.is_null() {
            app.close_panel(self.preview);
            self.preview = null_mut()
        }
    }
    fn switch(&mut self, w: &mut Window, app: &mut App, index: usize) {
        if self.index == index || self.busy {
            return;
        }
        self.index = index;
        self.preset = app.prefs.presets[index].clone();
        self.scan(w, app, false)
    }
    fn scan(&mut self, w: &mut Window, app: &mut App, stay: bool) {
        self.reset_preview(w, app);
        self.cancel.store(true, Ordering::Release);
        self.cancel = Arc::new(false.into());
        self.cache.clear();
        self.loading.clear();
        self.rows.clear();
        self.dates.clear();
        self.previewing = false;
        if !stay {
            self.position = 0.;
            self.goal = 0.;
            self.offset = 0
        }
        self.timeline = None;
        self.date_goal = None;
        self.notice = "正在读取截图目录…".into();
        self.pressed = None;
        w.controls.clear();
        w.repaint();
        let cancel = self.cancel.clone();
        let today = self.today;
        let folder = self.preset.folder.clone();
        let bus = app.bus.clone();
        let h = w.hwnd as isize;
        std::thread::spawn(move || {
            let result = library::discover(Path::new(&folder), today, &cancel);
            if cancel.load(Ordering::Acquire) {
                return;
            }
            bus.post(move |app| {
                app.with::<Self, _>(h as HWND, move |s, w, _| {
                    if !Arc::ptr_eq(&s.cancel, &cancel) {
                        return;
                    }
                    match result {
                        Ok(days) => s.populate(days),
                        Err(err) => s.notice = format!("{err}"),
                    }
                    w.repaint()
                });
            })
        });
    }
    fn populate(&mut self, days: Vec<Day>) {
        self.notice.clear();
        let mut slot = 0;
        for (i, mut day) in days.into_iter().enumerate() {
            let start = self.rows.len();
            if !day.pending() {
                self.rows.extend(day.entries.drain(..).map(|entry| Row { entry, day: i }))
            }
            let count = self.rows.len() - start;
            self.dates.push(DateGroup {
                day: day.date,
                start,
                slot,
                count,
                partial: day.partial,
                reading: false,
                pending: day.pending().then_some(day),
            });
            slot += count.max(1);
        }
    }
    fn complete_day(&mut self, w: &mut Window, app: &mut App, i: usize, day: Day) {
        let active = self.active();
        let size = self.row();
        let group = &mut self.dates[i];
        group.reading = false;
        group.partial = day.partial;
        let count = day.entries.len();
        group.count = count;
        let start = group.start;
        if count != 0 {
            self.rows.splice(start..start, day.entries.into_iter().map(|entry| Row { entry, day: i }));
            for later in &mut self.dates[i + 1..] {
                later.start += count;
                later.slot += count - 1
            }
            // 后台补齐当前视口之前的日期时，同步移动滚动锚点和缓存，正在看的图片保持原位。
            if i < active {
                let delta = (count as i32 - 1) * size;
                self.offset += delta;
                self.position += delta as f64;
                self.goal += delta as f64;
            }
            self.cache = std::mem::take(&mut self.cache)
                .into_iter()
                .map(|(k, v)| (if k < start { k } else { k + count }, v))
                .collect();
            if self.hover.is_some_and(|v| v >= start) {
                self.reset_preview(w, app)
            }
        }
        w.repaint()
    }
    fn request_dates(&mut self, u: &Controls, app: &App) {
        let mut pending = self.dates.iter().filter(|d| d.reading).take(2).count();
        let active = self.active();
        for i in std::iter::once(active).chain(self.visible_dates()) {
            if pending >= 2 {
                break;
            }
            let Some(group) = self.dates.get_mut(i) else { break };
            let Some(day) = group.pending.take() else { continue };
            group.reading = true;
            pending += 1;
            let bus = app.bus.clone();
            let h = u.hwnd as isize;
            let token = self.cancel.clone();
            std::thread::spawn(move || {
                let loaded = day.load(&token);
                if token.load(Ordering::Acquire) {
                    return;
                }
                bus.post(move |app| {
                    app.with::<Self, _>(h as HWND, |s, w, a| {
                        if !Arc::ptr_eq(&s.cancel, &token) {
                            return;
                        }
                        s.complete_day(w, a, i, loaded)
                    });
                })
            });
        }
    }
    fn arrange(&mut self, area: Rect) {
        let (w, h) = (area.w, area.h);
        if self.horizontal() {
            self.rail = Rect::new(0, 56, w, 42);
            self.view = Rect::new(6, 98, w - 12, h - 108);
            self.length = self.view.w;
        } else {
            self.rail = Rect::new(0, 56, 66, h - 56);
            self.view = Rect::new(66, 56, w - 76, h - 63);
            self.length = self.view.h;
        }
        self.length = self.length.max(1);
        let slots = self.dates.last().map_or(0, |v| v.slot + v.count.max(1));
        let total = slots as i32 * self.row() + self.dates.len() as i32 * 6;
        self.limit =
            if self.dates.is_empty() { 0 } else { (total - self.length).max(self.top(self.dates.len() - 1)) };
        self.goal = self.goal.clamp(0., self.limit as f64);
        self.position = self.position.clamp(0., self.limit as f64);
        self.offset = self.position.round() as _;
    }
    fn load_thumbs(&mut self, u: &Controls, app: &App) {
        self.request_dates(u, app);
        let visible = self.visible();
        let prefetch = visible.start.saturating_sub(3)..(visible.end + 3).min(self.rows.len());
        self.cache.retain(|k, _| prefetch.contains(k));
        let max = (self.view.w.min(225).max(self.view.h.min(145)) as f32 * u.scale).ceil() as i32;
        for i in visible.chain(prefetch) {
            if self.loading.len() >= 3 {
                break;
            }
            if self.cache.contains_key(&i) || !self.loading.insert(i) {
                continue;
            }
            let item = self.rows[i].entry.clone();
            let bus = app.bus.clone();
            let h = u.hwnd as isize;
            let token = self.cancel.clone();
            std::thread::spawn(move || {
                if token.load(Ordering::Acquire) {
                    return;
                }
                let _a = platform::Apartment::mta();
                let image =
                    if item.unchanged() { platform::pixels::load(&item.path, max).ok() } else { None };
                bus.post(move |app| {
                    app.with::<Self, _>(h as HWND, |s, w, _| {
                        if !Arc::ptr_eq(&s.cancel, &token) {
                            return;
                        }
                        s.loading.remove(&i);
                        if s.rows.get(i).is_some_and(|r| r.entry.path == item.path) {
                            s.cache.insert(i, image);
                        }
                        w.repaint()
                    });
                })
            });
        }
    }

    fn draw_header(&self, c: &Canvas, u: &mut Controls, font: i32) {
        let w = u.area.w;
        c.fill(Rect::size(w, 56), WHITE);
        c.fill(Rect::new(0, 55, w, 1), DIVIDER);
        let title = self.preset.display(self.index);
        let multiple = self.valid.len() > 1;
        let max = w - 196;
        let name = Rect::new(13, 5, max - if multiple { 22 } else { 0 }, 25);
        let style = Font::body(font + 2).bold();
        c.text(&title, name, style, INK);
        if multiple {
            c.icon(
                0xe70d,
                Rect::new(name.x + c.measure(&title, style, 1400).0.min(name.w) + 3, 6, 23, 24),
                12,
                RED,
            );
            u.tip(GROUP, Rect::new(9, 3, max + 8, 49), "切换图片组预设")
        }
        if let Some(day) = self.dates.get(self.active()) {
            let stamp = day.day.format("%Y-%m-%d").to_string();
            let text = if day.reading || day.pending.is_some() {
                format!("{stamp}  ·  加载中")
            } else if day.partial {
                format!("{stamp}  ·  部分不可读")
            } else {
                format!("{stamp}  ·  {} 张", day.count)
            };
            c.label(
                if c.measure(&text, Font::body(font - 2), 800).0 > max { &stamp } else { &text },
                Rect::new(13, 29, max, 21),
                font - 2,
                MUTED,
            );
        }
        let x = w - 174;
        c.round(Rect::new(x, 12, 100, 32), 7., HOVER);
        for (i, (id, txt)) in [(VER, "纵向"), (HOR, "横向")].into_iter().enumerate() {
            let b = Rect::new(x + 2 + i as i32 * 49, 14, 47, 28);
            let on = self.horizontal() == (id == HOR);
            if on || u.hot(b) {
                c.round(b, 5., WHITE)
            }
            c.center(txt, b, (font - 1).min(16), if on { RED } else { INK });
            u.hit(id, b)
        }
        for (id, x, icon, tip) in
            [(FOLDER, w - 69, 0xe8b7, "打开截图目录"), (CLOSE, w - 36, 0xe711, "关闭（Esc）")]
        {
            let b = Rect::new(x, 12, 31, 32);
            if u.hot(b) {
                c.round(b, 5., HOVER)
            }
            c.icon(icon, b, if id == CLOSE { 14 } else { 16 }, INK);
            u.tip(id, b, tip)
        }
    }
    fn draw_dates(&self, c: &Canvas, u: &mut Controls, font: i32) {
        let start = self.date_start();
        let step = self.step();
        let horizontal = self.horizontal();
        let active = self.active();
        let area = self.rail;
        let (x, y) = (area.right() - 8, area.bottom() - 8);
        c.clip(area, || {
            if horizontal {
                c.fill(Rect::new(0, y, area.w, 1), DIVIDER)
            } else {
                c.fill(Rect::new(x, area.y + 25, 1, area.h - 23), DIVIDER)
            }
            let last = (start as usize + (self.length / step) as usize + 3).min(self.dates.len());
            // “今天”占固定一格，其余日期的绘制和命中使用相同的裁剪范围。
            for i in std::iter::once(0).chain(1 + start as usize..last) {
                let day = self.dates[i].day;
                let delta = if i == 0 { 0 } else { ((i as f64 - start) * step as f64).round() as i32 };
                let r = if horizontal {
                    Rect::new(delta + 5, area.y, step, area.h)
                } else {
                    Rect::new(0, area.y + 6 + delta, area.w, step)
                };
                let clip = if i == 0 {
                    area
                } else if horizontal {
                    Rect::new(area.x + 5 + step, area.y, area.w - step - 5, area.h)
                } else {
                    Rect::new(area.x, area.y + 6 + step, area.w, area.h - 6 - step)
                };
                let r_hit = r.intersect(clip);
                if r_hit.empty() {
                    continue;
                }
                c.clip(clip, || {
                    let chosen = i == active;
                    let tag = if day == self.today {
                        "今天".to_owned()
                    } else if day.succ_opt() == Some(self.today) {
                        "昨天".into()
                    } else if day.year() != self.today.year() {
                        day.format("%y.%m.%d").to_string()
                    } else {
                        day.format("%m.%d").to_string()
                    };
                    let point =
                        if horizontal { Point::new(r.center().x, y) } else { Point::new(x, r.center().y) };
                    let tone = if chosen || u.hot(r_hit) { RED } else { MUTED };
                    if chosen {
                        c.dot(point.x as _, point.y as _, 8., 0x1fc73027)
                    }
                    c.dot(
                        point.x as _,
                        point.y as _,
                        if chosen { 4. } else { 3. },
                        if chosen { RED } else { EDGE },
                    );
                    let px = if tag.len() > 6 { 10 } else { (font - 2).clamp(11, 14) };
                    if horizontal {
                        c.center(&tag, Rect::new(r.x, r.y, r.w, 27), px, tone)
                    } else {
                        c.text(&tag, Rect::new(2, r.y, 45, r.h), Font::body(px).right(), tone)
                    }
                    u.tip(DAY + i as u32, r_hit, &day.to_string())
                });
            }
        });
    }
    fn draw_rows(&self, c: &Canvas, u: &mut Controls, px: i32) {
        let horizontal = self.horizontal();
        c.clip(self.view, || {
            for i in self.visible_dates() {
                let day = &self.dates[i];
                if day.count != 0 {
                    continue;
                }
                let pos = self.top(i) + 6 - self.offset;
                let mut r = self.view;
                if horizontal {
                    r.x += pos;
                    r.w = self.row()
                } else {
                    r.y += pos;
                    r.h = self.row()
                }
                let label = if day.reading || day.pending.is_some() {
                    "加载中…"
                } else if day.partial {
                    "部分截图目录无法读取"
                } else if day.day == self.today {
                    "今天还没有截图"
                } else {
                    "暂无图片"
                };
                c.center(label, r, px - 1, MUTED)
            }
            for i in self.visible() {
                let row = &self.rows[i];
                let pos = self.row_top(i) - self.offset;
                let mut r = self.view;
                if horizontal {
                    r.x += pos;
                    r.w = self.row()
                } else {
                    r.y += pos;
                    r.h = self.row()
                }
                r = r.inflate(-3);
                let hit = r.intersect(self.view);
                if hit.empty() {
                    continue;
                }
                if i > 0 && self.dates[row.day].start == i {
                    c.fill(
                        if horizontal {
                            Rect::new(r.x - 6, r.y + 6, 1, r.h - 12)
                        } else {
                            Rect::new(r.x + 6, r.y - 6, r.w - 12, 1)
                        },
                        DIVIDER,
                    )
                }
                let hover = hit.contains(u.mouse) && !self.busy;
                c.round(r, 10., WHITE);
                c.round_border(r, 10., if hover { EDGE } else { DIVIDER }, 1.);
                let area = r.inflate(-4);
                match self.cache.get(&i) {
                    Some(Some(p)) => {
                        let scale = (area.w as f32 / p.width() as f32).min(area.h as f32 / p.height() as f32);
                        let size = p.size().scaled(scale);
                        c.image(
                            p,
                            Rect::new(
                                area.center().x - size.w / 2,
                                area.center().y - size.h / 2,
                                size.w.max(1),
                                size.h.max(1),
                            ),
                        )
                    }
                    Some(None) => c.center("图片不可用", area, px - 2, MUTED),
                    None => c.round(area, 6., HOVER),
                }
                let id = CARD + i as u32 * 3;
                u.hit(id, hit);
                let entry = &row.entry;
                if hover
                    || self.time == TimeDisplay::Always
                    || self.time == TimeDisplay::PastDays && entry.time.date() != self.today
                {
                    let stamp = entry.time.format("%H:%M:%S").to_string();
                    let width = c.measure(&stamp, Font::body(px - 2), 200).0 + 10;
                    let plate = Rect::new(area.x + 2, area.bottom() - px - 7, width, px + 5);
                    c.round(plate, 5., 0xae242323);
                    c.center(&stamp, plate, px - 2, WHITE)
                }
                if hover {
                    for (k, glyph, title) in [(1, 0xe718, "钉在桌面"), (2, 0xe74d, "移至回收站")] {
                        let b = Rect::new(
                            area.right() - 30,
                            if k == 1 { area.y + 1 } else { area.bottom() - 30 },
                            29,
                            29,
                        );
                        c.round(
                            b,
                            15.,
                            if u.hot(b) {
                                if k == 2 {
                                    0xd6c73027
                                } else {
                                    0xb6242323
                                }
                            } else {
                                0x8a242323
                            },
                        );
                        c.icon(glyph, b, 17, WHITE);
                        u.tip(id + k, b.intersect(self.view), title)
                    }
                }
            }
        });
        if self.limit > 0 {
            let n = (self.length as f32 * self.length as f32 / (self.limit + self.length) as f32)
                .round()
                .max(18.) as i32;
            let a = ((self.length - n) as f32 * self.offset as f32 / self.limit as f32) as i32;
            let r = if horizontal {
                Rect::new(self.view.x + a, u.area.h - 7, n, 3)
            } else {
                Rect::new(u.area.w - 7, self.view.y + a, 3, n)
            };
            c.round(r, 2., EDGE)
        }
    }
    fn scroll(&mut self, w: &Window, app: &mut App, pos: f64, smooth: bool) {
        self.reset_preview(w, app);
        self.timeline = None;
        self.date_goal = None;
        self.goal = pos.clamp(0., self.limit as f64);
        if smooth {
            self.moment = Instant::now();
            win::timer(w.hwnd, MOTION, 12)
        } else {
            self.position = self.goal;
            self.offset = self.goal.round() as _;
            win::cancel_timer(w.hwnd, MOTION);
            w.repaint()
        }
    }
    fn layout(&mut self, w: &mut Window, app: &mut App, layout: HistoryLayout) -> Result<()> {
        if layout == self.layout {
            return Ok(());
        }
        let mut p = app.prefs.clone();
        p.layout = layout;
        app.config.save(&app.prefs, &p)?;
        app.prefs.layout = layout;
        if app.home.draft.layout == self.layout {
            app.home.draft.layout = layout;
            app.home.original.layout = layout
        }
        let idx = self.visible().start;
        let active = self.active();
        self.layout = layout;
        win::set_bounds(w.hwnd, place(w.bounds().center(), layout));
        self.arrange(win::client(w.hwnd).scaled(1. / w.scale));
        let to = if self.dates.get(active).is_some_and(|d| d.count == 0) {
            self.top(active)
        } else if idx < self.rows.len() {
            self.row_top(idx) - 6
        } else {
            0
        };
        self.cache.clear();
        self.scroll(w, app, to as _, false);
        Ok(())
    }
    fn browse(&mut self, w: &mut Window, app: &mut App, id: u32) -> Result<()> {
        match id {
            GROUP => {
                let labels = entries(&app.prefs, &self.valid);
                if let Some(i) = shell::choices(
                    w.hwnd,
                    w.controls.anchor(GROUP),
                    &labels,
                    self.valid.iter().position(|i| *i == self.index),
                ) {
                    self.switch(w, app, self.valid[i])
                }
            }
            VER => self.layout(w, app, HistoryLayout::Vertical)?,
            HOR => self.layout(w, app, HistoryLayout::Horizontal)?,
            FOLDER => {
                ensure!(Path::new(&self.preset.folder).is_dir(), "截图目录不可用。");
                shell::open(w.hwnd, &self.preset.folder)?;
            }
            CLOSE => w.close(),
            DAY..=999_999 => {
                let i = (id - DAY) as usize;
                if i < self.dates.len() {
                    let keep = if i == 0 { None } else { self.timeline };
                    self.scroll(w, app, self.top(i) as f64, false);
                    self.timeline = keep;
                }
            }
            CARD.. => {
                let i = ((id - CARD) / 3) as usize;
                let Some(row) = self.rows.get(i) else { return Ok(()) };
                if let Some((index, path)) = self.pressed.take() {
                    if index != i || row.entry.path != path {
                        return Ok(());
                    }
                }
                let entry = row.entry.clone();
                ensure!(entry.unchanged(), "图片发生变化，请重新打开图片组。");
                let cmd = (id - CARD) % 3;
                if cmd == 2 {
                    shell::recycle(w.hwnd, &entry.path)?;
                    self.scan(w, app, true);
                } else {
                    self.busy = true;
                    let h = w.hwnd;
                    if cmd == 1 {
                        let bus = app.bus.clone();
                        let owner = h as isize;
                        std::thread::spawn(move || {
                            let _apt = platform::Apartment::mta();
                            let img = platform::pixels::load(&entry.path, 0);
                            bus.post(move |app| {
                                app.with::<Self, _>(owner as HWND, |s, w, app| {
                                    s.busy = false;
                                    match img.and_then(|p| app.pin(p, None)) {
                                        Ok(_) => w.close(),
                                        Err(e) => platform::warn(w.hwnd, "贴图", &e.to_string()),
                                    }
                                });
                            });
                        });
                    } else {
                        app.submit_clip(
                            h,
                            move || {
                                let _apt = platform::Apartment::mta()?;
                                let image = platform::pixels::load(&entry.path, 0)?;
                                let png = document::output::encode(&image)?;
                                Ok(Content::image(&image, png))
                            },
                            move |app, result| {
                                app.with::<Self, _>(h, |s, w, _| {
                                    s.busy = false;
                                    match result {
                                        Ok(()) => w.close(),
                                        Err(e) => platform::warn(w.hwnd, "复制图片", &e.to_string()),
                                    }
                                });
                            },
                        )
                    }
                }
            }
            _ => {}
        }
        Ok(())
    }

    fn preview_pointer(&mut self, w: &Window, p: Point) {
        let hit = w.controls.at(p);
        let current = if hit >= CARD && (hit - CARD).is_multiple_of(3) {
            Some(((hit - CARD) / 3) as usize)
        } else {
            None
        };
        if self.hover != current {
            self.hover = current;
            self.preview_seq += 1;
            win::cancel_timer(w.hwnd, PREVIEW);
            if current.is_some() {
                win::timer(w.hwnd, PREVIEW, 400)
            }
        }
        self.dismiss_at =
            if self.hover.is_none() { Some(Instant::now() + Duration::from_millis(260)) } else { None };
        if !self.preview.is_null() {
            win::timer(w.hwnd, DISMISS, 60)
        }
    }
    fn open_preview(&mut self, w: &Window, app: &mut App) {
        if self.previewing {
            return;
        }
        win::cancel_timer(w.hwnd, PREVIEW);
        let Some(index) = self.hover else { return };
        let Some(row) = self.rows.get(index) else { return };
        if app.panels.get::<Large>(self.preview).is_some_and(|v| v.index == index) {
            return;
        }
        self.previewing = true;
        let version = self.preview_seq;
        let token = self.cancel.clone();
        let h = w.hwnd as isize;
        let item = row.entry.clone();
        let bus = app.bus.clone();
        let limit = (1680. * w.scale).min(4000.) as i32;
        std::thread::spawn(move || {
            let _apt = platform::Apartment::mta();
            let image = if item.unchanged() { platform::pixels::load(&item.path, limit).ok() } else { None };
            bus.post(move |app| {
                app.with::<Self, _>(h as HWND, move |s, w, a| {
                    if !Arc::ptr_eq(&token, &s.cancel) {
                        return;
                    }
                    s.previewing = false;
                    if s.busy || s.preview_seq != version || s.hover != Some(index) {
                        return;
                    }
                    if let Some(image) = image {
                        let anchor = w.controls.rect(CARD + index as u32 * 3).scaled(w.scale);
                        let popup = w.bounds();
                        let anchor = anchor.shift(popup.x, popup.y);
                        let Some(bounds) =
                            preview_bounds(popup, anchor, image.size(), s.horizontal(), w.scale)
                        else {
                            return;
                        };
                        if !s.preview.is_null() {
                            a.close_panel(s.preview)
                        }
                        let Ok(mut child) = Window::create(
                            "墨影 · 历史大图预览",
                            bounds,
                            WS_POPUP,
                            WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST,
                            w.hwnd,
                        ) else {
                            return;
                        };
                        child.physical = true;
                        child.rounded(true);
                        let pad = (5. * child.scale) as i32;
                        s.preview = a.panel(
                            child,
                            Large {
                                image,
                                index,
                                pad,
                                zoom: Zoom::default(),
                                pan: (0., 0.),
                                anchor: Point::default(),
                                grab: None,
                                owner: w.hwnd,
                            },
                            false,
                        );
                    }
                });
            })
        });
    }
}
impl Panel for History {
    fn draw(&mut self, c: &Canvas, u: &mut Controls, app: &App) {
        let px = app.prefs.font;
        self.arrange(u.area);
        c.clear(PAPER);
        self.draw_header(c, u, px);
        if self.dates.is_empty() {
            c.text(
                &self.notice,
                Rect::new(16, u.area.center().y - 15, u.area.w - 32, 82),
                Font::body(px).wrap().center(),
                MUTED,
            );
        } else {
            self.load_thumbs(u, app);
            self.draw_dates(c, u, px);
            self.draw_rows(c, u, px);
        }
        u.focus_ring(c)
    }
    fn before(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<bool> {
        if self.busy {
            return Ok(true);
        }
        if matches!(e.msg, WM_LBUTTONDOWN | WM_LBUTTONDBLCLK) {
            self.reset_preview(w, app);
            self.goal = self.position;
            self.date_goal = self.timeline;
            win::cancel_timer(w.hwnd, MOTION);
            let id = w.controls.at(w.logical(e.pt));
            self.pressed = id.checked_sub(CARD).and_then(|n| {
                self.rows.get((n / 3) as usize).map(|v| ((n / 3) as usize, v.entry.path.clone()))
            });
        }
        if e.msg == WM_KEYDOWN && e.w == VK_TAB as usize && e.ctrl() {
            let i = self.valid.iter().position(|v| *v == self.index).unwrap_or(0);
            let n = self.valid.len();
            let next = (i + if e.shift() { n - 1 } else { 1 }) % n;
            self.switch(w, app, self.valid[next]);
            return Ok(true);
        }
        Ok(false)
    }
    fn event(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()> {
        let p = w.logical(e.pt);
        match e.msg {
            WM_CLOSE => w.close(),
            WM_ACTIVATE if e.w & 0xffff == 0 => win::timer(w.hwnd, CHECK, 90),
            WM_LBUTTONDOWN if p.y < 56 => win::drag(w.hwnd),
            WM_MOUSEMOVE if w.controls.pressed == 0 => {
                if self.date_goal.is_some() || self.position == self.goal {
                    self.preview_pointer(w, p)
                }
                w.repaint()
            }
            win::LEAVE => {
                self.preview_pointer(w, Point::new(-1000, -1000));
                w.repaint()
            }
            win::ACTION => self.browse(w, app, e.id())?,
            WM_MOUSEWHEEL => {
                if self.rail.contains(p) {
                    self.reset_preview(w, app);
                    self.goal = self.position;
                    let start = self.date_start();
                    let limit = self.dates.len().saturating_sub((self.length / self.step()).max(1) as usize);
                    self.timeline = Some(start);
                    self.date_goal = Some(
                        (self.date_goal.unwrap_or(start) - e.wheel() as f64 / 40.).clamp(0., limit as f64),
                    );
                    self.moment = Instant::now();
                    win::timer(w.hwnd, MOTION, 12)
                } else {
                    self.scroll(w, app, self.goal - e.wheel() as f64 * self.row() as f64 / 120., true)
                }
            }
            WM_TIMER if e.w == MOTION => {
                let blend = 1. - (-self.moment.elapsed().as_secs_f64() / 0.064).exp();
                self.moment = Instant::now();
                let done = if let Some(target) = self.date_goal {
                    let at = self.timeline.unwrap_or(0.);
                    self.timeline = Some(at + (target - at) * blend);
                    if (target - at).abs() < 0.01 {
                        self.timeline = Some(target);
                        true
                    } else {
                        false
                    }
                } else {
                    self.position += (self.goal - self.position) * blend;
                    if (self.goal - self.position).abs() < 0.5 {
                        self.position = self.goal;
                        true
                    } else {
                        false
                    }
                };
                if done {
                    win::cancel_timer(w.hwnd, MOTION);
                    self.preview_pointer(w, w.logical(win::client_point(w.hwnd, win::cursor())))
                }
                w.repaint()
            }
            WM_TIMER if e.w == PREVIEW => self.open_preview(w, app),
            WM_TIMER if e.w == DISMISS => {
                if self.preview.is_null() {
                    win::cancel_timer(w.hwnd, DISMISS)
                } else if win::rect(self.preview).contains(win::cursor())
                    || app.panels.get::<Large>(self.preview).is_some_and(|p| p.grab.is_some())
                {
                    self.dismiss_at = None;
                } else if self.hover.is_none() {
                    if self.dismiss_at.is_some_and(|v| Instant::now() > v) {
                        self.reset_preview(w, app);
                    } else {
                        self.dismiss_at.get_or_insert_with(|| Instant::now() + Duration::from_millis(260));
                    }
                }
            }
            WM_TIMER if e.w == CHECK => {
                win::cancel_timer(w.hwnd, CHECK);
                if win::foreground() != w.hwnd
                    && (self.preview.is_null() || win::foreground() != self.preview)
                {
                    w.close()
                }
            }
            WM_KEYDOWN | WM_SYSKEYDOWN => match e.w as u16 {
                VK_ESCAPE => w.close(),
                VK_HOME => self.scroll(w, app, 0., false),
                VK_END => self.scroll(w, app, self.limit as _, false),
                VK_DOWN if e.alt() => self.browse(w, app, GROUP)?,
                VK_UP | VK_LEFT => self.scroll(w, app, self.goal - self.row() as f64, true),
                VK_DOWN | VK_RIGHT => self.scroll(w, app, self.goal + self.row() as f64, true),
                VK_PRIOR => self.scroll(w, app, self.goal - self.length as f64, true),
                VK_NEXT => self.scroll(w, app, self.goal + self.length as f64, true),
                _ => {}
            },
            _ => {}
        }
        Ok(())
    }
    fn close(&mut self, w: &mut Window, app: &mut App) {
        self.cancel.store(true, Ordering::Release);
        self.reset_preview(w, app);
        if self.valid.len() > 1 {
            app.remember(&self.preset, &self.entry)
        }
    }
    fn busy(&self) -> bool {
        self.busy
    }
}
fn preview_bounds(popup: Rect, anchor: Rect, image: Rect, horizontal: bool, d: f32) -> Option<Rect> {
    let bounds = win::work(popup.center()).inflate(-(8. * d) as i32);
    let gap = (12. * d) as i32;
    let frame = (5. * d) as i32 * 2;
    let zoom = (480. * d / image.w.max(image.h) as f32).clamp(1., 3.);
    let mut best = None;
    let mut area = 0;
    for side in if horizontal { [2, 3, 0, 1] } else { [0, 1, 2, 3] } {
        let max = match side {
            0 => Rect::size(bounds.right() - popup.right() - gap, bounds.h),
            1 => Rect::size(popup.x - bounds.x - gap, bounds.h),
            2 => Rect::size(bounds.w, popup.y - bounds.y - gap),
            _ => Rect::size(bounds.w, bounds.bottom() - popup.bottom() - gap),
        };
        if max.w <= frame || max.h <= frame {
            continue;
        }
        let scale =
            zoom.min((max.w - frame) as f32 / image.w as f32).min((max.h - frame) as f32 / image.h as f32);
        let size = image.scaled(scale);
        let (w, h) = (size.w.max(1) + frame, size.h.max(1) + frame);
        let x = match side {
            0 => popup.right() + gap,
            1 => popup.x - gap - w,
            _ => anchor.center().x - w / 2,
        };
        let y = match side {
            2 => popup.y - gap - h,
            3 => popup.bottom() + gap,
            _ => anchor.center().y - h / 2,
        };
        let next = Rect::new(x, y, w, h).fitted(bounds);
        if next.intersect(popup).empty() && w * h > area {
            area = w * h;
            best = Some(next)
        }
    }
    best
}
struct Large {
    image: Pixels,
    index: usize,
    pad: i32,
    zoom: Zoom,
    pan: (f64, f64),
    anchor: Point,
    grab: Option<Point>,
    owner: HWND,
}
impl Large {
    fn restrict(&mut self, r: Rect) {
        let limit = |v: i32| (v as f64 * (self.zoom.ratio - 1.) / 2.).max(0.);
        self.pan.0 = self.pan.0.clamp(-limit(r.w), limit(r.w));
        self.pan.1 = self.pan.1.clamp(-limit(r.h), limit(r.h))
    }
    fn advance(&mut self, w: &Window) {
        let old = self.zoom.ratio;
        if !self.zoom.tick() {
            win::cancel_timer(w.hwnd, 1);
            return;
        }
        let r = win::client(w.hwnd).inflate(-self.pad);
        let dx = (self.anchor.x - r.center().x) as f64;
        let dy = (self.anchor.y - r.center().y) as f64;
        self.pan =
            (dx - (dx - self.pan.0) * self.zoom.ratio / old, dy - (dy - self.pan.1) * self.zoom.ratio / old);
        self.restrict(r);
        win::timer(w.hwnd, 2, 1050);
        w.repaint()
    }
}
impl Panel for Large {
    fn draw(&mut self, c: &Canvas, u: &mut Controls, app: &App) {
        c.clear(WHITE);
        let r = u.area.inflate(-self.pad);
        let size = r.at(0, 0).scaled(self.zoom.ratio as f32);
        let dest = size.at(
            r.center().x - size.w / 2 + self.pan.0.round() as i32,
            r.center().y - size.h / 2 + self.pan.1.round() as i32,
        );
        c.clip(r, || c.image(&self.image, dest));
        self.zoom.badge(c, r, (app.prefs.font * self.pad / 5).max(11), false);
    }
    fn event(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()> {
        match e.msg {
            WM_MOUSEMOVE => {
                win::set_cursor(w.hwnd, IDC_SIZEALL);
                if let Some(grab) = self.grab {
                    self.pan.0 += (e.pt.x - grab.x) as f64;
                    self.pan.1 += (e.pt.y - grab.y) as f64;
                    self.grab = Some(e.pt);
                    self.restrict(win::client(w.hwnd).inflate(-self.pad));
                    w.repaint()
                }
                win::cancel_timer(self.owner, PREVIEW)
            }
            WM_LBUTTONDOWN => {
                self.zoom.stop();
                self.grab = Some(e.pt);
                win::mouse_capture(w.hwnd, true)
            }
            WM_LBUTTONUP | WM_CAPTURECHANGED => {
                self.grab = None;
                win::mouse_capture(w.hwnd, false)
            }
            WM_LBUTTONDBLCLK => {
                self.zoom.reset();
                self.pan = (0., 0.);
                w.repaint();
                win::timer(w.hwnd, 2, 1050)
            }
            WM_MOUSEWHEEL => {
                self.anchor = e.pt;
                self.zoom.wheel(e.wheel(), app.prefs.zoom_step, 16.);
                self.advance(w);
                win::timer(w.hwnd, 1, 12)
            }
            WM_TIMER if e.w == 1 => self.advance(w),
            WM_TIMER => {
                w.repaint();
                win::cancel_timer(w.hwnd, 2)
            }
            WM_CLOSE => w.close(),
            _ => {}
        }
        Ok(())
    }
}

#[cfg(feature = "qa")]
pub fn verify(app: &mut App, out: &Path, f: &Factory) -> Result<()> {
    use crate::qa::{drag, pump, render, settle};
    use chrono::Duration as Delta;
    use settings::Grouping;
    let root = out.join(format!("groups-{}", std::process::id()));
    std::fs::create_dir_all(&root)?;
    let default_file = app.config.clone();
    let prefs = app.prefs.clone();
    app.config = settings::ConfigFile(root.join("config.ini"));
    let now = Local::now().naive_local();
    let pics = [
        platform::pixels::decode(include_bytes!("../../../assets/ink-home.png"), 580)?,
        platform::pixels::decode(include_bytes!("../../../assets/moying.png"), 224)?,
    ];
    let png = [document::output::encode(&pics[0])?, document::output::encode(&pics[1])?];
    let mut p = app.prefs.clone();
    p.presets.clear();
    p.time = TimeDisplay::Always;
    for (i, name) in ["工作记录", "学习笔记"].iter().enumerate() {
        let dir = root.join(name);
        std::fs::create_dir_all(&dir)?;
        p.presets.push(Preset {
            auto_save_key: format!("F{}", i + 3),
            history_key: format!("F{}", i + 6),
            folder: dir.to_string_lossy().into_owned(),
            name: name.to_string(),
            grouping: Grouping::Day,
        });
        for n in 0..42 {
            let archive = library::Archive {
                root: dir.clone(),
                group: Grouping::Day,
                start: now - Delta::days(n / 2) - Delta::seconds(n % 2),
            };
            archive.save(&png[(n as usize + i) % 2])?;
        }
    }
    app.prefs = app.config.save(&app.prefs, &p)?;
    let mut window = Window::popup("图片组验收", Rect::size(616, 1012), false)?;
    window.scale = 2.;
    let h = window.hwnd;
    let mut v = History {
        index: 0,
        valid: vec![0, 1],
        entry: "F6".into(),
        preset: p.presets[0].clone(),
        layout: HistoryLayout::Vertical,
        time: TimeDisplay::Always,
        today: now.date(),
        dates: vec![],
        rows: vec![],
        cache: HashMap::new(),
        loading: HashSet::new(),
        cancel: Arc::new(false.into()),
        position: 0.,
        goal: 0.,
        timeline: None,
        date_goal: None,
        offset: 0,
        length: 0,
        limit: 0,
        rail: Rect::default(),
        view: Rect::default(),
        notice: String::new(),
        busy: false,
        hover: None,
        preview: null_mut(),
        preview_seq: 0,
        previewing: false,
        moment: Instant::now(),
        dismiss_at: None,
        pressed: None,
    };
    v.scan(&mut window, app, false);
    app.register_panel(window, v);
    let wait = |app: &mut App| -> Result<()> {
        let start = Instant::now();
        loop {
            pump(app)?;
            let v = app.panels.get::<History>(h).ok_or_else(|| anyhow::anyhow!("历史面板意外关闭"))?;
            if !v.rows.is_empty()
                && v.visible_dates().all(|i| !v.dates[i].reading && v.dates[i].pending.is_none())
                && v.visible().all(|k| v.cache.get(&k).is_some_and(|v| v.is_some()))
            {
                break;
            }
            ensure!(start.elapsed() < Duration::from_secs(10), "缩略图未就绪");
            if !v.dates.is_empty() {
                app.with::<History, _>(h, |s, w, a| {
                    s.arrange(win::client(h).scaled(1. / w.scale));
                    s.load_thumbs(&w.controls, a)
                });
            }
            std::thread::sleep(Duration::from_millis(20));
        }
        Ok(())
    };
    wait(app)?;
    render::<History>(app, h, f, Some(&out.join("history.png")))?;
    app.with::<History, _>(h, |s, _, _| s.timeline = Some(7.5));
    render::<History>(app, h, f, Some(&out.join("history-rail.png")))?;
    let day_point = |app: &mut App, index: u32| {
        app.with::<History, _>(h, |_, w, _| w.controls.rect(DAY + index).scaled(w.scale).center()).unwrap()
    };
    let point = day_point(app, 10);
    drag(app, h, point, point)?;
    wait(app)?;
    let loaded = app.panels.get::<History>(h).unwrap();
    ensure!(
        loaded.active() == 10 && loaded.timeline == Some(7.5) && loaded.dates[10].count == 2,
        "选择较早日期后时间轴跳动或记录丢失"
    );
    render::<History>(app, h, f, None)?;
    let point = day_point(app, 0);
    drag(app, h, point, point)?;
    wait(app)?;
    ensure!(
        app.panels.get::<History>(h).is_some_and(|s| s.active() == 0 && s.timeline.is_none()),
        "固定的今天入口失效"
    );
    render::<History>(app, h, f, None)?;
    let point = app.with::<History, _>(h, |_, w, _| w.controls.rect(HOR).scaled(w.scale).center()).unwrap();
    drag(app, h, point, point)?;
    ensure!(app.prefs.layout == HistoryLayout::Horizontal, "布局没有持久化");
    render::<History>(app, h, f, None)?;
    wait(app)?;
    render::<History>(app, h, f, Some(&out.join("history-wide.png")))?;
    app.with::<History, _>(h, |s, w, a| {
        for i in 0..9 {
            s.switch(w, a, (i + 1) % 2)
        }
    });
    wait(app)?;
    let first = app.panels.get::<History>(h).unwrap();
    ensure!(
        first.index == 1
            && first.dates.len() >= 21
            && first.rows.len() < 42
            && !first.rows.is_empty()
            && first.cache.len() < 18
            && first.rows.iter().all(|r| r.entry.path.starts_with(root.join("学习笔记"))),
        "切组时出现旧条目"
    );
    render::<History>(app, h, f, None)?;
    let point = app.with::<History, _>(h, |_, w, _| w.controls.rect(CARD).scaled(w.scale).center()).unwrap();
    let previous = app.delivery.copied.len();
    drag(app, h, point, point)?;
    settle(app)?;
    ensure!(!app.panels.has(h) && app.delivery.copied.len() == previous + 1, "复制图片未关闭面板");
    let img = platform::pixels::decode(app.delivery.copied.last().unwrap().formats().next().unwrap().1, 0)?;
    ensure!(img.size() == pics[1].size(), "不同图片组复制目标混淆");
    let after = app.config.read()?;
    ensure!(after.history_index(0, "F6", &[0, 1]) == 1, "上次的图片组未恢复");
    ensure!(
        root.starts_with(out)
            && root.file_name().unwrap().to_string_lossy() == format!("groups-{}", std::process::id()),
        "测试目录异常"
    );
    std::fs::remove_dir_all(&root)?;
    app.config = default_file;
    app.prefs = prefs;
    Ok(())
}
