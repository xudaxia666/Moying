use super::*;
use crate::{
    home::{Art, Page, BACK, CLOSE, MINI},
    panels::Modal,
};
use search::Options;
use std::{
    collections::BTreeSet,
    fs,
    os::windows::{fs::OpenOptionsExt, io::AsRawHandle},
};
use windows_sys::Win32::System::Threading::{GetExitCodeProcess, WaitForSingleObject, INFINITE};

const FILTER_EDIT: u32 = 60;
const INTERVAL: u32 = 61;
const ADD: u32 = 62;
const REMOVE: u32 = 63;
const RESTORE_DEFAULTS: u32 = 64;
const REBUILD: u32 = 65;
const SAVE: u32 = 66;
const CANCEL: u32 = 67;
const MODE: u32 = 68;
const UNIT: u32 = 69;
const MINUS: u32 = 70;
const PLUS: u32 = 71;
const FAST: u32 = 72;
const REPAIR: u32 = 73;
const VOLUME: u32 = 100;
const PATH: u32 = 500;

pub struct Preferences {
    modal: Modal,
    art: Art,
    options: Options,
    paths: Vec<String>,
    tab: usize,
    query: String,
    marked: BTreeSet<usize>,
    anchor: usize,
    offset: usize,
    visible: usize,
    disk_offset: i32,
    timed: bool,
    interval: String,
    unit: usize,
    message: String,
    busy: bool,
    devices: Vec<Volume>,
}
pub fn open(owner: &Window, app: &mut App) -> Result<()> {
    let s = &app.search.session;
    ensure!(s.started(), "正在读取磁盘，请稍后打开索引设置。");
    let area = win::centered(672, 550, owner.bounds().center());
    let w = Window::create(
        "墨影 · 索引设置",
        area,
        WS_POPUP | WS_SYSMENU | WS_MINIMIZEBOX,
        WS_EX_DLGMODALFRAME,
        owner.hwnd,
    )?;
    w.rounded(true);
    let mut art = Art::default();
    art.ensure(Page::Settings)?;
    let options = s.options.clone();
    let n = options.update_interval_seconds;
    let unit = if n > 0 && n % 3600 == 0 {
        2
    } else if n > 0 && n % 60 == 0 {
        1
    } else {
        0
    };
    let interval = if n == 0 { 5 } else { n / [1, 60, 3600][unit] };
    let paths = options.paths();
    let devices = s.connected.iter().filter(|v| v.portable).cloned().collect();
    unsafe {
        EnableWindow(owner.hwnd, 0);
    }
    win::timer(w.hwnd, 1, 1000);
    app.panel(
        w,
        Preferences {
            modal: Modal { owner: owner.hwnd },
            art,
            options,
            paths,
            tab: 0,
            query: String::new(),
            marked: BTreeSet::new(),
            anchor: 0,
            offset: 0,
            visible: 1,
            disk_offset: 0,
            timed: n != 0,
            interval: interval.to_string(),
            unit,
            message: String::new(),
            busy: false,
            devices,
        },
        true,
    );
    Ok(())
}
impl Preferences {
    fn filtered(&self) -> Vec<usize> {
        let term = self.query.trim().to_lowercase().replace('/', "\\");
        self.paths
            .iter()
            .enumerate()
            .filter_map(|(i, p)| p.to_lowercase().contains(&term).then_some(i))
            .collect()
    }
    fn update(&mut self, w: &Window) {
        if self.tab == 0 {
            if let Some(s) = w.controls.input(FILTER_EDIT) {
                if self.query != s {
                    self.query = s;
                    self.offset = 0;
                    self.marked.clear()
                }
            }
        } else if self.tab == 2 && self.timed {
            if let Some(s) = w.controls.input(INTERVAL) {
                self.interval = s
            }
        }
    }
    fn save(&mut self, w: &mut Window, app: &mut App, rebuild: bool, repair: bool) -> Result<()> {
        if self.busy {
            return Ok(());
        }
        self.update(w);
        self.options.set_paths(&self.paths)?;
        let seconds = if self.timed {
            let interval = self.interval.parse::<i32>().unwrap_or_default();
            let unit = [1, 60, 3600][self.unit];
            if !(1..=86400 / unit).contains(&interval) {
                self.tab = 2;
                w.controls.focus_field(INTERVAL);
                bail!("更新周期范围为 1 秒至 24 小时。")
            }
            interval * unit
        } else {
            0
        };
        self.options.update_interval_seconds = seconds;
        let install = repair
            || self.options.fast && !app.search.session.options.fast && search::protocol::service_pid() == 0;
        if install {
            ensure!(!app.preview, "预览副本不安装系统服务，可使用普通扫描。");
            // 摘要由打包器嵌入主程序。校验和运行期间锁定同一安装文件，拒绝替换。
            let path = platform::exe_dir().join("Moying.IndexSetup.exe");
            let expected = option_env!("MOYING_INDEX_HASH").context("此副本未随附快速索引组件。")?;
            let file = fs::OpenOptions::new().read(true).share_mode(1).open(&path)?;
            ensure!(
                platform::storage::hex(&platform::storage::sha256(&path)?) == expected,
                "快速索引安装程序不匹配。"
            );
            let pid = shell::launch_admin(w.hwnd, &path, "")?;
            self.busy = true;
            self.message = "正在更新快速索引服务…".into();
            let h = w.hwnd as isize;
            let bus = app.bus.clone();
            std::thread::spawn(move || {
                let done = (|| -> Result<()> {
                    let process = unsafe { platform::security::owned(pid as _) }?;
                    let mut code = 1;
                    unsafe {
                        WaitForSingleObject(process.as_raw_handle(), INFINITE);
                        ensure!(
                            GetExitCodeProcess(process.as_raw_handle(), &mut code) != 0 && code == 0,
                            "快速索引组件安装失败。"
                        );
                    }
                    ensure!(search::protocol::service_pid() != 0, "服务未就绪，请检查安装状态。");
                    Ok(())
                })();
                drop(file);
                bus.post(move |a| {
                    a.with::<Self, _>(h as HWND, |v, w, a| {
                        v.busy = false;
                        if let Err(e) = done
                            .and_then(|_| a.search.session.configure(v.options.clone(), rebuild || repair))
                        {
                            v.message = e.to_string();
                            w.repaint()
                        } else {
                            w.close()
                        }
                    });
                });
            });
            return Ok(());
        }
        app.search.session.configure(self.options.clone(), rebuild)?;
        w.close();
        Ok(())
    }
    fn act(&mut self, w: &mut Window, e: Event, id: u32, app: &mut App) -> Result<()> {
        self.update(w);
        self.message.clear();
        let p = w.controls.anchor(id);
        match id {
            BACK | CLOSE | CANCEL => w.close(),
            MINI => unsafe {
                ShowWindow(w.hwnd, SW_MINIMIZE);
            },
            30..=32 => {
                self.tab = (id - 30) as usize;
                w.controls.clear()
            }
            ADD => {
                if let Some(folder) = shell::folder(w.hwnd, "")? {
                    ensure!(
                        app.search.session.connected.iter().any(|v| folder.starts_with(&v.root)),
                        "请选择本机磁盘或已连接的移动存储。"
                    );
                    let path = folder.to_string_lossy().into_owned();
                    let index =
                        self.paths.iter().position(|s| s.eq_ignore_ascii_case(&path)).unwrap_or_else(|| {
                            self.paths.push(path);
                            self.paths.len() - 1
                        });
                    self.query.clear();
                    w.controls.set_text(FILTER_EDIT, "");
                    self.marked.clear();
                    self.marked.insert(index);
                    self.offset = index;
                    self.anchor = index
                }
            }
            REMOVE => {
                for i in std::mem::take(&mut self.marked).into_iter().rev() {
                    if i < self.paths.len() {
                        self.paths.remove(i);
                    }
                }
            }
            RESTORE_DEFAULTS => {
                for p in search::defaults(&app.search.session.connected) {
                    if !self.paths.iter().any(|v| v.eq_ignore_ascii_case(&p)) {
                        self.paths.push(p)
                    }
                }
                self.query.clear();
                self.marked.clear();
                w.controls.set_text(FILTER_EDIT, "")
            }
            REBUILD | SAVE | REPAIR => self.save(w, app, id == REBUILD, id == REPAIR)?,
            FAST => self.options.fast ^= true,
            MODE => {
                if let Some(index) =
                    shell::choices(w.hwnd, p, &["实时更新", "每隔"], Some(self.timed as usize))
                {
                    self.timed = index == 1
                }
            }
            UNIT => {
                if let Some(index) = shell::choices(w.hwnd, p, &["秒", "分钟", "小时"], Some(self.unit))
                {
                    self.unit = index;
                    self.interval = self
                        .interval
                        .parse::<i32>()
                        .unwrap_or(1)
                        .clamp(1, [86400, 1440, 24][index])
                        .to_string();
                    w.controls.set_text(INTERVAL, &self.interval)
                }
            }
            PLUS | MINUS => {
                self.interval = self
                    .interval
                    .parse::<i32>()
                    .unwrap_or(1)
                    .saturating_add(if id == PLUS { 1 } else { -1 })
                    .clamp(1, [86400, 1440, 24][self.unit])
                    .to_string();
                w.controls.set_text(INTERVAL, &self.interval)
            }
            VOLUME..=499 => {
                if let Some(volume) = self.devices.get((id - VOLUME) as usize) {
                    if self.options.includes(volume) {
                        self.options.portable_ids.retain(|v| !v.eq_ignore_ascii_case(&volume.id))
                    } else {
                        self.options.portable_ids.push(volume.id.clone())
                    }
                }
            }
            PATH.. => {
                let i = (id - PATH) as usize;
                if !e.ctrl() {
                    self.marked.clear()
                }
                if e.shift() {
                    self.marked.extend(
                        self.filtered()
                            .into_iter()
                            .filter(|v| *v >= self.anchor.min(i) && *v <= self.anchor.max(i)),
                    )
                } else {
                    if !self.marked.insert(i) {
                        self.marked.remove(&i);
                    }
                    self.anchor = i
                }
            }
            _ => {}
        }
        Ok(())
    }
    fn paths(&mut self, c: &Canvas, u: &mut Controls, area: Rect, px: i32) {
        let (x, y, w, h) = (area.x, area.y, area.w, area.h);
        let filtered = self.filtered();
        let label = if self.query.is_empty() {
            format!("排除路径 · {}", self.paths.len())
        } else {
            format!("排除路径 · {}/{}", filtered.len(), self.paths.len())
        };
        c.text(&label, Rect::new(x, y, w - 214, 36), Font::body(px + 1).bold(), INK);
        u.edit(
            c,
            FILTER_EDIT,
            Rect::new(x + w - 210, y, 210, 36),
            &self.query,
            px - 1,
            EditOptions::default(),
        );
        if self.query.is_empty() && unsafe { GetFocus() } != u.field(FILTER_EDIT) {
            u.tip(FILTER_EDIT, Rect::new(x + w - 210, y, 210, 36), "筛选排除路径")
        }
        let list = Rect::new(x, y + 48, w, h - 100);
        c.round(list, 6., WHITE);
        c.round_border(list, 6., DIVIDER, 1.);
        self.visible = ((list.h - 6) / 29).max(1) as usize;
        self.offset = self.offset.min(filtered.len().saturating_sub(self.visible));
        if filtered.is_empty() {
            c.center(if self.query.is_empty() { "还没有排除路径" } else { "没有匹配的路径" }, list, px, MUTED)
        }
        for (idx, &i) in filtered.iter().skip(self.offset).take(self.visible).enumerate() {
            let r = Rect::new(x + 4, list.y + 3 + idx as i32 * 29, w - 10, 29);
            if self.marked.contains(&i) || u.hot(r) {
                c.round(r, 4., if self.marked.contains(&i) { 0xfaeae4 } else { HOVER })
            }
            c.label(&self.paths[i], r.inflate(-5), px - 1, if self.marked.contains(&i) { RED } else { INK });
            u.tip(PATH + i as u32, r, &self.paths[i])
        }
        if filtered.len() > self.visible {
            let len = (list.h as usize * self.visible / filtered.len()).max(12) as i32;
            let top = (list.h - len) as usize * self.offset / (filtered.len() - self.visible);
            c.round(Rect::new(list.right() - 6, list.y + top as i32, 4, len), 2., EDGE)
        }
        for (id, text, left, width) in [
            (ADD, "添加…", x, 88),
            (REMOVE, "移除", x + 96, 72),
            (RESTORE_DEFAULTS, "补回默认", x + w - 102, 102),
        ] {
            u.button(
                c,
                if id == REMOVE && self.marked.is_empty() { 0 } else { id },
                Rect::new(left, y + h - 36, width, 35),
                text,
                px - 1,
                false,
            )
        }
    }

    fn storage(&mut self, c: &Canvas, u: &mut Controls, r: Rect, app: &App, px: i32) {
        let s = &app.search.session;
        let (x, w) = (r.x, r.w);
        let n = s.indexes().len().max(1);
        let height = 82 + n as i32 * 63 + 78 + self.devices.len().max(1) as i32 * 43;
        self.disk_offset = self.disk_offset.clamp(0, (height - r.h).max(0));
        let y = r.y - self.disk_offset;
        c.clip(r, || {
            c.text("磁盘索引", Rect::new(x, y, w, 36), Font::body(px + 2).bold(), INK);
            c.label("本机磁盘自动收录。移动存储按设备单独选择。", Rect::new(x, y + 37, w, 36), px - 1, MUTED);
            if s.indexes().is_empty() {
                c.label("没有可搜索的磁盘", Rect::new(x, y + 83, w, 35), px, MUTED)
            }
            for (i, index) in s.indexes().iter().enumerate() {
                let top = y + 82 + i as i32 * 63;
                let status = index.progress();
                c.round(Rect::new(x, top, w, 58), 7., WHITE);
                c.label(
                    &format!("{}    {} · Rust", index.volume.root, if status.ntfs { "NTFS" } else { "普通" }),
                    Rect::new(x + 12, top + 2, w - 134, 28),
                    px,
                    INK,
                );
                c.text(
                    &format!("{} 项", index.count()),
                    Rect::new(x + w - 146, top + 2, 132, 28),
                    Font::body(px).right(),
                    INK,
                );
                let label = if !status.warning.is_empty() {
                    status.warning.clone()
                } else {
                    let state = if status.scanning { "索引中" } else { "就绪" };
                    if status.skipped == 0 {
                        state.into()
                    } else {
                        format!("{state} · 已跳过 {} 个不可访问目录", status.skipped)
                    }
                };
                c.label(
                    &label,
                    Rect::new(x + 12, top + 28, w - 24, 26),
                    px - 2,
                    if status.warning.is_empty() { MUTED } else { RED },
                )
            }
            let top = y + 112 + n as i32 * 63;
            c.text("移动存储", Rect::new(x, top, w, 36), Font::body(px + 2).bold(), INK);
            if self.devices.is_empty() {
                c.label("未连接移动存储", Rect::new(x, top + 40, w, 38), px, MUTED)
            }
            for (i, v) in self.devices.iter().enumerate() {
                let b = Rect::new(x, top + 40 + i as i32 * 43, w, 40);
                if !b.intersect(r).empty() {
                    u.toggle(c, VOLUME + i as u32, b, &v.root, self.options.includes(v), px)
                }
            }
        });
    }
    fn updates(&self, c: &Canvas, u: &mut Controls, r: Rect, px: i32) {
        let (x, y, w) = (r.x, r.y, r.w);
        c.text("索引更新", Rect::new(x, y, 102, 38), Font::body(px + 2).bold(), INK);
        let pos = x + w;
        if self.timed {
            u.select_box(c, MODE, Rect::new(pos - 320, y, 86, 36), "每隔", px);
            u.button(c, MINUS, Rect::new(pos - 224, y + 3, 26, 30), "−", px, false);
            u.edit(
                c,
                INTERVAL,
                Rect::new(pos - 197, y + 3, 68, 30),
                &self.interval,
                px - 1,
                EditOptions::default(),
            );
            u.button(c, PLUS, Rect::new(pos - 128, y + 3, 26, 30), "+", px, false);
            u.select_box(c, UNIT, Rect::new(pos - 89, y, 89, 36), ["秒", "分钟", "小时"][self.unit], px)
        } else {
            u.select_box(c, MODE, Rect::new(pos - 134, y, 134, 36), "实时更新", px)
        }
        c.text(
            "定时合并文件变更，最长 24 小时。权限变化优先处理。",
            Rect::new(x, y + 50, w, 49),
            Font::body(px - 1).wrap(),
            MUTED,
        );
        c.fill(Rect::new(x, y + 110, w, 1), DIVIDER);
        c.text("索引加速", Rect::new(x, y + 132, w, 36), Font::body(px + 2).bold(), INK);
        u.toggle(c, FAST, Rect::new(x, y + 174, w, 39), "启用 NTFS 快速索引服务", self.options.fast, px);
        c.text(
            "关闭加速后继续使用普通搜索。\n要卸载服务，请前往 Windows「已安装的应用」。",
            Rect::new(x, y + 220, w, 52),
            Font::body(px - 1).wrap(),
            MUTED,
        );
        c.label("安装或修复需要管理员许可。", Rect::new(x, y + 281, w - 133, 36), px - 1, MUTED);
        u.button(c, REPAIR, Rect::new(pos - 124, y + 281, 124, 36), "安装 / 修复", px - 1, false)
    }
}
impl Panel for Preferences {
    fn busy(&self) -> bool {
        self.busy
    }
    fn draw(&mut self, c: &Canvas, u: &mut Controls, app: &App) {
        let px = app.prefs.font;
        let (w, h) = (u.area.w, u.area.h);
        c.clear(PAPER);
        self.art.header(c, u, Page::Settings, 62, px, "索引设置");
        let foot = h - 72;
        c.fill(Rect::new(180, 78, 1, foot - 92), DIVIDER);
        for (i, (label, icon)) in
            [("排除路径", 0xe8b7), ("磁盘范围", 0xeda2), ("更新与加速", 0xe72c)].into_iter().enumerate()
        {
            let rect = Rect::new(16, 78 + i as i32 * 50, 148, 44);
            let on = self.tab == i;
            let ink = if on { RED } else { INK };
            if on || u.hot(rect) {
                c.round(rect, 8., if on { 0xfaeae4 } else { HOVER })
            }
            c.icon(icon, Rect::new(26, rect.y, 26, 44), 18, ink);
            c.text(
                label,
                Rect::new(58, rect.y, 100, 44),
                if on { Font::body(px).bold() } else { Font::body(px) },
                ink,
            );
            u.hit(30 + i as u32, rect);
        }
        let body = Rect::new(208, 78, w - 228, foot - 92);
        match self.tab {
            0 => self.paths(c, u, body, px),
            1 => self.storage(c, u, body, app, px),
            _ => self.updates(c, u, body, px),
        }
        c.fill(Rect::new(20, foot, w - 40, 1), DIVIDER);
        u.button(c, REBUILD, Rect::new(20, foot + 18, 108, 36), "重新建库", px, false);
        u.button(c, SAVE, Rect::new(w - 132, foot + 18, 112, 36), "保存设置", px, true);
        u.button(c, CANCEL, Rect::new(w - 217, foot + 18, 75, 36), "取消", px, false);
        let status =
            if self.message.is_empty() { rows_status(&app.search.session) } else { self.message.clone() };
        c.text(
            &status,
            Rect::new(144, foot + 15, w - 374, 48),
            Font::body(px - 2).wrap(),
            if self.message.is_empty() { MUTED } else { RED },
        );
        u.focus_ring(c);
        if self.busy {
            c.fill(u.area, 0x49ffffff)
        }
    }
    fn event(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()> {
        if self.busy {
            return Ok(());
        }
        match e.msg {
            WM_CLOSE => w.close(),
            WM_KEYDOWN if e.w == VK_ESCAPE as usize => w.close(),
            win::EDIT_KEY if e.l as u16 == VK_ESCAPE => w.close(),
            WM_KEYDOWN if e.w == VK_DELETE as usize && self.tab == 0 => self.act(w, e, REMOVE, app)?,
            WM_LBUTTONDOWN if w.logical(e.pt).y < 62 => win::drag(w.hwnd),
            WM_MOUSEWHEEL => {
                if self.tab == 0 {
                    self.offset = self.offset.saturating_add_signed(-e.wheel() as isize / 40)
                } else if self.tab == 1 {
                    self.disk_offset -= e.wheel() / 2
                }
            }
            WM_COMMAND if (e.w >> 16) as u32 == EN_CHANGE => self.update(w),
            WM_TIMER => {}
            win::ACTION => {
                if let Err(err) = self.act(w, e, e.id(), app) {
                    self.message = err.to_string()
                }
            }
            _ => return Ok(()),
        }
        w.repaint();
        Ok(())
    }
    fn close(&mut self, _: &mut Window, app: &mut App) {
        app.with::<SearchPanel, _>(self.modal.owner, |s, w, a| s.query(w, a, true));
    }
}
