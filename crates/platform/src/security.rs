//! 服务、计划任务和主程序按 Windows 用户与交互会话隔离。
use crate::{last_error, string};
use std::{
    io,
    os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle},
    ptr::null_mut,
};
use windows_sys::Win32::{
    Foundation::*,
    Security::{Authorization::ConvertSidToStringSidW, *},
    System::{RemoteDesktop::ProcessIdToSessionId, Threading::*},
};

/// # Safety
/// h 必须由当前代码刚取得、尚未转移所有权，且适用 CloseHandle。也可传入 Win32 的失败标志。
pub unsafe fn owned(h: HANDLE) -> io::Result<OwnedHandle> {
    if h.is_null() || h == INVALID_HANDLE_VALUE {
        Err(last_error())
    } else {
        Ok(unsafe { OwnedHandle::from_raw_handle(h) })
    }
}
pub fn user_sid() -> io::Result<String> {
    process_sid(unsafe { GetCurrentProcess() })
}
pub fn process_sid(process: HANDLE) -> io::Result<String> {
    unsafe {
        let mut h = null_mut();
        if OpenProcessToken(process, TOKEN_QUERY, &mut h) == 0 {
            return Err(last_error());
        }
        let token = owned(h)?;
        let mut buf = [0usize; 64];
        let mut size = 0;
        if GetTokenInformation(
            token.as_raw_handle(),
            TokenUser,
            buf.as_mut_ptr().cast(),
            size_of_val(&buf) as u32,
            &mut size,
        ) == 0
        {
            return Err(last_error());
        }
        let data = &*buf.as_ptr().cast::<TOKEN_USER>();
        let mut ptr = null_mut();
        if ConvertSidToStringSidW(data.User.Sid, &mut ptr) == 0 {
            return Err(last_error());
        }
        let mut n = 0;
        while *ptr.add(n) != 0 {
            n += 1
        }
        let id = string(std::slice::from_raw_parts(ptr, n));
        LocalFree(ptr.cast());
        Ok(id)
    }
}
pub fn same_session(pid: u32) -> bool {
    let (mut me, mut peer) = (0, 0);
    unsafe {
        ProcessIdToSessionId(GetCurrentProcessId(), &mut me) != 0
            && ProcessIdToSessionId(pid, &mut peer) != 0
            && me == peer
    }
}
pub fn elevated() -> bool {
    unsafe {
        let mut token = null_mut();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 {
            return false;
        }
        let mut elevation = TOKEN_ELEVATION::default();
        let mut size = 0;
        let ok = GetTokenInformation(
            token,
            TokenElevation,
            (&mut elevation as *mut TOKEN_ELEVATION).cast(),
            size_of::<TOKEN_ELEVATION>() as u32,
            &mut size,
        );
        CloseHandle(token);
        ok != 0 && elevation.TokenIsElevated != 0
    }
}
