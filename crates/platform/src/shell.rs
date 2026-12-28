//! 系统对话框和 Shell 操作。显式指定所有者，不把截图之外的窗口全局置顶。
use crate::{instance, last_error, os_string, wide, Point};
use anyhow::{ensure, Context, Result};
use std::{
    ffi::OsStr,
    path::{Path, PathBuf},
    ptr,
};
use windows::{
    core::PCWSTR,
    Win32::{
        Foundation::HWND as Owner,
        System::{
            Com::{CoCreateInstance, IDataObject, CLSCTX_INPROC_SERVER},
            Ole::DROPEFFECT_COPY,
        },
        UI::Shell as shell,
    },
};
use windows_sys::Win32::{
    Foundation::*,
    System::Com::CoTaskMemFree,
    UI::{Controls::Dialogs::*, Shell::*, WindowsAndMessaging::*},
};

pub fn open(owner: HWND, target: impl AsRef<OsStr>) -> Result<()> {
    let result = unsafe {
        ShellExecuteW(owner, ptr::null(), wide(target).as_ptr(), ptr::null(), ptr::null(), SW_SHOWNORMAL)
    };
    ensure!(result as usize > 32, "无法打开目标（Windows {}）", result as usize);
    Ok(())
}
pub fn locate(path: &Path) -> Result<()> {
    unsafe {
        let mut pidl = ptr::null_mut();
        shell::SHParseDisplayName(PCWSTR(wide(path).as_ptr()), None, &mut pidl, 0, None)?;
        let result = shell::SHOpenFolderAndSelectItems(pidl, None, 0);
        CoTaskMemFree(pidl.cast());
        result.context("无法打开所在位置")
    }
}
pub fn recycle(owner: HWND, path: &Path) -> Result<()> {
    ensure!(path.is_absolute() && path.is_file(), "图片已移除或无法访问。");
    let mut name = wide(path);
    name.push(0);
    unsafe {
        let mut op = SHFILEOPSTRUCTW {
            hwnd: owner,
            wFunc: FO_DELETE,
            pFrom: name.as_ptr(),
            fFlags: (FOF_ALLOWUNDO | FOF_NOERRORUI | FOF_SILENT | FOF_NOCONFIRMATION) as _,
            ..Default::default()
        };
        let code = SHFileOperationW(&mut op);
        ensure!(code == 0 && op.fAnyOperationsAborted == 0, "无法将图片移入回收站（{code}）。");
    }
    Ok(())
}
pub fn drag_file(owner: HWND, path: &Path) -> Result<bool> {
    unsafe {
        let item: shell::IShellItem = shell::SHCreateItemFromParsingName(PCWSTR(wide(path).as_ptr()), None)?;
        let data: IDataObject = item.BindToHandler(None, &shell::BHID_DataObject)?;
        let effect = shell::SHDoDragDrop(Some(Owner(owner)), &data, None, DROPEFFECT_COPY)?;
        Ok(effect == DROPEFFECT_COPY)
    }
}
pub fn folder(owner: HWND, current: &str) -> Result<Option<PathBuf>> {
    unsafe {
        let dialog: shell::IFileOpenDialog =
            CoCreateInstance(&shell::FileOpenDialog, None, CLSCTX_INPROC_SERVER)?;
        dialog.SetOptions(
            dialog.GetOptions()?
                | shell::FOS_PICKFOLDERS
                | shell::FOS_FORCEFILESYSTEM
                | shell::FOS_PATHMUSTEXIST
                | shell::FOS_DONTADDTORECENT,
        )?;
        if !current.is_empty() {
            if let Ok(item) = shell::SHCreateItemFromParsingName::<_, _, shell::IShellItem>(
                PCWSTR(wide(current).as_ptr()),
                None,
            ) {
                let _ = dialog.SetFolder(&item);
            }
        }
        if let Err(e) = dialog.Show(Some(Owner(owner))) {
            if e.code() == windows::core::HRESULT::from_win32(ERROR_CANCELLED) {
                return Ok(None);
            }
            return Err(e.into());
        }
        let path = dialog.GetResult()?.GetDisplayName(shell::SIGDN_FILESYSPATH)?;
        let name = os_string(path.as_wide());
        CoTaskMemFree(path.0.cast());
        Ok(Some(name.into()))
    }
}
pub fn file(
    owner: HWND,
    save: bool,
    title: &str,
    filename: &str,
    extension: &str,
    filter: &str,
) -> Result<Option<PathBuf>> {
    let filter = wide(format!("{}\0", filter.replace('|', "\0")));
    let name = wide(filename);
    let mut buf = vec![0; 32768];
    if name.len() <= buf.len() {
        buf[..name.len()].copy_from_slice(&name)
    }
    let title = wide(title);
    let ext = wide(extension);
    let mut ofn = OPENFILENAMEW {
        lStructSize: size_of::<OPENFILENAMEW>() as _,
        hwndOwner: owner,
        hInstance: instance(),
        lpstrFilter: filter.as_ptr(),
        lpstrFile: buf.as_mut_ptr(),
        nMaxFile: buf.len() as _,
        lpstrTitle: title.as_ptr(),
        lpstrDefExt: ext.as_ptr(),
        Flags: OFN_EXPLORER
            | OFN_NOCHANGEDIR
            | OFN_PATHMUSTEXIST
            | OFN_DONTADDTORECENT
            | if save { OFN_OVERWRITEPROMPT } else { OFN_FILEMUSTEXIST },
        ..Default::default()
    };
    unsafe {
        let ok = if save { GetSaveFileNameW(&mut ofn) } else { GetOpenFileNameW(&mut ofn) };
        if ok == 0 {
            let code = CommDlgExtendedError();
            ensure!(code == 0, "选择文件失败（{code}）");
            return Ok(None);
        }
    }
    Ok(Some(os_string(&buf).into()))
}
pub fn color(owner: HWND, current: u32, custom: &mut [u32; 16]) -> Option<u32> {
    let swap = |c: u32| (c & 0xff00) | ((c & 0xff) << 16) | ((c >> 16) & 0xff);
    let mut dlg = CHOOSECOLORW {
        lStructSize: size_of::<CHOOSECOLORW>() as _,
        hwndOwner: owner,
        rgbResult: swap(current),
        lpCustColors: custom.as_mut_ptr(),
        Flags: CC_RGBINIT | CC_FULLOPEN,
        ..Default::default()
    };
    (unsafe { ChooseColorW(&mut dlg) } != 0).then(|| swap(dlg.rgbResult))
}

#[derive(Default)]
pub struct Menu(Vec<(String, u32)>);
impl Menu {
    pub fn add(&mut self, label: impl Into<String>) -> &mut Self {
        self.choice(label, false, true)
    }
    pub fn choice(&mut self, label: impl Into<String>, checked: bool, enabled: bool) -> &mut Self {
        self.0.push((
            label.into().replace('&', "&&"),
            (if checked { MF_CHECKED } else { 0 }) | (if enabled { 0 } else { MF_GRAYED }),
        ));
        self
    }
    pub fn sep(&mut self) -> &mut Self {
        self.0.push((String::new(), MF_SEPARATOR));
        self
    }
    pub fn show(&self, hwnd: HWND, p: Point) -> Option<usize> {
        unsafe {
            let m = CreatePopupMenu();
            if m.is_null() {
                return None;
            }
            for (i, (s, flags)) in self.0.iter().enumerate() {
                AppendMenuW(m, *flags, i + 1, wide(s).as_ptr());
            }
            SetForegroundWindow(hwnd);
            let id = TrackPopupMenu(
                m,
                TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON,
                p.x,
                p.y,
                0,
                hwnd,
                ptr::null(),
            );
            DestroyMenu(m);
            PostMessageW(hwnd, WM_NULL, 0, 0);
            (id as usize).checked_sub(1)
        }
    }
}
pub fn choices(hwnd: HWND, p: Point, labels: &[impl AsRef<str>], current: Option<usize>) -> Option<usize> {
    let mut menu = Menu::default();
    for (i, s) in labels.iter().enumerate() {
        menu.choice(s.as_ref(), current == Some(i), true);
    }
    menu.show(hwnd, p)
}
pub fn launch_admin(owner: HWND, path: &Path, args: &str) -> Result<isize> {
    let verb = wide("runas");
    let file = wide(path);
    let args = wide(args);
    let mut si = SHELLEXECUTEINFOW {
        cbSize: size_of::<SHELLEXECUTEINFOW>() as _,
        hwnd: owner,
        lpVerb: verb.as_ptr(),
        lpFile: file.as_ptr(),
        lpParameters: args.as_ptr(),
        nShow: SW_HIDE,
        fMask: SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC | SEE_MASK_FLAG_NO_UI,
        ..Default::default()
    };
    if unsafe { ShellExecuteExW(&mut si) } == 0 {
        return Err(last_error()).context("未能启动授权程序");
    }
    ensure!(!si.hProcess.is_null(), "无法确认授权程序状态。");
    Ok(si.hProcess as isize)
}
