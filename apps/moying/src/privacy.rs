use crate::{
    app::App,
    editor::Editor,
    panels::{Modal, Panel},
};
use anyhow::{ensure, Context, Result};
use document::{Document, Frame, Preview};
use platform::{shell, Rect};
use std::{
    path::PathBuf,
    sync::{atomic::Ordering, Arc},
};
use text::{
    ocr::{self, Options},
    rules::{self, Candidate, Rule},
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

fn identify(
    doc: &Document,
    rules: Option<&[Rule]>,
    preference: ocr::Preference,
    cancel: &Cancel,
) -> Result<Vec<Candidate>> {
    let _apt = platform::Apartment::mta()?;
    let f = Factory::new()?;
    let size = doc.size();
    let mut hits = Vec::new();
    // 每块独立判定数字和标签。跨块词框依靠上下文定位，仅中央区拥有该候选。
    for (core, read) in ocr::tiles(size) {
        worker::check(cancel)?;
        let img = doc.render_region(&f, Frame::default(), read)?;
        let result = ocr::recognize(
            &img,
            Options { numbers: rules.is_some(), preference, ..Default::default() },
            cancel,
        )?;
        for mut hit in rules::detect(&result, img.size(), rules, cancel)? {
            hit.bounds = hit.bounds.shift(read.x, read.y);
            if core.contains(hit.bounds.center()) {
                hits.push(hit)
            }
        }
    }
    Ok(hits)
}
impl App {
    fn rule_file(&self) -> PathBuf {
        self.config.0.parent().unwrap().join("redaction-rules.json")
    }
    pub fn rules(&mut self, owner: HWND) -> Result<()> {
        let path = self.rule_file();
        let items = rules::load(&path)?;
        let (w, modal) = Modal::create(owner, "墨影 · 打码规则", 560, 385)?;
        self.panel(
            w,
            RulesPanel {
                _modal: modal,
                path,
                items,
                offset: 0,
                selected: None,
                notice: String::new(),
                error: false,
                shown: 0,
            },
            true,
        );
        Ok(())
    }
    pub fn mask(&self, h: HWND, doc: Document, cancel: Cancel, automatic: bool) -> Result<()> {
        let selected = if automatic { Some(rules::load(&self.rule_file())?) } else { None };
        let preference = self.ocr_preference;
        let expected = doc.revision;
        let bus = self.bus.clone();
        let owner = h as isize;
        std::thread::spawn(move || {
            let result = identify(&doc, selected.as_deref(), preference, &cancel);
            bus.post(move |app| {
                if cancel.load(Ordering::Acquire) {
                    return;
                }
                app.with::<Editor, _>(owner as HWND, move |ed, w, app| {
                    if !ed.cancel_ocr.as_ref().is_some_and(|job| Arc::ptr_eq(job, &cancel)) {
                        return;
                    }
                    ed.cancel_ocr = None;
                    let result = result.and_then(|hits| {
                        if automatic {
                            let d = ed.doc.as_mut().context("截图已关闭。")?;
                            d.redact_with_style(
                                &hits.iter().map(|v| v.bounds).collect::<Vec<_>>(),
                                expected,
                                Some(ed.style.mosaic_style),
                            )?;
                            ed.set_message(
                                w,
                                if hits.is_empty() {
                                    "未找到可自动打码的内容，请自行核对。".into()
                                } else {
                                    format!("已打码 {} 处，请核对图片。", hits.len())
                                },
                            );
                        } else {
                            let (view, modal) = Modal::create(w.hwnd, "墨影 · 隐私预览", 710, 465)?;
                            app.panel(view, Review { modal, doc, hits }, true);
                        }
                        Ok(())
                    });
                    if let Err(e) = result {
                        platform::warn(w.hwnd, "隐私打码", &format!("{e:#}"))
                    }
                    w.repaint()
                });
            });
        });
        Ok(())
    }
}
struct RulesPanel {
    _modal: Modal,
    path: PathBuf,
    items: Vec<Rule>,
    offset: usize,
    selected: Option<usize>,
    notice: String,
    error: bool,
    shown: usize,
}
impl RulesPanel {
    fn act(&mut self, w: &mut Window, id: u32) -> Result<()> {
        match id {
            1 => {
                let name = w.controls.input(10).unwrap_or_default();
                let name = name.trim();
                ensure!(!name.is_empty(), "请先输入要遮盖的关键词。");
                ensure!(!self.items.iter().any(|r| r.name == name), "已有同名规则。");
                self.items = rules::merge(&self.items, vec![Rule::keyword(name)])?;
                self.offset = self.items.len().saturating_sub(self.shown);
                w.controls.set_text(10, "");
                self.notice = "已添加关键词，保存后生效。".into()
            }
            2 => {
                if let Some(i) = self.selected.take() {
                    if !self.items[i].builtin() {
                        self.items.remove(i);
                        self.notice = "已移除自定义规则，保存后生效。".into()
                    }
                }
            }
            3 => {
                if let Some(file) = shell::file(
                    w.hwnd,
                    false,
                    "导入打码规则",
                    "",
                    "json",
                    "打码规则|*.json;*.txt|JSON 规则|*.json|关键词列表|*.txt",
                )? {
                    let merged = rules::import(&file, &self.items)?;
                    let added = merged.len() - self.items.len();
                    let updated = self.items.iter().filter(|r| !merged.contains(r)).count();
                    self.notice = format!("新增 {added} 条，更新 {updated} 条同名规则。请核对后保存。");
                    self.items = merged;
                }
            }
            4 => {
                if let Some(file) = shell::file(
                    w.hwnd,
                    true,
                    "导出当前列表",
                    "墨影打码规则.json",
                    "json",
                    "JSON 规则|*.json",
                )? {
                    ensure!(
                        !file.as_os_str().eq_ignore_ascii_case(self.path.as_os_str()),
                        "要更新本机配置，请点「保存规则」。"
                    );
                    rules::save(&file, &self.items, false)?;
                    self.notice = "已导出当前列表，包含尚未保存的调整。".into()
                }
            }
            5 => w.close(),
            6 => {
                ensure!(self.items.iter().any(|r| r.enabled), "请至少启用一条打码规则。");
                rules::save(&self.path, &self.items, true)?;
                w.close()
            }
            100..=227 => {
                let i = (id - 100) as usize;
                if let Some(r) = self.items.get_mut(i) {
                    r.enabled ^= true;
                    self.selected = Some(i)
                }
            }
            300..=427 => {
                let i = (id - 300) as usize;
                if i < self.items.len() {
                    self.selected = Some(i)
                }
            }
            _ => {}
        }
        Ok(())
    }
}
impl Panel for RulesPanel {
    fn draw(&mut self, c: &Canvas, u: &mut Controls, app: &App) {
        c.clear(PAPER);
        let px = app.prefs.font;
        let (w, h) = (u.area.w, u.area.h);
        c.label(
            if self.notice.is_empty() {
                "勾选「一键打码」使用的规则。识别和匹配均在本机完成。"
            } else {
                &self.notice
            },
            Rect::new(17, 5, w - 34, 32),
            px - 1,
            if self.error {
                RED
            } else if self.notice.is_empty() {
                MUTED
            } else {
                0x158272
            },
        );
        c.round(Rect::new(16, 42, w - 32, h - 153), 5., WHITE);
        c.round_border(Rect::new(16, 42, w - 32, h - 153), 5., EDGE, 1.);
        c.label("启用规则", Rect::new(28, 44, 155, 30), px, INK);
        c.label("打码范围", Rect::new(210, 44, w - 248, 30), px, INK);
        c.fill(Rect::new(17, 75, w - 34, 1), DIVIDER);
        self.shown = ((h - 189).max(0) / 28) as usize;
        self.offset = self.offset.min(self.items.len().saturating_sub(self.shown));
        for (i, rule) in self.items.iter().enumerate().skip(self.offset).take(self.shown) {
            let y = 77 + (i - self.offset) as i32 * 28;
            let r = Rect::new(18, y, w - 36, 28);
            if self.selected == Some(i) || u.hot(r) {
                c.fill(r, HOVER)
            }
            c.round_border(Rect::new(28, y + 6, 16, 16), 3., EDGE, 1.);
            if rule.enabled {
                c.round(Rect::new(28, y + 6, 16, 16), 3., RED);
                c.icon(0xe73e, Rect::new(28, y + 6, 16, 16), 11, WHITE)
            }
            c.label(&rule.name, Rect::new(56, y, 144, 28), px - 1, INK);
            let hint = rule.hint();
            c.label(&hint, Rect::new(210, y, w - 240, 28), px - 1, MUTED);
            u.tip(300 + i as u32, r, &hint);
            u.hit(100 + i as u32, Rect::new(18, y, 33, 28));
        }
        if self.shown > 0 && self.items.len() > self.shown {
            let height = self.shown * 28;
            let n = self.items.len();
            c.round(
                Rect::new(
                    w - 25,
                    77 + (self.offset * height / n) as i32,
                    5,
                    (self.shown * height / n).max(9) as i32,
                ),
                2.,
                EDGE,
            );
        }
        c.label("关键词", Rect::new(16, h - 101, 62, 34), px, INK);
        u.edit(c, 10, Rect::new(80, h - 101, w - 267, 34), "", px, EditOptions::default());
        u.button(c, 1, Rect::new(w - 178, h - 101, 72, 34), "添加", px, false);
        let removable = self.selected.is_some_and(|i| !self.items[i].builtin());
        u.button(c, if removable { 2 } else { 0 }, Rect::new(w - 98, h - 101, 82, 34), "移除", px, false);
        for (id, label, x, width) in [
            (3, "导入…", 16, 80),
            (4, "导出…", 104, 80),
            (5, "取消", w - 208, 78),
            (6, "保存规则", w - 122, 106),
        ] {
            u.button(c, id, Rect::new(x, h - 48, width, 35), label, px, id == 6)
        }
        u.focus_ring(c)
    }
    fn event(&mut self, w: &mut Window, e: Event, _: &mut App) -> Result<()> {
        let id = match e.msg {
            WM_CLOSE => 5,
            win::ACTION => e.id(),
            win::EDIT_KEY => {
                if e.l as u16 == VK_RETURN {
                    1
                } else {
                    5
                }
            }
            WM_MOUSEWHEEL => {
                self.offset = self.offset.saturating_add_signed(-e.wheel() as isize / 40);
                0
            }
            WM_KEYDOWN => match e.w as u16 {
                VK_ESCAPE => 5,
                VK_DELETE => 2,
                VK_SPACE if self.selected.is_some() => 100 + self.selected.unwrap() as u32,
                VK_UP | VK_DOWN => {
                    let i = self
                        .selected
                        .unwrap_or(0)
                        .saturating_add_signed(if e.w == VK_UP as usize { -1 } else { 1 })
                        .min(self.items.len() - 1);
                    self.selected = Some(i);
                    self.offset = self.offset.min(i).max((i + 1).saturating_sub(self.shown));
                    0
                }
                _ => 0,
            },
            _ => return Ok(()),
        };
        self.error = false;
        if let Err(err) = self.act(w, id) {
            self.error = true;
            self.notice = err.to_string()
        }
        w.repaint();
        Ok(())
    }
}

struct Review {
    modal: Modal,
    doc: Document,
    hits: Vec<Candidate>,
}
impl Panel for Review {
    fn draw(&mut self, c: &Canvas, u: &mut Controls, app: &App) {
        c.clear(0x272a31);
        let (w, h) = (u.area.w, u.area.h - 70);
        let size = self.doc.size();
        let factor = (w as f32 / size.w as f32).min(h as f32 / size.h as f32);
        let shown = size.scaled(factor);
        let x = (w - shown.w) / 2;
        let y = (h - shown.h) / 2;
        c.transform(factor, x as _, y as _, || self.doc.draw(c, size, Preview::default()));
        for hit in &self.hits {
            let r = hit.bounds.scaled(factor).shift(x, y);
            c.fill(r, 0x80e75d32);
            c.border(r, 0xff7b41, 1.5);
        }
        c.fill(Rect::new(0, h, w, 70), PAPER);
        let mut labels = std::collections::BTreeMap::new();
        for hit in &self.hits {
            *labels.entry(&hit.name).or_insert(0) += 1
        }
        let message = if self.hits.is_empty() {
            "未找到符合样式的区域。请自行检查画面，以防漏检。".into()
        } else {
            let list = labels.iter().map(|(name, n)| format!("{name} {n} 处")).collect::<Vec<_>>().join("、");
            format!("{list}\n请核对框选位置，并检查未识别的信息。")
        };
        c.text(&message, Rect::new(14, h + 12, w - 258, 56), Font::body(app.prefs.font - 1).wrap(), MUTED);
        u.button(
            c,
            if self.hits.is_empty() { 0 } else { 1 },
            Rect::new(w - 235, h + 16, 138, 36),
            &format!("确认遮盖 {} 处", self.hits.len()),
            app.prefs.font,
            true,
        );
        u.button(c, 2, Rect::new(w - 87, h + 16, 75, 36), "取消", app.prefs.font, false)
    }
    fn event(&mut self, w: &mut Window, e: Event, app: &mut App) -> Result<()> {
        if e.msg == WM_CLOSE
            || e.msg == WM_KEYDOWN && e.w == VK_ESCAPE as usize
            || e.msg == win::ACTION && e.id() == 2
        {
            w.close()
        }
        if e.msg == win::ACTION && e.id() == 1 {
            app.with::<Editor, _>(self.modal.owner, |ed, window, _| {
                let d = ed.doc.as_mut().context("已关闭截图。")?;
                d.redact(&self.hits.iter().map(|v| v.bounds).collect::<Vec<_>>(), self.doc.revision, false)?;
                window.repaint();
                Ok::<_, anyhow::Error>(())
            })
            .context("截图已关闭。")??;
            w.close()
        }
        Ok(())
    }
}

#[cfg(feature = "qa")]
pub fn verify(app: &mut App, out: &std::path::Path, f: &Factory) -> Result<()> {
    use crate::{
        editor::{id::*, Frozen},
        qa::{click, drag, render, settle, until},
    };
    use std::fs;
    let sample = crate::qa::privacy_sample(f)?;
    let pos = Point::new(120, 180);
    let mut shot = platform::Pixels::new(1150, 700)?;
    shot.solid(shot.size(), 0xffedf0f3);
    shot.blit(&sample, sample.size(), pos);
    let mut w = Window::popup("隐私验收", shot.size(), false)?;
    w.physical = true;
    w.scale = 1.;
    let mut p = Editor::new(&app.prefs, capture::Mode::Screenshot, Some(Frozen::from_fixture(shot)), None);
    p.dpi = 1.;
    let h = app.register_panel(w, p);
    let draw = |a: &mut App| render::<Editor>(a, h, f, None).map(|_| ());
    let tap = |a: &mut App, id| -> Result<()> {
        click::<Editor>(a, h, id)?;
        draw(a)
    };
    drag(app, h, pos, pos.shift(sample.width(), sample.height()))?;
    draw(app)?;
    tap(app, EFFECT_DOWN)?;
    tap(app, RULES)?;
    let modal = app.panels.find::<RulesPanel>().context("未打开打码规则")?;
    render::<RulesPanel>(app, modal, f, Some(&out.join("rules.png")))?;
    click::<RulesPanel>(app, modal, 6)?;
    ensure!(
        app.rule_file().is_file() && rules::load(&app.rule_file())? == rules::defaults(),
        "没有写入原规则"
    );
    draw(app)?;
    tap(app, OPTIONS)?;
    tap(app, PRIVACY)?;
    until(app, "隐私预览", |a| a.panels.find::<Review>().is_some())?;
    let modal = app.panels.find::<Review>().unwrap();
    let found = &app.panels.get::<Review>(modal).unwrap().hits;
    ensure!(
        found.iter().any(|v| v.name == "手机号") && found.iter().any(|v| v.name == "邮箱"),
        "预览没有检出手机号或邮箱"
    );
    render::<Review>(app, modal, f, Some(&out.join("review.png")))?;
    click::<Review>(app, modal, 1)?;
    draw(app)?;
    let redacted = |a: &App| a.panels.get::<Editor>(h).unwrap().doc.as_ref().unwrap().redacted();
    ensure!(redacted(app), "预览未写入遮盖");
    tap(app, UNDO)?;
    ensure!(!redacted(app), "未能撤销隐私遮盖");
    let expected =
        |a: &App| a.panels.get::<Editor>(h).unwrap().doc.as_ref().unwrap().render(f, Frame::default());
    let ice = f.image(sample.size(), |c| {
        document::MosaicPaint::sample(settings::MosaicStyle::Ice, false).swatch(c, sample.size())
    })?;
    let automatic = |app: &mut App, preference| -> Result<_> {
        app.ocr_preference = preference;
        tap(app, EFFECT_DOWN)?;
        tap(app, AUTO_MASK)?;
        until(app, "自动打码", |a| a.panels.get::<Editor>(h).is_some_and(|e| e.cancel_ocr.is_none()))?;
        ensure!(redacted(app), "自动打码没有发现目标");
        draw(app)?;
        let masked = expected(app)?;
        let covered = |x, y| {
            let color = masked.color(x, y);
            match preference {
                ocr::Preference::Bundled => (0xfffcfbf9..0xffffffff).contains(&color),
                _ => color == ice.color(x, y),
            }
        };
        for p in [Point::new(189, 107), Point::new(532, 104), Point::new(88, 166)] {
            ensure!(covered(p.x, p.y), "漏遮 {p:?}")
        }
        // 验证首字仍可见，遮盖连续覆盖第二个字至末字，包含姓名中间的间隔号。
        for (first, rest) in [(41, 58..120), (169, 186..216), (265, 282..312), (361, 378..615)] {
            ensure!(masked.color(first, 228) == sample.color(first, 228), "误遮姓名首字 {first}");
            for x in rest {
                ensure!(covered(x, 228), "漏遮姓名 {preference:?} {x}");
            }
        }
        Ok(masked)
    };
    let bundled = automatic(app, ocr::Preference::Bundled)?;
    fs::write(out.join("bundled.png"), document::output::encode(&bundled)?)?;
    tap(app, UNDO)?;
    ensure!(expected(app)?.bytes() == sample.bytes(), "自动打码未整批撤销");
    tap(app, EFFECT)?;
    tap(app, MOSAIC_STYLES)?;
    tap(app, MOSAIC_CHOICE + settings::MosaicStyle::Ice.code() as u32)?;
    tap(app, EFFECT)?;
    let masked = automatic(app, ocr::Preference::Auto)?;
    tap(app, EFFECT_DOWN)?;
    tap(app, ERASER)?;
    let p = pos.shift(532, 104);
    drag(app, h, p, p)?;
    draw(app)?;
    let peeled = expected(app)?;
    ensure!(
        peeled.color(532, 104) == sample.color(532, 104) && peeled.color(88, 166) == masked.color(88, 166),
        "单项移除影响了其他打码"
    );
    tap(app, UNDO)?;
    ensure!(expected(app)?.bytes() == masked.bytes(), "撤销未恢复已移除的单项");
    render::<Editor>(app, h, f, Some(&out.join("mask.png")))?;
    click::<Editor>(app, h, DONE)?;
    settle(app)?;
    let clip = app.delivery.copied.first().context("打码后缺少剪贴板结果")?;
    let mut buffers = clip.formats();
    let png = buffers.next().unwrap().1;
    let dib = buffers.next().unwrap().1;
    ensure!(
        buffers.next().is_none() && platform::pixels::decode(png, 0)?.bytes() == masked.bytes(),
        "打码成图 PNG 异常"
    );
    ensure!(dib.len() == 40 + masked.bytes().len(), "DIB 大小不符");
    for (row, n) in dib[40..].chunks_exact(masked.stride() as usize).zip((0..masked.height()).rev()) {
        ensure!(row == masked.row(n), "位图打码不一致 {n}")
    }
    fs::write(out.join("redacted.png"), png)?;
    Ok(())
}
