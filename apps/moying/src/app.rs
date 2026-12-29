use crate::{
    home::{Home, Intent, Page},
    hotkeys::Registry,
    instance::Instance,
};
use anyhow::{bail, ensure, Context, Result};
use platform::{shell, write_wide};
use settings::{Command, ConfigFile, Settings};
use std::{
    os::windows::io::AsRawHandle,
    path::PathBuf,
    ptr::null_mut,
    sync::mpsc::{self, Receiver, Sender},
};
use ui::{
    window::{self as win, Event, Window},
    Factory,
};
use windows_sys::Win32::{
    Foundation::*,
    UI::{Shell::*, WindowsAndMessaging::*},
};

type Callback = Box<dyn FnOnce(&mut App) + Send>;
#[derive(Clone)]
pub struct Bus {
    sender: Sender<Callback>,
    root: isize,
}
impl Bus {
    pub fn post(&self, cb: impl FnOnce(&mut App) + Send + 'static) {
        if self.sender.send(Box::new(cb)).is_ok() {
            win::post(self.root as HWND, win::WAKE, 0, 0)
        }
    }
}
pub struct App {
    pub search: crate::find::Manager,
    pub authority: crate::authority::Authority,
    pub pending_history: Option<settings::HistorySelection>,
    pub engine: text::online::Engine,
    pub ocr_preference: text::ocr::Preference,
    pub prefs: Settings,
    pub config: ConfigFile,
    pub preview: bool,
    pub keys: Registry,
    pub factory: Option<Factory>,
    pub root: Window,
    pub home: Home,
    pub bus: Bus,
    events: Receiver<Callback>,
    pub exiting: bool,
    pub models: PathBuf,
    pub data: PathBuf,
    tray_added: bool,
    pub shares: crate::share::Temps,
    pub panels: crate::panels::Panels,
    pub current_serial: u64,
    pub delivery: crate::delivery::Queue,
    pub archives: crate::delivery::PendingArchives,
}
impl App {
    pub fn new(preview: bool) -> Result<Self> {
        let data = if preview { platform::exe_dir().join("PreviewData") } else { platform::data_dir() };
        Self::with_data(preview, data)
    }
    pub(crate) fn with_data(preview: bool, data: PathBuf) -> Result<Self> {
        let config = ConfigFile(if preview {
            data.join("config.ini")
        } else {
            platform::exe_dir().join("config.ini")
        });
        if preview {
            std::fs::create_dir_all(&data)?;
        }
        let prefs = config.read()?;
        let root = Window::create(
            if preview { "墨影 · 原生预览" } else { "墨影 · 截图与录屏" },
            win::centered(428, 450, win::cursor()),
            WS_POPUP | WS_SYSMENU | WS_MINIMIZEBOX,
            WS_EX_APPWINDOW,
            null_mut(),
        )?;
        root.rounded(true);
        let (sender, events) = mpsc::channel();
        let bus = Bus { sender, root: root.hwnd as isize };
        let keys = Registry::new(root.hwnd);
        let home = Home::new(&prefs, preview);
        Ok(Self {
            authority: Default::default(),
            search: crate::find::Manager::new(&data),
            pending_history: None,
            engine: Default::default(),
            ocr_preference: Default::default(),
            prefs,
            config,
            preview,
            keys,
            root,
            home,
            factory: None,
            bus,
            events,
            exiting: false,
            models: data.join("TranslationModels"),
            data,
            tray_added: false,
            shares: Default::default(),
            panels: Default::default(),
            current_serial: 0,
            delivery: Default::default(),
            archives: Default::default(),
        })
    }
    pub fn start(&mut self, silent: bool) -> Result<()> {
        self.keys.apply(&self.prefs, true, || Ok(()))?;
        self.add_tray()?;
        self.automatic_hotkey(None)?;
        self.resume_search();
        self.schedule_updates();
        if !silent {
            self.open_home(Page::Home)
        } else if self.prefs.run_tip {
            self.balloon(
                "墨影",
                if self.keys.warning.is_empty() { "已在系统托盘就绪" } else { &self.keys.warning },
            )
        }
        Ok(())
    }
    pub fn open_home(&mut self, page: Page) {
        if page == Page::Settings {
            self.inspect_grant()
        }
        self.home.switch(&mut self.root, page, &self.prefs, !self.keys.warning.is_empty());
    }
    fn tray(&self) -> NOTIFYICONDATAW {
        let mut n = NOTIFYICONDATAW {
            cbSize: size_of::<NOTIFYICONDATAW>() as _,
            hWnd: self.root.hwnd,
            uID: 1,
            uFlags: NIF_ICON | NIF_MESSAGE | NIF_TIP,
            uCallbackMessage: win::TRAY,
            hIcon: win::app_icon(),
            ..Default::default()
        };
        write_wide(
            &mut n.szTip,
            &if let Some(status) = self.recording_status() {
                format!("墨影 · {status}")
            } else if self.preview {
                "墨影 · 原生预览".into()
            } else {
                "墨影 · 截图与录屏".into()
            },
        );
        n
    }
    fn add_tray(&mut self) -> Result<()> {
        self.tray_added = unsafe { Shell_NotifyIconW(NIM_ADD, &self.tray()) != 0 };
        ensure!(self.tray_added, "无法添加系统托盘图标，请稍后重试。");
        Ok(())
    }
    pub fn update_tray(&mut self) {
        self.home.recording_status = self.recording_status();
        if self.tray_added {
            unsafe {
                Shell_NotifyIconW(NIM_MODIFY, &self.tray());
            }
        }
        self.root.repaint();
    }
    pub fn dispatch_key(&mut self, key: settings::Key, cmd: Command) -> Result<()> {
        if self.panels.has_modal() {
            return Ok(());
        }
        if win::foreground() == self.root.hwnd
            && self.home.capture_registered(&mut self.root, key, &self.keys)
        {
            return Ok(());
        }
        self.command(cmd)
    }
    pub fn balloon(&self, title: &str, message: &str) {
        self.home.updates.balloon.set(false);
        let mut n = self.tray();
        n.uFlags = NIF_INFO;
        n.dwInfoFlags = NIIF_INFO;
        write_wide(&mut n.szInfoTitle, title);
        write_wide(&mut n.szInfo, message);
        unsafe {
            Shell_NotifyIconW(NIM_MODIFY, &n);
        }
    }
    pub fn dispatch(&mut self, e: Event) -> Result<()> {
        if e.hwnd != self.root.hwnd {
            return self.panel_event(e);
        }
        match e.msg {
            WM_TIMER if e.w == crate::find::VOLUMES => self.poll_volumes(),
            WM_TIMER if e.w == 101 => self.shares.sweep(),
            WM_TIMER if e.w == crate::delivery::CLIP_TIMER => self.pump_clipboard(),
            WM_TIMER if e.w == crate::update::CHECK_TIMER => self.auto_check(),
            WM_TIMER if e.w == crate::update::APPLY_TIMER => self.poll_installer(),
            WM_HOTKEY => {
                if let Some((key, cmd)) = self.keys.key_for(e.w as _) {
                    self.dispatch_key(key, cmd)?
                }
            }
            win::TASKBAR => self.add_tray()?,
            win::TRAY => match e.l as u32 {
                WM_LBUTTONUP => {
                    if self.prefs.tray_shot {
                        self.intent(Intent::Shot)?
                    } else {
                        self.open_home(Page::Home)
                    }
                }
                WM_RBUTTONUP | WM_CONTEXTMENU => self.tray_menu()?,
                NIN_BALLOONUSERCLICK if self.home.updates.balloon.replace(false) => self.show_update(),
                _ => {}
            },
            win::WAKE => {
                while let Ok(cb) = self.events.try_recv() {
                    cb(self)
                }
            }
            WM_ENDSESSION if e.w != 0 => self.exiting = true,
            WM_DPICHANGED => {
                self.root.handle_dpi(e);
                self.home.layout(&self.root, !self.keys.warning.is_empty());
            }
            WM_PAINT => {
                if !win::visible(self.root.hwnd) {
                    return Ok(());
                }
                if self.factory.is_none() {
                    self.factory = Some(Factory::new()?)
                }
                self.home.art.ensure(self.home.page)?;
                self.root.paint(self.factory.as_ref().unwrap(), |c, u| {
                    self.home.paint(c, u, &self.prefs, &self.keys)
                })?;
            }
            _ => {
                if let Some(e) = self.root.controls.route(e) {
                    let result = self
                        .home
                        .event(&mut self.root, e, &self.prefs, &self.keys)
                        .and_then(|i| self.intent(i));
                    if let Err(error) = result {
                        if self.home.page == Page::Settings {
                            self.home.feedback = format!("{error:#}");
                            self.root.repaint();
                        } else {
                            return Err(error);
                        }
                    }
                }
            }
        }
        Ok(())
    }
    pub fn run(&mut self, guard: Instance) -> Result<()> {
        let signal = guard.signal.as_raw_handle();
        while !self.exiting {
            self.drain();
            if self.exiting {
                break;
            }
            let status = unsafe {
                MsgWaitForMultipleObjectsEx(1, &signal, u32::MAX, QS_ALLINPUT, MWMO_INPUTAVAILABLE)
            };
            if status == WAIT_FAILED {
                return Err(platform::last_error().into());
            }
            if status == WAIT_OBJECT_0 {
                self.open_home(Page::Home);
            }
            let mut msg = MSG::default();
            while unsafe { PeekMessageW(&mut msg, null_mut(), 0, 0, PM_REMOVE) } != 0 {
                if msg.message == WM_QUIT {
                    self.exiting = true;
                    break;
                }
                unsafe {
                    TranslateMessage(&msg);
                    DispatchMessageW(&msg);
                }
                self.drain();
                if self.exiting {
                    break;
                }
            }
        }
        Ok(())
    }
    fn drain(&mut self) {
        while let Some(e) = win::next() {
            if self.exiting {
                return;
            }
            if let Err(err) = self.dispatch(e) {
                if e.msg == WM_PAINT {
                    win::hide(e.hwnd)
                }
                if win::visible(e.hwnd) {
                    platform::warn(e.hwnd, "墨影", &format!("{err:#}"))
                } else {
                    self.balloon("墨影", &format!("{err:#}"))
                }
            }
        }
    }
    fn tray_menu(&mut self) -> Result<()> {
        let mut menu = shell::Menu::default();
        let p = &self.prefs;
        let label = |name: &str, key: &str| {
            if self.keys.active(key) {
                format!("{name}\t{key}")
            } else {
                name.to_string()
            }
        };
        menu.choice(label("截图", &p.shot_key), false, p.screenshot)
            .add(label(if self.recording_busy() { "停止录屏" } else { "屏幕录制" }, &p.record_key))
            .choice(label("暂停 / 继续", &p.pause_key), false, self.recording_status().is_some())
            .sep()
            .choice("长截图…", false, p.screenshot)
            .choice(label("文件搜索", &p.search_key), false, p.search)
            .add("打开墨影")
            .add("通用设置…")
            .choice(
                "管理员窗口截图快捷键",
                self.keys.delegated.is_some(),
                self.keys.shot().is_some()
                    && !self.preview
                    && !self.home.grant_busy
                    && !platform::security::elevated(),
            )
            .add("打开录屏目录")
            .add(self.home.updates.menu())
            .sep()
            .add("退出墨影");
        match menu.show(self.root.hwnd, win::cursor()) {
            Some(0) => self.intent(Intent::Shot)?,
            Some(1) => {
                if self.recording_busy() {
                    self.record_shortcut(false)?
                } else {
                    self.intent(Intent::Record)?
                }
            }
            Some(2) => self.command(Command::Pause)?,
            Some(4) => self.long_capture()?,
            Some(5) => self.intent(Intent::Search)?,
            Some(6) => self.open_home(Page::Home),
            Some(7) => self.open_home(Page::Settings),
            Some(8) => self.temporary_hotkey()?,
            Some(9) => self.intent(Intent::Folder)?,
            Some(10) => {
                self.show_update();
                if self.home.updates.release.is_none() {
                    self.check_update(false)
                }
            }
            Some(12) => {
                if self.delivery.busy()
                    || self.home.updates.installing()
                    || self.panels.any_busy()
                    || self.search.clearing
                    || self.home.grant_busy
                    || self.panels.has_modal()
                {
                    self.balloon("墨影", "请先完成正在进行的操作。")
                } else if self.panels.find::<crate::editor::Editor>().is_some() || self.scroll_busy() {
                    self.balloon("墨影", "请先完成或取消当前截图。")
                } else {
                    self.exiting = true
                }
            }
            _ => {}
        }
        Ok(())
    }
    pub fn save_settings(&mut self) -> Result<()> {
        let p = self.home.normalized();
        let change = self.config.prepare(&self.home.original, &p)?;
        if self.home.startup.editable
            && self.home.startup.current != p.auto_run
            && change.next.auto_run != p.auto_run
        {
            bail!("开机启动项已变化，请重新打开通用设置。")
        }
        let next = change.next.clone();
        let applied =
            self.keys.apply(&next, false, || self.home.startup.commit(p.auto_run, || change.commit()))?;
        let old = std::mem::replace(&mut self.prefs, applied);
        self.home.reset(&self.prefs);
        self.home.feedback = "设置已保存".into();
        self.root.controls.clear();
        self.root.repaint();
        self.after_settings(&old)
    }
    fn intent(&mut self, action: Intent) -> Result<()> {
        match action {
            Intent::None => {}
            Intent::Settings => self.open_home(Page::Settings),
            Intent::Save => self.save_settings()?,
            Intent::Folder => {
                let folder = &self.prefs.recording.folder;
                ensure!(std::path::Path::new(folder).is_absolute(), "请在通用设置选择完整的保存目录。");
                std::fs::create_dir_all(folder)?;
                shell::open(self.root.hwnd, folder)?;
            }
            Intent::History => self.choose_history()?,
            Intent::Clear => self.clear_cache()?,
            Intent::CacheSize => self.cache_size(),
            Intent::Shot => self.command(Command::Capture(None))?,
            Intent::Search => self.command(Command::Search)?,
            Intent::Record => self.select(capture::Mode::Recording, None)?,
            Intent::Authorize => self.authorize(true)?,
            Intent::Revoke => self.authorize(false)?,
            Intent::Update(action) => self.update_action(action),
        }
        Ok(())
    }
}
impl Drop for App {
    fn drop(&mut self) {
        self.shutdown_panels();
        if self.tray_added {
            unsafe {
                Shell_NotifyIconW(NIM_DELETE, &self.tray());
            }
        }
    }
}

impl App {
    pub fn command(&mut self, cmd: Command) -> Result<()> {
        match cmd {
            Command::Capture(i) => self.select(
                capture::Mode::Screenshot,
                i.and_then(|i| self.prefs.presets.get(i).map(library::Archive::from_preset)),
            ),
            Command::Archive(i) => self.select(
                capture::Mode::Screenshot,
                Some(library::Archive::from_preset(&self.prefs.presets[i])),
            ),
            Command::Record => self.record_shortcut(false),
            Command::Pause => self.record_shortcut(true),
            Command::Search => self.open_search(),
            Command::History(index) => self.open_history(
                index,
                self.prefs.presets.get(index).context("图片组已变化。")?.history_key.clone(),
            ),
        }
    }
    fn long_capture(&mut self) -> Result<()> {
        self.select(capture::Mode::Long, None)
    }
    pub fn capture_allowed(&mut self, mode: capture::Mode) -> Result<bool> {
        ensure!(!self.scroll_busy(), "请先完成或取消当前长截图。");
        if mode == capture::Mode::Recording && self.recording_busy() {
            if let Some(h) = self.panels.find::<crate::record::Bar>() {
                win::show(h, true)
            }
            return Ok(false);
        }
        Ok(true)
    }
    pub fn hide_before_capture(&mut self) -> Option<HWND> {
        self.dismiss::<crate::share::Card>();
        self.dismiss::<crate::history::History>();
        self.root.hide();
        self.suspend_recorder()
    }
    fn after_settings(&mut self, old: &Settings) -> Result<()> {
        if old.check_updates != self.prefs.check_updates {
            self.schedule_updates()
        }
        if old.font != self.prefs.font
            || old.presets != self.prefs.presets
            || old.layout != self.prefs.layout
            || old.time != self.prefs.time
            || old.hotkeys != self.prefs.hotkeys
        {
            self.dismiss::<crate::history::History>();
        }
        if old.search != self.prefs.search {
            if self.prefs.search {
                self.resume_search()
            } else {
                self.disable_search()
            }
        }
        self.update_panels();
        self.automatic_hotkey(Some(old))
    }
}
