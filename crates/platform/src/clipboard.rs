//! 先完整准备每种格式，再打开剪贴板。系统接管句柄后不得提前释放。
use crate::{last_error, wide, Pixels};
use anyhow::{ensure, Context, Result};
use std::{path::Path, ptr};
use windows_sys::Win32::{
    Foundation::*,
    System::{
        DataExchange::*,
        Memory::*,
        Ole::{CF_DIB, CF_HDROP, CF_UNICODETEXT, DROPEFFECT_COPY},
    },
};

#[derive(Default)]
pub struct Content(Vec<(u32, Vec<u8>)>);
fn unicode(words: Vec<u16>) -> Vec<u8> {
    words.into_iter().flat_map(u16::to_le_bytes).collect()
}
fn register(s: &str) -> u32 {
    unsafe { RegisterClipboardFormatW(wide(s).as_ptr()) }
}
impl Content {
    pub fn text(text: &str) -> Self {
        Self(vec![(CF_UNICODETEXT as _, unicode(wide(text)))])
    }
    pub fn file(path: &Path) -> Result<Self> {
        ensure!(path.is_absolute() && path.exists(), "文件已删除或无法读取。");
        // DROPFILES 为 20 字节，标记 UTF-16，以两个 NUL 结尾。
        let mut data = vec![0; 20];
        data[0] = 20;
        data[16] = 1;
        data.extend(unicode(wide(path)));
        data.extend([0, 0]);
        Ok(Self(vec![
            (CF_HDROP as _, data),
            (register("Preferred DropEffect"), DROPEFFECT_COPY.to_le_bytes().to_vec()),
        ]))
    }
    pub fn image(img: &Pixels, png: Vec<u8>) -> Self {
        // 传统应用从 DIB 读取，支持 PNG 的应用可以取到完整透明度。
        let mut dib = vec![0u8; 40];
        dib[0] = 40;
        dib[4..8].copy_from_slice(&img.width().to_le_bytes());
        dib[8..12].copy_from_slice(&img.height().to_le_bytes());
        dib[12] = 1;
        dib[14] = 32;
        dib[20..24].copy_from_slice(&(img.bytes().len() as u32).to_le_bytes());
        dib.reserve_exact(img.bytes().len());
        for y in (0..img.height()).rev() {
            dib.extend_from_slice(img.row(y))
        }
        Self(vec![(register("PNG"), png), (CF_DIB as _, dib)])
    }
    pub fn formats(&self) -> impl Iterator<Item = (u32, &[u8])> {
        self.0.iter().map(|(f, b)| (*f, b.as_slice()))
    }
    pub fn prepare(self) -> Result<Prepared> {
        let mut blocks = Vec::new();
        for (f, b) in self.0 {
            ensure!(f != 0 && !b.is_empty(), "剪贴板格式无效");
            unsafe {
                let block = Block(GlobalAlloc(GMEM_MOVEABLE, b.len()));
                ensure!(!block.0.is_null(), "剪贴板内存不足");
                let target = GlobalLock(block.0);
                if target.is_null() {
                    return Err(last_error()).context("无法写入剪贴板内存");
                }
                ptr::copy_nonoverlapping(b.as_ptr(), target.cast(), b.len());
                GlobalUnlock(block.0);
                blocks.push((f, block));
            }
        }
        Ok(Prepared(blocks))
    }
}
struct Block(HGLOBAL);
impl Drop for Block {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe {
                GlobalFree(self.0);
            }
        }
    }
}
pub struct Prepared(Vec<(u32, Block)>);
impl Prepared {
    /// 只在无法打开时重试。已发布部分格式时不自动重发。
    pub fn try_write(&mut self, owner: HWND) -> Result<bool> {
        unsafe {
            ensure!(
                !owner.is_null() && !self.0.is_empty() && self.0.iter().all(|(_, b)| !b.0.is_null()),
                "剪贴板内容失效"
            );
            if OpenClipboard(owner) == 0 {
                return Ok(false);
            }
            struct Open;
            impl Drop for Open {
                fn drop(&mut self) {
                    unsafe {
                        CloseClipboard();
                    }
                }
            }
            let _open = Open;
            ensure!(EmptyClipboard() != 0, "清空剪贴板失败");
            for (f, block) in &mut self.0 {
                if SetClipboardData(*f, block.0).is_null() {
                    return Err(last_error()).context("提交剪贴板失败");
                }
                block.0 = ptr::null_mut();
            }
        }
        Ok(true)
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn independent_clipboard_formats() {
        let mut p = Pixels::new(2, 2).unwrap();
        p.row_mut(1)[..4].copy_from_slice(&[1, 2, 3, 255]);
        let c = Content::image(&p, vec![1, 2]);
        assert_eq!(&c.0[1].1[40..44], &[1, 2, 3, 255]);
        let _mem = c.prepare().unwrap();
    }
}
