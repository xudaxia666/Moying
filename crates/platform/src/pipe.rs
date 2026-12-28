//! 本机命名管道。创建时拒绝远程连接，取消后必须等重叠操作完成才能归还缓冲区。
use crate::{last_error, security::owned, wide};
use std::{
    io::{self, Read, Write},
    os::windows::io::{AsRawHandle, OwnedHandle},
    ptr::{null, null_mut},
    sync::atomic::{AtomicBool, Ordering},
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Foundation::*,
    Security::{Authorization::*, SECURITY_ATTRIBUTES},
    Storage::FileSystem::*,
    System::{Pipes::*, Threading::CreateEventW, IO::*},
};

pub struct Pipe(OwnedHandle);
impl Pipe {
    pub fn raw(&self) -> HANDLE {
        self.0.as_raw_handle()
    }
    pub fn server(name: &str, sddl: &str) -> io::Result<Self> {
        unsafe {
            let mut descriptor = null_mut();
            if ConvertStringSecurityDescriptorToSecurityDescriptorW(
                wide(sddl).as_ptr(),
                SDDL_REVISION_1,
                &mut descriptor,
                null_mut(),
            ) == 0
            {
                return Err(last_error());
            }
            let sa = SECURITY_ATTRIBUTES {
                nLength: size_of::<SECURITY_ATTRIBUTES>() as u32,
                lpSecurityDescriptor: descriptor,
                bInheritHandle: 0,
            };
            let h = owned(CreateNamedPipeW(
                wide(format!(r"\\.\pipe\{name}")).as_ptr(),
                PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE | FILE_FLAG_OVERLAPPED,
                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
                1,
                65536,
                65536,
                0,
                &sa,
            ));
            LocalFree(descriptor);
            Ok(Self(h?))
        }
    }
    pub fn client(name: &str, deadline: Instant, stop: &AtomicBool) -> io::Result<Self> {
        let n = wide(format!(r"\\.\pipe\{name}"));
        loop {
            ready(deadline, stop)?;
            let opened = unsafe {
                owned(CreateFileW(
                    n.as_ptr(),
                    GENERIC_READ | GENERIC_WRITE,
                    0,
                    null(),
                    OPEN_EXISTING,
                    FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IMPERSONATION,
                    null_mut(),
                ))
            };
            match opened {
                Ok(h) => return Ok(Self(h)),
                Err(e) if e.raw_os_error() == Some(ERROR_PIPE_BUSY as i32) => unsafe {
                    WaitNamedPipeW(n.as_ptr(), 100);
                },
                Err(e) => return Err(e),
            }
        }
    }
    pub fn disconnect(&self) {
        unsafe {
            DisconnectNamedPipe(self.raw());
        }
    }
    pub fn io<'a>(&'a self, stop: &'a AtomicBool, until: Instant) -> io::Result<Channel<'a>> {
        let event = unsafe { owned(CreateEventW(null(), 1, 0, null()))? };
        Ok(Channel { pipe: self, stop, until, event })
    }
}
fn ready(deadline: Instant, stop: &AtomicBool) -> io::Result<()> {
    if stop.load(Ordering::Acquire) {
        return Err(io::Error::other("任务已停止"));
    }
    if Instant::now() >= deadline {
        return Err(io::ErrorKind::TimedOut.into());
    }
    Ok(())
}
pub struct Channel<'a> {
    pipe: &'a Pipe,
    stop: &'a AtomicBool,
    pub until: Instant,
    event: OwnedHandle,
}
impl Channel<'_> {
    pub fn accept(&mut self) -> io::Result<()> {
        let h = self.pipe.raw();
        self.overlapped(|ov| unsafe {
            if ConnectNamedPipe(h, ov) != 0 || GetLastError() == ERROR_PIPE_CONNECTED {
                1
            } else {
                0
            }
        })?;
        Ok(())
    }
    fn overlapped(&mut self, submit: impl FnOnce(*mut OVERLAPPED) -> i32) -> io::Result<usize> {
        ready(self.until, self.stop)?;
        unsafe {
            let h = self.pipe.raw();
            let mut ov = OVERLAPPED { hEvent: self.event.as_raw_handle(), ..Default::default() };
            if submit(&mut ov) == 0 {
                let e = GetLastError();
                if e != ERROR_IO_PENDING {
                    return Err(io::Error::from_raw_os_error(e as i32));
                }
            } else {
                // 客户端可能先于 ConnectNamedPipe 连接。此时 InternalHigh 为 0。
                return Ok(ov.InternalHigh);
            }
            let mut n = 0u32;
            loop {
                if let Err(err) = ready(self.until, self.stop) {
                    CancelIoEx(h, &ov);
                    GetOverlappedResult(h, &ov, &mut n, 1);
                    return Err(err);
                }
                let ms = self
                    .until
                    .saturating_duration_since(Instant::now())
                    .min(Duration::from_millis(120))
                    .as_millis()
                    .max(1) as u32;
                if GetOverlappedResultEx(h, &ov, &mut n, ms, 0) != 0 {
                    return Ok(n as usize);
                }
                let error = GetLastError();
                if error == WAIT_TIMEOUT {
                    continue;
                }
                return Err(io::Error::from_raw_os_error(error as i32));
            }
        }
    }
}
impl Read for Channel<'_> {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        if buf.is_empty() {
            return Ok(0);
        }
        let h = self.pipe.raw();
        self.overlapped(|ov| unsafe {
            ReadFile(h, buf.as_mut_ptr(), buf.len().min(65536) as u32, null_mut(), ov)
        })
    }
}
impl Write for Channel<'_> {
    fn write(&mut self, buf: &[u8]) -> io::Result<usize> {
        if buf.is_empty() {
            return Ok(0);
        }
        let h = self.pipe.raw();
        self.overlapped(|ov| unsafe {
            WriteFile(h, buf.as_ptr(), buf.len().min(65536) as u32, null_mut(), ov)
        })
    }
    fn flush(&mut self) -> io::Result<()> {
        Ok(())
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn local_duplex_and_cancel() {
        let name = format!("Moying.Test.{}", std::process::id());
        let p = Pipe::server(&name, "D:P(A;;GA;;;OW)(A;;GA;;;IU)(A;;GA;;;SY)").unwrap();
        let stop = AtomicBool::new(false);
        let until = Instant::now() + Duration::from_secs(4);
        let peer = std::thread::spawn(move || {
            let cancel = AtomicBool::new(false);
            let client = Pipe::client(&name, until, &cancel).unwrap();
            let mut io = client.io(&cancel, until).unwrap();
            io.write_all(b"abcd").unwrap();
            let mut bytes = [0; 7];
            io.read_exact(&mut bytes).unwrap();
            assert_eq!(&bytes, b"moying2");
            io.write_all(b"!").unwrap()
        });
        let mut io = p.io(&stop, until).unwrap();
        io.accept().unwrap();
        let mut buf = [0; 4];
        io.read_exact(&mut buf).unwrap();
        assert_eq!(&buf, b"abcd");
        io.write_all(b"moying2").unwrap();
        io.read_exact(&mut [0]).unwrap();
        peer.join().unwrap();
        p.disconnect();
        io.until = Instant::now() + Duration::from_millis(60);
        assert_eq!(io.accept().unwrap_err().kind(), io::ErrorKind::TimedOut)
    }
}
