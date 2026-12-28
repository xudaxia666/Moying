use crate::Pixels;
use anyhow::{Context, Result};
use bitmap::checked_len;
use std::{path::Path, ptr};
use windows::{
    core::{Interface, PCWSTR},
    Win32::{
        Foundation::GENERIC_READ,
        Graphics::Imaging::*,
        System::Com::{CoCreateInstance, CLSCTX_INPROC_SERVER},
    },
};

pub fn decode(bytes: &[u8], max_side: i32) -> Result<Pixels> {
    unsafe {
        let f = wic()?;
        let stream = f.CreateStream()?;
        stream.InitializeFromMemory(bytes)?;
        let decoder = f.CreateDecoderFromStream(&stream, ptr::null(), WICDecodeMetadataCacheOnDemand)?;
        decode_frame(&f, &decoder, max_side)
    }
}
pub fn load(path: &Path, max_side: i32) -> Result<Pixels> {
    unsafe {
        let f = wic()?;
        let s = crate::wide(path);
        let decoder = f
            .CreateDecoderFromFilename(PCWSTR(s.as_ptr()), None, GENERIC_READ, WICDecodeMetadataCacheOnDemand)
            .context("无法读取图片")?;
        decode_frame(&f, &decoder, max_side)
    }
}
pub fn from_wic(src: &IWICBitmapSource) -> Result<Pixels> {
    let (mut w, mut h) = (0, 0);
    unsafe { src.GetSize(&mut w, &mut h)? }
    let mut out = Pixels::new(w as i32, h as i32)?;
    unsafe { src.CopyPixels(ptr::null(), out.stride(), out.bytes_mut())? }
    Ok(out)
}
pub fn wic() -> windows::core::Result<IWICImagingFactory> {
    unsafe { CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER) }
}
unsafe fn decode_frame(f: &IWICImagingFactory, dec: &IWICBitmapDecoder, max_side: i32) -> Result<Pixels> {
    // 解码器返回的图标帧顺序不固定，明确挑选最大尺寸。动图仍只读取首帧。
    let mut frame = dec.GetFrame(0)?;
    if dec.GetContainerFormat()? == GUID_ContainerFormatIco {
        let (mut w, mut h) = (0, 0);
        frame.GetSize(&mut w, &mut h)?;
        let mut area = u64::from(w) * u64::from(h);
        for i in 1..dec.GetFrameCount()? {
            let next = dec.GetFrame(i)?;
            next.GetSize(&mut w, &mut h)?;
            let size = u64::from(w) * u64::from(h);
            if size > area {
                area = size;
                frame = next
            }
        }
    }
    let (mut w, mut h) = (0, 0);
    frame.GetSize(&mut w, &mut h)?;
    checked_len(w as i32, h as i32)?;
    let mut src = frame.cast::<IWICBitmapSource>()?;
    if max_side > 0 && w.max(h) > max_side as u32 {
        let ratio = max_side as f64 / w.max(h) as f64;
        let resize = f.CreateBitmapScaler()?;
        resize.Initialize(
            &src,
            ((w as f64 * ratio).round() as u32).max(1),
            ((h as f64 * ratio).round() as u32).max(1),
            WICBitmapInterpolationModeFant,
        )?;
        src = resize.cast()?;
    }
    let converted = f.CreateFormatConverter()?;
    converted.Initialize(
        &src,
        &GUID_WICPixelFormat32bppPBGRA,
        WICBitmapDitherTypeNone,
        None,
        0.,
        WICBitmapPaletteTypeCustom,
    )?;
    from_wic(&converted.cast()?)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn downsample_resource() {
        let _sta = crate::Apartment::sta().unwrap();
        let px = decode(include_bytes!("../../../tests/fixtures/english-200.png"), 224).unwrap();
        assert_eq!(px.width(), 224);
        assert!(px.height() > 12);
        let icon = decode(include_bytes!("../../../assets/moying.ico"), 144).unwrap();
        assert_eq!((icon.width(), icon.height()), (144, 144));
    }
}
