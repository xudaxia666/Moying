//! 同一个窗口内切换取字和翻译。关闭、重新识别、修改原文或引擎都会撤销旧任务。
use crate::{
    app::App,
    panels::{Modal, Panel},
};
use anyhow::{ensure, Result};
use platform::{clipboard::Content, shell};
use std::{
    ptr::null_mut,
    sync::{atomic::Ordering, Arc},
};
use text::{
    local::{self, LANGUAGES},
    ocr::{self, Options},
    online::{Engine, Profile},
    worker::{self, Cancel},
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

const ORIGINAL: u32 = 101;
const RESULT: u32 = 102;
const TAB_OCR: u32 = 1;
const TAB_TRANS: u32 = 2;
const SCAN: u32 = 3;
const PRIMARY: u32 = 4;
const FOLD: u32 = 5;
const ZOOM: u32 = 6;
const FROM: u32 = 7;
const TO: u32 = 8;
const EXPORT_ORIGINAL: u32 = 9;
const EXPORT_RESULT: u32 = 10;
const COPY: u32 = 11;
const ENGINE: u32 = 12;
const CONFIGURE: u32 = 13;
const ACCENT: u32 = 0x1768ed;
const SOFT: u32 = 0xe8f1ff;
const GRAY: u32 = 0x58667a;
const PAPER_BG: u32 = 0xf4f7fb;

#[derive(Clone, Copy, PartialEq, Eq)]
enum Zoom {
    All,
    Width,
    Actual,
}
struct TextPanel {
    image: Pixels,
    translation: bool,
    hide_preview: bool,
    hide_text: bool,
    zoom: Zoom,
    pan: Point,
    grab: Option<(Point, Point)>,
    preview: Rect,
    original: String,
    translated: String,
    src: &'static str,
    dst: &'static str,
    manual: bool,
    work: Option<Cancel>,
    reading: bool,
    status: String,
    error: bool,
    ocr_engine: String,
    engine: Engine,
    profile: Option<Profile>,
    missing: u64,
    font: i32,
}
fn crlf(text: &str) -> String {
    text.replace("\r\n", "\n").replace('\r', "\n").replace('\n', "\r\n")
}
impl App {
    pub fn text_window(&mut self, image: Pixels, translate: bool) -> Result<()> {
        let w = Window::create(
            "墨影 · 提取文字与截图翻译",
            win::centered(690 + (self.prefs.font - 14).max(0) * 16, 445, win::cursor()),
            WS_OVERLAPPEDWINDOW,
            WS_EX_APPWINDOW,
            null_mut(),
        )?;
        let zoom = if image.height() > image.width() * 2 { Zoom::Width } else { Zoom::All };
        let mut view = TextPanel {
            image,
            translation: translate,
            hide_preview: false,
            hide_text: false,
            zoom,
            pan: Point::default(),
            grab: None,
            preview: Rect::default(),
            original: String::new(),
            translated: String::new(),
            src: "en",
            dst: "zh-Hans",
            manual: false,
            work: None,
            reading: false,
            status: String::new(),
            error: false,
            ocr_engine: "本地 OCR".into(),
            engine: self.engine,
            profile: None,
            missing: 0,
            font: self.prefs.font,
        };
        view.reload(self);
        view.recognize(&w, self);
        self.panel(w, view, true);
        Ok(())
    }
}
impl TextPanel {
    fn cancel(&mut self) {
        if let Some(old) = self.work.take() {
            old.store(true, Ordering::Release)
        }
        self.reading = false;
    }
    fn current(&self, token: &Cancel) -> bool {
        !token.load(Ordering::Acquire) && self.work.as_ref().is_some_and(|v| Arc::ptr_eq(v, token))
    }
    fn fail(&mut self, e: anyhow::Error) {
        self.status = format!("{e:#}");
        self.error = true
    }
    fn refresh_route(&mut self, app: &App) {
        self.missing = if self.engine == Engine::Local {
            text::translation_engines(self.src, self.dst, &app.models, None)
                .ok()
                .and_then(|v| v.preferred_local())
                .map_or(0, |(_, state)| match state {
                    language::Availability::Download(bytes) => bytes,
                    _ => 0,
                })
        } else {
            0
        }
    }
    fn reload(&mut self, app: &App) {
        self.profile = None;
        match self.engine.load(&app.data) {
            Ok(profile) => self.profile = profile,
            Err(e) => self.fail(e),
        }
        self.refresh_route(app)
    }
    fn invalidate_result(&mut self, w: &Window, app: &App) {
        self.translated.clear();
        w.controls.set_text(RESULT, "");
        if !self.manual {
            self.src = local::suggest(&self.original);
            self.dst = if self.src == "en" { "zh-Hans" } else { "en" };
        }
        self.refresh_route(app);
        w.repaint();
    }
    fn recognize(&mut self, w: &Window, app: &App) {
        self.cancel();
        let token = worker::token();
        self.work = Some(token.clone());
        self.reading = true;
        self.status = "正在本机识别选区…".into();
        self.error = false;
        w.repaint();
        let preference = app.ocr_preference;
        let image = self.image.clone();
        let h = w.hwnd as isize;
        let bus = app.bus.clone();
        std::thread::spawn(move || {
            let result =
                ocr::recognize(&image, Options { review: true, preference, ..Default::default() }, &token);
            bus.post(move |app| {
                app.with::<Self, _>(h as HWND, move |view, w, app| {
                    if !view.current(&token) {
                        return;
                    }
                    view.work = None;
                    view.reading = false;
                    match result {
                        Ok(data) => {
                            view.ocr_engine = data.provider.clone();
                            let value = data.text();
                            if value.trim().is_empty() {
                                view.status = "选区中没有识别到文字，请重新框选。".into();
                                view.error = true;
                            } else {
                                view.original = crlf(&value);
                                w.controls.set_text(ORIGINAL, &view.original);
                                view.invalidate_result(w, app);
                                view.status = "已提取文字，可直接校对。".into();
                                view.auto_translate(w, app)
                            }
                        }
                        Err(e) => view.fail(e),
                    }
                    w.repaint()
                });
            })
        });
    }
    fn needs_setup(&self) -> bool {
        self.engine != Engine::Local && self.profile.is_none()
    }
    fn auto_translate(&mut self, w: &Window, app: &App) {
        if self.translation
            && self.engine == Engine::Local
            && self.work.is_none()
            && self.missing == 0
            && self.translated.is_empty()
            && !self.original.trim().is_empty()
        {
            if let Err(e) = self.run(w, app, false) {
                self.fail(e)
            }
        }
    }
    fn run(&mut self, w: &Window, app: &App, explicit: bool) -> Result<()> {
        let offline = self.engine == Engine::Local;
        ensure!(offline || explicit, "请点击「发送并翻译」发送原文。");
        ensure!(!self.original.trim().is_empty(), "请输入要翻译的文字。");
        let (src, dst) = (self.src, self.dst);
        let engines = text::translation_engines(src, dst, &app.models, self.profile.clone())?;
        let id = if offline {
            engines
                .preferred_local()
                .ok_or_else(|| anyhow::anyhow!("本机暂无适用于当前语言组合的翻译引擎。"))?
                .0
                .id
        } else {
            self.engine.key()
        };
        let intent = if !offline {
            language::translation::Intent::SendText
        } else if explicit {
            language::translation::Intent::DownloadAndTranslate
        } else {
            language::translation::Intent::LocalOnly
        };
        self.cancel();
        let token = worker::token();
        self.work = Some(token.clone());
        self.status = if offline {
            "正在准备离线翻译…".into()
        } else {
            format!("正在使用{}…", self.engine.name())
        };
        self.error = false;
        w.repaint();
        let h = w.hwnd as isize;
        let input = self.original.clone();
        let bus = app.bus.clone();
        std::thread::spawn(move || {
            let answer = engines.run(id, intent, &input, &token, &mut |percent| {
                let job = token.clone();
                bus.post(move |app| {
                    app.with::<Self, _>(h as HWND, move |v, w, _| {
                        if v.current(&job) {
                            v.status = if percent < 0 {
                                "正在本机翻译…".into()
                            } else {
                                format!("正在下载离线语言包  {percent}%")
                            };
                            w.repaint()
                        }
                    });
                });
            });
            bus.post(move |app| {
                app.with::<Self, _>(h as HWND, move |v, w, app| {
                    if !v.current(&token) || input != v.original || src != v.src || dst != v.dst {
                        return;
                    }
                    v.work = None;
                    match answer {
                        Ok(text) => {
                            v.translated = crlf(&text);
                            w.controls.set_text(RESULT, &v.translated);
                            v.status =
                                format!("翻译完成，译文共 {} 个字符。", v.translated.encode_utf16().count());
                            v.error = false;
                        }
                        Err(e) => {
                            v.fail(e);
                            if offline && v.status.contains("已损坏") {
                                v.missing = 1
                            }
                        }
                    }
                    if !v.error {
                        v.refresh_route(app)
                    }
                    w.repaint()
                });
            });
        });
        Ok(())
    }
    fn original_changed(&mut self, w: &Window, app: &App) {
        if let Some(value) = w.controls.input(ORIGINAL) {
            if self.original != value {
                self.cancel();
                self.original = value;
                self.invalidate_result(w, app);
                self.error = false;
                self.status = "原文已更新。".into()
            }
        }
    }
    fn primary(&self) -> &'static str {
        if !self.translation {
            "复制文字"
        } else if self.work.is_some() && !self.reading {
            "取消翻译"
        } else if !self.translated.is_empty() {
            "复制译文"
        } else if self.needs_setup() {
            "配置引擎"
        } else if self.engine != Engine::Local {
            "发送并翻译"
        } else if self.missing > 0 {
            "下载并翻译"
        } else {
            "开始翻译"
        }
    }
    fn instruction(&self) -> String {
        if self.reading {
            return "正在识别选区…".into();
        }
        if self.needs_setup() {
            return format!("请先配置{}\n\n仅点击「发送并翻译」后发送原文", self.engine.name());
        }
        if self.original.is_empty() {
            return if self.hide_text {
                "点击「显示原文」后输入文字"
            } else {
                "请在左侧输入原文"
            }
            .into();
        }
        if self.work.is_some() {
            return "正在准备译文…".into();
        }
        if let Some(p) = &self.profile {
            let target = if self.engine.custom() {
                p.endpoint.split_once("://").and_then(|v| v.1.split('/').next()).unwrap_or(self.engine.name())
            } else {
                self.engine.name()
            };
            return format!("原文将发送至 {target}\n\n不上传截图，可能消耗服务额度");
        }
        if self.missing > 0 {
            return if self.missing == 1 {
                "离线模型需修复，请点击「下载并翻译」。".into()
            } else {
                format!("需下载 {:.1} MB 离线语言包\n\n截图和原文均留在本机", self.missing as f64 / 1048576.)
            };
        }
        "校对原文后点击「开始翻译」".into()
    }
}

const OCR_SELECT: u32 = 14;
#[derive(PartialEq, Eq)]
enum ActionStyle {
    Default,
    Selected,
    Primary,
}
fn action(
    c: &Canvas,
    u: &mut Controls,
    id: u32,
    r: Rect,
    label: &str,
    (glyph, px): (u32, i32),
    style: ActionStyle,
) {
    let active = style == ActionStyle::Selected;
    let primary = style == ActionStyle::Primary;
    let ink = if id == 0 {
        0x99a4b5
    } else if primary {
        WHITE
    } else if active {
        ACCENT
    } else {
        GRAY
    };
    if primary || active || id != 0 && u.hot(r) {
        c.round(
            r,
            6.,
            if primary {
                if id == 0 {
                    0x9cbaf0
                } else if u.hot(r) {
                    0x0d57cd
                } else {
                    ACCENT
                }
            } else {
                SOFT
            },
        )
    }
    if glyph != 0 && r.w >= label.chars().count() as i32 * px + 20 {
        let x = (r.w - (label.chars().count() as i32 * px + 20)) / 2;
        c.icon(glyph, Rect::new(r.x + x, r.y, 16, r.h), px + 2, ink);
        c.label(label, Rect::new(r.x + x + 19, r.y, r.w - x - 20, r.h), px, ink)
    } else {
        c.center(label, r, px, ink)
    }
    if id != 0 {
        u.tip(id, r, label)
    }
}
impl TextPanel {
    fn paint_preview(&mut self, c: &Canvas, u: &mut Controls, r: Rect) {
        let factor = match self.zoom {
            Zoom::Actual => 1. / u.scale,
            Zoom::Width => (r.w as f32 / self.image.width() as f32).min(1.),
            Zoom::All => {
                (r.w as f32 / self.image.width() as f32).min(r.h as f32 / self.image.height() as f32).min(1.)
            }
        };
        let size = self.image.size().scaled(factor);
        self.pan.x = self.pan.x.clamp(0, (size.w - r.w).max(0));
        self.pan.y = self.pan.y.clamp(0, (size.h - r.h).max(0));
        let frame = size
            .at(r.x + (r.w - size.w).max(0) / 2 - self.pan.x, r.y + (r.h - size.h).max(0) / 2 - self.pan.y);
        self.preview = r;
        c.fill(r, 0xeff3f8);
        c.clip(r, || {
            c.image(&self.image, frame);
            if size.h > r.h {
                let n = (r.h * r.h / size.h).max(12);
                c.round(
                    Rect::new(r.right() - 6, r.y + (r.h - n) * self.pan.y / (size.h - r.h), 5, n),
                    2.,
                    0x998999af,
                )
            }
        })
    }
    fn body(&mut self, c: &Canvas, u: &mut Controls, r: Rect, pane: u32) {
        let px = self.font - 1;
        c.fill(r, WHITE);
        c.fill(Rect::new(r.x, r.y, r.w, 1), 0xe0e6ef);
        c.fill(Rect::new(r.x, r.y + 34, r.w, 1), 0xe5e9f0);
        let title = match pane {
            0 => "选区预览",
            1 if self.translation => "原文",
            1 => "识别结果",
            _ => "译文",
        };
        let y = r.y + 2;
        c.text(title, Rect::new(r.x + 12, y, 92, 31), Font::body(px).bold(), 0x152339);
        let sm = px.min((r.w / 22).clamp(11, 16));
        let ready = !self.reading;
        if pane == 0 {
            c.label(
                &format!("{} × {}", self.image.width(), self.image.height()),
                Rect::new(r.x + 18 + px * 4, y, r.w - 138 - px * 4, 31),
                px - 1,
                GRAY,
            );
            action(
                c,
                u,
                ZOOM,
                Rect::new(r.right() - 115, y, 108, 30),
                match self.zoom {
                    Zoom::All => "显示整图  ▾",
                    Zoom::Width => "适合宽度  ▾",
                    Zoom::Actual => "实际像素  ▾",
                },
                (0, px),
                ActionStyle::Default,
            );
            self.paint_preview(c, u, Rect::new(r.x + 6, r.y + 41, r.w - 12, r.h - 47));
        } else {
            let result = pane == 2;
            let fold = !self.translation || result;
            let caption = if result {
                if self.hide_text {
                    "显示原文"
                } else {
                    "只看译文"
                }
            } else if self.hide_preview {
                "显示选区"
            } else {
                "只看结果"
            };
            let field = if result { RESULT } else { ORIGINAL };
            let value = if result { &self.translated } else { &self.original };
            let copyable = ready && !value.is_empty();
            let mut right = r.right() - 6;
            if fold {
                let width = 4 * sm + 14;
                right -= width;
                action(c, u, FOLD, Rect::new(right, y, width, 30), caption, (0, sm), ActionStyle::Default);
            }
            let width = if r.w < 315 { 44 } else { 2 * sm + 30 };
            right -= width;
            action(
                c,
                u,
                if !copyable {
                    0
                } else if result {
                    EXPORT_RESULT
                } else {
                    EXPORT_ORIGINAL
                },
                Rect::new(right, y, width, 30),
                "导出",
                (0xe896, sm),
                ActionStyle::Default,
            );
            if self.translation {
                if !result {
                    right -= width;
                    action(
                        c,
                        u,
                        if copyable { COPY } else { 0 },
                        Rect::new(right, y, width, 30),
                        "复制",
                        (0xe8c8, sm),
                        ActionStyle::Default,
                    )
                }
                let x = r.x + 20 + 2 * px;
                action(
                    c,
                    u,
                    if !ready {
                        0
                    } else if result {
                        TO
                    } else {
                        FROM
                    },
                    Rect::new(x, y, (right - x).min(114), 30),
                    &format!("{}  ▾", local::name(if result { self.dst } else { self.src })),
                    (0, sm),
                    ActionStyle::Default,
                );
            } else {
                let x = r.x + 18 + 4 * px;
                c.label(
                    &format!("{} 字符", value.encode_utf16().count()),
                    Rect::new(x, y, right - x - 2, 31),
                    sm - 1,
                    GRAY,
                );
            }
            let body = Rect::new(r.x + 5, r.y + 39, r.w - 10, r.h - 43);
            if result && value.is_empty() {
                let hint = self.instruction();
                c.text(
                    &hint,
                    Rect::new(body.x + 8, body.center().y - 44, body.w - 16, 110),
                    Font::body(px).center().wrap(),
                    GRAY,
                )
            } else {
                u.edit(
                    c,
                    field,
                    body,
                    value,
                    self.font + 2,
                    EditOptions { multiline: true, readonly: result, ..Default::default() },
                );
            }
        }
    }
    fn pick_language(&mut self, w: &Window, source: bool, app: &App) {
        let id = if source { FROM } else { TO };
        let now = if source { self.src } else { self.dst };
        let names: Vec<_> = LANGUAGES.iter().map(|p| p.1).collect();
        let choice =
            shell::choices(w.hwnd, w.controls.anchor(id), &names, LANGUAGES.iter().position(|p| p.0 == now));
        let Some(choice) = choice else { return };
        let new = LANGUAGES[choice].0;
        if new == now {
            return;
        }
        self.manual = true;
        if new == self.src || new == self.dst {
            std::mem::swap(&mut self.src, &mut self.dst)
        } else if source {
            self.src = new
        } else {
            self.dst = new
        }
        self.cancel();
        self.invalidate_result(w, app);
        self.auto_translate(w, app)
    }
    fn copy_value(&mut self, w: &Window, app: &mut App, result: bool) {
        let s = if result { &self.translated } else { &self.original };
        if s.is_empty() {
            return;
        }
        let data = Content::text(s);
        let h = w.hwnd;
        app.submit_clip(
            h,
            move || Ok(data),
            move |app, status| {
                app.with::<Self, _>(h, |v, w, _| {
                    match status {
                        Ok(()) => {
                            v.status = "已复制".into();
                            v.error = false
                        }
                        Err(e) => v.fail(e),
                    }
                    w.repaint()
                });
            },
        )
    }
    fn configure(&self, w: &Window, app: &mut App) -> Result<()> {
        ensure!(self.engine != Engine::Local, "本地离线引擎不需要配置。");
        let initial = self.engine.load(&app.data)?;
        let title = format!("墨影 · {}设置", self.engine.name());
        let (view, modal) =
            Modal::create(w.hwnd, &title, 488, if self.engine == Engine::Chat { 426 } else { 367 })?;
        let p = initial.clone().unwrap_or_else(|| Profile::blank(self.engine));
        let endpoint = p.endpoint.clone();
        app.panel(view, Configure { modal, profile: p, initial, endpoint, error: String::new() }, true);
        Ok(())
    }
    fn act(&mut self, w: &mut Window, app: &mut App, id: u32) -> Result<()> {
        let h = w.hwnd;
        self.original_changed(w, app);
        match id {
            TAB_OCR | TAB_TRANS if (id == TAB_TRANS) != self.translation => {
                // 校对与译文只是两个视图，在途的本地或已获同意的在线请求都由同一份原文持有。
                self.translation = id == TAB_TRANS;
                self.auto_translate(w, app)
            }
            SCAN if !self.reading => self.recognize(w, app),
            OCR_SELECT if !self.reading => {
                use ocr::Preference::*;
                let prefs = [Auto, System, Bundled];
                if let Some(i) = shell::choices(
                    h,
                    w.controls.anchor(id),
                    &["自动 · 优先 Windows OCR", "Windows OCR", "Tesseract · 随包离线"],
                    prefs.iter().position(|p| *p == app.ocr_preference),
                ) {
                    app.ocr_preference = prefs[i];
                    self.recognize(w, app)
                }
            }
            PRIMARY if !self.translation => self.copy_value(w, app, false),
            PRIMARY if self.work.is_some() => {
                self.cancel();
                self.status = if self.engine == Engine::Local {
                    "已取消翻译"
                } else {
                    "已停止等待，服务端可能已经处理。"
                }
                .into();
                self.error = false
            }
            PRIMARY if self.needs_setup() => self.configure(w, app)?,
            PRIMARY if !self.translated.is_empty() => self.copy_value(w, app, true),
            PRIMARY => self.run(w, app, true)?,
            CONFIGURE => self.configure(w, app)?,
            FOLD => {
                if self.translation {
                    self.hide_text ^= true
                } else {
                    self.hide_preview ^= true
                }
            }
            FROM | TO => self.pick_language(w, id == FROM, app),
            EXPORT_ORIGINAL | EXPORT_RESULT => {
                let s = if id == EXPORT_ORIGINAL { &self.original } else { &self.translated };
                let name =
                    if id == EXPORT_ORIGINAL { "墨影-识别文字.txt" } else { "墨影-译文.txt" };
                if let Some(path) = shell::file(h, true, "导出文字", name, "txt", "文本文件|*.txt")? {
                    platform::storage::atomic_write(&path, s.as_bytes(), false)?;
                    self.status = "已导出 TXT".into();
                    self.error = false
                }
            }
            COPY => self.copy_value(w, app, false),
            ENGINE if !self.reading => {
                let names = Engine::ALL.map(Engine::name);
                if let Some(i) = shell::choices(h, w.controls.anchor(id), &names, Some(self.engine as usize))
                {
                    let e = Engine::ALL[i];
                    if e != self.engine {
                        self.cancel();
                        app.engine = e;
                        self.engine = e;
                        self.translated.clear();
                        self.status.clear();
                        self.error = false;
                        self.reload(app);
                        self.auto_translate(w, app);
                    }
                }
            }
            ZOOM => {
                let choices = [Zoom::All, Zoom::Width, Zoom::Actual];
                if let Some(i) = shell::choices(
                    h,
                    w.controls.anchor(id),
                    &["显示整图", "适合宽度", "实际像素 100%"],
                    choices.iter().position(|z| *z == self.zoom),
                ) {
                    self.zoom = choices[i];
                    self.pan = Point::default()
                }
            }
            _ => {}
        }
        Ok(())
    }
}
impl Panel for TextPanel {
    fn draw(&mut self, c: &Canvas, u: &mut Controls, _: &App) {
        c.clear(PAPER_BG);
        let (w, h, px) = (u.area.w, u.area.h, self.font - 1);
        c.fill(Rect::size(w, 40), WHITE);
        let tab = (35 + 4 * px).max(94);
        action(
            c,
            u,
            TAB_OCR,
            Rect::new(10, 3, tab, 34),
            "提取文字",
            (0xe8c1, px),
            if !self.translation { ActionStyle::Selected } else { ActionStyle::Default },
        );
        action(
            c,
            u,
            TAB_TRANS,
            Rect::new(14 + tab, 3, tab, 34),
            "截图翻译",
            (0xf2b7, px),
            if self.translation { ActionStyle::Selected } else { ActionStyle::Default },
        );
        let width = 5 * px + 42;
        action(
            c,
            u,
            if self.reading || self.original.trim().is_empty() && !(self.translation && self.needs_setup()) {
                0
            } else {
                PRIMARY
            },
            Rect::new(w - width - 10, 4, width, 32),
            self.primary(),
            (if self.primary().starts_with("复制") { 0xe8c8 } else { 0xe72a }, px),
            ActionStyle::Primary,
        );
        action(
            c,
            u,
            if self.reading { 0 } else { SCAN },
            Rect::new(w - width - tab - 32, 4, tab, 32),
            "重新识别",
            (0xe72c, px),
            ActionStyle::Default,
        );
        action(
            c,
            u,
            if self.reading { 0 } else { OCR_SELECT },
            Rect::new(w - width - 34, 4, 22, 32),
            "▾",
            (0, px),
            ActionStyle::Default,
        );
        let single = if self.translation { self.hide_text } else { self.hide_preview };
        let half = w / 2;
        let bottom = h - 29;
        if !single {
            self.body(c, u, Rect::new(0, 40, half, bottom - 40), if self.translation { 1 } else { 0 })
        } else if self.translation {
            u.keep_hidden(ORIGINAL)
        }
        let left = if single { 0 } else { half + 1 };
        self.body(c, u, Rect::new(left, 40, w - left, bottom - 40), if self.translation { 2 } else { 1 });
        let mut right = w - 10;
        if self.translation {
            if self.engine != Engine::Local {
                right -= 65;
                action(
                    c,
                    u,
                    if self.work.is_some() { 0 } else { CONFIGURE },
                    Rect::new(right, bottom, 65, 27),
                    "设置",
                    (0xe713, px - 1),
                    ActionStyle::Default,
                );
                right -= 4;
            }
            let label = format!("引擎   {}  ▾", self.engine.name());
            let width = c.measure(&label, Font::body(px - 1), 380).0 + 21;
            right -= width;
            action(
                c,
                u,
                if self.reading { 0 } else { ENGINE },
                Rect::new(right, bottom, width, 27),
                &label,
                (0, px - 1),
                ActionStyle::Selected,
            );
        } else {
            c.text(
                &format!("{}  ·  本地识别", self.ocr_engine),
                Rect::new(w - 229, bottom, 219, 27),
                Font::body(px - 1).right(),
                0x13766d,
            );
            right -= 192;
        }
        let status = Rect::new(12, bottom, right - 18, 27);
        c.label(&self.status, status, px - 1, if self.error { RED } else { GRAY });
        if u.hot(status) && c.measure(&self.status, Font::body(px - 1), 3000).0 > status.w {
            u.tip(1000, status, &self.status)
        }
        u.focus_ring(c)
    }
    fn event(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()> {
        let p = w.logical(e.pt);
        match e.msg {
            WM_CLOSE => w.close(),
            win::EDIT_KEY if e.l as u16 == VK_ESCAPE => w.close(),
            WM_KEYDOWN if e.w == VK_ESCAPE as usize => w.close(),
            win::ACTION if e.id() == 1000 => {
                platform::message(w.hwnd, "墨影", &self.status, MB_OK);
            }
            win::ACTION => {
                if let Err(e) = self.act(w, app, e.id()) {
                    self.fail(e)
                }
                w.repaint()
            }
            WM_COMMAND if e.w as u16 as u32 == ORIGINAL && (e.w >> 16) as u32 == EN_CHANGE => {
                self.original_changed(w, app)
            }
            WM_LBUTTONDBLCLK if !self.translation && !self.hide_preview && self.preview.contains(p) => {
                self.zoom = if self.zoom == Zoom::Actual { Zoom::All } else { Zoom::Actual };
                self.pan = Point::default();
                w.repaint()
            }
            WM_MOUSEWHEEL if !self.translation && !self.hide_preview && self.preview.contains(p) => {
                let jump = e.wheel() / 2;
                if e.shift() {
                    self.pan.x -= jump
                } else {
                    self.pan.y -= jump
                }
                w.repaint()
            }
            WM_LBUTTONDOWN if !self.translation && !self.hide_preview && self.preview.contains(p) => {
                self.grab = Some((p, self.pan));
                win::mouse_capture(w.hwnd, true)
            }
            WM_MOUSEMOVE => {
                if let Some((down, origin)) = self.grab {
                    self.pan = origin.shift(down.x - p.x, down.y - p.y);
                    w.repaint()
                }
            }
            WM_LBUTTONUP | WM_CAPTURECHANGED => {
                self.grab = None;
                win::mouse_capture(w.hwnd, false)
            }
            _ => {}
        }
        Ok(())
    }
    fn close(&mut self, _: &mut Window, _: &mut App) {
        self.cancel()
    }
}

struct Configure {
    modal: Modal,
    profile: Profile,
    initial: Option<Profile>,
    endpoint: String,
    error: String,
}
impl Configure {
    fn save(&mut self, w: &Window, app: &mut App) -> Result<()> {
        let get = |id| w.controls.input(id).unwrap_or_default().trim().to_owned();
        let mut saved = Profile::blank(self.profile.kind());
        saved.app_id = get(11);
        saved.region = get(12);
        saved.endpoint = get(13);
        saved.model = get(14);
        saved.secret = get(15);
        ensure!(
            saved.kind().load(&app.data)? == self.initial,
            "此引擎的设置已在其他窗口更新，请重新打开设置。"
        );
        saved.save(&app.data)?;
        app.with::<TextPanel, _>(self.modal.owner, move |panel, w, _| {
            panel.profile = Some(saved);
            panel.translated.clear();
            panel.status = "已保存设置，尚未发送原文。".into();
            panel.error = false;
            w.repaint()
        });
        Ok(())
    }
}
impl Panel for Configure {
    fn draw(&mut self, c: &Canvas, u: &mut Controls, app: &App) {
        c.clear(WHITE);
        let e = self.profile.kind();
        let px = app.prefs.font - 1;
        let (w, h) = (u.area.w, u.area.h);
        let instruction = match e {
            Engine::Youdao => "使用有道智云已绑定文本翻译服务的应用。",
            Engine::Baidu => "使用百度翻译开放平台的通用文本翻译服务。",
            Engine::Microsoft => "使用 Azure Translator 资源的密钥和区域。",
            Engine::Google => "使用已启用 Cloud Translation API 的 Google Cloud 项目。",
            Engine::Chat => "兼容 OpenAI Chat Completions，可填写以 /v1 结尾的基础地址或完整接口地址。",
            _ => "兼容 LibreTranslate，基础地址会自动补全 /translate。",
        };
        c.text(instruction, Rect::new(24, 15, w - 48, 58), Font::body(px).wrap(), GRAY);
        let mut y = 58;
        for (id, caption, value, active) in [
            (11, "应用 ID", &self.profile.app_id, e.pair()),
            (12, "区域（全局资源可留空）", &self.profile.region, e == Engine::Microsoft),
            (13, "接口地址", &self.profile.endpoint, e.custom()),
            (14, "模型名称", &self.profile.model, e == Engine::Chat),
            (15, if e.custom() { "密钥（可选）" } else { "密钥" }, &self.profile.secret, true),
        ] {
            if active {
                c.label(caption, Rect::new(24, y, w - 48, 24), px, INK);
                u.edit(
                    c,
                    id,
                    Rect::new(24, y + 25, w - 48, 38),
                    value,
                    px,
                    EditOptions { password: id == 15, ..Default::default() },
                );
                y += 74
            }
        }
        c.text(
            if self.error.is_empty() {
                "配置由当前 Windows 账户加密保存。翻译可能消耗服务额度，保存时不会发送原文。"
            } else {
                &self.error
            },
            Rect::new(24, y + 3, w - 48, (h - y - 61).max(36)),
            Font::body(px).wrap(),
            if self.error.is_empty() { GRAY } else { RED },
        );
        u.button(c, 1, Rect::new(w - 216, h - 55, 88, 36), "取消", px + 1, false);
        u.button(c, 2, Rect::new(w - 118, h - 55, 94, 36), "保存", px + 1, true);
        u.focus_ring(c)
    }
    fn event(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()> {
        if e.msg == WM_COMMAND && e.w as u16 == 13 && (e.w >> 16) as u32 == EN_CHANGE {
            if let Some(v) = w.controls.input(13) {
                // 新服务绝不接收旧服务的密钥，除非用户重新输入。
                if v != self.endpoint {
                    self.endpoint = v;
                    self.profile.secret.clear();
                    w.controls.set_text(15, "")
                }
            }
        }
        if e.msg == WM_CLOSE
            || e.msg == WM_KEYDOWN && e.w == VK_ESCAPE as usize
            || e.msg == win::EDIT_KEY && e.l as u16 == VK_ESCAPE
            || e.msg == win::ACTION && e.id() == 1
        {
            w.close()
        }
        if e.msg == win::ACTION && e.id() == 2 || e.msg == win::EDIT_KEY && e.l as u16 == VK_RETURN {
            match self.save(w, app) {
                Ok(()) => w.close(),
                Err(e) => {
                    self.error = e.to_string();
                    w.repaint()
                }
            }
        }
        Ok(())
    }
}

#[cfg(feature = "qa")]
pub fn verify(app: &mut App, out: &std::path::Path, f: &Factory, models: Option<&String>) -> Result<()> {
    use crate::qa::{click, input, pump, render, settle, until};
    use anyhow::Context;
    if let Some(folder) = models {
        app.models = folder.into()
    }
    let image = platform::pixels::decode(include_bytes!("../../../tests/fixtures/english-200.png"), 0)?;
    app.text_window(image, false)?;
    let h = app.panels.find::<TextPanel>().context("未打开取字面板")?;
    let wait = |a: &mut App| {
        until(a, "文字面板", |a| a.panels.get::<TextPanel>(h).is_some_and(|v| v.work.is_none()))
    };
    wait(app)?;
    let text = app.panels.get::<TextPanel>(h).unwrap();
    ensure!(
        text.original == "The meeting starts at nine tomorrow." && !text.error,
        "原文识别错误 {}",
        text.status
    );
    render::<TextPanel>(app, h, f, Some(&out.join("text.png")))?;
    click::<TextPanel>(app, h, FOLD)?;
    render::<TextPanel>(app, h, f, Some(&out.join("text-fold.png")))?;
    click::<TextPanel>(app, h, PRIMARY)?;
    settle(app)?;
    let original = app.panels.get::<TextPanel>(h).unwrap().original.clone();
    let expected = Content::text(&original);
    ensure!(
        app.delivery.copied.len() == 1 && app.delivery.copied[0].formats().eq(expected.formats()),
        "复制的文字不是当前原文"
    );
    click::<TextPanel>(app, h, TAB_TRANS)?;
    render::<TextPanel>(app, h, f, None)?;
    click::<TextPanel>(app, h, FOLD)?;
    render::<TextPanel>(app, h, f, None)?;
    click::<TextPanel>(app, h, TAB_OCR)?;
    render::<TextPanel>(app, h, f, None)?;
    click::<TextPanel>(app, h, TAB_TRANS)?;
    wait(app)?;
    render::<TextPanel>(app, h, f, Some(&out.join("translation-fold.png")))?;
    click::<TextPanel>(app, h, FOLD)?;
    render::<TextPanel>(app, h, f, Some(&out.join("translation.png")))?;
    let p = app.panels.get::<TextPanel>(h).unwrap();
    ensure!(p.original == original && p.translation && !p.hide_text, "多视图切换丢失原文");
    if models.is_some() {
        ensure!(
            !p.translated.trim().is_empty() && p.missing == 0 && !p.error,
            "本机模型没有译文 {}",
            p.status
        );
        let translated = p.translated.clone();
        click::<TextPanel>(app, h, PRIMARY)?;
        settle(app)?;
        let expected = Content::text(&translated);
        ensure!(
            app.delivery.copied.len() == 2 && app.delivery.copied[1].formats().eq(expected.formats()),
            "复制译文错误"
        )
    } else {
        ensure!(p.missing > 0 && p.translated.is_empty(), "缺少模型时不应静默下载")
    }
    let corrected = "手工校对后的原文\r\n第二行";
    input::<TextPanel>(app, h, ORIGINAL, corrected)?;
    ensure!(
        app.panels.get::<TextPanel>(h).is_some_and(|v| v.original == corrected && v.translated.is_empty()),
        "已校对的原文没有使旧译文失效"
    );
    // 先排入识别请求，再通过真实 EDIT 发起校对。持有旧任务的结果不能写回。
    let old = app
        .with::<TextPanel, _>(h, |v, w, a| {
            v.recognize(w, a);
            v.work.clone().unwrap()
        })
        .unwrap();
    let corrected = "校对优先，保留本行内容。";
    input::<TextPanel>(app, h, ORIGINAL, corrected)?;
    ensure!(
        old.load(Ordering::Acquire)
            && app.panels.get::<TextPanel>(h).is_some_and(|v| v.original == corrected && v.work.is_none()),
        "手工输入没有取消旧识别"
    );
    render::<TextPanel>(app, h, f, None)?;
    click::<TextPanel>(app, h, TAB_OCR)?;
    render::<TextPanel>(app, h, f, None)?;
    ensure!(
        app.with::<TextPanel, _>(h, |_, w, _| w.controls.input(ORIGINAL)).flatten().as_deref()
            == Some(corrected),
        "切换后编辑框还原了旧内容"
    );
    app.close_panel(h);
    pump(app)?;
    Ok(())
}

/// 本机回环测试。仅使用合成文字和无密钥模拟端点，不访问真实翻译服务。
#[cfg(feature = "qa")]
pub fn verify_online(app: &mut App, out: &std::path::Path, f: &Factory) -> Result<()> {
    use crate::qa::{click, input, pump, render, until};
    use anyhow::Context;
    use std::{
        io::{BufRead, BufReader, Read, Write},
        net::TcpListener,
        time::{Duration, Instant},
    };
    ensure!(app.engine == Engine::Local, "默认应为离线");
    let socket = TcpListener::bind("127.0.0.1:0")?;
    socket.set_nonblocking(true)?;
    let mut p = Profile::blank(Engine::LibreTranslate);
    p.endpoint = format!("http://{}", socket.local_addr()?);
    p.save(&app.data)?;
    app.engine = Engine::LibreTranslate;
    let image = platform::pixels::decode(include_bytes!("../../../tests/fixtures/english-200.png"), 0)?;
    app.text_window(image, true)?;
    let h = app.panels.find::<TextPanel>().context("翻译未打开")?;
    let wait = |a: &mut App| {
        until(a, "取字和翻译", |a| a.panels.get::<TextPanel>(h).is_some_and(|v| v.work.is_none()))
    };
    wait(app)?;
    render::<TextPanel>(app, h, f, None)?;
    input::<TextPanel>(app, h, ORIGINAL, "the corrected words")?;
    click::<TextPanel>(app, h, TAB_OCR)?;
    render::<TextPanel>(app, h, f, None)?;
    click::<TextPanel>(app, h, TAB_TRANS)?;
    render::<TextPanel>(app, h, f, Some(&out.join("before-send.png")))?;
    ensure!(
        app.panels.get::<TextPanel>(h).is_some_and(|t| t.primary() == "发送并翻译"),
        "初次发送提示不准确"
    );
    let idle = || matches!(socket.accept(),Err(ref err)if err.kind()==std::io::ErrorKind::WouldBlock);
    ensure!(idle(), "用户确认前发出了请求");
    let receive = |app: &mut App, code: u16, body: &str| -> Result<()> {
        click::<TextPanel>(app, h, PRIMARY)?;
        let t = Instant::now();
        let mut client = loop {
            pump(app)?;
            match socket.accept() {
                Ok((c, _)) => break c,
                Err(e) if e.kind() == std::io::ErrorKind::WouldBlock => {}
                Err(e) => return Err(e.into()),
            }
            ensure!(t.elapsed() < Duration::from_secs(8), "没有收到明确发送的请求");
            std::thread::sleep(Duration::from_millis(5));
        };
        client.set_read_timeout(Some(Duration::from_secs(3)))?;
        let mut reader = BufReader::new(&client);
        let mut first = String::new();
        reader.read_line(&mut first)?;
        ensure!(first.starts_with("POST /translate "), "端点错误");
        let mut n = 0usize;
        loop {
            let mut item = String::new();
            ensure!(reader.read_line(&mut item)? > 0, "请求头不完整");
            if item == "\r\n" {
                break;
            }
            if let Some(v) = item.to_lowercase().strip_prefix("content-length:") {
                n = v.trim().parse()?
            }
        }
        ensure!(n > 0 && n < 512, "消息长度异常");
        let mut bytes = vec![0; n];
        reader.read_exact(&mut bytes)?;
        let raw = String::from_utf8(bytes)?;
        ensure!(
            raw.contains("q=the+corrected+words")
                && !raw.contains("meeting")
                && !raw.contains("base64")
                && raw.split('&').count() == 4,
            "发送正文出现无关字段"
        );
        write!(client,"HTTP/1.1 {code} Test\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",body.len())?;
        drop(client);
        Ok(())
    };
    receive(app, 503, "{}")?;
    wait(app)?;
    render::<TextPanel>(app, h, f, None)?;
    let after = app.panels.get::<TextPanel>(h).unwrap();
    ensure!(
        after.error && after.translated.is_empty() && after.original == "the corrected words" && idle(),
        "请求失败后丢失原文或自动重试"
    );
    receive(app, 200, r#"{"translatedText":"只翻译当前校对文本"}"#)?;
    wait(app)?;
    render::<TextPanel>(app, h, f, Some(&out.join("after-send.png")))?;
    ensure!(
        app.panels.get::<TextPanel>(h).is_some_and(|t| t.translated == "只翻译当前校对文本" && !t.error)
            && idle(),
        "手动重试未正确处理"
    );
    app.close_panel(h);
    Ok(())
}
