use crate::{
    tess,
    worker::{self, Cancel, Worker},
};
use anyhow::{ensure, Context, Result};
pub use language::ocr::*;
use language::{Availability, Kind, Provider};
use platform::{Pixels, Rect};
use std::sync::OnceLock;
use windows::{
    Graphics::Imaging::{BitmapAlphaMode, BitmapPixelFormat, SoftwareBitmap},
    Media::Ocr::OcrEngine,
    Storage::Streams::DataWriter,
};

struct WindowsEngine {
    primary: OcrEngine,
    english: Option<OcrEngine>,
}
impl WindowsEngine {
    fn new() -> Result<Self> {
        let languages = OcrEngine::AvailableRecognizerLanguages()?;
        let mut zh = None;
        let mut en = None;
        let mut first = None;
        for i in 0..languages.Size()? {
            let lang = languages.GetAt(i)?;
            let tag = lang.LanguageTag()?.to_string().to_ascii_lowercase();
            if first.is_none() {
                first = Some(lang.clone())
            }
            if tag.starts_with("zh") && zh.is_none() {
                zh = OcrEngine::TryCreateFromLanguage(&lang).ok()
            }
            if tag.starts_with("en") && en.is_none() {
                en = OcrEngine::TryCreateFromLanguage(&lang).ok()
            }
        }
        let primary = zh
            .or_else(|| OcrEngine::TryCreateFromUserProfileLanguages().ok())
            .or_else(|| OcrEngine::TryCreateFromLanguage(&first?).ok())
            .context("无可用的 Windows OCR 语言。")?;
        Ok(Self { primary, english: en })
    }
    fn recognize(&self, image: &Pixels, opt: Options) -> Result<Recognition> {
        let mut lines = read_windows(&self.primary, image, 1.)?;
        let mut numbers = Vec::new();
        let review = opt.review
            && lines.iter().any(|l| l.text.is_ascii() && l.text.bytes().any(|v| v.is_ascii_alphabetic()));
        let mut sizes: Vec<_> = lines
            .iter()
            .flat_map(|l| l.words.iter())
            .filter(|w| w.text.bytes().filter(|b| b.is_ascii_alphabetic()).count() >= 2)
            .map(|w| w.bounds.h)
            .collect();
        sizes.sort_unstable();
        let median = sizes.get(sizes.len() / 2).copied().unwrap_or(0);
        let en = self.english.as_ref().unwrap_or(&self.primary);
        if review {
            let scale = if median >= 22 {
                let d = median as f32 / 17.;
                (1. / if d >= 2. { d.round() } else { d }).max(40. / image.height() as f32).min(1.)
            } else {
                1.
            };
            if let Ok(second) = read_windows(en, image, scale) {
                for l in &mut lines {
                    let bounds = l.bounds();
                    if l.text.is_ascii() {
                        if let Some(other) = second.iter().find(|other| {
                            let r = other.bounds();
                            bounds.intersect(r).h > 0
                                && (bounds.x - r.x).abs() < bounds.h.max(6)
                                && (bounds.right() - r.right()).abs() < bounds.h.max(6)
                                && equivalent(&l.text, &other.text)
                        }) {
                            l.text = other.text.clone()
                        }
                    }
                }
            }
        }
        if opt.numbers || review && image.height() > 2000 {
            if let Ok(second) = read_windows(en, image, 1.) {
                numbers = second
                    .into_iter()
                    .filter_map(|mut l| {
                        l.words.retain(|w| {
                            w.text
                                .bytes()
                                .all(|v| v.is_ascii_digit() || matches!(v, b'+' | b'-' | b'x' | b'X'))
                                && w.text.bytes().any(|v| v.is_ascii_digit())
                        });
                        l.text = display(&l.words);
                        (!l.words.is_empty()).then_some(l)
                    })
                    .collect()
            }
        }
        Ok(Recognition { lines, numbers, ..Default::default() })
    }
}
fn read_windows(engine: &OcrEngine, image: &Pixels, scale: f32) -> Result<Vec<Line>> {
    let max = OcrEngine::MaxImageDimension()?;
    let factor = scale.min(max as f32 / image.width().max(image.height()) as f32);
    let width = ((image.width() as f32 * factor) as i32).max(1);
    let height = ((image.height() as f32 * factor) as i32).max(1);
    let scaled;
    let data = if factor < 0.999 {
        scaled = ui_scale(image, width, height)?;
        &scaled
    } else {
        image
    };
    let writer = DataWriter::new()?;
    writer.WriteBytes(data.bytes())?;
    let bitmap = SoftwareBitmap::CreateCopyWithAlphaFromBuffer(
        &writer.DetachBuffer()?,
        BitmapPixelFormat::Bgra8,
        width,
        height,
        BitmapAlphaMode::Premultiplied,
    )?;
    let result = engine.RecognizeAsync(&bitmap)?.join()?;
    bitmap.Close()?;
    let angle = result.TextAngle().and_then(|v| v.Value()).unwrap_or(0.);
    let (sin, cos) = if angle.is_finite() { angle.to_radians().sin_cos() } else { (0., 1.) };
    let (cx, cy) = (width as f64 / 2., height as f64 / 2.);
    let lines = result.Lines()?;
    let mut all = vec![];
    for i in 0..lines.Size()? {
        let line = lines.GetAt(i)?;
        let words = line.Words()?;
        let mut items = Vec::new();
        for j in 0..words.Size()? {
            let word = words.GetAt(j)?;
            let b = word.BoundingRect()?;
            let text = word.Text()?.to_string();
            if text.trim().is_empty() {
                continue;
            }
            let (mut l, mut t, mut r, mut bottom) = (f64::MAX, f64::MAX, f64::MIN, f64::MIN);
            for x in [b.X, b.X + b.Width] {
                for y in [b.Y, b.Y + b.Height] {
                    let (dx, dy) = (x as f64 - cx, y as f64 - cy);
                    let x = (cx + dx * cos - dy * sin) * image.width() as f64 / width as f64;
                    let y = (cy + dx * sin + dy * cos) * image.height() as f64 / height as f64;
                    l = l.min(x);
                    r = r.max(x);
                    t = t.min(y);
                    bottom = bottom.max(y);
                }
            }
            let bounds = Rect::edges(l.floor() as _, t.floor() as _, r.ceil() as _, bottom.ceil() as _)
                .intersect(image.size());
            if !bounds.empty() {
                items.push(Word { text, bounds })
            }
        }
        if !items.is_empty() {
            let mut text = line.Text()?.to_string();
            if text == items.iter().map(|w| w.text.as_str()).collect::<Vec<_>>().join(" ") {
                text = display(&items)
            }
            all.push(Line { text, words: items })
        }
    }
    Ok(all)
}
fn ui_scale(img: &Pixels, w: i32, h: i32) -> Result<Pixels> {
    use windows::{core::Interface, Win32::Graphics::Imaging::*};
    unsafe {
        let f = platform::pixels::wic()?;
        let bitmap = f.CreateBitmapFromMemory(
            img.width() as _,
            img.height() as _,
            &GUID_WICPixelFormat32bppPBGRA,
            img.stride(),
            img.bytes(),
        )?;
        let scaler = f.CreateBitmapScaler()?;
        scaler.Initialize(&bitmap, w as _, h as _, WICBitmapInterpolationModeFant)?;
        platform::pixels::from_wic(&scaler.cast()?)
    }
}

impl Recognizer for WindowsEngine {
    fn info(&self) -> Provider {
        Provider { id: "windows.ocr", label: "Windows OCR", kind: Kind::System }
    }
    fn status(&self) -> Availability {
        Availability::Ready
    }
    fn read(&mut self, image: &Pixels, opt: Options) -> Result<Recognition> {
        self.recognize(image, opt)
    }
}
#[derive(Default)]
struct Bundled {
    local: Option<tess::Engine>,
    english: Option<tess::Engine>,
}
impl Recognizer for Bundled {
    fn info(&self) -> Provider {
        Provider { id: "tesseract", label: "Tesseract", kind: Kind::Local }
    }
    fn status(&self) -> Availability {
        if crate::native::folder().join("tesseract50.dll").is_file() {
            Availability::Ready
        } else {
            Availability::Unsupported
        }
    }
    fn read(&mut self, image: &Pixels, opt: Options) -> Result<Recognition> {
        if self.local.is_none() {
            self.local = Some(tess::Engine::new(false)?)
        }
        let mut lines = self.local.as_ref().unwrap().recognize(image)?;
        let mut numbers = Vec::new();
        for l in &mut lines {
            l.text = display(&l.words)
        }
        if opt.numbers || opt.review && lines.iter().any(|l| l.text.is_ascii()) {
            if self.english.is_none() {
                self.english = tess::Engine::new(true).ok()
            }
            if let Some(en) = &self.english {
                let mut other = en.recognize(image)?;
                for l in &mut other {
                    l.text = display(&l.words)
                }
                if opt.review && other.len() == lines.len() {
                    for (a, b) in lines.iter_mut().zip(&other) {
                        if a.text.is_ascii() && equivalent(&a.text, &b.text) {
                            a.text = b.text.clone()
                        }
                    }
                }
                if opt.numbers {
                    for mut l in other {
                        l.words.retain(|w| w.text.chars().all(|c| c.is_ascii_digit() || c == '-'));
                        if !l.words.is_empty() {
                            l.text = display(&l.words);
                            numbers.push(l)
                        }
                    }
                }
            }
        }
        Ok(Recognition { lines, numbers, ..Default::default() })
    }
}
pub const WORKER: &str = "--ocr-local";
pub fn serve() -> Result<()> {
    // 本机引擎通过相对路径打开语言包。子进程启动后固定到自身目录，不能依赖调用者的工作目录。
    std::env::set_current_dir(platform::exe_dir()).context("无法定位随附的 OCR 语言包。")?;
    let _apt = platform::Apartment::mta()?;
    let mut engines = Engines::default();
    if let Ok(system) = WindowsEngine::new() {
        engines.register(system)?
    }
    engines.register(Bundled::default())?;
    worker::serve(move |packet| {
        ensure!(packet.len() >= 9, "识别请求不完整。");
        let flags = packet[0];
        let preference = match flags & 12 {
            4 => Preference::Bundled,
            8 => Preference::System,
            _ => Preference::Auto,
        };
        let opt = Options { review: flags & 1 != 0, numbers: flags & 2 != 0, preference };
        let w = i32::from_le_bytes(packet[1..5].try_into().unwrap());
        let h = i32::from_le_bytes(packet[5..9].try_into().unwrap());
        ensure!(w > 0 && h > 0 && w.max(h) <= 4000, "识别分块尺寸无效。");
        let image = Pixels::from_bgra(w, h, packet[9..].to_vec())?;
        Ok(serde_json::to_vec(&engines.read(&image, opt)?)?)
    })
}
fn read_tile(image: &Pixels, opt: Options, cancel: &Cancel) -> Result<Recognition> {
    static OCR: OnceLock<Worker> = OnceLock::new();
    let mut packet = Vec::with_capacity(9 + image.bytes().len());
    packet.push(
        opt.review as u8
            | (opt.numbers as u8) << 1
            | match opt.preference {
                Preference::Bundled => 4,
                Preference::System => 8,
                Preference::Auto => 0,
            },
    );
    packet.extend_from_slice(&image.width().to_le_bytes());
    packet.extend_from_slice(&image.height().to_le_bytes());
    packet.extend_from_slice(image.bytes());
    for pixel in packet[9..].as_chunks_mut::<4>().0 {
        let white = 255 - pixel[3];
        if white != 0 {
            for b in &mut pixel[..3] {
                *b = b.saturating_add(white)
            }
            pixel[3] = 255;
        }
    }
    let response = OCR.get_or_init(|| Worker::start(WORKER, 45, 30)).call(packet, cancel)?;
    serde_json::from_slice(&response).context("本地 OCR 未提供有效的文字位置。")
}

pub fn recognize(image: &Pixels, opt: Options, cancel: &Cancel) -> Result<Recognition> {
    read_parts(
        read_tile,
        image.size(),
        |r| if r == image.size() { Ok(image.clone()) } else { image.crop(r) },
        opt,
        cancel,
    )
}
