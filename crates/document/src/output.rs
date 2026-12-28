use anyhow::{ensure, Result};
use platform::Pixels;
use std::io::Write;

/// PNG 使用非预乘 RGBA。每行复用缓存，避免再持有一整份长图。
pub fn rgba_row(src: &[u8], out: &mut Vec<u8>) {
    out.clear();
    for bgra in src.as_chunks::<4>().0 {
        let a = bgra[3];
        match a {
            255 => out.extend_from_slice(&[bgra[2], bgra[1], bgra[0], 255]),
            0 => out.extend_from_slice(&[0; 4]),
            _ => {
                let straight = |v: u8| ((v as u32 * 255 + a as u32 / 2) / a as u32).min(255) as u8;
                out.extend_from_slice(&[straight(bgra[2]), straight(bgra[1]), straight(bgra[0]), a])
            }
        }
    }
}
pub fn write_strips(
    w: i32,
    h: i32,
    mut render: impl FnMut(i32, i32) -> Result<Pixels>,
    out: impl Write,
) -> Result<()> {
    ensure!(w > 0 && h > 0, "图像为空。");
    let mut encoder = png::Encoder::new(out, w as u32, h as u32);
    encoder.set_color(png::ColorType::Rgba);
    encoder.set_depth(png::BitDepth::Eight);
    encoder.set_compression(png::Compression::Fast);
    let mut writer = encoder.write_header()?;
    let mut stream = writer.stream_writer_with_size(65536)?;
    let mut line = Vec::with_capacity(w as usize * 4);
    let mut y = 0;
    while y < h {
        let rows = (h - y).min((2_097_152 / w).clamp(1, 1024));
        let pixels = render(y, rows)?;
        ensure!(pixels.width() == w && pixels.height() == rows, "图像分块尺寸错误。");
        for i in 0..rows {
            rgba_row(pixels.row(i), &mut line);
            stream.write_all(&line)?
        }
        y += rows
    }
    stream.finish()?;
    writer.finish()?;
    Ok(())
}
pub fn encode(img: &Pixels) -> Result<Vec<u8>> {
    let mut png = Vec::new();
    write_strips(
        img.width(),
        img.height(),
        |y, h| img.crop(platform::Rect::new(0, y, img.width(), h)),
        &mut png,
    )?;
    Ok(png)
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn transparent_png() {
        let _a = platform::Apartment::sta().unwrap();
        let src = Pixels::from_bgra(2, 2, vec![2, 8, 64, 128, 0, 0, 0, 0, 20, 40, 60, 255, 30, 30, 30, 255])
            .unwrap();
        let bytes = encode(&src).unwrap();
        assert_eq!(platform::pixels::decode(&bytes, 0).unwrap().bytes(), src.bytes());
    }
}
