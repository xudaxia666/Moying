//! 主程序仅依赖状态协议。媒体组件缺失时仍可截图、搜索和编辑。
pub mod gif;
use anyhow::{bail, ensure, Context, Result};
use platform::Rect;
use serde::{Deserialize, Serialize};
use std::{
    fs,
    io::{BufRead, BufReader, Write},
    os::windows::process::CommandExt,
    path::{Path, PathBuf},
    process::{ChildStdin, Command, Stdio},
    thread,
};
#[derive(Serialize, Deserialize, Clone, Copy, PartialEq, Eq, Debug)]
pub enum Source {
    Display,
    Area,
    Window { hwnd: isize, pid: u32 },
}
#[derive(Serialize, Deserialize, Clone, Debug)]
pub struct Spec {
    pub bounds: Rect,
    pub display: Rect,
    pub device: String,
    pub source: Source,
    pub fps: u32,
    pub fixed: bool,
    pub folder: PathBuf,
    pub speaker: bool,
    pub mic: bool,
    pub cursor: bool,
    pub clicks: bool,
}
impl Spec {
    pub fn validate(&self) -> Result<()> {
        let r = self.bounds;
        ensure!(
            r.w >= 16 && r.h >= 16 && r.w.max(r.h) <= 16384 && (r.w as i64) * (r.h as i64) <= 64_000_000,
            "录制范围尺寸无效。"
        );
        ensure!(matches!(self.fps, 15 | 30 | 60), "请选择 15、30 或 60 帧。");
        if let Source::Window { hwnd, pid } = self.source {
            ensure!(hwnd != 0 && pid != 0, "所选窗口已失效。")
        } else {
            ensure!(self.display.encloses(self.bounds) && self.fixed, "录制区域超出当前显示器。")
        }
        ensure!(self.folder.is_absolute(), "请在通用设置选择完整的保存目录。");
        Ok(())
    }
    pub fn audio(&self) -> bool {
        self.mic || self.speaker
    }
}
pub const WORKER: &str = "--record-session";
#[derive(Clone, Copy, Debug, Serialize, Deserialize, PartialEq, Eq)]
pub enum Control {
    Pause,
    Resume,
    Stop,
}
#[derive(Debug, Serialize, Deserialize)]
pub enum Status {
    Started,
    Paused,
    Resumed,
    Finishing,
    Saved(PathBuf),
    Failed(String),
}

pub struct Recorder {
    input: ChildStdin,
}
impl Recorder {
    pub fn start(spec: Spec, send: impl Fn(Status) + Send + 'static) -> Result<Self> {
        spec.validate()?;
        let folder = spec.folder.clone();
        fs::create_dir_all(&folder)?;
        let root = platform::exe_dir();
        let worker = root.join("Moying.Recorder.exe");
        let worker = if !worker.exists() && root.join("moying-recorder.exe").exists() {
            root.join("moying-recorder.exe")
        } else {
            worker
        };
        ensure!(worker.is_file(), "缺少录屏组件，请使用完整安装包。");
        let mut child = Command::new(worker)
            .arg(WORKER)
            .current_dir(platform::child_dir(&root))
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .creation_flags(0x08000000)
            .spawn()
            .context("无法启动媒体组件，Windows N/KN 版请检查媒体功能包。")?;
        let mut input = child.stdin.take().unwrap();
        let output = child.stdout.take().unwrap();
        let result = writeln!(input, "{}", serde_json::to_string(&spec)?);
        thread::spawn(move || {
            let mut last = None;
            for line in BufReader::new(output).lines().map_while(Result::ok) {
                let Ok(state) = serde_json::from_str::<Status>(&line) else { continue };
                match state {
                    Status::Saved(_) | Status::Failed(_) => {
                        last = Some(state);
                        break;
                    }
                    _ => send(state),
                }
            }
            let ok = child.wait().is_ok_and(|v| v.success());
            let event = match last {
                Some(Status::Saved(path))
                    if ok && path.parent() == Some(folder.as_path()) && is_recording(&path) =>
                {
                    Status::Saved(path)
                }
                Some(Status::Failed(err)) => Status::Failed(err),
                _ => Status::Failed("录屏组件已中止，未发布视频。请检查系统媒体功能和保存目录。".into()),
            };
            send(event)
        });
        result.context("录屏组件不可用，Windows N/KN 版请检查媒体功能包。")?;
        Ok(Self { input })
    }
    pub fn control(&mut self, cmd: Control) -> Result<()> {
        if writeln!(self.input, "{}", serde_json::to_string(&cmd)?).is_err() {
            bail!("录屏进程已退出。")
        }
        Ok(())
    }
}
pub fn is_recording(path: &Path) -> bool {
    path.file_name()
        .and_then(|s| s.to_str())
        .is_some_and(|s| s.starts_with("录屏_") && s.ends_with(".mp4") && !s.ends_with(".recording.mp4"))
        && fs::symlink_metadata(path)
            .is_ok_and(|m| m.is_file() && !platform::storage::is_link(&m) && m.len() > 0)
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn no_cross_monitor_recording() {
        let mut spec = Spec {
            bounds: Rect::new(-100, 0, 400, 100),
            display: Rect::size(1200, 700),
            device: String::new(),
            source: Source::Area,
            fps: 30,
            fixed: true,
            folder: std::env::temp_dir(),
            speaker: false,
            mic: false,
            cursor: true,
            clicks: false,
        };
        assert!(spec.validate().is_err());
        spec.bounds.x = 10;
        assert!(spec.validate().is_ok());
        spec.fps = 99;
        assert!(spec.validate().is_err());
    }
}
