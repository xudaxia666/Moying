use crate::encoder::{Encoder, Media, RATE, SECOND};
use anyhow::Result;
use std::path::Path;
use ui::{Factory, Font, Rect};
pub fn verify(dir: &Path) -> Result<()> {
    std::fs::create_dir_all(dir)?;
    let _apt = platform::Apartment::mta()?;
    let _media = Media::startup()?;
    let f = Factory::new()?;
    if std::env::args().nth(3).as_deref() == Some("window") {
        return window_test(dir, &f);
    }
    let mut paths = Vec::new();
    for (fps, sound) in [(30, true), (15, false), (60, false)] {
        let mut encode = Encoder::new(dir, 640, 360, fps, sound)?;
        let end = if sound { 3 } else { 1 };
        for i in 0..fps * end {
            let img = f.image(Rect::size(640, 360), |c| {
                c.clear(0xfcfbf9);
                c.fill(Rect::new(0, 305, 640, 55), 0x242323);
                c.text("墨影  /  录制校验", Rect::new(40, 23, 520, 67), Font::body(32).bold(), 0x242323);
                c.label(
                    &format!("原生视频 · {fps} 帧/秒   {i:03}"),
                    Rect::new(40, 100, 450, 44),
                    23,
                    0x635f5d,
                );
                c.dot(50. + 540. * (i % fps) as f32 / fps as f32, 215., 30., 0xc73027);
                if i % fps < fps / 10 {
                    c.fill(Rect::new(525, 44, 65, 70), 0x183d8b);
                }
                c.label("H.264     640 × 360", Rect::new(40, 305, 320, 55), 20, 0xffffff)
            })?;
            let t = i as i64 * SECOND / fps as i64;
            let next = (i + 1) as i64 * SECOND / fps as i64;
            encode.frame(&img, t, next - t)?;
            if sound {
                let first = i as i64 * RATE / fps as i64;
                let mut pcm = vec![[0i16; 2]; RATE as usize / fps as usize];
                // 每一秒的第一帧与短校验脉冲同步。只用于校验时间戳，不读取任何真实设备。
                if i % fps == 0 {
                    for (n, f) in pcm.iter_mut().enumerate().take(960) {
                        let level = if n % 48 < 24 { 7400 } else { -7400 };
                        *f = [level, level];
                    }
                }
                encode.sound(&pcm, first)?
            }
        }
        let path = encode.finish()?;
        paths.push(path.file_name().unwrap().to_string_lossy().into_owned());
        if fps == 30 {
            recording::gif::export(&path, &dir.join("sample.gif"))?;
        }
    }
    std::fs::write(dir.join("output.txt"), paths.join("\n"))?;
    Ok(())
}

/// 只允许这个测试进程自己画的窗口。关闭激活，置于所有窗口之后，覆盖自己的测试画布，不采集用户应用，不打开音频端点。
fn window_test(dir: &Path, f: &Factory) -> Result<()> {
    use anyhow::{bail, ensure};
    use platform::Point;
    use recording::{Control, Recorder, Source, Spec, Status};
    use std::{
        ptr::null_mut,
        sync::mpsc,
        time::{Duration, Instant},
    };
    use ui::window::{self as win, Window};
    use windows_sys::Win32::UI::WindowsAndMessaging::*;
    win::register()?;
    let origin = win::display(Point::default());
    let area = Rect::new(origin.x + 80, origin.y + 80, 640, 360);
    let target = Window::create(
        "墨影媒体测试 · 合成画面",
        area,
        WS_POPUP,
        WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
        null_mut(),
    )?;
    unsafe {
        SetWindowPos(
            target.hwnd,
            HWND_BOTTOM,
            area.x,
            area.y,
            area.w,
            area.h,
            SWP_NOACTIVATE | SWP_SHOWWINDOW,
        );
    }
    win::flush();
    let bounds = target.bounds();
    ensure!(win::foreground() != target.hwnd && bounds == area, "测试窗口状态不符合预期");
    use windows_sys::Win32::Graphics::Gdi::*;
    let info = BITMAPINFO {
        bmiHeader: BITMAPINFOHEADER {
            biSize: size_of::<BITMAPINFOHEADER>() as _,
            biWidth: 640,
            biHeight: -360,
            biPlanes: 1,
            biBitCount: 32,
            biCompression: BI_RGB,
            ..Default::default()
        },
        ..Default::default()
    };
    let mut msg = MSG::default();
    let mut frame = 0;
    let mut paint = || -> Result<()> {
        while unsafe { PeekMessageW(&mut msg, null_mut(), 0, 0, PM_REMOVE) } != 0 {
            unsafe {
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        }
        while win::next().is_some() {}
        let img = f.image(Rect::size(640, 360), |c| {
            c.clear(0xfcfbf9);
            c.fill(Rect::new(0, 285, 640, 75), 0x242323);
            c.text("墨影  /  窗口录制", Rect::new(40, 28, 545, 54), Font::body(34).bold(), 0x242323);
            c.label(&format!("暂停与恢复测试     {frame:04}"), Rect::new(42, 96, 540, 36), 20, 0x636062);
            c.label("Windows Graphics Capture", Rect::new(39, 285, 580, 74), 21, 0xffffff);
            let p = Point::new(52 + ((frame * 5) % 533), 214);
            c.dot(p.x as _, p.y as _, 32., 0xc73027)
        })?;
        unsafe {
            let dc = GetDC(target.hwnd);
            let rows = SetDIBitsToDevice(
                dc,
                0,
                0,
                640,
                360,
                0,
                0,
                0,
                360,
                img.bytes().as_ptr().cast(),
                &info,
                DIB_RGB_COLORS,
            );
            GdiFlush();
            if frame % 20 == 0 {
                println!(
                    "frame {frame} own dc colors {:X} {:X}",
                    GetPixel(dc, 461, 244),
                    GetPixel(dc, 560, 320)
                );
            }
            ReleaseDC(target.hwnd, dc);
            ensure!(rows != 0, "样本窗口没有有效的绘图表面");
        }
        frame += 1;
        Ok(())
    };
    paint()?;
    for fixed in [true, false] {
        let spec = Spec {
            bounds,
            display: origin,
            source: Source::Window { hwnd: target.hwnd as isize, pid: std::process::id() },
            device: "".into(),
            fps: 30,
            fixed,
            folder: dir.to_owned(),
            speaker: false,
            mic: false,
            cursor: false,
            clicks: false,
        };
        if fixed {
            // 在调用采集 API 之前检查目标状态，不能改变捕获来源。
            let mut wrong = spec.clone();
            wrong.source = Source::Window { hwnd: target.hwnd as isize, pid: 0 };
            ensure!(crate::screen::validate(&wrong).is_err(), "窗口身份变化未被拦截");
            let offscreen = win::desktop().right() + 800;
            unsafe {
                SetWindowPos(target.hwnd, HWND_BOTTOM, offscreen, area.y, 640, 360, SWP_NOACTIVATE);
            }
            ensure!(crate::screen::validate(&spec).is_err(), "离屏窗口可被错误录制");
            unsafe {
                SetWindowPos(target.hwnd, HWND_BOTTOM, area.x, area.y, 640, 360, SWP_NOACTIVATE);
            }
            win::flush();
            paint()?;
            crate::screen::validate(&spec)?;
        }
        let (tx, rx) = mpsc::channel();
        let mut recorder = Recorder::start(spec, move |event| {
            let _ = tx.send(event);
        })?;
        let start = Instant::now();
        let mut stage = 0;
        let mut stamp = Instant::now();
        let mut active = Duration::ZERO;
        let mut log = String::new();
        loop {
            ensure!(start.elapsed() < Duration::from_secs(25), "录制回调超时 {stage}");
            if fixed || !matches!(stage, 1 | 5) || stamp.elapsed() < Duration::from_millis(270) {
                paint()?
            }
            while let Ok(e) = rx.try_recv() {
                log.push_str(&format!("{e:?} at {:.3}\n", start.elapsed().as_secs_f64()));
                match e {
                    Status::Started if stage == 0 => {
                        stage = 1;
                        stamp = Instant::now()
                    }
                    Status::Paused if stage == 2 => {
                        stage = 3;
                        active += stamp.elapsed();
                        stamp = Instant::now()
                    }
                    Status::Resumed if stage == 4 => {
                        stage = 5;
                        stamp = Instant::now()
                    }
                    Status::Finishing if stage == 6 => {
                        stage = 7;
                        active += stamp.elapsed();
                    }
                    Status::Saved(p) if stage == 7 => {
                        log.push_str(&format!("expected seconds {:.3}\n", active.as_secs_f64()));
                        std::fs::write(dir.join(format!("window-{fixed}.txt")), &log)?;
                        std::fs::rename(p, dir.join(format!("window-{fixed}.mp4")))?;
                        stage = 8;
                        break;
                    }
                    Status::Failed(e) => bail!("隔离窗口录制失败　{e}"),
                    other => bail!("录制状态顺序异常　{other:?}"),
                }
            }
            match stage {
                1 if stamp.elapsed().as_millis() >= 980 => {
                    recorder.control(Control::Pause)?;
                    stage = 2
                }
                3 if stamp.elapsed().as_millis() >= 550 => {
                    recorder.control(Control::Resume)?;
                    stage = 4
                }
                5 if stamp.elapsed().as_millis() >= 980 => {
                    recorder.control(Control::Stop)?;
                    stage = 6
                }
                8 => break,
                _ => {}
            }
            std::thread::sleep(Duration::from_millis(16));
        }
    }
    Ok(())
}
