use crate::{Pixels, Point, Rect};
use anyhow::{Context, Result};
use std::{cell::RefCell, collections::HashMap, sync::Weak};
use windows::{
    core::{w, Interface, PCWSTR},
    Win32::{
        Foundation::HWND,
        Graphics::{
            Direct2D::{Common::*, *},
            DirectWrite::*,
            Dxgi::Common::DXGI_FORMAT_B8G8R8A8_UNORM,
            Imaging::*,
        },
    },
};
use windows_numerics::{Matrix3x2, Vector2};

fn rgba(rgb: u32) -> D2D1_COLOR_F {
    let c = |shift: u32| ((rgb >> shift) & 255) as f32 / 255.;
    D2D1_COLOR_F { r: c(16), g: c(8), b: c(0), a: if rgb < 0x1000000 { 1. } else { c(24) } }
}
fn frect(r: Rect) -> D2D_RECT_F {
    D2D_RECT_F { left: r.x as f32, top: r.y as f32, right: r.right() as f32, bottom: r.bottom() as f32 }
}
fn pt(x: f32, y: f32) -> Vector2 {
    Vector2 { X: x, Y: y }
}
fn format() -> D2D1_PIXEL_FORMAT {
    D2D1_PIXEL_FORMAT { format: DXGI_FORMAT_B8G8R8A8_UNORM, alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED }
}
fn properties() -> D2D1_RENDER_TARGET_PROPERTIES {
    D2D1_RENDER_TARGET_PROPERTIES {
        r#type: D2D1_RENDER_TARGET_TYPE_DEFAULT,
        pixelFormat: format(),
        dpiX: 96.,
        dpiY: 96.,
        usage: D2D1_RENDER_TARGET_USAGE_NONE,
        minLevel: D2D1_FEATURE_LEVEL_DEFAULT,
    }
}

#[derive(Debug, Clone, Copy, Hash, PartialEq, Eq)]
pub enum Align {
    Left,
    Center,
    Right,
}
#[derive(Debug, Clone, Copy, Hash, PartialEq, Eq)]
pub struct Font {
    pub size: i32,
    pub bold: bool,
    pub align: Align,
    pub family: &'static str,
    pub wrap: bool,
}
impl Font {
    pub fn body(size: i32) -> Self {
        Self { size, bold: false, align: Align::Left, family: "Microsoft YaHei UI", wrap: false }
    }
    pub fn bold(mut self) -> Self {
        self.bold = true;
        self
    }
    pub fn center(mut self) -> Self {
        self.align = Align::Center;
        self
    }
    pub fn right(mut self) -> Self {
        self.align = Align::Right;
        self
    }
    pub fn family(mut self, f: &'static str) -> Self {
        self.family = f;
        self
    }
    pub fn wrap(mut self) -> Self {
        self.wrap = true;
        self
    }
}

#[derive(Clone)]
pub struct Factory {
    d2d: ID2D1Factory,
    dwrite: IDWriteFactory,
    symbol: &'static str,
}
impl Factory {
    pub fn new() -> Result<Self> {
        unsafe {
            let d2d = D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, None)?;
            let dwrite: IDWriteFactory = DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED)?;
            let mut fonts = None;
            dwrite.GetSystemFontCollection(&mut fonts, false)?;
            let mut found = windows::core::BOOL::default();
            if let Some(fonts) = fonts {
                let _ = fonts.FindFamilyName(w!("Segoe Fluent Icons"), &mut 0, &mut found);
            }
            let symbol = if found.as_bool() { "Segoe Fluent Icons" } else { "Segoe MDL2 Assets" };
            Ok(Self { d2d, dwrite, symbol })
        }
    }
    /// 预览、导出及自动验收使用同一批绘制指令；软件目标与窗口资源相互独立。
    pub fn image(&self, size: Rect, draw: impl FnOnce(&Canvas)) -> Result<Pixels> {
        anyhow::ensure!(!size.empty(), "无法绘制空图像");
        unsafe {
            let bitmap = platform::pixels::wic()?.CreateBitmap(
                size.w as _,
                size.h as _,
                &GUID_WICPixelFormat32bppPBGRA,
                WICBitmapCacheOnLoad,
            )?;
            let mut props = properties();
            props.r#type = D2D1_RENDER_TARGET_TYPE_SOFTWARE;
            let target = self.d2d.CreateWicBitmapRenderTarget(&bitmap, &props)?;
            let canvas = Canvas::new(self, target)?;
            canvas.begin();
            canvas.target.Clear(None);
            draw(&canvas);
            canvas.end()?;
            drop(canvas);
            platform::pixels::from_wic(&bitmap.cast()?)
        }
    }
    pub fn surface(
        &self,
        window: windows_sys::Win32::Foundation::HWND,
        w: i32,
        h: i32,
        software: bool,
    ) -> Result<Surface> {
        unsafe {
            let hwnd = HWND(window);
            let mut props = properties();
            props.pixelFormat.alphaMode = D2D1_ALPHA_MODE_IGNORE;
            if software {
                props.r#type = D2D1_RENDER_TARGET_TYPE_SOFTWARE;
            }
            let size = D2D_SIZE_U { width: w.max(1) as _, height: h.max(1) as _ };
            let rt = self.d2d.CreateHwndRenderTarget(
                &props,
                &D2D1_HWND_RENDER_TARGET_PROPERTIES {
                    hwnd,
                    pixelSize: size,
                    presentOptions: D2D1_PRESENT_OPTIONS_IMMEDIATELY,
                },
            )?;
            let canvas = Canvas::new(self, rt.cast()?)?;
            Ok(Surface { rt, canvas, size })
        }
    }
}

pub struct Surface {
    rt: ID2D1HwndRenderTarget,
    canvas: Canvas,
    size: D2D_SIZE_U,
}
impl Surface {
    pub fn paint(&mut self, w: i32, h: i32, draw: impl FnOnce(&Canvas)) -> Result<()> {
        if w <= 0 || h <= 0 {
            return Ok(());
        }
        let size = D2D_SIZE_U { width: w as _, height: h as _ };
        if self.size != size {
            unsafe { self.rt.Resize(&size)? }
            self.size = size;
        }
        self.canvas.begin();
        draw(&self.canvas);
        self.canvas.end()
    }
}
struct Tile {
    src: Weak<Vec<u8>>,
    bitmap: ID2D1Bitmap,
    frame: u64,
}
type TileKey = (usize, i32, i32);
pub struct Canvas {
    d2d: ID2D1Factory,
    symbol: &'static str,
    target: ID2D1RenderTarget,
    brush: ID2D1SolidColorBrush,
    dwrite: IDWriteFactory,
    formats: RefCell<HashMap<Font, IDWriteTextFormat>>,
    tiles: RefCell<HashMap<TileKey, Tile>>,
    mosaic_brushes: RefCell<HashMap<*const crate::MosaicTile, ID2D1BitmapBrush>>,
    frame: std::cell::Cell<u64>,
    error: RefCell<Option<windows::core::Error>>,
}
impl Canvas {
    fn new(factory: &Factory, target: ID2D1RenderTarget) -> Result<Self> {
        unsafe {
            target.SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
            let brush = target.CreateSolidColorBrush(&rgba(0), None)?;
            Ok(Self {
                d2d: factory.d2d.clone(),
                symbol: factory.symbol,
                target,
                brush,
                dwrite: factory.dwrite.clone(),
                formats: Default::default(),
                tiles: Default::default(),
                mosaic_brushes: Default::default(),
                frame: Default::default(),
                error: Default::default(),
            })
        }
    }
    fn begin(&self) {
        self.frame.set(self.frame.get() + 1);
        self.error.borrow_mut().take();
        unsafe {
            self.target.BeginDraw();
            self.target.SetTransform(&Matrix3x2::identity());
        }
    }
    fn end(&self) -> Result<()> {
        self.tiles
            .borrow_mut()
            .retain(|_, tile| tile.frame == self.frame.get() && tile.src.strong_count() > 0);
        unsafe { self.target.EndDraw(None, None).context("绘制画面失败")? }
        if let Some(err) = self.error.borrow_mut().take() {
            return Err(err.into());
        }
        Ok(())
    }
    pub fn clear(&self, c: u32) {
        unsafe { self.target.Clear(Some(&rgba(c))) }
    }
    fn brush(&self, c: u32) -> &ID2D1SolidColorBrush {
        unsafe { self.brush.SetColor(&rgba(c)) };
        &self.brush
    }
    pub fn fill(&self, r: Rect, c: u32) {
        if !r.empty() {
            unsafe { self.target.FillRectangle(&frect(r), self.brush(c)) }
        }
    }
    pub fn border(&self, r: Rect, c: u32, width: f32) {
        if !r.empty() {
            let mut rr = frect(r);
            let h = width / 2.;
            rr.left += h;
            rr.top += h;
            rr.right -= h;
            rr.bottom -= h;
            unsafe { self.target.DrawRectangle(&rr, self.brush(c), width, None) }
        }
    }
    pub fn round(&self, r: Rect, radius: f32, c: u32) {
        if !r.empty() {
            let rr = D2D1_ROUNDED_RECT { rect: frect(r), radiusX: radius, radiusY: radius };
            unsafe { self.target.FillRoundedRectangle(&rr, self.brush(c)) }
        }
    }
    pub fn round_border(&self, r: Rect, radius: f32, c: u32, width: f32) {
        if !r.empty() {
            let mut rect = frect(r);
            let h = width / 2.;
            rect.left += h;
            rect.top += h;
            rect.right -= h;
            rect.bottom -= h;
            let rr = D2D1_ROUNDED_RECT { rect, radiusX: radius, radiusY: radius };
            unsafe { self.target.DrawRoundedRectangle(&rr, self.brush(c), width, None) }
        }
    }
    pub fn oval(&self, r: Rect, c: u32, width: f32) {
        let (radius_x, radius_y) = (r.w as f32 / 2., r.h as f32 / 2.);
        let e = D2D1_ELLIPSE {
            point: pt(r.x as f32 + radius_x, r.y as f32 + radius_y),
            radiusX: radius_x,
            radiusY: radius_y,
        };
        unsafe {
            if width <= 0. {
                self.target.FillEllipse(&e, self.brush(c))
            } else {
                self.target.DrawEllipse(&e, self.brush(c), width, None)
            }
        }
    }
    pub fn dot(&self, x: f32, y: f32, r: f32, c: u32) {
        let e = D2D1_ELLIPSE { point: pt(x, y), radiusX: r, radiusY: r };
        unsafe { self.target.FillEllipse(&e, self.brush(c)) }
    }
    pub fn line(&self, a: Point, b: Point, c: u32, width: f32) {
        self.linef(a.x as _, a.y as _, b.x as _, b.y as _, c, width)
    }
    pub fn linef(&self, x: f32, y: f32, x2: f32, y2: f32, c: u32, width: f32) {
        unsafe { self.target.DrawLine(pt(x, y), pt(x2, y2), self.brush(c), width, None) }
    }
    pub fn polyline(&self, points: &[Point], c: u32, width: f32) {
        for pair in points.windows(2) {
            self.line(pair[0], pair[1], c, width)
        }
        for p in points {
            self.dot(p.x as _, p.y as _, width / 2., c)
        }
    }
    pub fn clip<T>(&self, area: Rect, f: impl FnOnce() -> T) -> T {
        unsafe {
            self.target.PushAxisAlignedClip(&frect(area), D2D1_ANTIALIAS_MODE_ALIASED);
        }
        let result = f();
        unsafe {
            self.target.PopAxisAlignedClip();
        }
        result
    }
    pub fn transform<T>(&self, scale: f32, x: f32, y: f32, f: impl FnOnce() -> T) -> T {
        self.matrix(Matrix3x2 { M11: scale, M22: scale, M31: x, M32: y, ..Default::default() }, f)
    }
    pub fn rotate<T>(&self, deg: f32, x: f32, y: f32, f: impl FnOnce() -> T) -> T {
        let (a, b) = deg.to_radians().sin_cos();
        self.matrix(
            Matrix3x2 { M11: b, M12: a, M21: -a, M22: b, M31: x - x * b + y * a, M32: y - y * b - x * a },
            f,
        )
    }
    fn matrix<T>(&self, m: Matrix3x2, f: impl FnOnce() -> T) -> T {
        unsafe {
            let mut old = Matrix3x2::identity();
            self.target.GetTransform(&mut old);
            self.target.SetTransform(&(m * old));
            let v = f();
            self.target.SetTransform(&old);
            v
        }
    }

    fn font(&self, spec: Font) -> windows::core::Result<IDWriteTextFormat> {
        if let Some(fmt) = self.formats.borrow().get(&spec) {
            return Ok(fmt.clone());
        }
        unsafe {
            let family = platform::wide(spec.family);
            let fmt = self.dwrite.CreateTextFormat(
                PCWSTR(family.as_ptr()),
                None,
                if spec.bold { DWRITE_FONT_WEIGHT_BOLD } else { DWRITE_FONT_WEIGHT_NORMAL },
                DWRITE_FONT_STYLE_NORMAL,
                DWRITE_FONT_STRETCH_NORMAL,
                spec.size.max(1) as f32,
                w!("zh-CN"),
            )?;
            fmt.SetTextAlignment(match spec.align {
                Align::Left => DWRITE_TEXT_ALIGNMENT_LEADING,
                Align::Center => DWRITE_TEXT_ALIGNMENT_CENTER,
                Align::Right => DWRITE_TEXT_ALIGNMENT_TRAILING,
            })?;
            if !spec.wrap {
                fmt.SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP)?;
                fmt.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER)?;
                let sign = self.dwrite.CreateEllipsisTrimmingSign(&fmt)?;
                fmt.SetTrimming(
                    &DWRITE_TRIMMING {
                        granularity: DWRITE_TRIMMING_GRANULARITY_CHARACTER,
                        delimiter: 0,
                        delimiterCount: 0,
                    },
                    &sign,
                )?;
            }
            self.formats.borrow_mut().insert(spec, fmt.clone());
            Ok(fmt)
        }
    }
    pub fn factory(&self) -> Factory {
        Factory { d2d: self.d2d.clone(), dwrite: self.dwrite.clone(), symbol: self.symbol }
    }
    /// 文字选择位置沿用原生编辑框的 UTF-16 偏移，并使用导出时的 DirectWrite 布局。
    pub fn selection(&self, value: &str, font: Font, range: std::ops::Range<u32>, origin: Point) {
        if range.is_empty() {
            return;
        }
        let Ok(format) = self.font(font) else { return };
        unsafe {
            let Ok(layout) = self.dwrite.CreateTextLayout(
                &value.encode_utf16().collect::<Vec<_>>(),
                &format,
                65535.,
                65535.,
            ) else {
                return;
            };
            let mut n = 0;
            let _ = layout.HitTestTextRange(
                range.start,
                range.end - range.start,
                origin.x as _,
                origin.y as _,
                None,
                &mut n,
            );
            if n == 0 || n > 8192 {
                return;
            }
            let mut boxes = vec![DWRITE_HIT_TEST_METRICS::default(); n as usize];
            if layout
                .HitTestTextRange(
                    range.start,
                    range.end - range.start,
                    origin.x as _,
                    origin.y as _,
                    Some(&mut boxes),
                    &mut n,
                )
                .is_ok()
            {
                for b in boxes.iter().take(n as usize) {
                    self.fill(
                        Rect::new(b.left as _, b.top as _, b.width.ceil() as _, b.height.ceil() as _),
                        0x623a88ef,
                    );
                }
            }
        }
    }
    pub fn measure(&self, s: &str, font: Font, width: i32) -> (i32, i32) {
        let Ok(format) = self.font(font) else { return (0, 0) };
        unsafe {
            let Ok(layout) = self.dwrite.CreateTextLayout(
                &s.encode_utf16().collect::<Vec<_>>(),
                &format,
                width as f32,
                65535.,
            ) else {
                return (0, 0);
            };
            let mut metrics = DWRITE_TEXT_METRICS::default();
            let _ = layout.GetMetrics(&mut metrics);
            (metrics.widthIncludingTrailingWhitespace.ceil() as i32, metrics.height.ceil() as i32)
        }
    }
    pub fn text(&self, s: &str, r: Rect, font: Font, c: u32) {
        if s.is_empty() || r.empty() {
            return;
        }
        match self.font(font) {
            Ok(fmt) => unsafe {
                self.target.DrawText(
                    &s.encode_utf16().collect::<Vec<_>>(),
                    &fmt,
                    &frect(r),
                    self.brush(c),
                    D2D1_DRAW_TEXT_OPTIONS_CLIP,
                    DWRITE_MEASURING_MODE_NATURAL,
                )
            },
            Err(e) => *self.error.borrow_mut() = Some(e),
        }
    }
    pub fn label(&self, s: &str, r: Rect, px: i32, c: u32) {
        self.text(s, r, Font::body(px), c)
    }
    pub fn center(&self, s: &str, r: Rect, px: i32, c: u32) {
        self.text(s, r, Font::body(px).center(), c)
    }
    pub fn icon(&self, glyph: u32, r: Rect, px: i32, color: u32) {
        if let Some(c) = char::from_u32(glyph) {
            self.text(&c.to_string(), r, Font::body(px).family(self.symbol).center(), color);
        }
    }
    pub fn image(&self, pixels: &Pixels, dest: Rect) {
        self.image_rect(pixels, pixels.size(), dest, false, 1.)
    }
    pub fn image_rect(&self, pixels: &Pixels, src: Rect, dest: Rect, nearest: bool, opacity: f32) {
        if src.empty() || dest.empty() || opacity <= 0. {
            return;
        }
        let part = src.intersect(pixels.size());
        if part.empty() {
            return;
        }
        let to_x = |x: i32| dest.x as f32 + (x - src.x) as f32 * dest.w as f32 / src.w as f32;
        let to_y = |y: i32| dest.y as f32 + (y - src.y) as f32 * dest.h as f32 / src.h as f32;
        let limit = unsafe { self.target.GetMaximumBitmapSize() }.clamp(1, 4096) as i32;
        let identity = pixels.identity();
        let mut cache = self.tiles.borrow_mut();
        for top in (part.y / limit * limit..part.bottom()).step_by(limit as usize) {
            for left in (part.x / limit * limit..part.right()).step_by(limit as usize) {
                let key = (identity.as_ptr() as usize, left, top);
                let r = Rect::new(left, top, limit, limit).intersect(pixels.size());
                let tile = match cache.entry(key) {
                    std::collections::hash_map::Entry::Occupied(entry) => entry.into_mut(),
                    std::collections::hash_map::Entry::Vacant(entry) => {
                        let size = D2D_SIZE_U { width: r.w as u32, height: r.h as u32 };
                        let props = D2D1_BITMAP_PROPERTIES { pixelFormat: format(), dpiX: 96., dpiY: 96. };
                        let origin = &pixels.row(r.y)[r.x as usize * 4..];
                        let result = unsafe {
                            self.target.CreateBitmap(
                                size,
                                Some(origin.as_ptr().cast()),
                                pixels.stride(),
                                &props,
                            )
                        };
                        match result {
                            Ok(bitmap) => entry.insert(Tile { src: identity.clone(), bitmap, frame: 0 }),
                            Err(e) => {
                                *self.error.borrow_mut() = Some(e);
                                return;
                            }
                        }
                    }
                };
                tile.frame = self.frame.get();
                let p = part.intersect(r);
                let d = D2D_RECT_F {
                    left: to_x(p.x),
                    top: to_y(p.y),
                    right: to_x(p.right()),
                    bottom: to_y(p.bottom()),
                };
                let s = frect(p.shift(-left, -top));
                unsafe {
                    self.target.DrawBitmap(
                        &tile.bitmap,
                        Some(&d),
                        opacity,
                        if nearest {
                            D2D1_BITMAP_INTERPOLATION_MODE_NEAREST_NEIGHBOR
                        } else {
                            D2D1_BITMAP_INTERPOLATION_MODE_LINEAR
                        },
                        Some(&s),
                    )
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn render_tiles_and_text() {
        let _a = platform::Apartment::sta().unwrap();
        let f = Factory::new().unwrap();
        let mut p = Pixels::new(5000, 200).unwrap();
        p.solid(p.size(), 0xff5081be);
        let result = f
            .image(Rect::size(1100, 120), |c| {
                c.image_rect(&p, Rect::new(3500, 0, 1100, 120), Rect::size(1100, 120), true, 1.);
                c.label("墨影 · 托盘", Rect::new(10, 10, 200, 30), 16, 0xffffff);
                c.transform(1., 48., 0., || c.fill(Rect::new(0, 80, 20, 20), 0xff123456));
            })
            .unwrap();
        assert_eq!(result.color(600, 65), 0xff5081be);
        assert_eq!(result.color(1099, 80), 0xff5081be);
        assert_eq!(result.color(50, 83), 0xff123456);
        assert!(result.row(23).as_chunks::<4>().0.iter().any(|c| c[0] > 190));
    }
}

#[path = "geometry.rs"]
mod geometry;
