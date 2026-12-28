//! 每种本地引擎最多一个可回收的进程。单独线程负责阻塞管道，外层可随时取消本次进程。
//! 不把图片、识别原文、翻译文本写入临时文件、命令行和日志。
use anyhow::{bail, ensure, Context, Result};
use std::{
    io::{self, IsTerminal, Read, Write},
    os::windows::process::CommandExt,
    process::{Child, Command, Stdio},
    sync::{
        atomic::{AtomicBool, Ordering},
        mpsc::{self, Receiver, RecvTimeoutError, Sender},
    },
    thread,
    time::{Duration, Instant},
};
const MAX: usize = 68 * 1024 * 1024;
fn read_packet(input: &mut impl Read) -> io::Result<Vec<u8>> {
    let mut len = [0u8; 4];
    input.read_exact(&mut len)?;
    let n = u32::from_le_bytes(len) as usize;
    if n > MAX {
        return Err(io::Error::other("本地任务超出大小限制"));
    }
    let mut bytes = vec![0; n];
    input.read_exact(&mut bytes)?;
    Ok(bytes)
}
fn write_packet(output: &mut impl Write, data: &[u8]) -> io::Result<()> {
    if data.len() > MAX {
        return Err(io::Error::other("本地任务超出大小限制"));
    }
    output.write_all(&(data.len() as u32).to_le_bytes())?;
    output.write_all(data)?;
    output.flush()
}
pub fn serve(mut execute: impl FnMut(&[u8]) -> Result<Vec<u8>>) -> Result<()> {
    ensure!(!io::stdin().is_terminal() && !io::stdout().is_terminal(), "本地引擎只接受管道请求。");
    let (mut input, mut output) = (io::stdin().lock(), io::stdout().lock());
    loop {
        let data = match read_packet(&mut input) {
            Ok(v) => v,
            Err(e) if e.kind() == io::ErrorKind::UnexpectedEof => return Ok(()),
            Err(e) => return Err(e.into()),
        };
        let mut reply = match execute(&data) {
            Ok(bytes) => {
                let mut out = Vec::with_capacity(bytes.len() + 1);
                out.push(0);
                out.extend_from_slice(&bytes);
                out
            }
            Err(e) => {
                let mut out = vec![1];
                out.extend_from_slice(e.to_string().as_bytes());
                out
            }
        };
        write_packet(&mut output, &reply)?;
        reply.fill(0);
    }
}
pub use language::cancel::{check, token, Cancel};
struct Request {
    input: Vec<u8>,
    cancel: Cancel,
    reply: Sender<Result<Vec<u8>>>,
}
struct Session {
    child: Child,
    write: Sender<Vec<u8>>,
    read: Receiver<io::Result<Vec<u8>>>,
}
impl Session {
    fn create(arg: &str) -> Result<Self> {
        let mut child = Command::new(std::env::current_exe()?)
            .arg(arg)
            .current_dir(platform::child_dir(&platform::exe_dir()))
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .creation_flags(0x08000000)
            .spawn()?;
        let mut output = child.stdin.take().unwrap();
        let mut input = child.stdout.take().unwrap();
        let (write, rx) = mpsc::channel::<Vec<u8>>();
        let (tx, read) = mpsc::channel();
        thread::spawn(move || {
            while let Ok(mut data) = rx.recv() {
                let result = write_packet(&mut output, &data).and_then(|_| read_packet(&mut input));
                data.fill(0);
                let broken = result.is_err();
                if tx.send(result).is_err() || broken {
                    break;
                }
            }
        });
        Ok(Self { child, write, read })
    }
    fn request(&mut self, data: Vec<u8>, timeout: Duration, cancel: &AtomicBool) -> Result<Vec<u8>> {
        self.write.send(data).map_err(|_| anyhow::anyhow!("引擎连接已关闭"))?;
        let start = Instant::now();
        loop {
            check(cancel)?;
            ensure!(start.elapsed() < timeout, "本地引擎处理超时，请缩小选区或缩短原文后重试。");
            match self.read.recv_timeout(Duration::from_millis(35)) {
                Ok(Ok(data)) if data.first() == Some(&0) => return Ok(data[1..].to_vec()),
                Ok(Ok(data)) if data.first() == Some(&1) => bail!("{}", String::from_utf8_lossy(&data[1..])),
                Err(RecvTimeoutError::Timeout) => continue,
                _ => bail!("本地引擎已停止。请重试或检查安装目录中的原生组件。"),
            }
        }
    }
}
impl Drop for Session {
    fn drop(&mut self) {
        if self.child.try_wait().ok().flatten().is_none() {
            let _ = self.child.kill();
        }
        let _ = self.child.wait();
    }
}
#[derive(Clone)]
pub struct Worker(Sender<Request>);
impl Worker {
    pub fn start(arg: &'static str, timeout: u64, idle: u64) -> Self {
        let (tx, rx) = mpsc::channel::<Request>();
        thread::spawn(move || {
            let mut session = None;
            loop {
                let req = if session.is_some() {
                    match rx.recv_timeout(Duration::from_secs(idle)) {
                        Ok(v) => v,
                        Err(RecvTimeoutError::Timeout) => {
                            session = None;
                            continue;
                        }
                        Err(RecvTimeoutError::Disconnected) => break,
                    }
                } else {
                    let Ok(req) = rx.recv() else { break };
                    req
                };
                if req.cancel.load(Ordering::Acquire) {
                    let _ = req.reply.send(Err(anyhow::anyhow!("已取消")));
                    continue;
                }
                let result = (|| {
                    if session.is_none() {
                        session = Some(Session::create(arg)?)
                    }
                    session.as_mut().unwrap().request(req.input, Duration::from_secs(timeout), &req.cancel)
                })();
                if result.is_err() {
                    session = None
                }
                let _ = req.reply.send(result);
            }
        });
        Self(tx)
    }
    pub fn call(&self, input: Vec<u8>, cancel: &Cancel) -> Result<Vec<u8>> {
        check(cancel)?;
        let (reply, rx) = mpsc::channel();
        self.0.send(Request { input, cancel: cancel.clone(), reply }).context("本地任务队列已关闭")?;
        loop {
            check(cancel)?;
            match rx.recv_timeout(Duration::from_millis(80)) {
                Ok(v) => return v,
                Err(RecvTimeoutError::Timeout) => {}
                Err(_) => bail!("本地引擎已停止。"),
            }
        }
    }
}
