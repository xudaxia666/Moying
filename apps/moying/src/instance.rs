use anyhow::{bail, Result};
use platform::{security::*, wide};
use std::{
    os::windows::io::{AsRawHandle, OwnedHandle},
    ptr::null,
};
use windows_sys::Win32::{
    Foundation::*,
    System::{Diagnostics::ToolHelp::*, Threading::*},
};

pub struct Instance {
    pub signal: OwnedHandle,
    _guard: OwnedHandle,
}
impl Instance {
    pub fn claim(preview: bool, silent: bool) -> Result<Option<Self>> {
        let sid = user_sid()?;
        let suffix = if preview { ".Preview" } else { "" };
        let name = format!("Local\\Moying{suffix}.{sid}");
        unsafe {
            let signal = owned(CreateEventW(null(), 0, 0, wide(format!("{name}.Show")).as_ptr()))?;
            let guard = CreateMutexW(null(), 0, wide(name).as_ptr());
            let running = GetLastError() == ERROR_ALREADY_EXISTS;
            let guard = owned(guard)?;
            if running {
                if !silent {
                    SetEvent(signal.as_raw_handle());
                }
                return Ok(None);
            }
            if !preview && old_copy_running(&sid)? {
                if silent {
                    return Ok(None);
                }
                bail!("当前用户已运行另一个版本的墨影。请先保存正在编辑的内容并从托盘退出旧版。")
            }
            Ok(Some(Self { signal, _guard: guard }))
        }
    }
}
/// 迁移前只检查同会话的同名产品进程，绝不代用户结束旧的录制或编辑。
unsafe fn old_copy_running(user: &str) -> Result<bool> {
    let snapshot = owned(CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0))?;
    let mut item = PROCESSENTRY32W { dwSize: size_of::<PROCESSENTRY32W>() as _, ..Default::default() };
    let mut ok = Process32FirstW(snapshot.as_raw_handle(), &mut item);
    while ok != 0 {
        let pid = item.th32ProcessID;
        if pid != GetCurrentProcessId()
            && platform::string(&item.szExeFile).eq_ignore_ascii_case("Moying.exe")
            && same_session(pid)
        {
            if let Ok(process) = owned(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid)) {
                if process_sid(process.as_raw_handle()).ok().as_deref() == Some(user) {
                    // 正在运行中的预览进程由独立互斥量管理。
                    let mut path = [0u16; 32768];
                    let mut len = path.len() as u32;
                    if QueryFullProcessImageNameW(process.as_raw_handle(), 0, path.as_mut_ptr(), &mut len)
                        != 0
                    {
                        let file = std::path::PathBuf::from(platform::os_string(&path[..len as usize]));
                        if file.with_extension("dll").is_file() {
                            return Ok(true);
                        }
                    }
                }
            }
        }
        ok = Process32NextW(snapshot.as_raw_handle(), &mut item);
    }
    Ok(false)
}
