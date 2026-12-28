//! 原生助手只接管一个普通截图键。权限申请只在用户明确启用时触发，启动恢复永远不申请新授权。
mod task;
use crate::app::{App, Bus};
use anyhow::{bail, ensure, Context, Result};
use platform::{pipe::Pipe, security::*, shell};
use settings::{Key, Settings};
use std::{
    io::{Read, Write},
    os::windows::io::{AsRawHandle, OwnedHandle},
    ptr::null_mut,
    sync::{
        atomic::{AtomicBool, Ordering},
        mpsc, Arc,
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};
use task::Task;
use windows_sys::Win32::{
    Foundation::*,
    Security::Cryptography::*,
    System::{Pipes::GetNamedPipeClientProcessId, Threading::*},
};
pub const MANAGE: &str = "--manage-screenshot-hotkey";
pub const SESSION: &str = "--session-screenshot-hotkey";
pub fn auxiliary(args: &[String]) -> Option<i32> {
    if args.first().is_none_or(|s| s != MANAGE && s != SESSION) {
        return None;
    }
    let [mode, op, id] = args else { return Some(1) };
    let Ok(pid) = id.parse::<u32>() else { return Some(1) };
    if task::verify_parent(pid).is_err() {
        return Some(2);
    }
    if mode == SESSION {
        return Some(if moying_hotkey::session(op, pid) { 0 } else { 1 });
    }
    if !matches!(op.as_str(), "install" | "remove") {
        return Some(1);
    }
    let result = (|| -> Result<()> {
        let _sta = platform::Apartment::sta()?;
        Task::new()?.change(op == "install")
    })();
    Some(if result.is_ok() { 0 } else { 1 })
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Request {
    Restore,
    Temporary,
    Grant,
    Revoke,
}
struct Connection {
    stop: Arc<AtomicBool>,
    thread: Option<JoinHandle<()>>,
}
impl Drop for Connection {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Release);
        if let Some(worker) = self.thread.take() {
            // 不在界面线程等待 UAC；尚未接管按键的连接会自行结束。
            if worker.is_finished() {
                let _ = worker.join();
            }
        }
    }
}
#[derive(Default)]
pub struct Authority {
    generation: u64,
    connection: Option<Connection>,
}

fn nonce() -> Result<String> {
    let mut bytes = [0; 16];
    ensure!(
        unsafe { BCryptGenRandom(null_mut(), bytes.as_mut_ptr(), 16, BCRYPT_USE_SYSTEM_PREFERRED_RNG) } == 0,
        "无法创建热键会话。"
    );
    Ok(platform::storage::hex(&bytes))
}
fn admin(owner: isize, args: &str) -> Result<OwnedHandle> {
    let exe = std::env::current_exe()?;
    let h = shell::launch_admin(owner as HWND, &exe, args)?;
    Ok(unsafe { owned(h as HANDLE) }?)
}
fn change(owner: isize, grant: bool) -> Result<()> {
    let h = admin(
        owner,
        &format!("{MANAGE} {} {}", if grant { "install" } else { "remove" }, std::process::id()),
    )?;
    let mut code = 1;
    unsafe {
        ensure!(
            WaitForSingleObject(h.as_raw_handle(), INFINITE) == WAIT_OBJECT_0
                && GetExitCodeProcess(h.as_raw_handle(), &mut code) != 0,
            "授权结果未知，请检查任务状态。"
        );
    }
    ensure!(code != 2, "请使用当前登录用户的管理员权限。");
    ensure!(code == 0, "更改截图快捷键授权失败，请检查任务计划程序和助手文件。");
    Ok(())
}
fn connect(
    owner: isize,
    bus: &Bus,
    key: Key,
    request: Request,
    generation: u64,
    stop: &AtomicBool,
) -> Result<()> {
    let _apt = platform::Apartment::mta()?;
    let task = Task::new()?;
    if request == Request::Revoke {
        change(owner, false)?;
        return Ok(());
    }
    // 托盘启动后未必打开过设置页，已有的可用授权以实际任务与助手映像为准。
    let request = if request == Request::Temporary && task.ready().unwrap_or(false) {
        Request::Restore
    } else {
        request
    };
    if request == Request::Grant && !task.ready()? {
        change(owner, true)?
    }
    if stop.load(Ordering::Acquire) {
        return Ok(());
    }
    let name = nonce()?;
    let pipe = Pipe::server(&name, &format!("D:P(D;;GA;;;NU)(A;;GA;;;{})", task.sid))?;
    let temp = if request == Request::Temporary {
        Some(admin(owner, &format!("{SESSION} {name} {}", std::process::id()))?)
    } else {
        task.run(&name)?;
        None
    };
    let mut io = pipe.io(stop, Instant::now() + Duration::from_secs(12))?;
    io.accept()?;
    let mut client = 0;
    ensure!(
        unsafe { GetNamedPipeClientProcessId(pipe.raw(), &mut client) } != 0 && same_session(client),
        "热键助手会话校验失败。"
    );
    let process = if let Some(child) = temp {
        ensure!(unsafe { GetProcessId(child.as_raw_handle()) } == client, "临时助手身份校验失败。");
        child
    } else {
        let handle = unsafe {
            owned(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SYNCHRONIZE, 0, client))
        }?;
        ensure!(task::process_path(handle.as_raw_handle())? == task.path, "助手映像路径校验失败。");
        handle
    };
    let mut ready = [0u8];
    io.read_exact(&mut ready)?;
    ensure!(ready == [1], "助手未能完成启动。");
    let (send, recv) = mpsc::channel();
    // 对端已就绪后才请主窗口释放原键。所有设置变更都通过代次丢弃失效交接。
    bus.post(move |app| {
        let ok = app.authority.generation == generation
            && app.keys.shot().is_some_and(|v| v.0 == key)
            && app.keys.delegate(key).is_ok();
        let _ = send.send(ok);
    });
    let deadline = Instant::now() + Duration::from_secs(9);
    loop {
        if stop.load(Ordering::Acquire) {
            return Ok(());
        }
        ensure!(Instant::now() < deadline, "热键交接超时。");
        match recv.recv_timeout(Duration::from_millis(35)) {
            Ok(true) => break,
            Err(mpsc::RecvTimeoutError::Timeout) => continue,
            _ => bail!("截图键已变化，已取消交接。"),
        }
    }
    let out = (|| -> Result<()> {
        io.until = Instant::now() + Duration::from_secs(5);
        io.write_all(&[2, key.mods as u8, key.vk as u8])?;
        let mut buf = [0u8; 4];
        io.read_exact(&mut buf)?;
        ensure!(buf == [0; 4], "快捷键交接失败（Windows {}）。", u32::from_le_bytes(buf));
        bus.post(move |app| {
            if app.authority.generation == generation {
                app.home.grant_busy = false;
                if request != Request::Temporary {
                    app.home.grant = true
                }
                app.root.repaint();
            }
        });
        loop {
            io.until = Instant::now() + Duration::from_secs(86400 * 60);
            let mut pressed = [0; 1];
            io.read_exact(&mut pressed)?;
            ensure!(pressed == [3], "快捷键助手返回了未知消息。");
            bus.post(move |app| {
                if app.authority.generation == generation && app.keys.delegated == Some(key) {
                    if let Some((_, cmd)) = app.keys.shot() {
                        if let Err(e) = app.dispatch_key(key, cmd) {
                            app.balloon("屏幕截图", &e.to_string())
                        }
                    }
                }
            });
        }
    })();
    pipe.disconnect();
    unsafe {
        WaitForSingleObject(process.as_raw_handle(), 2000);
    }
    out
}
impl App {
    pub fn inspect_grant(&mut self) {
        if self.preview || self.home.grant_busy {
            return;
        }
        let generation = self.authority.generation;
        let bus = self.bus.clone();
        thread::spawn(move || {
            let _com = platform::Apartment::mta();
            let ready = Task::new().and_then(|task| task.ready()).unwrap_or(false);
            bus.post(move |app| {
                if app.authority.generation == generation && !app.home.grant_busy {
                    app.home.grant = ready;
                    app.root.repaint()
                }
            })
        });
    }
    fn stop_helper(&mut self) -> Result<()> {
        self.authority.generation += 1;
        if let Some(mut session) = self.authority.connection.take() {
            session.stop.store(true, Ordering::Release);
            if self.keys.delegated.is_some() {
                if let Some(thread) = session.thread.take() {
                    let _ = thread.join();
                }
            }
        }
        self.home.grant_busy = false;
        self.keys.restore()?;
        self.root.repaint();
        Ok(())
    }
    fn trigger_helper(&mut self, request: Request) -> Result<()> {
        ensure!(!self.preview, "预览副本不修改管理员授权。");
        if request != Request::Revoke && elevated() {
            return Ok(());
        }
        let key = if request == Request::Revoke {
            Key::default()
        } else {
            self.keys.shot().context("请先启用全局快捷键并设置截图快捷键。")?.0
        };
        self.stop_helper()?;
        self.home.grant_busy = true;
        let (generation, bus, owner) = (self.authority.generation, self.bus.clone(), self.root.hwnd as isize);
        let stop = Arc::new(AtomicBool::new(false));
        let cancelled = stop.clone();
        let worker = thread::spawn(move || {
            let result = connect(owner, &bus, key, request, generation, &cancelled);
            if cancelled.load(Ordering::Acquire) {
                return;
            }
            bus.post(move |app| {
                if app.authority.generation != generation {
                    return;
                }
                let was_active = app.keys.delegated.is_some();
                let restored = app.stop_helper();
                if let Err(e) = restored {
                    app.balloon("普通截图快捷键恢复失败", &e.to_string())
                } else if request == Request::Revoke && result.is_ok() {
                    app.home.grant = false;
                    app.home.feedback = "已撤销管理员截图快捷键授权。".into();
                } else if request != Request::Restore || was_active {
                    if let Err(err) = result {
                        let notice = format!("{} 普通截图快捷键仍可用。", err);
                        app.home.feedback = notice.clone();
                        app.balloon("管理员窗口截图快捷键", &notice);
                    }
                }
                app.inspect_grant();
                app.root.repaint()
            })
        });
        self.authority.connection = Some(Connection { stop, thread: Some(worker) });
        self.root.repaint();
        Ok(())
    }
    pub fn automatic_hotkey(&mut self, previous: Option<&Settings>) -> Result<()> {
        if self.preview {
            return Ok(());
        }
        let auto = self.prefs.auto_elevate;
        let changed = previous.is_some_and(|old| old.auto_elevate != auto);
        let key = self.keys.shot().map(|v| v.0);
        let requested = previous.is_none()
            || changed
            || previous.is_some_and(|s| {
                s.shot_key != self.prefs.shot_key
                    || s.hotkeys != self.prefs.hotkeys
                    || s.screenshot != self.prefs.screenshot
            });
        if !requested {
            return Ok(());
        }
        if auto && key.is_some() {
            self.trigger_helper(if changed { Request::Grant } else { Request::Restore })
        } else {
            self.stop_helper()
        }
    }
    pub fn temporary_hotkey(&mut self) -> Result<()> {
        if self.authority.connection.is_some() {
            self.stop_helper()
        } else {
            self.trigger_helper(if self.home.grant { Request::Restore } else { Request::Temporary })
        }
    }
    pub fn authorize(&mut self, grant: bool) -> Result<()> {
        ensure!(!self.home.grant_busy, "正在更新授权，请稍后再试。");
        if grant{
            ensure!(self.prefs.auto_elevate,"请先保存自动授权设置。");
            self.trigger_helper(Request::Grant)
        }else if platform::confirm(self.root.hwnd,"撤销授权","将停止当前助手，删除此用户的墨影 2.0 截图快捷键任务和助手副本。保留普通截图和原有配置。确定撤销吗？"){
            self.trigger_helper(Request::Revoke)
        }else{Ok(())}
    }
}
