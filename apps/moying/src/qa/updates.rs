//! 只用本地样例回放各状态。交互验证使用隔离桌面和独立数据目录。
use super::*;
use crate::{
    home::{self, about, Home},
    update::Phase,
};
use moying_update::Update;
use windows_sys::Win32::UI::Input::KeyboardAndMouse::VK_ESCAPE;

fn release() -> Update {
    Update {
        version: "2.1.0".into(),
        size: 14_234_000,
        notes: "优化截图工具栏的位置，框选时更容易看清边缘。修复高缩放屏幕上部分文本显示不完整的问题，改进长截图的拼接效果。".into(),
    }
}

pub(super) fn render(app: &App, out: &std::path::Path, f: &Factory) -> Result<()> {
    let mut home = Home::new(&app.prefs, false);
    home.page = Page::About;
    home.art.ensure(home.page)?;
    for (screen, percent, px) in [(1366, 100, 14), (1920, 125, 16), (1366, 200, 18)] {
        let scale = percent as f32 / 100.;
        let screen_h = if screen == 1366 { 768 } else { 1080 };
        let size = Rect::size(about::SIZE.0, about::SIZE.1)
            .scaled(scale)
            .fitted(Rect::size(screen - 16, screen_h - 16 - (48. * scale) as i32));
        let mut w = Window::popup("版本更新验收", size, false)?;
        w.scale = scale;
        home.draft.font = px;
        for (name, phase, shown, required) in [
            ("idle", Phase::Idle, false, about::CHECK),
            ("current", Phase::Current, false, about::CHECK),
            ("error", Phase::Failed, false, about::CHECK),
            ("offer", Phase::Available, true, about::LATER),
            ("download", Phase::Downloading(62), true, about::STOP),
            ("ready", Phase::Ready, true, about::SKIP),
        ] {
            home.updates.message = if phase == Phase::Failed {
                "GitHub 暂时无法连接，请稍后重试。".into()
            } else {
                String::new()
            };
            home.updates.phase = phase;
            home.updates.release = shown.then(release);
            let image = f.image(size, |c| {
                w.controls.begin(size, scale);
                c.transform(scale, 0., 0., || home.paint(c, &mut w.controls, &app.prefs, &app.keys));
                w.controls.end();
            })?;
            for hit in &w.controls.hits {
                ensure!(
                    w.controls.area.encloses(hit.r) && w.controls.at(hit.r.center()) == hit.id,
                    "版本更新按钮越界或被遮盖 {name} {}",
                    hit.id
                );
            }
            for id in [home::BACK, home::CLOSE, required] {
                ensure!(!w.controls.rect(id).empty(), "更新入口缺失 {name} {id}");
            }
            fs::write(out.join(format!("update-{name}-{percent}.png")), document::output::encode(&image)?)?;
        }
    }
    Ok(())
}

pub(super) fn interact(app: &mut App, activate: impl Fn(&mut App, u32) -> Result<()>) -> Result<()> {
    ensure!(app.preview, "更新交互必须在隔离副本验证");
    let prefs = app.home.draft.clone();
    activate(app, 33)?;
    activate(app, 95)?;
    ensure!(app.home.unsaved(), "未检测到检查更新开关修改");
    activate(app, home::ABOUT)?;
    ensure!(
        app.home.page == Page::About && !app.root.controls.rect(about::CHECK).empty(),
        "检查更新按钮不可用"
    );
    // 常规回归保持离线。显式联网验收从实际按钮进入，等待消息线程接收 GitHub 响应。
    if std::env::args().any(|arg| arg == "--github") {
        activate(app, about::CHECK)?;
        until(app, "GitHub 更新检查", |app| app.home.updates.phase != Phase::Checking)?;
        ensure!(
            matches!(app.home.updates.phase, Phase::Current | Phase::Available)
                && !app.home.updates.installing(),
            "手动检查失败　{}",
            app.home.updates.message
        );
    }
    let root = app.root.hwnd;
    send(app, root, WM_KEYDOWN, VK_ESCAPE as usize, Point::default())?;
    ensure!(
        app.home.page == Page::Settings && app.home.section == 3 && app.home.unsaved(),
        "关于页丢失设置草稿"
    );
    activate(app, 95)?;
    ensure!(app.home.draft == prefs, "开关未恢复");
    activate(app, home::ABOUT)?;
    for id in [about::LATER, about::SKIP, about::STOP] {
        app.home.preview = false; // 展示正式副本的按钮，App 继续强制预览隔离。
        app.home.updates.release = Some(release());
        app.home.updates.phase = if id == about::STOP { Phase::Downloading(62) } else { Phase::Available };
        app.root.repaint();
        activate(app, id)?;
        ensure!(!app.exiting && !app.home.updates.installing(), "误触发更新安装");
        if id == about::STOP {
            ensure!(app.home.updates.phase == Phase::Available, "取消下载没有返回可更新状态");
        } else {
            ensure!(
                app.home.updates.release.is_none() && !app.home.updates.message.is_empty(),
                "提醒状态未保存"
            );
        }
    }
    app.home.updates = Default::default();
    app.home.preview = true;
    activate(app, home::BACK)?;
    activate(app, 30)?;
    Ok(())
}
