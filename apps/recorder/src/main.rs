mod audio;
mod encoder;
#[cfg(feature = "qa")]
mod qa;
mod screen;

use anyhow::{bail, ensure, Context, Result};
use encoder::{Encoder, Media, SECOND};
use platform::Pixels;
use recording::{Control, Spec, Status};
use std::{
    io::{self, BufRead, IsTerminal, Write},
    path::PathBuf,
    sync::mpsc::{self, Receiver, RecvTimeoutError},
    time::{Duration, Instant},
};

fn report(status: Status) -> Result<()> {
    let mut out = io::stdout().lock();
    writeln!(out, "{}", serde_json::to_string(&status)?)?;
    out.flush()?;
    Ok(())
}

/// 暂停时冻结所有媒体的公共时钟。每个视频帧都有严格递增的 100 纳秒时间戳。
struct Timeline {
    origin: Instant,
    paused_at: Option<Instant>,
}
impl Timeline {
    fn new() -> Self {
        Self { origin: Instant::now(), paused_at: None }
    }
    fn position(&self) -> i64 {
        (self.paused_at.unwrap_or_else(Instant::now).duration_since(self.origin).as_nanos() / 100) as i64
    }
    fn pause(&mut self) {
        if self.paused_at.is_none() {
            self.paused_at = Some(Instant::now())
        }
    }
    fn resume(&mut self) {
        if let Some(t) = self.paused_at.take() {
            self.origin += t.elapsed()
        }
    }
}

struct VideoClock {
    fps: i64,
    constant: bool,
    next: i64,
    first: i64,
    held: Pixels,
}
impl VideoClock {
    fn new(spec: &Spec, initial: Pixels) -> Self {
        Self { fps: spec.fps as i64, constant: spec.fixed, next: 0, first: 0, held: initial }
    }
    fn time(&self) -> i64 {
        self.next * SECOND / self.fps
    }
    fn send(&mut self, enc: &mut Encoder, elapsed: i64, fresh: Option<Pixels>) -> Result<()> {
        if self.constant {
            if let Some(frame) = fresh {
                self.held = frame
            }
            ensure!(elapsed - self.time() <= SECOND * 5, "当前设备不能及时编码，请降低帧率或缩小区域。");
            while self.time() <= elapsed {
                let start = self.time();
                self.next += 1;
                enc.frame(&self.held, start, self.time() - start)?
            }
        } else {
            // 无声窗口允许可变帧率。相同画面延长上一帧持续时间，静态画面定期提交。
            if elapsed > self.first
                && (fresh.as_ref().is_some_and(|p| p.bytes() != self.held.bytes())
                    || elapsed - self.first >= SECOND)
            {
                enc.frame(&self.held, self.first, elapsed - self.first)?;
                self.first = elapsed;
            }
            if let Some(frame) = fresh {
                self.held = frame
            }
            self.next = elapsed * self.fps / SECOND + 1
        }
        Ok(())
    }
    fn finish(&mut self, enc: &mut Encoder, elapsed: i64) -> Result<i64> {
        if self.constant {
            if elapsed > self.time() || self.next == 0 {
                self.send(enc, elapsed, None)?
            }
            Ok(self.time())
        } else {
            let end = elapsed.max(self.first + 1).max(SECOND / self.fps);
            enc.frame(&self.held, self.first, end - self.first)?;
            Ok(end)
        }
    }
}
fn record(spec: Spec, control: Receiver<Control>) -> Result<PathBuf> {
    spec.validate()?;
    let _apt = platform::Apartment::mta()?;
    let _media = Media::startup()?;
    let mut capture = screen::Screen::new(&spec)?;
    let mut sound = audio::Sound::open(&spec)?;
    let size = capture.size();
    let mut encoder = Encoder::new(&spec.folder, size.w as _, size.h as _, spec.fps, spec.audio())?;
    let temp = encoder.temporary_path();
    let result = (move || -> Result<PathBuf> {
        let begin = Instant::now();
        let first = loop {
            if let Some(frame) = capture.read(&spec)? {
                break frame;
            }
            ensure!(
                begin.elapsed() < Duration::from_secs(6),
                "{} 未返回第一帧，请检查目标窗口。",
                capture.name()
            );
            std::thread::sleep(Duration::from_millis(6));
        };
        let mut video = VideoClock::new(&spec, first);
        sound.start()?;
        let mut clock = Timeline::new();
        report(Status::Started)?;
        video.send(&mut encoder, 0, None)?;
        loop {
            let delay = if clock.paused_at.is_some() {
                Duration::from_millis(300)
            } else {
                Duration::from_nanos((video.time() - clock.position()).clamp(0, 155_000) as u64 * 100)
            };
            match control.recv_timeout(delay) {
                Ok(Control::Stop) | Err(RecvTimeoutError::Disconnected) => break,
                Ok(Control::Pause) if clock.paused_at.is_none() => {
                    clock.pause();
                    sound.tick(clock.position(), true, &encoder)?;
                    sound.pause()?;
                    report(Status::Paused)?;
                    continue;
                }
                Ok(Control::Resume) if clock.paused_at.is_some() => {
                    // 丢弃暂停期间帧池中的旧画面，重新开始录制后只继续写入当前内容。
                    for _ in 0..3 {
                        let _ = capture.read(&spec)?;
                    }
                    sound.start()?;
                    clock.resume();
                    report(Status::Resumed)?;
                    continue;
                }
                _ => {}
            }
            if clock.paused_at.is_some() {
                continue;
            }
            let now = clock.position();
            if video.time() <= now {
                let fresh = capture.read(&spec)?;
                video.send(&mut encoder, now, fresh)?;
            }
            sound.tick(clock.position(), false, &encoder)?;
        }
        clock.pause();
        let _ = report(Status::Finishing);
        let end = video.finish(&mut encoder, clock.position())?;
        sound.tick(end, true, &encoder)?;
        drop(sound);
        drop(capture);
        encoder.finish()
    })();
    // 编码或设备出错时保留已有的非空临时文件。只有 Finalize 和原子改名都成功才上报 Saved。
    if result.is_err() && temp.metadata().is_ok_and(|m| m.len() > 0) {
        return result
            .with_context(|| format!("录制中断，临时文件可能无法播放，已保留在 {}。", temp.display()));
    }
    result
}
fn serve() -> Result<()> {
    ensure!(!io::stdin().is_terminal() && !io::stdout().is_terminal(), "只接受主程序的录制请求。");
    let mut packet = String::new();
    io::stdin().read_line(&mut packet)?;
    ensure!(packet.len() <= 131072, "无效的录制配置。");
    let spec: Spec = serde_json::from_str(&packet).context("录制配置不完整")?;
    let (tx, rx) = mpsc::channel();
    std::thread::spawn(move || {
        for msg in io::stdin().lock().lines().map_while(Result::ok) {
            if let Ok(cmd) = serde_json::from_str::<Control>(&msg) {
                if tx.send(cmd).is_err() || cmd == Control::Stop {
                    break;
                }
            }
        }
    });
    let file = record(spec, rx)?;
    report(Status::Saved(file))
}
fn run() -> Result<()> {
    #[cfg(feature = "qa")]
    if let Some(dir) =
        std::env::args_os().nth(1).filter(|_| std::env::args().nth(2).as_deref() == Some("--verify"))
    {
        return qa::verify(&PathBuf::from(dir));
    }
    if std::env::args().nth(1).as_deref() == Some(recording::WORKER) {
        return serve();
    }
    bail!("请通过墨影工具条开始录制。")
}
fn main() {
    if let Err(error) = run() {
        if std::env::args().nth(1).as_deref() == Some(recording::WORKER) {
            let _ = report(Status::Failed(format!("{error:#}")));
        } else {
            eprintln!("{error:#}")
        }
        std::process::exit(1)
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn clock_excludes_pause() {
        let mut clock = Timeline::new();
        clock.pause();
        let t = clock.position();
        std::thread::sleep(Duration::from_millis(30));
        assert_eq!(clock.position(), t);
        clock.resume();
        assert!(clock.position() - t < SECOND / 40);
    }
}
