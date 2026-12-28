//! 普通截图采集用户看见的桌面；录制窗口身份与标注选区分离。
mod snap;
pub use snap::{Displays, Kind, Mode, Snap, Snapshot, Target, WindowLease};
pub mod scroll;
use anyhow::{ensure, Context, Result};
use platform::{Pixels, Rect};
use std::ptr::null_mut;
use windows_sys::Win32::{Foundation::HWND, Graphics::Gdi::*};

/// 单帧采集不会为托盘常驻进程长期持有图形设备。使用自上而下的 32 位 DIB。
pub struct Grabber {
    dc: HDC,
    bitmap: HBITMAP,
    old: HGDIOBJ,
    bits: *const u8,
    w: i32,
    h: i32,
}
impl Grabber {
    pub fn new(w: i32, h: i32) -> Result<Self> {
        ensure!(w > 0 && h > 0 && w as i64 * h as i64 <= 128_000_000, "选区过大。");
        unsafe {
            let dc = CreateCompatibleDC(null_mut());
            ensure!(!dc.is_null(), "无法建立截屏设备。");
            let info = BITMAPINFO {
                bmiHeader: BITMAPINFOHEADER {
                    biSize: size_of::<BITMAPINFOHEADER>() as _,
                    biWidth: w,
                    biHeight: -h,
                    biPlanes: 1,
                    biBitCount: 32,
                    biCompression: BI_RGB,
                    ..Default::default()
                },
                ..Default::default()
            };
            let mut bits = null_mut();
            let bitmap = CreateDIBSection(dc, &info, DIB_RGB_COLORS, &mut bits, null_mut(), 0);
            if bitmap.is_null() || bits.is_null() {
                if !bitmap.is_null() {
                    DeleteObject(bitmap);
                }
                DeleteDC(dc);
                anyhow::bail!("无法创建屏幕缓冲区。")
            }
            let old = SelectObject(dc, bitmap);
            if old.is_null() || old as isize == -1 {
                DeleteObject(bitmap);
                DeleteDC(dc);
                anyhow::bail!("屏幕绘制设备不可用。")
            }
            Ok(Self { dc, bitmap, old, bits: bits.cast(), w, h })
        }
    }
    pub fn read(&mut self, x: i32, y: i32) -> Result<Pixels> {
        let mut pixels = Pixels::new(self.w, self.h)?;
        self.read_into(x, y, &mut pixels)?;
        Ok(pixels)
    }
    pub fn read_into(&mut self, x: i32, y: i32, pixels: &mut Pixels) -> Result<()> {
        ensure!(pixels.size() == Rect::size(self.w, self.h), "屏幕缓冲区尺寸不匹配。");
        unsafe {
            let screen = GetDC(null_mut());
            ensure!(!screen.is_null(), "无法读取屏幕。");
            let ok = BitBlt(self.dc, 0, 0, self.w, self.h, screen, x, y, SRCCOPY | CAPTUREBLT);
            let error = platform::last_error();
            ReleaseDC(null_mut(), screen);
            if ok == 0 {
                return Err(error).context("桌面取帧失败");
            }
            GdiFlush();
            let src = std::slice::from_raw_parts(self.bits.cast::<u32>(), self.w as usize * self.h as usize);
            for (chunk, value) in pixels.bytes_mut().as_chunks_mut::<4>().0.iter_mut().zip(src) {
                chunk.copy_from_slice(&(value | 0xff000000).to_le_bytes())
            }
        }
        Ok(())
    }
}
impl Drop for Grabber {
    fn drop(&mut self) {
        unsafe {
            SelectObject(self.dc, self.old);
            DeleteObject(self.bitmap);
            DeleteDC(self.dc);
        }
    }
}
pub fn read_area(bounds: Rect) -> Result<Pixels> {
    Grabber::new(bounds.w, bounds.h)?.read(bounds.x, bounds.y)
}
#[allow(clippy::not_unsafe_ptr_arg_deref)] // 系统句柄只用于设置本进程窗口的录制排除选项。
pub fn exclude(hwnd: HWND) -> bool {
    unsafe { windows_sys::Win32::UI::WindowsAndMessaging::SetWindowDisplayAffinity(hwnd, 0x11) != 0 }
}
