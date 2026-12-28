//! 在独立桌面回放原生滚轮消息，计时包含窗口绘制、提交和提示框更新。
use super::*;
use crate::qa::{pump, send, until};
use anyhow::Context;
use std::fs;

pub(super) fn ready(s: &History) -> bool {
    !s.visible().is_empty()
        && s.visible_dates().all(|i| !s.dates[i].reading && s.dates[i].pending.is_none())
        && s.visible().all(|i| s.thumbnail(i).is_some_and(Option::is_some))
}

fn percentile(data: &mut [f64], p: usize) -> f64 {
    data.sort_by(f64::total_cmp);
    data.get(data.len() * p / 100).copied().unwrap_or_default()
}

fn replay(app: &mut App, h: HWND, name: &str, count: u64, every: u64, delta: i16) -> Result<String> {
    let rail = name == "rail";
    let (point, scale, layout, distance) = app
        .with::<History, _>(h, |s, w, _| {
            let area = if rail { s.rail } else { s.view };
            let tick = if rail { s.step() as f64 / 40. } else { s.row() as f64 / 240. };
            (area.scaled(w.scale).center(), w.scale, s.layout, -f64::from(delta) * tick * count as f64)
        })
        .context("图片组窗口未打开")?;
    send(app, h, WM_MOUSEMOVE, 0, point)?;
    let screen = win::screen_point(h, point);
    let xy = (screen.x as u16 as usize | ((screen.y as u16 as usize) << 16)) as isize;
    let mut sent = 0;
    let mut frames = 0;
    let mut misses = 0;
    let mut gaps = Vec::new();
    let mut paints = Vec::new();
    let mut previous = 0;
    let mut last = 0.;
    let mut msg = MSG::default();
    let duration = (every * count) as f64;
    let start = Instant::now();
    let ms = || start.elapsed().as_secs_f64() * 1000.;
    loop {
        ensure!(ms() < duration + 5000., "图片组滚动未稳定 {name}");
        if sent < count && ms() >= (sent * every) as f64 {
            win::post(h, WM_MOUSEWHEEL, (delta as u16 as usize) << 16, xy);
            sent += 1;
        }
        if unsafe { PeekMessageW(&mut msg, null_mut(), 0, 0, PM_REMOVE) } != 0 {
            unsafe {
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        } else {
            std::thread::sleep(Duration::from_micros(500));
        }
        while let Some(e) = win::next() {
            let at = ms();
            app.dispatch(e)?;
            if e.hwnd != h || e.msg != WM_PAINT {
                continue;
            }
            let s = app.panels.get::<History>(h).context("滚动中窗口关闭")?;
            let pos = if rail { (s.date_start() * s.step() as f64).round() as i32 } else { s.offset };
            ensure!(pos >= previous && (!rail || s.offset == 0), "画面倒跳或日期轴带动图片");
            if at < duration {
                paints.push(ms() - at);
                if previous != pos {
                    frames += 1;
                    gaps.push(at - last);
                    last = at;
                    if s.visible().any(|i| !s.thumbnail(i).is_some_and(Option::is_some)) {
                        misses += 1;
                    }
                }
            }
            previous = pos;
        }
        if ms() >= duration && sent == count {
            let s = app.panels.get::<History>(h).context("图片组窗口意外关闭")?;
            if !s.motion.moving() && ready(s) && previous == distance.round() as i32 {
                ensure!(s.position == s.goal && s.timeline == s.date_goal, "滚动目标未到达");
                ensure!(s.thumbs.len() <= 34, "缩略图超出回看范围");
                break;
            }
        }
    }
    // 首帧等待和停止输入前的空档也计入，避免整段没有移动帧时误报低延迟。
    gaps.push(duration - last);
    let p95 = percentile(&mut gaps, 95);
    let max = gaps.last().unwrap();
    let paint = percentile(&mut paints, 95);
    ensure!(frames > 1, "{layout:?} {name} 输入期间未连续移动");
    Ok(format!("{layout:?},{scale},{name},{count},{every},{frames},{},{misses},{p95:.2},{max:.2},{paint:.3},{previous}\n", paints.len()))
}

fn interrupt(app: &mut App, h: HWND) -> Result<()> {
    let key = |app: &mut App, k: u16| send(app, h, WM_KEYDOWN, k as usize, Point::default());
    key(app, VK_HOME)?;
    key(app, VK_NEXT)?;
    until(app, "翻页开始", |a| a.panels.get::<History>(h).is_some_and(|s| s.offset > 0))?;
    let from = app.panels.get::<History>(h).unwrap().position;
    key(app, VK_UP)?;
    let s = app.panels.get::<History>(h).unwrap();
    ensure!(s.goal < from && s.timeline.is_none(), "反向滚动未立即改变方向");
    key(app, VK_END)?;
    key(app, VK_HOME)?;
    until(app, "复位", |a| a.panels.get::<History>(h).is_some_and(ready))?;
    // 点击按下后允许后台的上一帧返回，松开仍须定位同一日期。
    let day = 3;
    let point =
        app.with::<History, _>(h, |_, w, _| w.controls.rect(DAY + day).scaled(w.scale).center()).unwrap();
    key(app, VK_DOWN)?;
    send(app, h, WM_LBUTTONDOWN, 1, point)?;
    std::thread::sleep(Duration::from_millis(40));
    pump(app)?;
    let s = app.panels.get::<History>(h).unwrap();
    ensure!(!s.motion.moving() && s.position == s.goal, "按下日期后旧帧继续移动");
    send(app, h, WM_LBUTTONUP, 0, point)?;
    // 测试结束要立即删除样本，等预读线程释放 WIC 文件句柄。正式关闭窗口不阻塞。
    until(app, "日期首图和邻近预读", |a| {
        a.panels
            .get::<History>(h)
            .is_some_and(|s| ready(s) && s.thumbs.idle() && s.reading_days == 0 && !s.previewing)
    })?;
    let s = app.panels.get::<History>(h).unwrap();
    ensure!(s.active() == day as usize && s.offset == s.top(day as usize), "按下后定位到其他日期");
    Ok(())
}

pub(crate) fn verify(app: &mut App, out: &Path) -> Result<()> {
    let root = std::path::absolute(out)?.join(format!("images-{}", std::process::id()));
    fs::create_dir(&root)?;
    let today = Local::now().date_naive();
    let sample = root.join("sample.bin");
    fs::write(&sample, include_bytes!("../../../../assets/ink-home.png"))?;
    for day in 0..52 {
        let date = today - chrono::Duration::days(day);
        let dir = root.join(date.to_string());
        fs::create_dir(&dir)?;
        for n in 0..=day % 3 {
            let path = dir.join(format!("墨影-{date} 14-00-{n:02}.png"));
            if fs::hard_link(&sample, &path).is_err() {
                fs::copy(&sample, path)?;
            }
        }
    }
    app.prefs.presets = vec![Preset {
        auto_save_key: "F3".into(),
        folder: root.to_string_lossy().into_owned(),
        name: "滚动验收".into(),
        ..Default::default()
    }];
    app.prefs.time = TimeDisplay::Always;
    let mut log = "layout,scale,case,inputs,interval_ms,moving_frames,paints,missing_frames,gap_p95_ms,gap_max_ms,paint_p95_ms,end_px\n".to_owned();
    for scale in [1., 2.] {
        for layout in [HistoryLayout::Vertical, HistoryLayout::Horizontal] {
            app.prefs.layout = layout;
            app.open_history(0, String::new())?;
            let h = app.panels.find::<History>().context("未打开历史图片组")?;
            app.with::<History, _>(h, |s, w, _| {
                w.scale = scale;
                let size = if s.horizontal() { Rect::size(610, 232) } else { Rect::size(308, 506) };
                win::set_bounds(h, size.scaled(scale));
            });
            win::show(h, true);
            for (name, count, every, delta) in [
                ("wheel", 64, 26, -120),
                ("rapid", 80, 8, -30),
                ("rail", 32, 8, -30),
                ("double", 64, 26, -240),
            ] {
                send(app, h, WM_KEYDOWN, VK_HOME as usize, Point::default())?;
                until(app, "首屏缩略图", |a| a.panels.get::<History>(h).is_some_and(ready))?;
                log.push_str(&replay(app, h, name, count, every, delta)?);
                fs::write(out.join("history-scroll.csv"), &log)?;
            }
            interrupt(app, h)?;
            app.close_panel(h);
            pump(app)?;
        }
    }
    fs::remove_dir_all(root)?;
    Ok(())
}
