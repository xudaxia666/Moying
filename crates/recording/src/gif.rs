use anyhow::{ensure, Context, Result};
use platform::storage::{is_link, temporary};
use std::{
    env,
    ffi::OsStr,
    fs,
    os::windows::process::CommandExt,
    path::{Path, PathBuf},
    process::Command,
};

struct Temp(PathBuf);
impl Drop for Temp {
    fn drop(&mut self) {
        let _ = fs::remove_file(&self.0);
    }
}
pub fn ffmpeg() -> Result<PathBuf> {
    std::iter::once(platform::exe_dir().join("tools"))
        .chain(env::split_paths(&env::var_os("PATH").unwrap_or_default()))
        .filter(|p| p.is_absolute())
        .map(|p| p.join("ffmpeg.exe"))
        .find(|p| p.is_file())
        .context("未找到 FFmpeg。请将 ffmpeg.exe 放在墨影的 tools 目录后重新导出。")
}
pub fn export(video: &Path, destination: &Path) -> Result<()> {
    let ffmpeg = ffmpeg()?;
    let parent = destination.parent().context("导出路径无效")?;
    let tmp = Temp(temporary(parent, "gif"));
    let palette = Temp(temporary(&env::temp_dir(), "png"));
    let version = || -> Result<_> {
        if !destination.try_exists()? {
            return Ok(None);
        }
        let m = destination.symlink_metadata()?;
        ensure!(m.is_file() && !is_link(&m), "不能覆盖目标文件。");
        Ok(Some((m.len(), m.modified()?)))
    };
    let previous = version()?;
    let run = |args: &[&OsStr]| -> Result<()> {
        let info = Command::new(&ffmpeg)
            .creation_flags(0x08000000)
            .args(["-hide_banner", "-nostdin", "-loglevel", "error", "-n"])
            .args(args)
            .output()?;
        ensure!(
            info.status.success(),
            "GIF 导出失败，{}",
            String::from_utf8_lossy(&info.stderr).chars().take(440).collect::<String>()
        );
        Ok(())
    };
    let filter = "fps=12,scale=w='min(960,iw)':h=-1:flags=lanczos";
    // 分两次生成调色板和动图，长视频不缓存所有帧。
    run(&[
        "-i".as_ref(),
        video.as_os_str(),
        "-vf".as_ref(),
        format!("{filter},palettegen=stats_mode=diff").as_ref(),
        "-frames:v".as_ref(),
        "1".as_ref(),
        "-update".as_ref(),
        "1".as_ref(),
        palette.0.as_os_str(),
    ])?;
    run(&[
        "-i".as_ref(),
        video.as_os_str(),
        "-i".as_ref(),
        palette.0.as_os_str(),
        "-filter_complex".as_ref(),
        format!("[0:v]{filter}[v];[v][1:v]paletteuse=dither=sierra2_4a").as_ref(),
        "-an".as_ref(),
        "-loop".as_ref(),
        "0".as_ref(),
        tmp.0.as_os_str(),
    ])?;
    ensure!(tmp.0.metadata()?.len() > 0, "编码器没有生成动图。");
    ensure!(version()? == previous, "目标文件在导出过程中已变化，请换一个文件名。");
    if previous.is_some() {
        fs::rename(&tmp.0, destination)?
    } else {
        ensure!(
            unsafe {
                windows_sys::Win32::Storage::FileSystem::MoveFileW(
                    platform::wide(&tmp.0).as_ptr(),
                    platform::wide(destination).as_ptr(),
                )
            } != 0,
            "无法保存动图，请检查文件名是否重复。"
        )
    }
    Ok(())
}
