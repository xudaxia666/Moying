//! 本地验收快捷方式，不修改桌面、开始菜单或注册表，不进入发行包。
use anyhow::{ensure, Result};
use std::{path::Path, ptr::null_mut};
use windows::{
    core::{w, Interface, HSTRING},
    Win32::{
        System::Com::*,
        UI::Shell::{IShellLinkW, ShellLink},
    },
};

pub fn shortcut(dir: &Path) -> Result<()> {
    let folder = dir.join("Moying");
    let app = folder.join("Moying.exe");
    ensure!(app.is_file(), "请先生成完整的本地免安装包。");
    let output = dir.join("墨影2.0-独立预览.lnk");
    ensure!(!output.is_symlink(), "预览快捷方式指向其他位置。");
    struct Com;
    impl Drop for Com {
        fn drop(&mut self) {
            unsafe {
                CoUninitialize();
            }
        }
    }
    unsafe {
        CoInitializeEx(None, COINIT_APARTMENTTHREADED).ok()?;
        let _com = Com;
        let file = HSTRING::from(output.as_os_str());
        let link: IShellLinkW = CoCreateInstance(&ShellLink, None, CLSCTX_INPROC_SERVER)?;
        link.SetPath(&HSTRING::from(app.as_os_str()))?;
        link.SetWorkingDirectory(&HSTRING::from(folder.as_os_str()))?;
        link.SetArguments(w!("--preview"))?;
        link.SetDescription(w!("墨影 2.0 · 使用独立配置，不接管现有安装"))?;
        link.SetIconLocation(&HSTRING::from(app.as_os_str()), 0)?;
        let saved: IPersistFile = link.cast()?;
        saved.Save(&file, true)?;
        let verify: IShellLinkW = CoCreateInstance(&ShellLink, None, CLSCTX_INPROC_SERVER)?;
        verify.cast::<IPersistFile>()?.Load(&file, STGM_READ)?;
        let mut path = [0u16; 32768];
        let mut args = [0u16; 128];
        verify.GetPath(&mut path, null_mut(), 0)?;
        verify.GetArguments(&mut args)?;
        let read = |v: &[u16]| String::from_utf16_lossy(v.split(|c| *c == 0).next().unwrap_or_default());
        ensure!(
            Path::new(&read(&path)) == app && read(&args) == "--preview",
            "快捷方式与目标或预览参数不一致。"
        );
    }
    println!("已核对 {}", output.display());
    Ok(())
}
