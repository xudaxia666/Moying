//! 仅测试构建启用。所有样本从模板生成，不触及正式启动项、用户剪贴板和快捷键。
pub(crate) mod picker;
mod updates;
use crate::{app::App, home::Page};
use anyhow::Result;
use platform::{Pixels, Rect};
use std::{fs, path::PathBuf};
use ui::{window::Window, Factory};

thread_local! {
    static FRAMES: std::cell::RefCell<String> = const { std::cell::RefCell::new(String::new()) };
}
// 离屏验收含创建绘制目标、绘制和像素回读，不把 PNG 编码或写文件算作界面耗时。
pub(crate) fn record_frame(panel: &str, size: Rect, start: Instant) {
    let ms = start.elapsed().as_secs_f64() * 1000.;
    FRAMES.with_borrow_mut(|log| {
        log.push_str(&format!("{panel},{},{},{ms:.3}\n", size.w, size.h));
    });
}
pub fn verify(args: &[String]) -> Result<()> {
    let out = PathBuf::from(args.first().context("请指定测试输出目录")?);
    fs::create_dir_all(&out)?;
    let result = run(&out, args);
    let frames = FRAMES.take();
    if !frames.is_empty() {
        fs::write(out.join("render.csv"), format!("panel,width,height,offscreen_ms\n{frames}"))?;
    }
    fs::write(out.join("check.txt"), format!("{result:?}"))?;
    result
}
fn run(out: &std::path::Path, _args: &[String]) -> Result<()> {
    if _args.get(1).is_some_and(|v| v == "scroll") {
        return bench_scroll(out, _args.get(2).map(String::as_str));
    }
    if _args.get(1).is_some_and(|v| v == "translation") {
        let models = PathBuf::from(&_args[2]);
        let token = text::worker::token();
        let mut report = Vec::new();
        for (src, to, input) in [
            ("en", "zh-Hans", "The meeting starts at nine tomorrow."),
            ("zh-Hans", "en", "会议时间明天上午九点。"),
        ] {
            let route = text::local::Route::new(src, to, &models)?;
            ensure!(route.missing() == 0, "测试缺少模型");
            let mut before = None;
            for _ in 0..2 {
                let start = Instant::now();
                let output = route.translate(&format!("{input}\n\n{input}"), false, &token, |_| {})?;
                ensure!(
                    output.lines().count() == 3
                        && output.lines().next() == output.lines().last()
                        && output.lines().nth(1) == Some(""),
                    "分段结果不符"
                );
                if let Some(v) = before {
                    ensure!(v == output, "结果不稳定")
                }
                report.push(format!(
                    "{src} -> {to}  {:.1} ms   {}",
                    start.elapsed().as_secs_f32() * 1e3,
                    output.lines().next().unwrap()
                ));
                before = Some(output)
            }
        }
        fs::write(out.join("translation.txt"), report.join("\n"))?;
        return Ok(());
    }
    if _args.iter().any(|v| v == "ocr") {
        return verify_ocr(out);
    }
    if _args.get(1).is_some_and(|s| s == "engines") {
        return verify_engines(out);
    }
    if _args.get(1).is_some_and(|s| s == "ocr-seam") {
        return verify_seams(out);
    }
    let mut app = App::with_data(true, out.join(format!("sandbox-{}", std::process::id())))?;
    app.delivery.dry_run = true;
    if _args.get(1).is_some_and(|s| s == "windows") {
        return verify_windows(&mut app, out);
    }
    if _args.get(1).is_some_and(|s| s == "history-scroll") {
        return crate::history::scroll_qa::verify(&mut app, out);
    }
    app.prefs.recording.folder = r"D:\演示\墨影录屏".into();
    app.home.reset(&app.prefs);
    let f = Factory::new()?;
    if _args.get(1).is_some_and(|s| s == "updates") {
        return updates::render(&app, out, &f);
    }
    if _args.get(1).is_some_and(|s| s == "annotation") {
        return verify_annotation(&mut app, out, &f);
    }
    if _args.get(1).is_some_and(|s| s == "scales") {
        return crate::home::verify(&mut app, out, &f);
    }
    if _args.get(1).is_some_and(|s| s == "bar") {
        return crate::record::verify(
            &mut app,
            out,
            &f,
            PathBuf::from(_args.get(2).context("请提供合成录像")?),
        );
    }
    if _args.get(1).is_some_and(|s| s == "pin") {
        return crate::pin::verify(&mut app, out, &f);
    }
    if _args.get(1).is_some_and(|s| s == "long") {
        return Editor::verify_long(&mut app, out, &f);
    }
    if _args.get(1).is_some_and(|s| s == "privacy") {
        return crate::privacy::verify(&mut app, out, &f);
    }
    if _args.get(1).is_some_and(|s| s == "limits") {
        return verify_limits(out, &f);
    }
    if _args.get(1).is_some_and(|s| s == "search") {
        return crate::find::verify(&mut app, out, &f);
    }
    if _args.get(1).is_some_and(|s| s == "online") {
        return crate::words::verify_online(&mut app, out, &f);
    }
    if _args.get(1).is_some_and(|s| s == "words") {
        return crate::words::verify(&mut app, out, &f, _args.get(2));
    }
    let save = |id: &str, p: &Pixels| -> Result<()> {
        fs::write(out.join(format!("{id}.png")), document::output::encode(p)?)?;
        Ok(())
    };
    for (n, (name, page, w, h)) in [
        ("home", Page::Home, 428, 450),
        ("keys", Page::Settings, 672, 622),
        ("archive", Page::Settings, 672, 622),
        ("record", Page::Settings, 672, 622),
        ("tray", Page::Settings, 672, 622),
        ("cache", Page::Settings, 672, 622),
        ("about", Page::About, crate::home::about::SIZE.0, crate::home::about::SIZE.1),
    ]
    .into_iter()
    .enumerate()
    {
        app.home.page = page;
        app.home.section = n.saturating_sub(1) as u32;
        app.home.art.ensure(page)?;
        let mut hidden = Window::popup("测试", Rect::size(w, h), false)?;
        let size = Rect::size(w, h);
        let start = Instant::now();
        let p = f.image(size, |c| {
            hidden.controls.begin(size, 1.);
            app.home.paint(c, &mut hidden.controls, &app.prefs, &app.keys);
            hidden.controls.end()
        })?;
        let p = with_fields(p, &hidden)?;
        record_frame(name, size, start);
        save(name, &p)?;
    }
    app.delivery.dry_run = true;
    if _args.iter().any(|s| s == "history") {
        return crate::history::verify(&mut app, out, &f);
    }
    verify_capture(&mut app, &f, out)?;
    picker::verify(&mut app, &f, out)?;
    Ok(())
}

use crate::{
    editor::{id::*, Editor, Frozen},
    panels::Panel,
};
use anyhow::{ensure, Context};
use std::time::{Duration, Instant};
use ui::{window as win, Point};
use windows_sys::Win32::{Foundation::HWND, UI::WindowsAndMessaging::*};

pub(crate) fn pump(app: &mut App) -> Result<()> {
    let mut msg = MSG::default();
    while unsafe { PeekMessageW(&mut msg, std::ptr::null_mut(), 0, 0, PM_REMOVE) } != 0 {
        unsafe {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }
    while let Some(e) = win::next() {
        app.dispatch(e)?
    }
    Ok(())
}
pub(crate) fn settle(app: &mut App) -> Result<()> {
    let start = Instant::now();
    while app.delivery.busy() {
        ensure!(start.elapsed() < Duration::from_secs(18), "输出队列超时");
        pump(app)?;
        std::thread::sleep(Duration::from_millis(5))
    }
    Ok(())
}
pub(crate) fn send(app: &mut App, h: HWND, msg: u32, w: usize, p: Point) -> Result<()> {
    let l = ((p.x as u16 as usize) | ((p.y as u16 as usize) << 16)) as isize;
    unsafe {
        SendMessageW(h, msg, w, l);
    }
    pump(app)
}
pub(crate) fn drag(app: &mut App, h: HWND, p: Point, q: Point) -> Result<()> {
    send(app, h, WM_MOUSEMOVE, 0, p)?;
    send(app, h, WM_LBUTTONDOWN, 1, p)?;
    send(app, h, WM_MOUSEMOVE, 1, q)?;
    send(app, h, WM_LBUTTONUP, 0, q)
}
pub(crate) fn render<P: Panel>(
    app: &mut App,
    h: HWND,
    f: &Factory,
    out: Option<&std::path::Path>,
) -> Result<Pixels> {
    app.with::<P, _>(h, |p, w, a| -> Result<Pixels> {
        let size = win::client(h);
        let s = if w.physical { 1. } else { w.scale };
        let start = Instant::now();
        let pixels = f.image(size, |c| {
            w.controls.begin(size, s);
            c.transform(s, 0., 0., || p.draw(c, &mut w.controls, a));
            w.controls.end();
        })?;
        let pixels = with_fields(pixels, w)?;
        record_frame(std::any::type_name::<P>(), size, start);
        if let Some(file) = out {
            fs::write(file, document::output::encode(&pixels)?)?
        }
        Ok(pixels)
    })
    .context("测试窗口未找到")?
}
fn verify_capture(app: &mut App, f: &Factory, out: &std::path::Path) -> Result<()> {
    app.delivery.dry_run = true;
    let src = platform::pixels::decode(include_bytes!("../../../assets/ink-home.png"), 1200)?;
    let shot = f.image(Rect::size(1200, 740), |c| {
        c.clear(0xf2f3f4);
        c.image(&src, Rect::new(0, 0, 1200, 1200 * src.height() / src.width()));
        c.text("墨影   /   屏幕截图", Rect::new(135, 135, 560, 70), ui::Font::body(38).bold(), 0x32302e);
        c.label("在原图上圈选、标注和校对。", Rect::new(135, 215, 460, 30), 22, 0x63686b);
    })?;
    let create = |a: &mut App, archive: Option<library::Archive>| -> Result<HWND> {
        let mut w = Window::popup("验收 · 截图", shot.size(), false)?;
        w.physical = true;
        w.scale = 1.;
        let mut ed = Editor::new(
            &a.prefs,
            capture::Mode::Screenshot,
            Some(Frozen::from_fixture(shot.clone())),
            archive,
        );
        ed.dpi = 1.;
        Ok(a.register_panel(w, ed))
    };
    let archive_dir = out.join(format!("stills-{}", std::process::id()));
    fs::create_dir_all(&archive_dir)?;
    let group = library::Archive {
        root: archive_dir.clone(),
        group: settings::Grouping::Direct,
        start: chrono::Local::now().naive_local(),
    };
    let h = create(app, Some(group.clone()))?;
    let paint = |a: &mut App, name: &str| -> Result<()> {
        let path = out.join(name);
        render::<Editor>(a, h, f, (!name.is_empty()).then_some(path.as_path()))?;
        Ok(())
    };
    let click = |a: &mut App, id: u32| -> Result<()> {
        let rect = a.with::<Editor, _>(h, |_, w, _| w.controls.rect(id)).context("编辑器意外关闭")?;
        ensure!(!rect.empty(), "按钮缺失 {id}");
        drag(a, h, rect.center(), rect.center())
    };
    let p = Point::new(112, 115);
    let q = Point::new(990, 495);
    send(app, h, WM_MOUSEMOVE, 0, p)?;
    paint(app, "select.png")?;
    send(app, h, WM_KEYDOWN, 0x43, p)?;
    settle(app)?;
    ensure!(app.delivery.copied.len() == 1, "取色未提交");
    drag(app, h, p, q)?;
    ensure!(app.panels.get::<Editor>(h).unwrap().range == Rect::between(p, q), "框选区域偏移");
    paint(app, "capture.png")?;
    click(app, SHAPE)?;
    paint(app, "")?;
    drag(app, h, Point::new(129, 137), Point::new(493, 257))?;
    click(app, ARROW)?;
    paint(app, "")?;
    drag(app, h, Point::new(645, 340), Point::new(491, 245))?;
    click(app, EFFECT_DOWN)?;
    paint(app, "tools.png")?;
    let d = Point::new(123, 120);
    drag(app, h, d, d)?;
    ensure!(
        app.panels.get::<Editor>(h).is_some_and(|ed| ed.menu == 0 && ed.doc.as_ref().unwrap().revision == 2),
        "点击外部关闭菜单不能触发绘制"
    );
    paint(app, "")?;
    click(app, EFFECT)?;
    paint(app, "")?;
    drag(app, h, Point::new(159, 232), Point::new(264, 232))?;
    paint(app, "annotated.png")?;
    click(app, DONE)?;
    settle(app)?;
    ensure!(!app.panels.has(h) && app.delivery.copied.len() == 2, "结果未提交或重复提交");
    let copy = app.delivery.copied.last().unwrap();
    let png = copy.formats().next().unwrap().1;
    let image = platform::pixels::decode(png, 0)?;
    ensure!(image.size() == Rect::size(878, 380), "成图尺寸偏移");
    ensure!(image.color(150 - 112, 137 - 115) & 0xffffff == app.prefs.style.ink, "矩形位置错误");
    let saved = fs::read_dir(&archive_dir)?.collect::<std::io::Result<Vec<_>>>()?;
    ensure!(saved.len() == 1 && fs::read(saved[0].path())? == png, "归档与剪贴板必须使用同一最终 PNG");
    fs::write(out.join("final.png"), png)?;
    let h = create(app, Some(group.clone()))?;
    let a = Point::new(183, 266);
    drag(app, h, a, a)?;
    send(app, h, WM_LBUTTONDBLCLK, 1, a)?;
    send(app, h, WM_LBUTTONUP, 0, a)?;
    settle(app)?;
    ensure!(!app.panels.has(h) && app.delivery.copied.len() == 3, "双击未完成或重复复制");
    let h = create(app, Some(group))?;
    send(app, h, WM_KEYDOWN, 27, Point::default())?;
    settle(app)?;
    ensure!(!app.panels.has(h) && fs::read_dir(&archive_dir)?.count() == 2, "取消操作写入了文件");
    for retry in [false, true] {
        let path = archive_dir.join(if retry { "retry" } else { "skip" });
        let missing = library::Archive {
            root: path.clone(),
            group: settings::Grouping::Direct,
            start: chrono::Local::now().naive_local(),
        };
        let folder = path.clone();
        app.delivery.retry = Some(Box::new(move || retry && fs::create_dir(&folder).is_ok()));
        let total = app.delivery.copied.len();
        let h = create(app, Some(missing))?;
        drag(app, h, a, a)?;
        send(app, h, WM_LBUTTONDBLCLK, 1, a)?;
        send(app, h, WM_LBUTTONUP, 0, a)?;
        settle(app)?;
        ensure!(
            !app.panels.has(h) && app.archives.is_empty() && app.delivery.copied.len() == total + 1,
            "重试不能重复复制或阻塞完成操作"
        );
        if retry {
            let files = fs::read_dir(path)?.collect::<std::io::Result<Vec<_>>>()?;
            let bytes = app.delivery.copied.last().unwrap().formats().next().unwrap().1;
            ensure!(files.len() == 1 && fs::read(files[0].path())? == bytes, "归档重试必须沿用已提交的成图");
        } else {
            ensure!(!path.exists(), "跳过仍写盘")
        }
    }
    app.delivery.retry = None;
    Ok(())
}

pub(crate) fn privacy_sample(f: &Factory) -> Result<Pixels> {
    f.image(Rect::size(850, 285), |c| {
        c.clear(0xffffff);
        c.label("会议时间明天上午九点", Rect::new(25, 22, 780, 46), 32, 0x101010);
        c.label("联系人：张三    手机号：13812345678", Rect::new(25, 80, 799, 46), 31, 0x101010);
        c.label("support@example.com", Rect::new(25, 143, 700, 49), 30, 0x111111);
        c.label("李大壮，张磊，王强，阿里布鲁•迪丽热巴", Rect::new(25, 205, 800, 46), 32, 0x101010);
    })
}

fn verify_ocr(out: &std::path::Path) -> Result<()> {
    use text::{
        ocr::{self, recognize, Options},
        worker,
    };
    let cancel = worker::token();
    let f = Factory::new()?;
    let english = platform::pixels::decode(include_bytes!("../../../tests/fixtures/english-200.png"), 0)?;
    let sample = privacy_sample(&f)?;
    let mut ok = true;
    let mut report = String::new();
    for portable in [false, true] {
        for (name, img) in [("english", &english), ("mixed", &sample)] {
            let start = Instant::now();
            let result = recognize(
                img,
                Options {
                    review: true,
                    numbers: true,
                    preference: if portable { ocr::Preference::Bundled } else { ocr::Preference::Auto },
                },
                &cancel,
            )?;
            let value = result.text();
            let passed = if name == "english" {
                value == "The meeting starts at nine tomorrow."
            } else {
                value.replace(' ', "").contains("13812345678") && value.contains("会议时间")
            };
            if name == "mixed" {
                let found =
                    text::rules::detect(&result, img.size(), Some(&text::rules::defaults()), &cancel)?;
                report.push_str(&format!("candidates {found:?}\n"));
                ok &= found.iter().filter(|m| m.name == "姓名").count() == 5;
                ok &= found.iter().any(|m| {
                    m.name == "姓名"
                        && m.bounds.contains(Point::new(189, 107))
                        && !m.bounds.contains(Point::new(152, 107))
                }) && found.iter().any(|m| {
                    m.name == "手机号"
                        && m.bounds.contains(Point::new(532, 104))
                        && !m.bounds.contains(Point::new(460, 104))
                }) && found.iter().any(|m| {
                    m.name == "邮箱"
                        && m.bounds.contains(Point::new(88, 166))
                        && !m.bounds.contains(Point::new(260, 166))
                });
            }
            ok &= passed
                && (!portable || result.provider == "Tesseract")
                && result.lines.iter().flat_map(|l| &l.words).all(|w| img.size().encloses(w.bounds));
            report.push_str(&format!(
                "name={name} engine={} ms={:.2} passed={passed}\n{value}\n",
                result.provider,
                start.elapsed().as_secs_f32() * 1000.
            ));
            fs::write(out.join("ocr.txt"), &report)?;
            fs::write(out.join(format!("{name}-{portable}.json")), serde_json::to_string_pretty(&result)?)?;
        }
    }
    ensure!(ok, "本地识别样本未通过，查看 ocr.txt");
    Ok(())
}

fn memory() -> u64 {
    use windows_sys::Win32::System::{ProcessStatus::*, Threading::GetCurrentProcess};
    unsafe {
        let mut stats = PROCESS_MEMORY_COUNTERS_EX::default();
        let bytes = size_of_val(&stats) as u32;
        if GetProcessMemoryInfo(
            GetCurrentProcess(),
            (&mut stats as *mut PROCESS_MEMORY_COUNTERS_EX).cast(),
            bytes,
        ) == 0
        {
            return 0;
        }
        stats.PrivateUsage as u64
    }
}
fn bench_scroll(out: &std::path::Path, path: Option<&str>) -> Result<()> {
    use capture::scroll::{Axis, Scroll};
    use document::{Document, Frame};
    let full = if let Some(path) = path {
        platform::pixels::load(std::path::Path::new(path), 0)?
    } else {
        pattern(1440, 12000)?
    };
    ensure!(full.size() == Rect::size(1440, 12000), "基准尺寸不一致");
    let f = Factory::new()?;
    let mut log="round,step,appends,median_ms,p95_ms,private_after_append_mib,after_edit_mib,with_image_mib,retained_mib,post_close_mib,first_edit_ms,render_ms\n".to_owned();
    let cut = |offset| full.crop(Rect::new(0, offset, 1440, 1200));
    let run = |round: i32, step: usize| -> Result<String> {
        let mut buf = cut(0)?;
        let base = memory();
        let delta = || (memory() as f64 - base as f64) / 1048576.;
        let mut doc = Scroll::new(buf.crop(buf.size())?, Axis::Vertical)?;
        let mut times = vec![];
        for offset in (step..=10800).step_by(step) {
            buf.blit(&full, Rect::new(0, offset as i32, 1440, 1200), Point::default());
            let t = Instant::now();
            ensure!(doc.append(buf.clone())?, "新视口未能追加");
            times.push(t.elapsed().as_secs_f64() * 1e3)
        }
        times.sort_by(f64::total_cmp);
        let n = times.len();
        let median = (times[n / 2] + times[(n - 1) / 2]) / 2.;
        let p95 = times[(n * 95).div_ceil(100) - 1];
        let appended = delta();
        let retained = doc.retained_bytes() as f64 / 1048576.;
        let t = Instant::now();
        let mut edit = Document::new(doc.page());
        edit.redact(&[Rect::new(35, 35, 100, 100)], 0, false)?;
        let marked = delta();
        let edit_ms = t.elapsed().as_secs_f64() * 1e3;
        let t = Instant::now();
        let image = edit.render(&f, Frame::default())?;
        let render_ms = t.elapsed().as_secs_f64() * 1e3;
        let rendered = delta();
        ensure!(image.size() == full.size(), "拼接尺寸错误");
        for y in 0..image.height() {
            if (35..135).contains(&y) {
                let row = image.row(y);
                ensure!(
                    row[..35 * 4] == full.row(y)[..35 * 4]
                        && row[135 * 4..] == full.row(y)[135 * 4..]
                        && row[35 * 4..135 * 4].as_chunks::<4>().0.iter().all(|v| *v == [0, 0, 0, 255]),
                    "打码结果异常 {y}"
                );
            } else {
                ensure!(image.row(y) == full.row(y), "第 {y} 行像素异常")
            }
        }
        drop((image, edit, doc));
        let after = delta();
        drop(buf);
        Ok(format!("{round},{step},{n},{median:.3},{p95:.3},{appended:.2},{marked:.2},{rendered:.2},{retained:.2},{after:.2},{edit_ms:.2},{render_ms:.2}\n"))
    };
    for round in 0..=3 {
        for step in if round % 2 == 0 { [300, 600, 720] } else { [720, 600, 300] } {
            let values = run(round, step)?;
            log.push_str(&values);
            fs::write(out.join("scroll.csv"), &log)?;
        }
    }
    Ok(())
}

/// 只请本测试窗口的 EDIT 子控件绘制到内存 DC，不读桌面，也不采集其他窗口。
pub(crate) fn with_fields(mut pixels: Pixels, w: &Window) -> Result<Pixels> {
    use std::ptr::null_mut;
    use windows_sys::Win32::Graphics::Gdi::*;
    for item in &w.controls.hits {
        let h = w.controls.field(item.id);
        if h.is_null() || unsafe { GetWindowLongW(h, GWL_STYLE) } as u32 & WS_VISIBLE == 0 {
            continue;
        }
        let size = win::client(h);
        if size.empty() {
            continue;
        }
        let origin = win::client_point(w.hwnd, win::screen_point(h, Point::default()));
        let mut field = Pixels::new(size.w, size.h)?;
        unsafe {
            let dc = CreateCompatibleDC(null_mut());
            ensure!(!dc.is_null(), "测试绘制设备失败");
            let info = BITMAPINFO {
                bmiHeader: BITMAPINFOHEADER {
                    biSize: size_of::<BITMAPINFOHEADER>() as _,
                    biWidth: size.w,
                    biHeight: -size.h,
                    biPlanes: 1,
                    biBitCount: 32,
                    biCompression: BI_RGB,
                    ..Default::default()
                },
                ..Default::default()
            };
            let mut bits = null_mut();
            let bitmap = CreateDIBSection(dc, &info, DIB_RGB_COLORS, &mut bits, null_mut(), 0);
            if bits.is_null() || bitmap.is_null() {
                if !bitmap.is_null() {
                    DeleteObject(bitmap);
                }
                DeleteDC(dc);
                anyhow::bail!("测试控件绘制失败")
            }
            let old = SelectObject(dc, bitmap);
            PatBlt(dc, 0, 0, size.w, size.h, WHITENESS);
            SendMessageW(h, WM_PRINT, dc as usize, (PRF_CLIENT | PRF_ERASEBKGND | PRF_NONCLIENT) as isize);
            GdiFlush();
            let data = field.bytes_mut();
            std::ptr::copy_nonoverlapping(bits.cast::<u8>(), data.as_mut_ptr(), data.len());
            SelectObject(dc, old);
            DeleteObject(bitmap);
            DeleteDC(dc);
        }
        for p in field.bytes_mut().as_chunks_mut::<4>().0 {
            p[3] = 255
        }
        let visible = size.at(origin.x, origin.y).intersect(item.r.scaled(w.controls.scale));
        if !visible.empty() {
            pixels.blit(&field, visible.shift(-origin.x, -origin.y), visible.top_left())
        }
    }
    Ok(pixels)
}
pub(crate) fn until(app: &mut App, task: &str, ready: impl Fn(&App) -> bool) -> Result<()> {
    let start = Instant::now();
    loop {
        pump(app)?;
        if ready(app) {
            return Ok(());
        }
        ensure!(start.elapsed() < Duration::from_secs(45), "等待{task}超时");
        std::thread::sleep(Duration::from_millis(6))
    }
}
pub(crate) fn click<P: Panel>(app: &mut App, h: HWND, id: u32) -> Result<()> {
    let r = app
        .with::<P, _>(h, |_, w, _| w.controls.rect(id).scaled(if w.physical { 1. } else { w.scale }))
        .context("目标窗口已关闭")?;
    ensure!(!r.empty(), "缺失按钮 {id}");
    drag(app, h, r.center(), r.center())
}
pub(crate) fn input<P: Panel>(app: &mut App, h: HWND, id: u32, value: &str) -> Result<()> {
    app.with::<P, _>(h, |_, w, _| {
        use windows_sys::Win32::UI::Controls::{EM_REPLACESEL, EM_SETSEL};
        let field = w.controls.field(id);
        ensure!(!field.is_null(), "输入框不存在 {id}");
        // EDIT 多行控件对 WM_SETTEXT 不发送 EN_CHANGE。按用户替换所选文字的路径验证。
        unsafe {
            SendMessageW(field, EM_SETSEL, 0, -1);
            SendMessageW(field, EM_REPLACESEL, 1, platform::wide(value).as_ptr() as isize);
        }
        ensure!(w.controls.input(id).as_deref() == Some(value), "输入框内容不符 {id}");
        Ok::<_, anyhow::Error>(())
    })
    .context("目标窗口已关闭")??;
    pump(app)
}

use windows_sys::Win32::System::{StationsAndDesktops::*, Threading::GetCurrentThreadId};
/// 使用只属于验收线程的独立桌面，不切换用户当前的输入桌面。
pub struct Desktop {
    old: HDESK,
    handle: HDESK,
}
impl Desktop {
    pub fn create() -> Result<Self> {
        use std::ptr::null;
        unsafe {
            let old = GetThreadDesktop(GetCurrentThreadId());
            let name = platform::wide(format!("Moying.Verify.{}", std::process::id()));
            let handle = CreateDesktopW(
                name.as_ptr(),
                null(),
                null(),
                0,
                DESKTOP_CREATEWINDOW
                    | DESKTOP_CREATEMENU
                    | DESKTOP_READOBJECTS
                    | DESKTOP_WRITEOBJECTS
                    | DESKTOP_ENUMERATE,
                null(),
            );
            ensure!(!handle.is_null(), "创建测试桌面失败 {}", platform::last_error());
            let guard = Self { old, handle };
            ensure!(SetThreadDesktop(handle) != 0, "测试桌面隔离失败 {}", platform::last_error());
            Ok(guard)
        }
    }
}
impl Drop for Desktop {
    fn drop(&mut self) {
        unsafe {
            SetThreadDesktop(self.old);
            CloseDesktop(self.handle);
        }
    }
}
fn verify_windows(app: &mut App, out: &std::path::Path) -> Result<()> {
    use settings::Key;
    use windows_sys::Win32::UI::Input::KeyboardAndMouse::*;
    let root = app.root.hwnd;
    let activate = |app: &mut App, id: u32| -> Result<()> {
        pump(app)?;
        let rect = app.root.controls.rect(id).scaled(app.root.scale);
        ensure!(!rect.empty(), "未找到首页设置项 {id}，页签 {}", app.home.section);
        drag(app, root, rect.center(), rect.center())?;
        pump(app)
    };
    let mut report = String::new();
    ensure!(!win::visible(root), "启动时提前显示");
    app.open_home(Page::Home);
    until(app, "首页绘制", |a| a.root.painted().is_some())?;
    ensure!(win::visible(root) && app.root.controls.hits.len() >= 8, "未完成首页绘制");
    report.push_str(&format!("首帧软件绘制 {:?}，比例 {}\n", app.root.painted(), app.root.scale));
    activate(app, crate::home::MINI)?;
    ensure!(unsafe { IsIconic(root) } != 0, "最小化失败");
    app.open_home(Page::Home);
    pump(app)?;
    ensure!(unsafe { IsIconic(root) } == 0, "未从最小化恢复");
    activate(app, crate::home::SETTINGS)?;
    ensure!(app.home.page == Page::Settings, "通用设置未打开");
    updates::interact(app, activate)?;
    report.push_str("关于页保留草稿，检查更新、稍后提醒、跳过版本和下载取消命中通过\n");
    let key = Key { mods: MOD_CONTROL | MOD_ALT | MOD_SHIFT, vk: VK_F24 as u32 };
    let mut prefs = app.prefs.clone();
    prefs.hotkeys = true;
    prefs.shot_key = key.to_string();
    prefs.pause_key.clear();
    prefs.record_key.clear();
    prefs.search_key.clear();
    app.keys.apply(&prefs, false, || Ok(()))?;
    activate(app, 50)?;
    ensure!(app.home.capture_registered(&mut app.root, key, &app.keys), "快捷键录入状态异常");
    ensure!(
        app.home.draft.shot_key == key.to_string() && app.panels.find::<Editor>().is_none(),
        "已注册按键录入触发了截图"
    );
    activate(app, 51)?;
    ensure!(
        app.home.capture_registered(&mut app.root, key, &app.keys) && !app.home.feedback.is_empty(),
        "重复键未显示错误"
    );
    activate(app, 11)?;
    ensure!(!app.config.0.is_file() && app.home.section == 0, "无效配置写入或未定位");
    activate(app, 51)?;
    send(app, root, WM_KEYDOWN, VK_DELETE as usize, Point::default())?;
    ensure!(app.home.draft.record_key.is_empty(), "Delete 没有清除快捷键");
    let peer = Window::popup("隔离热键接收端", Rect::size(120, 80), false)?;
    let mut secondary = crate::hotkeys::Registry::new(peer.hwnd);
    ensure!(secondary.apply(&prefs, false, || Ok(())).is_err(), "未拦截真实的系统热键冲突");
    app.keys.delegate(key)?;
    secondary.apply(&prefs, false, || Ok(()))?;
    ensure!(app.keys.delegated == Some(key) && secondary.active(&key.to_string()), "组合键未交接");
    drop(secondary);
    app.keys.restore()?;
    ensure!(app.keys.delegated.is_none() && app.keys.active(&key.to_string()), "普通截图键未恢复");
    let mut next = prefs.clone();
    next.shot_key = "Ctrl+Alt+Shift+F23".into();
    let r: Result<()> = app.keys.apply(&next, false, || anyhow::bail!("模拟落盘失败"));
    ensure!(
        r.is_err() && app.keys.active(&key.to_string()) && !app.keys.active(&next.shot_key),
        "保存失败丢失了原绑定"
    );
    app.keys.check(Key::parse(&next.shot_key, false).unwrap())?;
    app.keys.apply(&app.prefs, false, || Ok(()))?;
    activate(app, 12)?;
    activate(app, crate::home::SETTINGS)?;
    for id in 20..24 {
        activate(app, id)?;
        for tab in 30..35 {
            activate(app, tab)?;
            ensure!(app.home.section == tab - 30, "切换标签失败")
        }
    }
    ensure!(!app.config.0.exists(), "换页或预览字号写入了配置");
    activate(app, 21)?;
    activate(app, 32)?;
    let dir = app.data.join("验收 录屏").to_string_lossy().into_owned();
    app.root.controls.set_text(80, &dir);
    pump(app)?;
    activate(app, 84)?;
    activate(app, 31)?;
    activate(app, 32)?;
    ensure!(app.root.controls.input(80).as_deref() == Some(&dir), "录屏目录草稿未保留");
    activate(app, 11)?;
    let saved = app.config.read()?;
    ensure!(
        saved.recording.folder == dir && saved.recording.speaker != prefs.recording.speaker && !saved.hotkeys,
        "点击保存后未写入预览沙盒 {}",
        app.home.feedback
    );
    report.push_str("最小化恢复、四档字号和五页连切、录屏目录、快捷键录入、冲突及写入失败回滚通过\n");
    activate(app, crate::home::BACK)?;
    picker::cancel_windows(app)?;
    report.push_str("红叉、Esc 取消后，分别核对托盘、最小化、后台、前台和不隐藏主窗口\n");
    picker::hide_home(app, out)?;
    report.push_str("设置页发起截图，框选前后切换隐藏当前窗口，核对重新采集的底图、选区和关闭后的还原\n");
    crate::long::verify_scroll_frames(app)?;
    report.push_str("长截图连续滚动跨越多个视口，固定导航和页眉下的正文逐像素通过\n");
    send(app, root, WM_CLOSE, 0, Point::default())?;
    ensure!(!win::visible(root) && !app.exiting, "关闭首页应只收起窗口");
    app.open_home(Page::Home);
    pump(app)?;
    app.root.simulate_loss = true;
    app.root.repaint();
    until(app, "软件渲染重建", |a| a.root.painted() == Some(true) && !a.root.simulate_loss)?;
    activate(app, crate::home::SETTINGS)?;
    ensure!(app.home.page == Page::Settings, "恢复后交互失效");
    report.push_str("截图取消恢复、关闭收起、图形设备丢失后软件重绘与命中通过\n");
    fs::write(out.join("windows.txt"), report)?;
    Ok(())
}

/// 坐标生成的纹理保证每行、每列都能辨别，便于复测逐像素回放。
fn pattern(w: i32, h: i32) -> Result<Pixels> {
    let mut out = Pixels::new(w, h)?;
    let mut sample = 0x4d59_0001u32;
    for px in out.bytes_mut().as_chunks_mut::<4>().0 {
        sample ^= sample << 13;
        sample ^= sample >> 17;
        sample ^= sample << 5;
        px.copy_from_slice(&(sample | 0xff000000).to_le_bytes())
    }
    Ok(out)
}
fn verify_limits(out: &std::path::Path, f: &Factory) -> Result<()> {
    use capture::scroll::{Axis, Scroll};
    use document::{Document, Frame};
    let mut report = String::new();
    for (axis, width, height) in [(Axis::Vertical, 1000, 32000), (Axis::Horizontal, 32000, 1000)] {
        let horizontal = axis == Axis::Horizontal;
        let full = pattern(width, height)?;
        let piece = |offset| {
            full.crop(if horizontal {
                Rect::new(offset, 0, 2000, 1000)
            } else {
                Rect::new(0, offset, 1000, 2000)
            })
        };
        let mut doc = Scroll::new(piece(0)?, axis)?;
        for n in 1..=30 {
            ensure!(doc.append(piece(n * 1000)?)?, "未加入第 {n} 个视口");
            if n == 12 {
                doc.adjust(1000, 395)?;
                doc.lock_edits()?;
                ensure!(!doc.undo(), "已标注页不应撤销旧片段")
            }
        }
        ensure!(doc.size() == full.size() && doc.count() == 31, "长图尺寸异常");
        ensure!(
            doc.join(piece(0)?, 1, 999, false).is_err() && doc.size() == full.size(),
            "超出像素限制仍追加"
        );
        let bytes = doc.retained_bytes();
        let mut edit = Document::new(doc.page());
        let mask = if horizontal { Rect::new(14980, 55, 1040, 55) } else { Rect::new(55, 14980, 55, 1040) };
        edit.redact(&[mask], 0, false)?;
        let t = Instant::now();
        let image = edit.render(f, Frame::default())?;
        let elapsed = t.elapsed().as_secs_f32() * 1e3;
        for y in 0..height {
            let row = image.row(y);
            let src = full.row(y);
            if y >= mask.y && y < mask.bottom() {
                let a = mask.x as usize * 4;
                let b = mask.right() as usize * 4;
                ensure!(
                    row[..a] == src[..a]
                        && row[b..] == src[b..]
                        && row[a..b].as_chunks::<4>().0.iter().all(|p| *p == [0, 0, 0, 255]),
                    "跨界遮盖错误 {y}"
                )
            } else {
                ensure!(row == src, "拼接发生跳行或重复 {y}")
            }
        }
        report.push_str(&format!(
            "{width}x{height}: {} 片，保留 {:.2} MiB，渲染 {elapsed:.2} ms，跨片遮盖逐像素通过\n",
            doc.count(),
            bytes as f64 / 1048576.
        ));
    }
    let mut edge = Scroll::new(Pixels::new(64, 32760)?, Axis::Vertical)?;
    ensure!(edge.join(edge.tail().clone(), 1, 15, false).is_err(), "单边超过限制");
    let src = Pixels::new(40, 40)?;
    let mut small = Scroll::new(src.clone(), Axis::Vertical)?;
    for _ in 1..512 {
        small.join(src.clone(), 1, 0, false)?
    }
    ensure!(small.count() == 512 && small.join(src, 1, 0, false).is_err(), "片段上限失效");
    fs::write(out.join("limits.txt"), report)?;
    Ok(())
}

fn verify_engines(out: &std::path::Path) -> Result<()> {
    use std::os::windows::io::{AsRawHandle, OwnedHandle};
    use text::ocr::{recognize, Options, Preference};
    use windows_sys::Win32::{
        Foundation::*,
        System::{Diagnostics::ToolHelp::*, Threading::*},
    };
    fn child() -> Result<OwnedHandle> {
        unsafe {
            let list = platform::security::owned(CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0))?;
            let mut item =
                PROCESSENTRY32W { dwSize: size_of::<PROCESSENTRY32W>() as _, ..Default::default() };
            let mut ok = Process32FirstW(list.as_raw_handle(), &mut item);
            while ok != 0 {
                if item.th32ParentProcessID == std::process::id()
                    && platform::string(&item.szExeFile).eq_ignore_ascii_case("Moying.exe")
                {
                    return Ok(platform::security::owned(OpenProcess(
                        PROCESS_SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION,
                        0,
                        item.th32ProcessID,
                    ))?);
                }
                ok = Process32NextW(list.as_raw_handle(), &mut item);
            }
            anyhow::bail!("未检测到本地引擎进程")
        }
    }
    let f = Factory::new()?;
    let sample = f.image(Rect::size(850, 245), |c| {
        c.clear(0xffffff);
        c.label("会议时间明天上午九点", Rect::new(25, 22, 780, 46), 32, 0x101010);
        c.label("联系人：张三    手机号：13812345678", Rect::new(25, 80, 799, 46), 31, 0x101010);
        c.label("support@example.com", Rect::new(25, 143, 700, 49), 30, 0x111111);
    })?;
    let cancel = text::worker::token();
    let mut report = "iteration,provider,time_ms,local_private_mib\n".to_owned();
    for round in 0..=12 {
        let order = if round % 2 == 0 {
            [Preference::System, Preference::Bundled]
        } else {
            [Preference::Bundled, Preference::System]
        };
        for pref in order {
            let t = Instant::now();
            let data =
                recognize(&sample, Options { review: true, numbers: true, preference: pref }, &cancel)?;
            let ms = t.elapsed().as_secs_f64() * 1e3;
            let status = text::rules::detect(&data, sample.size(), Some(&text::rules::defaults()), &cancel)?;
            ensure!(
                ["姓名", "手机号", "邮箱"].into_iter().all(|name| status.iter().any(|r| r.name == name)),
                "混排样本没有覆盖全部目标"
            );
            report.push_str(&format!(
                "{round},{},{ms:.2},{:.2}\n",
                data.provider,
                memory() as f64 / 1048576.
            ));
            fs::write(out.join("ocr.csv"), &report)?;
        }
    }
    let before = Instant::now();
    let reader = child()?;
    ensure!(
        unsafe { WaitForSingleObject(reader.as_raw_handle(), 38000) } == WAIT_OBJECT_0,
        "本机识别进程未在空闲时退出"
    );
    fs::write(out.join("idle.txt"), format!("OCR 回收 {:.2} s\n", before.elapsed().as_secs_f64()))?;
    Ok(())
}

fn verify_seams(out: &std::path::Path) -> Result<()> {
    use text::ocr::{recognize, Options, Preference};
    let f = Factory::new()?;
    let sample = f.image(Rect::size(620, 172), |c| {
        c.clear(0xffffff);
        c.label("验证码：586291", Rect::new(25, 13, 550, 46), 30, 0x101010);
        c.label("support@example.com", Rect::new(25, 63, 550, 46), 30, 0x111111);
        c.label("support@example.com", Rect::new(25, 113, 550, 46), 30, 0x111111);
    })?;
    let mut log = String::new();
    let cancel = text::worker::token();
    let mut good = true;
    for (width, height, pos) in [(750, 4800, Point::new(24, 3514)), (4600, 335, Point::new(2833, 54))] {
        let mut image = Pixels::new(width, height)?;
        image.solid(image.size(), 0xffffffff);
        image.blit(&sample, sample.size(), pos);
        for preference in [Preference::System, Preference::Bundled] {
            let data = recognize(&image, Options { review: true, numbers: true, preference }, &cancel)?;
            let status = text::rules::detect(&data, image.size(), Some(&text::rules::defaults()), &cancel)?;
            let emails = status.iter().filter(|v| v.name == "邮箱").count();
            let codes = status.iter().filter(|v| v.name == "验证码").count();
            log.push_str(&format!(
                "{width}×{height} {} 邮箱 {emails} 验证码 {codes}\n{}\n{status:?}\n",
                data.provider,
                data.text()
            ));
            fs::write(out.join("seams.txt"), &log)?;
            good &= emails == 2 && codes == 1 && data.lines.len() == 3;
        }
    }
    ensure!(good, "跨接缝的重复文本或验证码需要复核");
    Ok(())
}

fn verify_annotation(app: &mut App, out: &std::path::Path, f: &Factory) -> Result<()> {
    use windows_sys::Win32::UI::Input::KeyboardAndMouse::{VK_D, VK_ESCAPE, VK_LEFT, VK_RETURN};
    let bg = platform::pixels::decode(include_bytes!("../../../assets/ink-home.png"), 1200)?;
    let image = f.image(Rect::size(1200, 790), |c| {
        c.clear(0xf2f3f4);
        c.image(&bg, Rect::new(0, 10, 1200, 540));
        c.text("复核清单", Rect::new(140, 153, 210, 56), ui::Font::body(33).bold(), 0x26292c);
        // 固定文字周边底色，避免水墨背景的细微色差影响暖灰基准。
        c.fill(Rect::new(134, 218, 310, 49), ui::WHITE);
        c.label("在目录中核对今天的截图。", Rect::new(150, 226, 410, 40), 22, 0x484f56)
    })?;
    let mut w = Window::popup("标注验收", image.size(), false)?;
    w.physical = true;
    w.scale = 1.;
    let mut state =
        Editor::new(&app.prefs, capture::Mode::Screenshot, Some(Frozen::from_fixture(image)), None);
    state.dpi = 1.;
    let h = app.register_panel(w, state);
    let p = Point::new(75, 115);
    let q = Point::new(1100, 551);
    let draw = |a: &mut App, name: &str| -> Result<Pixels> {
        let path = out.join(name);
        render::<Editor>(a, h, f, (!name.is_empty()).then_some(path.as_path()))
    };
    let tap = |a: &mut App, id| -> Result<()> {
        click::<Editor>(a, h, id)?;
        draw(a, "")?;
        Ok(())
    };
    let stroke = |a: &mut App, x, y, x2, y2| -> Result<()> {
        drag(a, h, Point::new(x, y), Point::new(x2, y2))?;
        draw(a, "")?;
        Ok(())
    };
    let key = |a: &mut App, id, key| -> Result<()> {
        let edit = a.with::<Editor, _>(h, |_, w, _| w.controls.field(id)).unwrap();
        ensure!(!edit.is_null(), "输入框不存在 {id}");
        send(a, edit, WM_KEYDOWN, key as usize, Point::default())?;
        draw(a, "")?;
        Ok(())
    };
    let doc = |a: &App| a.panels.get::<Editor>(h).unwrap().doc.as_ref().unwrap().clone();
    drag(app, h, p, q)?;
    draw(app, "")?;
    tap(app, SHAPE)?;
    tap(app, ELLIPSE)?;
    stroke(app, 113, 145, 314, 215)?;
    tap(app, FILL)?;
    stroke(app, 476, 167, 492, 190)?;
    draw(app, "shapes.png")?;
    tap(app, ARROW)?;
    stroke(app, 423, 176, 326, 176)?;
    tap(app, PEN)?;
    stroke(app, 135, 270, 311, 270)?;
    tap(app, EFFECT_DOWN)?;
    draw(app, "effects.png")?;
    tap(app, HIGHLIGHT)?;
    stroke(app, 151, 244, 295, 244)?;
    tap(app, MARK_DOWN)?;
    draw(app, "text-menu.png")?;
    tap(app, NUMBER)?;
    stroke(app, 130, 332, 130, 332)?;
    tap(app, LETTERS)?;
    stroke(app, 130, 404, 130, 404)?;
    draw(app, "number.png")?;
    ensure!(
        doc(app).next_number(settings::Numbers::Decimal) == "2"
            && doc(app).next_number(settings::Numbers::Alphabetic) == "B",
        "序号没有分别计数"
    );
    tap(app, EFFECT_DOWN)?;
    tap(app, MOSAIC)?;
    tap(app, BOX)?;
    let paint = |a: &App| a.panels.get::<Editor>(h).unwrap().style.mosaic_style;
    ensure!(paint(app) == settings::MosaicStyle::WarmQuiet, "默认样式应为暖灰近无感");
    stroke(app, 258, 225, 397, 263)?;
    let quiet = draw(app, "mosaic-quiet.png")?;
    ensure!(quiet.color(280, 240) == 0xfffcfbf9, "白底暖灰颜色不符");
    tap(app, EFFECT_DOWN)?;
    tap(app, MOSAIC_STYLES)?;
    draw(app, "mosaic-styles.png")?;
    for &style in &settings::MosaicStyle::ALL[1..] {
        tap(app, MOSAIC_CHOICE + style.code() as u32)?;
        ensure!(paint(app) == style, "样式不可选 {style:?}");
        if style == settings::MosaicStyle::Mist {
            stroke(app, 447, 310, 516, 347)?;
            tap(app, MOSAIC_STYLES)?;
        }
    }
    stroke(app, 251, 315, 411, 352)?;
    // 效果菜单展开时，第一次点击可见的打码属性就应生效。
    let mosaic = |a: &App| {
        let ed = a.panels.get::<Editor>(h).unwrap();
        (ed.menu, ed.style.mosaic, ed.style.brush)
    };
    tap(app, EFFECT_DOWN)?;
    tap(app, BRUSH)?;
    ensure!(mosaic(app) == (0, settings::Mosaic::Brush, 24), "菜单吞掉了切换笔刷的点击");
    stroke(app, 550, 420, 550, 420)?;
    tap(app, BOX)?;
    let before = doc(app).render(f, document::Frame::default())?;
    ensure!(before.color(280 - p.x, 240 - p.y) == 0xfffcfbf9, "切换样式改动了已有打码");
    let ice = f.image(before.size(), |c| {
        document::MosaicPaint::sample(settings::MosaicStyle::Ice, false).swatch(c, before.size())
    })?;
    let masked = |image: &Pixels, x, y| image.color(x - p.x, y - p.y) == ice.color(x - p.x, y - p.y);
    ensure!(masked(&before, 330, 330) && masked(&before, 560, 420), "框选或笔刷点按未遮盖");
    let diameter = app.with::<Editor, _>(h, |_, w, _| w.controls.rect(DIAMETER)).unwrap();
    ensure!(!diameter.empty(), "框选时直径滑杆缺少点击区域");
    tap(app, EFFECT_DOWN)?;
    let left = Point::new(diameter.x, diameter.center().y);
    send(app, h, WM_LBUTTONDOWN, 1, left)?;
    ensure!(mosaic(app) == (0, settings::Mosaic::Brush, 1), "按下直径滑杆未切换到笔刷");
    let right = left.shift(diameter.w - 1, 0);
    send(app, h, WM_MOUSEMOVE, 1, right)?;
    ensure!(mosaic(app).2 == 128, "拖动时直径没有实时更新");
    send(app, h, WM_LBUTTONUP, 0, right)?;
    send(app, h, WM_KEYDOWN, VK_LEFT as usize, right)?;
    ensure!(mosaic(app).2 == 127, "方向键未微调笔刷直径");
    send(app, h, WM_LBUTTONDOWN, 1, Point::new(600, 240))?;
    send(app, h, WM_MOUSEMOVE, 1, Point::new(900, 240))?;
    let preview = draw(app, "")?;
    ensure!(preview.color(720, 240) == ice.color(720 - p.x, 240 - p.y), "涂抹过程中没有实时遮盖");
    send(app, h, WM_LBUTTONUP, 0, Point::new(900, 440))?;
    draw(app, "mosaic-brush.png")?;
    let brushed = doc(app).render(f, document::Frame::default())?;
    ensure!(
        (176..=304).all(|y| masked(&brushed, 720, y) == (177..=303).contains(&y))
            && masked(&brushed, 900, 350)
            && !masked(&brushed, 720, 350),
        "涂抹未按直径沿折线遮盖"
    );
    tap(app, UNDO)?;
    ensure!(doc(app).render(f, document::Frame::default())?.bytes() == before.bytes(), "涂抹未按笔撤销");
    tap(app, MARK_DOWN)?;
    tap(app, TEXT)?;
    stroke(app, 174, 310, 174, 310)?;
    key(app, IN_PLACE, VK_D)?;
    key(app, IN_PLACE, VK_LEFT)?;
    ensure!(app.panels.get::<Editor>(h).unwrap().range == Rect::between(p, q), "编辑文字时移动了选区");
    input::<Editor>(app, h, IN_PLACE, "标注文字 · 已核对\r\n保留换行")?;
    let live = draw(app, "inline.png")?;
    let edit = app.with::<Editor, _>(h, |_, w, _| w.controls.rect(IN_PLACE)).unwrap();
    key(app, IN_PLACE, VK_RETURN)?;
    let after = doc(app);
    let final_image = after.render(f, document::Frame::default())?;
    let mut diff = 0;
    for y in edit.y..edit.bottom() {
        for x in edit.x..edit.right() {
            if live.color(x, y) != final_image.color(x - p.x, y - p.y) {
                diff += 1
            }
        }
    }
    ensure!(diff == 0, "文字预览与最终合成的差异像素 {diff}，范围 {edit:?}");
    let rev = after.revision;
    stroke(app, 554, 385, 554, 385)?;
    input::<Editor>(app, h, IN_PLACE, "取消输入")?;
    key(app, IN_PLACE, VK_ESCAPE)?;
    ensure!(doc(app).revision == rev, "取消的输入写入了成图");
    tap(app, EFFECT_DOWN)?;
    tap(app, WATERMARK)?;
    key(app, WM_TEXT, VK_D)?;
    key(app, WM_TEXT, VK_LEFT)?;
    ensure!(app.panels.get::<Editor>(h).unwrap().range == Rect::between(p, q), "输入水印时移动了选区");
    input::<Editor>(app, h, WM_TEXT, "内部核对样张")?;
    key(app, WM_TEXT, VK_RETURN)?;
    let stamp = doc(app).watermark().cloned().context("水印未写入")?;
    let slide = app.with::<Editor, _>(h, |_, w, _| w.controls.rect(ANGLE)).unwrap();
    drag(app, h, slide.center(), Point::new(slide.right() - 11, slide.center().y))?;
    draw(app, "watermark.png")?;
    ensure!(doc(app).watermark().unwrap().style.angle != stamp.style.angle, "水印滑杆未生效");
    tap(app, UNDO)?;
    ensure!(doc(app).watermark().unwrap().style.angle == stamp.style.angle, "水印滑杆无法单次撤销");
    tap(app, EFFECT)?;
    draw(app, "annotations.png")?;
    // 不读取或打开用户正在运行的聊天程序。只回放五个客户端均可用时的菜单。
    app.with::<Editor, _>(h, |p, _, _| {
        p.menu = SHARE;
        p.client_available = [true; 5]
    });
    draw(app, "share.png")?;
    for id in COPY_CLIENT..COPY_CLIENT + 5 {
        ensure!(
            app.with::<Editor, _>(h, |_, w, _| !w.controls.rect(id).empty()) == Some(true),
            "缺少分享入口 {id}"
        );
    }
    send(app, h, WM_KEYDOWN, VK_ESCAPE as usize, Point::default())?;
    draw(app, "")?;
    ensure!(app.delivery.copied.is_empty(), "关闭分享菜单时误提交");
    click::<Editor>(app, h, DONE)?;
    settle(app)?;
    ensure!(!app.panels.has(h) && app.delivery.copied.len() == 1, "完成未生成唯一输出");
    let saved = app.config.read()?.style;
    ensure!(saved.mosaic_style == settings::MosaicStyle::Ice, "未记住选择的打码样式");
    ensure!(saved.mosaic == settings::Mosaic::Brush && saved.brush == 127, "完成后未记住笔刷模式和直径");
    if app.config.0.exists() {
        let value = fs::read_to_string(&app.config.0)?;
        ensure!(!value.contains("内部核对样张") && !value.contains("取消输入"), "配置保留了水印或标注正文");
    }
    Ok(())
}
