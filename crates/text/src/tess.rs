//! 无应用包身份时也可离线使用的引擎。直接调用 Tesseract C API，不加载托管封装。
//! 接口来源 https://github.com/tesseract-ocr/tesseract/blob/5.2.0/include/tesseract/capi.h
use crate::{
    native,
    ocr::{Line, Word},
};
use anyhow::{ensure, Result};
use platform::{Pixels, Rect};
use std::ffi::{c_char, c_void, CStr};
type Handle = *mut c_void;
type Delete = unsafe extern "C" fn(Handle);
type Image = unsafe extern "C" fn(Handle, *const u8, i32, i32, i32, i32);
type PageMode = unsafe extern "C" fn(Handle, i32);
type Tsv = unsafe extern "C" fn(Handle, i32) -> *mut c_char;
type Free = unsafe extern "C" fn(*mut c_char);
pub struct Engine {
    api: Handle,
    drop_api: Delete,
    set_image: Image,
    mode: PageMode,
    dpi: PageMode,
    read: Tsv,
    free: Free,
    _lib: libloading::Library,
}
impl Engine {
    pub fn new(english: bool) -> Result<Self> {
        native::verify(true)?;
        let lib = native::load("tesseract50.dll")?;
        unsafe {
            let create = lib.get::<unsafe extern "C" fn() -> Handle>(b"TessBaseAPICreate")?;
            let init = *lib.get::<unsafe extern "C" fn(Handle, *const c_char, *const c_char) -> i32>(
                b"TessBaseAPIInit3",
            )?;
            let mute = *lib.get::<unsafe extern "C" fn(Handle, *const c_char, *const c_char) -> i32>(
                b"TessBaseAPISetVariable",
            )?;
            let delete = *lib.get::<Delete>(b"TessBaseAPIDelete")?;
            let set_image = *lib.get::<Image>(b"TessBaseAPISetImage")?;
            let mode = *lib.get::<PageMode>(b"TessBaseAPISetPageSegMode")?;
            let dpi = *lib.get::<PageMode>(b"TessBaseAPISetSourceResolution")?;
            let read = *lib.get::<Tsv>(b"TessBaseAPIGetTsvText")?;
            let free = *lib.get::<Free>(b"TessDeleteText")?;
            let api = create();
            ensure!(!api.is_null(), "无法创建本地 OCR 引擎。");
            let engine = Self { api, drop_api: delete, set_image, mode, dpi, read, free, _lib: lib };
            // 子进程的工作目录固定为应用目录，使采用窄字符文件名的原生库能在中文路径运行。
            let lang = if english { c"eng" } else { c"chi_sim" };
            ensure!(init(api, c"./native".as_ptr(), lang.as_ptr()) == 0, "无法加载随附的 OCR 语言数据。");
            mute(api, c"debug_file".as_ptr(), c"NUL".as_ptr());
            Ok(engine)
        }
    }
    pub fn recognize(&self, image: &Pixels) -> Result<Vec<Line>> {
        let gray: Vec<_> = image
            .bytes()
            .as_chunks::<4>()
            .0
            .iter()
            .map(|p| {
                let lum = (p[0] as u32 * 29 + p[1] as u32 * 150 + p[2] as u32 * 77 + 128) >> 8;
                (lum + 255 - p[3] as u32).min(255) as u8
            })
            .collect();
        let mut lines = Vec::<Line>::new();
        unsafe {
            (self.mode)(self.api, if image.height() < 75 { 7 } else { 6 });
            (self.set_image)(self.api, gray.as_ptr(), image.width(), image.height(), 1, image.width());
            (self.dpi)(self.api, 144);
            let result = (self.read)(self.api, 0);
            ensure!(!result.is_null(), "本地 OCR 识别失败。");
            let tsv = CStr::from_ptr(result).to_string_lossy().into_owned();
            (self.free)(result);
            let mut previous = None;
            for row in tsv.lines() {
                let fields: Vec<_> = row.splitn(12, '\t').collect();
                if fields.len() != 12 || fields[0] != "5" || fields[11].trim().is_empty() {
                    continue;
                }
                let id = (fields[2], fields[3], fields[4]);
                let bounds =
                    Rect::new(fields[6].parse()?, fields[7].parse()?, fields[8].parse()?, fields[9].parse()?)
                        .intersect(image.size());
                if bounds.empty() {
                    continue;
                }
                if previous != Some(id) {
                    lines.push(Line::default());
                    previous = Some(id)
                }
                lines.last_mut().unwrap().words.push(Word { text: fields[11].trim().to_owned(), bounds })
            }
        }
        for row in &mut lines {
            refine_han(&mut row.words, &gray, image.size())
        }
        Ok(lines)
    }
}
impl Drop for Engine {
    fn drop(&mut self) {
        unsafe { (self.drop_api)(self.api) }
    }
}

/// 部分 LSTM 模型会把连续两个汉字的墨迹都分给首个字，后一个框则完全落在空白处。
/// 只纠正明显重叠或过宽的中文连续段，保持英文、数字和原本独立的列不变。
fn refine_han(words: &mut [Word], gray: &[u8], size: Rect) {
    let han = |w: &Word| w.text.chars().all(|c| ('\u{3400}'..='\u{9fff}').contains(&c));
    let mut start = 0;
    while start < words.len() {
        if !han(&words[start]) {
            start += 1;
            continue;
        }
        let mut end = start + 1;
        while end < words.len()
            && han(&words[end])
            && words[end].bounds.x - words[end - 1].bounds.right() < words[end].bounds.h / 2
        {
            end += 1
        }
        let run = &mut words[start..end];
        start = end;
        if run.len() < 2 {
            continue;
        }
        let b = run.iter().map(|w| w.bounds).fold(Rect::default(), Rect::union).intersect(size);
        if b.h < 8 || b.w < 10 {
            continue;
        }
        let count: usize = run.iter().map(|w| w.text.chars().count()).sum();
        let average = b.w as f32 / count as f32;
        if !run.windows(2).any(|w| w[0].bounds.right() - w[1].bounds.x >= 3)
            && run.iter().all(|w| {
                let width = w.bounds.w as f32 / w.text.chars().count() as f32;
                (0.68 * average..=average * 1.38).contains(&width)
            })
        {
            continue;
        }
        let ink = |x: &i32| {
            let (mut low, mut high) = (255, 0);
            for y in (b.y - 2).max(0)..(b.bottom() + 2).min(size.h) {
                let v = gray[(y * size.w + *x) as usize];
                low = low.min(v);
                high = high.max(v);
            }
            high - low > 55
        };
        let Some(left) = (b.x..b.right()).find(ink) else { continue };
        let right = (b.x..b.right()).rfind(ink).unwrap() + 1;
        let advance = (right - left) as f32 / count as f32;
        if !(0.50 * b.h as f32..=1.6 * b.h as f32).contains(&advance) {
            continue;
        }
        let mut n = 0;
        for word in run {
            let x = left + (advance * n as f32).floor() as i32;
            n += word.text.chars().count();
            let stop = left + (advance * n as f32).ceil() as i32;
            word.bounds = Rect::edges(x, word.bounds.y, stop, word.bounds.bottom());
        }
    }
}
