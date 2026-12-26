#![windows_subsystem = "windows"]
//! 计划任务的唯一入口。只接管一个已校验的截图热键，不启动进程、不加载外部插件或配置。
mod identity;

use std::{
    fs::OpenOptions,
    os::windows::{
        fs::OpenOptionsExt,
        io::{AsRawHandle, FromRawHandle, OwnedHandle},
    },
    ptr::{null, null_mut},
};
use windows_sys::Win32::{
    Foundation::*,
    Storage::FileSystem::*,
    System::{Pipes::GetNamedPipeServerProcessId, Threading::*, IO::*},
    UI::{Input::KeyboardAndMouse::*, Shell::IsUserAnAdmin, WindowsAndMessaging::*},
};

const READY: u8 = 1;
const REGISTER: u8 = 2;
const PRESSED: u8 = 3;
const ID: i32 = 1;

fn valid(mods: u8, key: u8) -> bool {
    // 与 Shortcut.Valid 的全局键范围一致，不接受裸字母、数字和修饰键。
    mods <= 15
        && (matches!(key, 0x70..=0x87 | 0x2c)
            || mods != 0
                && matches!(key,0x20..=0x28|0x2d|0x30..=0x39|0x41..=0x5a|0x60..=0x6f|0xba..=0xc0|0xdb..=0xde))
}

fn event() -> Option<OwnedHandle> {
    let raw = unsafe { CreateEventW(null(), 1, 0, null()) };
    if raw.is_null() {
        return None;
    }
    Some(unsafe { OwnedHandle::from_raw_handle(raw) })
}

// 所有异步 I/O 离开作用域前必须已经完成，超时先取消再等待，避免系统继续访问栈上的缓冲区。
unsafe fn cancel(pipe: HANDLE, op: &OVERLAPPED) {
    CancelIoEx(pipe, op);
    GetOverlappedResult(pipe, op, &mut 0, 1);
}

fn transfer(pipe: HANDLE, bytes: &mut [u8], write: bool) -> Option<()> {
    let signal = event()?;
    let mut op = OVERLAPPED {
        hEvent: signal.as_raw_handle(),
        ..Default::default()
    };
    let len = bytes.len() as u32;
    let mut actual = 0;
    unsafe {
        let ok = if write {
            WriteFile(pipe, bytes.as_ptr(), len, &mut actual, &mut op)
        } else {
            ReadFile(pipe, bytes.as_mut_ptr(), len, &mut actual, &mut op)
        };
        if ok == 0 {
            if GetLastError() != ERROR_IO_PENDING {
                return None;
            }
            if GetOverlappedResultEx(pipe, &op, &mut actual, 10000, 0) == 0 {
                cancel(pipe, &op);
                return None;
            }
        }
    }
    (actual == len).then_some(())
}

fn listen(pipe: HANDLE, owner: HANDLE, pid: u32) -> Option<()> {
    let signal = event()?;
    let mut op = OVERLAPPED {
        hEvent: signal.as_raw_handle(),
        ..Default::default()
    };
    let mut stop = 0;
    // 注册后不再接受操作。管道断开、收到任何字节或主程序退出，都立即释放按键，空闲时无需轮询。
    unsafe {
        if ReadFile(pipe, &mut stop, 1, null_mut(), &mut op) != 0
            || GetLastError() != ERROR_IO_PENDING
        {
            return None;
        }
        let handles = [op.hEvent, owner];
        let mut msg = MSG::default();
        'running: while MsgWaitForMultipleObjectsEx(
            2,
            handles.as_ptr(),
            INFINITE,
            QS_ALLINPUT,
            MWMO_INPUTAVAILABLE,
        ) == WAIT_OBJECT_0 + 2
        {
            while PeekMessageW(&mut msg, null_mut(), 0, 0, PM_REMOVE) != 0 {
                if msg.message == WM_QUIT {
                    break 'running;
                }
                if msg.message == WM_HOTKEY && msg.wParam == ID as usize {
                    AllowSetForegroundWindow(pid);
                    if transfer(pipe, &mut [PRESSED], true).is_none() {
                        break 'running;
                    }
                }
            }
        }
        cancel(pipe, &op);
    }
    Some(())
}

fn serve() -> Option<()> {
    let args: Vec<_> = std::env::args_os().skip(1).collect();
    let [mode, name] = &args[..] else {
        return None;
    };
    let name = name.to_str()?;
    if mode != "--listen"
        || name.len() != 32
        || !name.bytes().all(|b| b.is_ascii_hexdigit())
        || unsafe { IsUserAnAdmin() } == 0
    {
        return None;
    }
    // 禁止服务端模拟管理员。只有与管道实际服务进程的用户、会话和发布身份都匹配才交接。
    let stream = OpenOptions::new()
        .read(true)
        .write(true)
        .custom_flags(SECURITY_SQOS_PRESENT | SECURITY_ANONYMOUS | FILE_FLAG_OVERLAPPED)
        .open(format!(r"\\.\pipe\{name}"))
        .ok()?;
    let pipe = stream.as_raw_handle();
    let mut pid = 0;
    if unsafe { GetNamedPipeServerProcessId(pipe, &mut pid) } == 0 {
        return None;
    }
    let owner = identity::verify(pid)?;
    transfer(pipe, &mut [READY], true)?;
    let mut request = [0; 3];
    transfer(pipe, &mut request, false)?;
    let [action, mods, key] = request;
    if action != REGISTER || !valid(mods, key) {
        return None;
    }
    if unsafe { RegisterHotKey(null_mut(), ID, MOD_NOREPEAT | mods as u32, key as u32) } == 0 {
        transfer(pipe, &mut unsafe { GetLastError() }.to_le_bytes(), true)?;
        return None;
    }
    let result =
        transfer(pipe, &mut [0; 4], true).and_then(|_| listen(pipe, owner.as_raw_handle(), pid));
    unsafe {
        UnregisterHotKey(null_mut(), ID);
    }
    result
}

fn main() {
    if serve().is_none() {
        std::process::exit(1);
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn shortcut_policy() {
        for key in 0..=255u8 {
            assert_eq!(super::valid(0, key), matches!(key, 0x70..=0x87 | 0x2c));
            assert!(!super::valid(16, key));
        }
        assert!(super::valid(3, 0x41));
        assert!(!super::valid(2, 0x10));
    }
}
