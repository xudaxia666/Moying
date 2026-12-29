//! 所有 Win32 边界按 UTF-16 和物理屏幕坐标处理。内部图像使用预乘 BGRA。
// Win32 的 HWND 是系统管理的不透明句柄值。窗口函数将它交回系统，绝不作为内存地址解引用。
#![allow(clippy::not_unsafe_ptr_arg_deref)]
pub mod clipboard;
pub mod geometry;
pub mod http;
pub mod pixels;
pub mod security;
pub mod shell;
pub mod storage;
pub use bitmap::{Pixels, Point, Rect};

use std::{
    ffi::{OsStr, OsString},
    os::windows::ffi::{OsStrExt, OsStringExt},
    path::PathBuf,
    ptr,
};
use windows_sys::Win32::{
    Foundation::*,
    System::{Com::*, LibraryLoader::GetModuleHandleW},
    UI::{Shell::*, WindowsAndMessaging::*},
};
pub fn wide(s: impl AsRef<OsStr>) -> Vec<u16> {
    s.as_ref().encode_wide().chain([0]).collect()
}
pub fn string(v: &[u16]) -> String {
    String::from_utf16_lossy(&v[..v.iter().position(|c| *c == 0).unwrap_or(v.len())])
}
pub fn os_string(v: &[u16]) -> OsString {
    OsString::from_wide(&v[..v.iter().position(|c| *c == 0).unwrap_or(v.len())])
}

pub fn instance() -> HINSTANCE {
    unsafe { GetModuleHandleW(ptr::null()) }
}
pub fn exe_dir() -> PathBuf {
    std::env::current_exe().expect("无法确定安装目录").parent().unwrap().to_owned()
}
pub fn known_folder(id: &windows_sys::core::GUID) -> Option<PathBuf> {
    unsafe {
        let mut buf = ptr::null_mut();
        if SHGetKnownFolderPath(id, 0, ptr::null_mut(), &mut buf) < 0 || buf.is_null() {
            return None;
        }
        let mut n = 0;
        while *buf.add(n) != 0 {
            n += 1
        }
        let path = PathBuf::from(OsString::from_wide(std::slice::from_raw_parts(buf, n)));
        CoTaskMemFree(buf.cast());
        Some(path)
    }
}
/// Windows 的进程创建接口对工作目录仍可能返回 ERROR_DIRECTORY。程序路径始终为完整路径，
/// 长目录下用系统目录启动，需相对路径的独立工作进程在进程内部切换到已验证的位置。
pub fn child_dir(dir: &std::path::Path) -> PathBuf {
    if dir.as_os_str().encode_wide().count() + 1 >= MAX_PATH as usize {
        return known_folder(&FOLDERID_System).unwrap_or_else(|| dir.to_owned());
    }
    dir.to_owned()
}
pub fn data_dir() -> PathBuf {
    known_folder(&FOLDERID_LocalAppData).unwrap_or_else(|| exe_dir().join("Data")).join("Moying")
}
pub fn videos() -> PathBuf {
    known_folder(&FOLDERID_Videos).unwrap_or_else(exe_dir).join("墨影录屏")
}
pub fn desktop() -> PathBuf {
    known_folder(&FOLDERID_Desktop).unwrap_or_else(exe_dir)
}
pub fn valid_window(hwnd: HWND) -> bool {
    unsafe { !hwnd.is_null() && IsWindow(hwnd) != 0 }
}
pub fn message(hwnd: HWND, title: &str, text: &str, flags: u32) -> i32 {
    unsafe { MessageBoxW(hwnd, wide(text).as_ptr(), wide(title).as_ptr(), flags | MB_SETFOREGROUND) }
}
pub fn warn(hwnd: HWND, title: &str, text: &str) {
    message(hwnd, title, text, MB_OK | MB_ICONWARNING);
}
pub fn confirm(hwnd: HWND, title: &str, text: &str) -> bool {
    message(hwnd, title, text, MB_YESNO | MB_ICONQUESTION | MB_DEFBUTTON2) == IDYES
}

/// COM 初始化与释放在同一线程成对执行，后台解码线程不继承主线程的 STA。
pub struct Apartment(std::marker::PhantomData<std::rc::Rc<()>>);
impl Apartment {
    pub fn mta() -> windows::core::Result<Self> {
        Self::new(COINIT_MULTITHREADED)
    }
    pub fn sta() -> windows::core::Result<Self> {
        Self::new(COINIT_APARTMENTTHREADED)
    }
    fn new(mode: COINIT) -> windows::core::Result<Self> {
        unsafe { windows::core::HRESULT(CoInitializeEx(ptr::null(), mode as u32)).ok()? };
        Ok(Self(std::marker::PhantomData))
    }
}
impl Drop for Apartment {
    fn drop(&mut self) {
        unsafe { CoUninitialize() }
    }
}

pub fn last_error() -> std::io::Error {
    std::io::Error::last_os_error()
}

pub fn write_wide<const N: usize>(to: &mut [u16; N], s: &str) {
    to.fill(0);
    let mut i = 0;
    for ch in s.chars() {
        let n = ch.len_utf16();
        if i + n >= N {
            break;
        }
        ch.encode_utf16(&mut to[i..i + n]);
        i += n;
    }
}

pub mod pipe;
