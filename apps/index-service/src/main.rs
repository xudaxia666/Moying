//! 墨影快速索引服务。安装由索引设置页显式触发，主程序退出或停用搜索不停止共享服务。
mod ntfs;
mod setup;
use anyhow::{ensure, Result};
use platform::{pipe::Pipe, wide};
use search::protocol::{request_info, MAGIC, PIPE, SERVICE};
use std::{
    io::{BufWriter, Read, Write},
    ptr::{null, null_mut},
    sync::atomic::{AtomicBool, Ordering},
    time::{Duration, Instant},
};
use windows_sys::Win32::{Foundation::*, System::Services::*};
static STOP: AtomicBool = AtomicBool::new(false);
unsafe fn report(h: SERVICE_STATUS_HANDLE, state: u32, code: u32) {
    let status = SERVICE_STATUS {
        dwServiceType: SERVICE_WIN32_OWN_PROCESS,
        dwCurrentState: state,
        dwControlsAccepted: if state == SERVICE_RUNNING {
            SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN
        } else {
            0
        },
        dwWin32ExitCode: code,
        dwWaitHint: if state == SERVICE_STOP_PENDING || state == SERVICE_START_PENDING { 10000 } else { 0 },
        ..Default::default()
    };
    SetServiceStatus(h, &status);
}
unsafe extern "system" fn control(
    op: u32,
    _: u32,
    _: *mut std::ffi::c_void,
    _: *mut std::ffi::c_void,
) -> u32 {
    match op {
        SERVICE_CONTROL_STOP | SERVICE_CONTROL_SHUTDOWN => {
            STOP.store(true, Ordering::Release);
            0
        }
        SERVICE_CONTROL_INTERROGATE => 0,
        _ => ERROR_CALL_NOT_IMPLEMENTED,
    }
}
unsafe extern "system" fn service(_: u32, _: *mut *mut u16) {
    let handle = RegisterServiceCtrlHandlerExW(wide(SERVICE).as_ptr(), Some(control), null());
    if handle.is_null() {
        return;
    }
    report(handle, SERVICE_START_PENDING, 0);
    let pipe = Pipe::server(PIPE, "D:P(D;;GA;;;NU)(A;;GA;;;SY)(A;;GRGW;;;IU)");
    let Ok(pipe) = pipe else {
        report(handle, SERVICE_STOPPED, ERROR_SERVICE_SPECIFIC_ERROR);
        return;
    };
    report(handle, SERVICE_RUNNING, 0);
    while !STOP.load(Ordering::Acquire) {
        // 每次只接受一项请求。断开或拒绝访问只影响本次连接。
        let _ = serve_one(&pipe, &STOP);
        pipe.disconnect();
    }
    report(handle, SERVICE_STOP_PENDING, 0);
    drop(pipe);
    report(handle, SERVICE_STOPPED, 0);
}
fn serve_one(pipe: &Pipe, stop: &AtomicBool) -> Result<()> {
    let mut ch = pipe.io(stop, Instant::now() + Duration::from_secs(86400))?;
    ch.accept()?;
    ch.until = Instant::now() + Duration::from_secs(5);
    let mut request = [0; 37];
    ch.read_exact(&mut request)?;
    if let Some((volume, previous)) = request_info(&request)? {
        ch.until = Instant::now() + Duration::from_secs(180);
        let response = ntfs::fetch(volume, previous, pipe, stop)?;
        response.write(&mut BufWriter::with_capacity(65536, &mut ch))?
    } else {
        ch.write_all(&MAGIC.to_le_bytes())?
    }
    ch.until = Instant::now() + Duration::from_secs(5);
    let mut ack = [0u8];
    ch.read_exact(&mut ack)?;
    ensure!(ack[0] == 1, "响应未确认。");
    Ok(())
}
fn run() -> Result<()> {
    let args: Vec<_> = std::env::args().skip(1).collect();
    if !args.is_empty() {
        return setup::apply(&args);
    }
    let mut name = wide(SERVICE);
    let mut table = [
        SERVICE_TABLE_ENTRYW { lpServiceName: name.as_mut_ptr(), lpServiceProc: Some(service) },
        SERVICE_TABLE_ENTRYW { lpServiceName: null_mut(), lpServiceProc: None },
    ];
    if unsafe { StartServiceCtrlDispatcherW(table.as_mut_ptr()) } == 0 {
        return Err(platform::last_error().into());
    }
    Ok(())
}
fn main() {
    if let Err(err) = run() {
        eprintln!("快速索引组件未完成操作　{err}");
        std::process::exit(1)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn probe_isolated_named_pipe() {
        let name = format!("Moying.test.index.{}", std::process::id());
        let pipe = Pipe::server(&name, "D:P(D;;GA;;;NU)(A;;GA;;;SY)(A;;GRGW;;;IU)").unwrap();
        let client = std::thread::spawn(move || {
            let until = Instant::now() + Duration::from_secs(5);
            let p = Pipe::client(&name, until, &STOP).unwrap();
            let mut io = p.io(&STOP, until).unwrap();
            let mut req = [0; 37];
            req[..4].copy_from_slice(&MAGIC.to_le_bytes());
            io.write_all(&req).unwrap();
            let mut response = [0; 4];
            io.read_exact(&mut response).unwrap();
            assert_eq!(response, MAGIC.to_le_bytes());
            io.write_all(&[1]).unwrap()
        });
        serve_one(&pipe, &STOP).unwrap();
        client.join().unwrap()
    }
}
