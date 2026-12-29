//! 更新检查和下载不占用消息线程。安装器只在用户点击后启动，完成预检后
//! 再回到主线程核对当前工作，避免下载期间新开始的截图或录制被中断。
use crate::{
    app::{App, Bus},
    home::Page,
};
use anyhow::{ensure, Context, Result};
use moying_update::{Update, SETUP};
use platform::{
    shell,
    storage::{self, is_link},
};
use serde::{Deserialize, Serialize};
use std::{
    cell::Cell,
    fs::{self, File, OpenOptions},
    io::Write,
    os::windows::fs::OpenOptionsExt,
    path::{Path, PathBuf},
    process::{Child, Command},
    sync::{atomic::Ordering, Arc},
    thread,
    time::Duration,
};
use text::worker::{token, Cancel};
use ui::window as win;
use windows_sys::Win32::{
    Storage::FileSystem::{
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ, FILE_SHARE_WRITE,
    },
    UI::WindowsAndMessaging::IsIconic,
};

pub const CHECK_TIMER: usize = 107;
pub const APPLY_TIMER: usize = 108;
const DAY: i64 = 24 * 3600;
const PART: &str = "download.part";

#[derive(Debug)]
pub enum Action {
    Show,
    Check,
    Install,
    Cancel,
    Later,
    Skip,
    Notes,
}
#[derive(Default, PartialEq, Eq)]
pub enum Phase {
    #[default]
    Idle,
    Checking,
    Current,
    Available,
    Downloading(u8),
    Ready,
    Preparing,
    Failed,
}
#[derive(Default)]
pub struct Updater {
    pub phase: Phase,
    pub release: Option<Update>,
    pub message: String,
    pub balloon: Cell<bool>,
    cancel: Cancel,
    automatic: bool,
    package: Option<Package>,
    child: Option<Child>,
}
impl Updater {
    pub fn menu(&self) -> &'static str {
        match self.phase {
            Phase::Downloading(_) | Phase::Preparing => "查看更新进度…",
            Phase::Ready => "安装已下载的更新…",
            Phase::Available => "发现新版本…",
            _ => "检查更新…",
        }
    }
    pub fn installing(&self) -> bool {
        self.child.is_some()
    }
    fn busy(&self) -> bool {
        matches!(self.phase, Phase::Checking | Phase::Downloading(_) | Phase::Preparing)
    }
    fn reset(&mut self) {
        *self = Self::default();
    }
}
impl Drop for Updater {
    fn drop(&mut self) {
        self.cancel.store(true, Ordering::Release);
    }
}

#[derive(Serialize, Deserialize)]
struct Reminder {
    version: String,
    until: Option<i64>,
}
impl Reminder {
    fn muted(&self, v: &str, now: i64) -> bool {
        self.version == v && self.until.is_none_or(|end| end > now)
    }
}

fn reminder_path(data: &Path) -> PathBuf {
    use sha2::{Digest, Sha256};
    let dir = platform::exe_dir();
    let id = storage::hex(&Sha256::digest(dir.as_os_str().as_encoded_bytes()));
    data.join("Updates").join(format!("{id}.json"))
}

struct Package {
    stage: PathBuf,
    // 验签开始直至交接完成都不允许其他句柄修改或删除安装包。
    lock: Option<File>,
    directory: Option<File>,
    committed: bool,
}
impl Drop for Package {
    fn drop(&mut self) {
        self.lock.take();
        self.directory.take();
        if !self.committed {
            remove_stage(&self.stage);
        }
    }
}
fn remove_stage(stage: &Path) -> bool {
    if !stage.symlink_metadata().is_ok_and(|m| m.is_dir() && !is_link(&m)) {
        return true;
    }
    let _ = fs::remove_file(stage.join("ready"));
    let _ = fs::remove_file(stage.join(PART));
    let _ = fs::remove_file(stage.join(SETUP));
    fs::remove_dir(stage).is_ok()
}
pub fn cleanup(name: &str, background: bool) {
    if !moying_update::stage_name(name) {
        return;
    }
    let stage = platform::exe_dir().join(name);
    let finish = move || {
        // 新进程启动时安装器可能尚未退出。只清理本次交接的固定文件。
        for _ in 0..40 {
            if remove_stage(&stage) {
                break;
            }
            thread::sleep(Duration::from_millis(250));
        }
    };
    if background {
        thread::spawn(finish);
    } else {
        // 另一个副本已接管托盘，当前进程即将返回，不能让后台线程随之提前结束。
        finish();
    }
}

impl Package {
    fn create(dir: &Path) -> Result<Self> {
        let stage = storage::temporary(dir, "update");
        ensure!(platform::wide(&stage).len() < 235, "安装路径过长，请手动升级。");
        fs::create_dir(&stage).context("程序目录不可写，无法下载更新。")?;
        let mut package = Self { stage, lock: None, directory: None, committed: false };
        let directory = OpenOptions::new()
            .read(true)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS)
            .open(&package.stage)?;
        ensure!(!is_link(&directory.metadata()?), "暂存目录不能是链接。");
        package.directory = Some(directory);
        Ok(package)
    }
    fn download(release: &Update, cancel: &Cancel, bus: &Bus) -> Result<Self> {
        let dir = platform::exe_dir();
        moying_update::verify_host(&dir)?;
        let mut package = Self::create(&dir)?;
        let part = package.stage.join(PART);
        let mut output = File::create_new(&part)?;
        let mut received = 0;
        let mut progress = 0;
        let proof = release.download(cancel, |chunk| {
            output.write_all(chunk)?;
            received += chunk.len() as u64;
            let percent = (received * 100 / release.size) as u8;
            if percent != progress {
                progress = percent;
                let id = cancel.clone();
                bus.post(move |app| {
                    let u = &mut app.home.updates;
                    if Arc::ptr_eq(&u.cancel, &id) && matches!(u.phase, Phase::Downloading(_)) {
                        u.phase = Phase::Downloading(percent);
                        app.root.repaint();
                    }
                });
            }
            Ok(())
        })?;
        ensure!(received == release.size, "安装包未下载完整。");
        output.sync_all()?;
        drop(output);
        package.verify(release, &proof)?;
        Ok(package)
    }
    fn verify(&mut self, release: &Update, proof: &[u8]) -> Result<()> {
        let path = self.stage.join(SETUP);
        let part = self.stage.join(PART);
        // 不给未验证的下载内容可执行扩展名。改名后对锁定的实际启动文件再验一次。
        moying_update::verify_setup(&release.version, File::open(&part)?, proof)?;
        ensure!(!path.try_exists()?, "更新文件已被占用。");
        fs::rename(part, &path)?;
        let file = OpenOptions::new()
            .read(true)
            .share_mode(FILE_SHARE_READ)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
            .open(path)?;
        let meta = file.metadata()?;
        ensure!(!is_link(&meta) && meta.is_file() && meta.len() == release.size, "下载文件已变化。");
        moying_update::verify_setup(&release.version, &file, proof)?;
        self.lock = Some(file);
        Ok(())
    }
}

impl App {
    pub fn schedule_updates(&mut self) {
        win::cancel_timer(self.root.hwnd, CHECK_TIMER);
        if !self.preview && self.prefs.check_updates && platform::exe_dir().join("Moying.sig").is_file() {
            win::timer(self.root.hwnd, CHECK_TIMER, 15_000);
        } else if self.home.updates.automatic {
            self.home.updates.reset();
        }
    }
    pub fn auto_check(&mut self) {
        if self.preview || !self.prefs.check_updates {
            return;
        }
        win::timer(self.root.hwnd, CHECK_TIMER, DAY as u32 * 1000);
        if self.home.updates.package.is_none()
            && !(self.home.page == Page::About
                && win::visible(self.root.hwnd)
                && self.home.updates.release.is_some())
        {
            self.check_update(true);
        }
    }
    pub fn show_update(&mut self) {
        if self.home.page == Page::Home {
            self.home.reset(&self.prefs);
            self.inspect_grant();
        }
        self.open_home(Page::About);
    }
    pub fn check_update(&mut self, automatic: bool) {
        let u = &mut self.home.updates;
        if u.busy() || u.package.is_some() {
            if !automatic {
                u.automatic = false;
            }
            return;
        }
        u.reset();
        u.phase = Phase::Checking;
        u.automatic = automatic;
        let cancel = u.cancel.clone();
        let bus = self.bus.clone();
        let data = self.data.clone();
        self.root.repaint();
        thread::spawn(move || {
            let result = moying_update::latest(&cancel);
            let reminder = fs::read(reminder_path(&data))
                .ok()
                .and_then(|bytes| serde_json::from_slice::<Reminder>(&bytes).ok());
            bus.post(move |app| {
                if Arc::ptr_eq(&app.home.updates.cancel, &cancel) {
                    app.checked_update(result, reminder);
                }
            });
        });
    }
    fn checked_update(&mut self, result: Result<Option<Update>>, reminder: Option<Reminder>) {
        let u = &mut self.home.updates;
        match result {
            Ok(None) => u.phase = Phase::Current,
            Ok(Some(release)) => {
                if u.automatic
                    && reminder.is_some_and(|r| r.muted(&release.version, chrono::Utc::now().timestamp()))
                {
                    u.phase = Phase::Idle;
                } else {
                    let title = format!("墨影 {} 可用", release.version);
                    u.release = Some(release);
                    u.phase = Phase::Available;
                    if u.automatic
                        && !self.recording_busy()
                        && !self.scroll_busy()
                        && self.panels.find::<crate::editor::Editor>().is_none()
                    {
                        self.balloon(&title, "点击查看更新内容，选择方便的时间安装。");
                        self.home.updates.balloon.set(true);
                    }
                }
            }
            Err(error) => {
                u.phase = Phase::Failed;
                u.message = format!("检查失败 · {error}");
            }
        }
        self.root.repaint();
    }
    fn defer_update(&mut self, skip: bool) -> Result<()> {
        let u = &mut self.home.updates;
        ensure!(!u.busy(), "请先取消下载。");
        let version = u.release.as_ref().context("请先检查更新。")?.version.clone();
        let reminder = Reminder { version, until: (!skip).then(|| chrono::Utc::now().timestamp() + DAY) };
        storage::atomic_write(&reminder_path(&self.data), &serde_json::to_vec(&reminder)?, false)?;
        u.reset();
        u.message = if skip { "已跳过此版本，仍可手动检查。" } else { "明天再提醒你。" }.into();
        if !skip && self.prefs.check_updates && !self.preview {
            win::timer(self.root.hwnd, CHECK_TIMER, DAY as u32 * 1000);
        }
        Ok(())
    }
    fn can_restart(&self) -> Result<()> {
        ensure!(!self.preview, "预览模式仅支持检查更新。");
        ensure!(!platform::security::elevated(), "请用普通用户权限运行墨影后更新。");
        ensure!(
            self.home.page == Page::About
                && win::visible(self.root.hwnd)
                && unsafe { IsIconic(self.root.hwnd) } == 0,
            "已下载，回到此页即可安装。"
        );
        ensure!(!self.home.unsaved(), "请先返回设置，保存或取消修改。");
        ensure!(!self.recording_busy(), "请先完成录屏或导出。");
        ensure!(
            self.panels.find::<crate::editor::Editor>().is_none() && !self.scroll_busy(),
            "请先完成或取消截图。"
        );
        ensure!(
            !self.delivery.busy()
                && !self.panels.any_busy()
                && !self.search.clearing
                && !self.home.grant_busy
                && !self.panels.has_modal(),
            "请先完成正在进行的操作。"
        );
        ensure!(!self.panels.any_visible(), "请先处理并关闭其他墨影窗口和贴图。");
        Ok(())
    }
    fn start_update(&mut self) -> Result<()> {
        self.can_restart()?;
        let u = &mut self.home.updates;
        ensure!(!u.busy(), "正在处理更新。");
        let release = u.release.clone().context("请先检查更新。")?;
        u.automatic = false;
        u.message.clear();
        if let Some(package) = &u.package {
            let child = Command::new(package.stage.join(SETUP))
                .arg("/MOYINGUPDATE")
                .current_dir(&package.stage)
                .spawn()
                .context("无法启动安装器。")?;
            u.child = Some(child);
            u.phase = Phase::Preparing;
            win::timer(self.root.hwnd, APPLY_TIMER, 200);
            return Ok(());
        }
        u.cancel = token();
        let cancel = u.cancel.clone();
        u.phase = Phase::Downloading(0);
        let bus = self.bus.clone();
        thread::spawn(move || {
            let result = Package::download(&release, &cancel, &bus);
            bus.post(move |app| {
                let u = &mut app.home.updates;
                if !Arc::ptr_eq(&u.cancel, &cancel) {
                    return;
                }
                match result {
                    Ok(package) => {
                        u.package = Some(package);
                        u.phase = Phase::Ready;
                        app.update_action(Action::Install);
                    }
                    Err(error) => {
                        u.phase = Phase::Available;
                        u.message = format!("下载失败 · {error}");
                    }
                }
                app.root.repaint();
            });
        });
        Ok(())
    }
    pub fn poll_installer(&mut self) {
        let u = &mut self.home.updates;
        let Some(child) = u.child.as_mut() else {
            return;
        };
        let package = u.package.as_ref().unwrap();
        let ready = package.stage.join("ready");
        if !matches!(child.try_wait(), Ok(None)) {
            win::cancel_timer(self.root.hwnd, APPLY_TIMER);
            u.child = None;
            u.phase = Phase::Ready;
            if u.message.is_empty() {
                u.message = "安装预检失败，请核对安装文件和目录权限。".into();
            }
        } else if ready.is_file() {
            if let Err(error) = self.can_restart() {
                let _ = fs::remove_file(&ready);
                self.home.updates.message = error.to_string();
            } else {
                let package = self.home.updates.package.as_mut().unwrap();
                if fs::rename(&ready, package.stage.join("apply")).is_ok() {
                    package.committed = true;
                    self.exiting = true;
                }
            }
        }
        if self.home.page == Page::About {
            self.root.repaint();
        }
    }
    pub fn update_action(&mut self, action: Action) {
        let result =
            match action {
                Action::Show => {
                    self.show_update();
                    Ok(())
                }
                Action::Check => {
                    self.check_update(false);
                    Ok(())
                }
                Action::Install => self.start_update(),
                Action::Later | Action::Skip => self.defer_update(matches!(action, Action::Skip)),
                Action::Notes => {
                    let url =
                        self.home.updates.release.as_ref().map(Update::page).unwrap_or_else(|| {
                            concat!(env!("CARGO_PKG_REPOSITORY"), "/releases/latest").into()
                        });
                    shell::open(self.root.hwnd, &url)
                }
                Action::Cancel => {
                    let u = &mut self.home.updates;
                    if matches!(u.phase, Phase::Downloading(_)) {
                        u.cancel.store(true, Ordering::Release);
                        u.cancel = token();
                        u.phase = Phase::Available;
                        u.message = "已取消下载。".into();
                    } else if u.phase == Phase::Checking {
                        u.reset();
                    }
                    Ok(())
                }
            };
        if let Err(error) = result {
            self.home.updates.message = error.to_string();
        }
        self.root.repaint();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn untrusted_package_never_gets_an_executable_name() {
        let mut package = Package::create(&std::env::temp_dir()).unwrap();
        let stage = package.stage.clone();
        let release = Update { version: "2.1.0".into(), notes: String::new(), size: 6 };
        fs::write(stage.join(PART), b"sample").unwrap();
        assert!(package.verify(&release, &[0; 136]).is_err());
        assert!(!stage.join(SETUP).exists());
        drop(package);
        assert!(!stage.exists());
    }
    #[test]
    #[ignore = "使用当前版本的本地正式包验证真实下载暂存、文件占用和清理，不运行安装器"]
    fn signed_staging() -> Result<()> {
        let version = moying_update::VERSION;
        let artifacts = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../artifacts");
        let name = format!("Moying-{version}-win-x64-Setup.exe");
        let installer = artifacts.join(&name);
        let proof = fs::read(artifacts.join(format!("{name}.sig")))?;
        let mut package = Package::create(&std::env::temp_dir())?;
        let stage = package.stage.clone();
        let size = fs::copy(installer, stage.join(PART))?;
        package.verify(&Update { version: version.into(), notes: String::new(), size }, &proof)?;
        assert!(OpenOptions::new().write(true).open(stage.join(SETUP)).is_err());
        drop(package);
        assert!(!stage.exists());
        Ok(())
    }
    #[test]
    fn later_and_skip_only_apply_to_the_selected_release() {
        for until in [None, Some(20)] {
            let r = Reminder { version: "2.1.0".into(), until };
            assert!(r.muted("2.1.0", 19));
            assert_eq!(r.muted("2.1.0", 20), until.is_none());
            assert!(!r.muted("2.1.1", 19));
        }
    }
}
