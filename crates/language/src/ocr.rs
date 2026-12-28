use crate::cancel::{self, Cancel};
use anyhow::{bail, ensure, Result};
use bitmap::{Pixels, Rect};
use serde::{Deserialize, Serialize};

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct Word {
    pub text: String,
    pub bounds: Rect,
}
#[derive(Clone, Debug, Default, Serialize, Deserialize)]
pub struct Line {
    pub text: String,
    pub words: Vec<Word>,
}
impl Line {
    pub fn bounds(&self) -> Rect {
        self.words.iter().map(|w| w.bounds).fold(Rect::default(), Rect::union)
    }
}
#[derive(Clone, Debug, Default, Serialize, Deserialize)]
pub struct Recognition {
    pub lines: Vec<Line>,
    pub numbers: Vec<Line>,
    pub provider: String,
}
impl Recognition {
    pub fn text(&self) -> String {
        self.lines.iter().map(|l| clean(&l.text)).filter(|s| !s.is_empty()).collect::<Vec<_>>().join("\r\n")
    }
}
#[derive(Clone, Copy, Default)]
pub struct Options {
    pub review: bool,
    pub numbers: bool,
    pub preference: Preference,
}
fn chinese(c: char) -> bool {
    matches!(c, '\u{3400}'..='\u{9fff}' | '，' | '。' | '！' | '？' | '、' | '；' | '：')
}
fn clean(s: &str) -> String {
    let mut out = String::new();
    let mut spaces = String::new();
    let mut prior = false;
    for ch in s.trim().chars() {
        if ch == ' ' {
            spaces.push(ch);
            continue;
        }
        if !prior || !chinese(ch) {
            out.push_str(&spaces)
        }
        spaces.clear();
        out.push(ch);
        prior = chinese(ch);
    }
    out
}
fn needs_space(a: &Word, b: &Word) -> bool {
    let gap = b.bounds.x - a.bounds.right();
    let adjacent = a.text.ends_with(|c: char| c.is_ascii_alphabetic())
        && b.text.starts_with(|c: char| c.is_ascii_alphabetic());
    let standalone = |s: &str| matches!(s, "a" | "A" | "I");
    !((a.text.len() == 1 || b.text.len() == 1)
        && adjacent
        && !standalone(&a.text)
        && !standalone(&b.text)
        && gap >= 0
        && gap * 100 < a.bounds.h.max(b.bounds.h) * 23)
}
pub fn display(words: &[Word]) -> String {
    let mut out = String::new();
    for (i, word) in words.iter().enumerate() {
        if i > 0 && needs_space(&words[i - 1], word) {
            out.push(' ')
        }
        out.push_str(&word.text)
    }
    clean(&out)
}
pub fn equivalent(a: &str, b: &str) -> bool {
    if a == b {
        return true;
    }
    let plain = |s: &str| s.chars().filter(|v| !v.is_whitespace()).collect::<String>();
    let first = plain(a);
    let next = plain(b);
    if first.len() != next.len() || !first.is_ascii() || !next.is_ascii() {
        return false;
    }
    let join = a.split_whitespace().count() > b.split_whitespace().count();
    let bytes = first.as_bytes();
    bytes.iter().zip(next.as_bytes()).enumerate().all(|(i, (&x, &y))| {
        x == y
            || i != 0
                && i + 1 < bytes.len()
                && bytes[i - 1].is_ascii_alphabetic()
                && bytes[i + 1].is_ascii_lowercase()
                && (x == b'I' && y == b'l' || join && (x == b'0' || x == b'O') && y == b'o')
    })
}
/// 读取区保留上下文，按词框中心所属的正文区去重。相邻的同文表格行不按字符串合并。
pub fn tiles(size: Rect) -> Vec<(Rect, Rect)> {
    let w = if size.w > 4000 { 3000 } else { size.w };
    let h = if size.h > 4000 { 3600 } else { size.h };
    let mut out = vec![];
    if size.empty() {
        return out;
    }
    for y in (0..size.h).step_by(h as usize) {
        for x in (0..size.w).step_by(w as usize) {
            let core = Rect::new(x, y, w, h).intersect(size);
            let read = Rect::new(x - 500, y - 160, w + 1000, h + 320).intersect(size);
            out.push((core, read))
        }
    }
    out
}
fn collect(parts: &mut Vec<(i32, Line)>, lines: Vec<Line>, core: Rect, read: Rect) {
    for mut l in lines {
        let old = l.words.len();
        for w in &mut l.words {
            w.bounds = w.bounds.shift(read.x, read.y)
        }
        l.words.retain(|w| core.contains(w.bounds.center()));
        if l.words.is_empty() {
            continue;
        }
        if old != l.words.len() {
            l.text = display(&l.words)
        }
        parts.push((core.x, l))
    }
}
fn merge(mut parts: Vec<(i32, Line)>) -> Vec<Line> {
    parts.sort_by_key(|(_, l)| {
        let b = l.bounds();
        (b.y, b.x)
    });
    let mut rows: Vec<(i32, Line)> = Vec::new();
    for (col, line) in parts {
        let b = line.bounds();
        if let Some((old_col, prev)) = rows.iter_mut().rev().take(64).find(|(x, p)| {
            let a = p.bounds();
            (a.y + a.bottom() - b.y - b.bottom()).abs() <= a.h.max(b.h)
                && (*x != col || p.text == line.text && !a.intersect(b).empty())
        }) {
            if prev.text == line.text && !prev.bounds().intersect(b).empty() {
                continue;
            }
            prev.words.extend(line.words);
            prev.words.sort_by_key(|w| w.bounds.x);
            prev.text = display(&prev.words);
            *old_col = col;
        } else {
            rows.push((col, line))
        }
    }
    rows.into_iter().map(|(_, l)| l).collect()
}

pub fn read_parts(
    mut read_tile: impl FnMut(&Pixels, Options, &Cancel) -> Result<Recognition>,
    size: Rect,
    mut get: impl FnMut(Rect) -> Result<Pixels>,
    opt: Options,
    cancel: &Cancel,
) -> Result<Recognition> {
    let mut parts = Vec::new();
    let mut extra = Vec::new();
    let mut provider = String::new();
    for (core, read) in tiles(size) {
        cancel::check(cancel)?;
        let data = read_tile(&get(read)?, opt, cancel)?;
        if provider.is_empty() {
            provider = data.provider.clone()
        } else if provider != data.provider {
            provider = "本地组合识别".into()
        }
        collect(&mut parts, data.lines, core, read);
        collect(&mut extra, data.numbers, core, read);
    }
    cancel::check(cancel)?;
    Ok(Recognition { lines: merge(parts), numbers: merge(extra), provider })
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn tiling() {
        for size in [Rect::size(720, 16000), Rect::size(31000, 480), Rect::size(5000, 5000)] {
            let parts = tiles(size);
            assert_eq!(parts.iter().map(|p| p.0.w * p.0.h).sum::<i32>(), size.w * size.h);
            assert!(parts.iter().all(|(c, r)| r.w.max(r.h) <= 4000 && r.encloses(*c)))
        }
    }
    #[test]
    fn language_review() {
        assert!(equivalent("HeIlo", "Hello"));
        assert!(!equivalent("1350", "135O"));
        assert_eq!(clean("签 约 地 点  Room 302"), "签约地点  Room 302")
    }
}

use crate::{Availability, Kind, Provider};

/// 输入为提前旋正的 BGRA 图，识别结果相对本次输入。长图拼接统一在共享层处理。
pub trait Recognizer {
    fn info(&self) -> Provider;
    fn status(&self) -> Availability;
    fn read(&mut self, image: &Pixels, options: Options) -> Result<Recognition>;
}

#[derive(Default)]
pub struct Engines {
    providers: Vec<Box<dyn Recognizer>>,
}
impl Engines {
    pub fn register(&mut self, engine: impl Recognizer + 'static) -> Result<()> {
        let info = engine.info();
        ensure!(info.kind != Kind::Online, "本地取字和隐私打码不允许上传图片。");
        ensure!(
            !info.id.is_empty() && !self.providers.iter().any(|e| e.info().id == info.id),
            "识别引擎标识无效或重复。"
        );
        self.providers.push(Box::new(engine));
        self.providers.sort_by_key(|v| v.info().kind != Kind::System);
        Ok(())
    }
    pub fn available(&self) -> impl Iterator<Item = (Provider, Availability)> + '_ {
        self.providers.iter().map(|e| (e.info(), e.status()))
    }
    pub fn read(&mut self, image: &Pixels, options: Options) -> Result<Recognition> {
        let mut error = None;
        let mut blank = None;
        for provider in &mut self.providers {
            let info = provider.info();
            if !options.preference.accept(info.kind) || provider.status() != Availability::Ready {
                continue;
            }
            match provider.read(image, options) {
                Ok(mut result) => {
                    result.provider = info.label.to_owned();
                    if result
                        .lines
                        .iter()
                        .chain(&result.numbers)
                        .flat_map(|l| &l.words)
                        .any(|w| w.bounds.empty() || !image.size().encloses(w.bounds))
                    {
                        error = Some(anyhow::anyhow!("识别词框超出原图范围。"));
                        continue;
                    }
                    if result.lines.iter().any(|l| !l.words.is_empty()) {
                        return Ok(result);
                    }
                    blank = Some(result);
                }
                Err(e) => error = Some(e),
            }
        }
        if let Some(result) = blank {
            return Ok(result);
        }
        if let Some(err) = error {
            return Err(err);
        }
        bail!("选择的本机识别引擎不可用，请检查系统语言支持或随包组件。")
    }
}
#[derive(Default, Clone, Copy, Debug, PartialEq, Eq)]
pub enum Preference {
    #[default]
    Auto,
    System,
    Bundled,
}
impl Preference {
    fn accept(self, k: Kind) -> bool {
        match self {
            Self::Auto => matches!(k, Kind::System | Kind::Local),
            Self::System => k == Kind::System,
            Self::Bundled => k == Kind::Local,
        }
    }
}

/// 将以左下为原点的标准化矩形转换为原图像素。适配器在映射前先处理图像方向。
pub fn from_normalized_bottom_left(size: Rect, x: f64, y: f64, w: f64, h: f64) -> Option<Rect> {
    if size.empty() || ![x, y, w, h].iter().all(|v| v.is_finite()) || w <= 0. || h <= 0. {
        return None;
    }
    let left = (x.clamp(0., 1.) * size.w as f64 + 1e-8).floor() as i32;
    let top = ((1. - y - h).clamp(0., 1.) * size.h as f64 + 1e-8).floor() as i32;
    let right = ((x + w).clamp(0., 1.) * size.w as f64 - 1e-8).ceil() as i32;
    let bottom = ((1. - y).clamp(0., 1.) * size.h as f64 - 1e-8).ceil() as i32;
    let b = Rect::edges(left, top, right, bottom).shift(size.x, size.y);
    (!b.empty()).then_some(b)
}

#[cfg(test)]
mod contracts {
    use super::*;
    struct Fake(&'static str, Kind, Availability, bool);
    impl Recognizer for Fake {
        fn info(&self) -> Provider {
            Provider { id: self.0, label: self.0, kind: self.1 }
        }
        fn status(&self) -> Availability {
            self.2
        }
        fn read(&mut self, image: &Pixels, _: Options) -> Result<Recognition> {
            ensure!(self.3, "本地组件不可用");
            Ok(Recognition {
                lines: vec![Line {
                    text: "abc".into(),
                    words: vec![Word { text: "abc".into(), bounds: image.size() }],
                }],
                ..Default::default()
            })
        }
    }
    #[test]
    fn platform_independent_routing() {
        let mut set = Engines::default();
        let img = Pixels::new(100, 60).unwrap();
        set.register(Fake("fallback", Kind::Local, Availability::Ready, true)).unwrap();
        set.register(Fake("native", Kind::System, Availability::Ready, true)).unwrap();
        assert!(set.register(Fake("net", Kind::Online, Availability::Ready, true)).is_err());
        assert_eq!(set.read(&img, Options::default()).unwrap().provider, "native");
        assert_eq!(
            set.read(&img, Options { preference: Preference::Bundled, ..Default::default() })
                .unwrap()
                .provider,
            "fallback"
        );
        let mut set = Engines::default();
        set.register(Fake("native", Kind::System, Availability::Unsupported, false)).unwrap();
        set.register(Fake("fallback", Kind::Local, Availability::Ready, true)).unwrap();
        assert_eq!(set.read(&img, Options::default()).unwrap().provider, "fallback");
        assert!(set.read(&img, Options { preference: Preference::System, ..Default::default() }).is_err());
    }
    #[test]
    fn vision_coordinates() {
        assert_eq!(
            from_normalized_bottom_left(Rect::size(1200, 800), 0.1, 0.7, 0.2, 0.1),
            Some(Rect::new(120, 160, 240, 80))
        );
        assert_eq!(
            from_normalized_bottom_left(Rect::size(100, 100), -0.2, 0.95, 0.25, 0.2),
            Some(Rect::new(0, 0, 5, 5))
        );
        assert_eq!(from_normalized_bottom_left(Rect::size(100, 100), f64::NAN, 0., 1., 1.), None)
    }
}
