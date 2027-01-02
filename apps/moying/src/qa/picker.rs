use super::*;
use crate::editor::HomeRestore;
use platform::clipboard::Content;
use windows_sys::Win32::UI::Input::KeyboardAndMouse::*;

fn picker(app: &mut App, shot: Pixels, dpi: f32) -> Result<HWND> {
    let mut window = Window::popup("验收 · 选区", shot.size(), false)?;
    window.physical = true;
    let mut editor =
        Editor::new(&app.prefs, capture::Mode::Screenshot, Some(Frozen::from_fixture(shot)), None);
    editor.dpi = dpi;
    Ok(app.register_panel(window, editor))
}

pub(super) fn cancel_windows(app: &mut App) -> Result<()> {
    let root = app.root.hwnd;
    let peer = Window::create(
        "验收 · 原工作窗口",
        Rect::new(12, 12, 800, 550),
        WS_OVERLAPPEDWINDOW,
        WS_EX_APPWINDOW,
        std::ptr::null_mut(),
    )?;
    for red_x in [false, true] {
        for (state, hide) in [
            (HomeRestore::None, true),
            (HomeRestore::Minimized, true),
            (HomeRestore::Background, true),
            (HomeRestore::None, false),
            (HomeRestore::Foreground, true),
        ] {
            app.root.show();
            if state == HomeRestore::Minimized {
                unsafe {
                    ShowWindow(root, SW_MINIMIZE);
                }
            } else if hide && state == HomeRestore::None {
                app.root.hide();
            }
            let front = if state == HomeRestore::Foreground { root } else { peer.hwnd };
            win::show(front, true);
            pump(app)?;
            let restore = HomeRestore::remember(root, front, hide);
            ensure!(restore == state, "截图前状态错误 {restore:?} / {state:?}");
            if hide {
                app.hide_before_capture();
            }
            let h = picker(app, Pixels::new(900, 600)?, 1.)?;
            app.with::<Editor, _>(h, |ed, _, _| ed.restore_home = restore);
            win::show(h, true);
            pump(app)?;
            if red_x {
                drag(app, h, Point::new(70, 150), Point::new(755, 430))?;
                render::<Editor>(app, h, &Factory::new()?, None)?;
                click::<Editor>(app, h, CANCEL)?;
            } else {
                send(app, h, WM_KEYDOWN, VK_ESCAPE as _, Point::default())?;
            }
            pump(app)?;
            ensure!(!app.panels.has(h), "选区未关闭");
            ensure!(win::visible(root) == (!hide || state != HomeRestore::None), "主窗可见性错误 {state:?}");
            ensure!(
                (unsafe { IsIconic(root) } != 0) == (state == HomeRestore::Minimized),
                "最小化状态错误 {state:?}"
            );
            if state == HomeRestore::Background || !hide {
                ensure!(unsafe { GetActiveWindow() } != root, "后台主窗口抢占焦点");
            }
        }
    }
    Ok(())
}

/// 使用两种底色代替桌面像素，窗口和消息由独立桌面上的 Win32 实例提供。
pub(crate) fn screen_pixels(root: HWND, desktop: Rect) -> Result<Pixels> {
    let mut shot = Pixels::new(desktop.w, desktop.h)?;
    let visible = win::visible(root) && unsafe { IsIconic(root) } == 0;
    shot.solid(shot.size(), if visible { 0xffcddfe3 } else { 0xff34363a });
    Ok(shot)
}

pub(super) fn hide_home(app: &mut App, out: &std::path::Path) -> Result<()> {
    let root = app.root.hwnd;
    let f = Factory::new()?;
    let hide = app.prefs.hide_moying;
    app.prefs.hide_moying = false;
    app.open_home(Page::Settings);
    pump(app)?;
    ensure!(unsafe { GetActiveWindow() } == root, "设置页未激活");
    let key = settings::Key::parse(&app.prefs.shot_key, false).context("缺少验收截图键")?;
    app.dispatch_key(key, settings::Command::Capture(None))?;
    let h = app.panels.find::<Editor>().context("快捷键未打开截图")?;
    win::show(h, true);
    pump(app)?;
    ensure!(!capture::WindowLease::for_capture(h, root).available(), "错误允许隐藏截图层");
    let desktop = win::desktop();
    let screen = win::display(win::rect(root).center()).shift(-desktop.x, -desktop.y);
    let range = Rect::new(screen.x + 10, screen.y + 8, screen.w - 20, 205);
    send(app, h, WM_MOUSEMOVE, 0, range.top_left())?;
    for (selected, hidden) in [(false, true), (false, false), (true, true), (true, false), (true, true)] {
        if selected && app.panels.get::<Editor>(h).unwrap().doc.is_none() {
            drag(app, h, range.top_left(), Point::new(range.right(), range.bottom()))?;
            render::<Editor>(app, h, &f, None)?;
            click::<Editor>(app, h, PEN)?;
            drag(app, h, range.center().shift(-40, 0), range.center().shift(40, 0))?;
        }
        render::<Editor>(app, h, &f, None)?;
        let hit = app.with::<Editor, _>(h, |_, w, _| w.controls.rect(HIDE)).unwrap();
        ensure!(!hit.empty(), "未找到隐藏当前窗口");
        // 分别点左侧复选框和右侧文字。
        let point = if hidden { Point::new(hit.x + hit.w / 12, hit.center().y) } else { hit.center() };
        drag(app, h, point, point)?;
        until(app, "隐藏窗口后重新采集", |a| {
            a.panels.get::<Editor>(h).is_none_or(|ed| !ed.frozen.as_ref().unwrap().redraw)
        })?;
        let ed = app.panels.get::<Editor>(h).context("选区意外关闭")?;
        ensure!(ed.notice.is_none() && win::visible(h), "未恢复截图界面 {:?}", ed.notice);
        let bg = ed.frozen.as_ref().unwrap();
        ensure!((unsafe { IsIconic(root) } != 0) == hidden, "设置页最小化状态错误");
        ensure!(bg.lease.as_ref().is_some_and(|v| v.hidden == hidden), "勾选状态错误");
        let color = if hidden { 0xff34363a } else { 0xffcddfe3 };
        ensure!(bg.shot.color(0, 0) == color, "冻结画面未随窗口更新");
        if selected {
            let image = ed.doc.as_ref().unwrap().render(&f, Default::default())?;
            ensure!(ed.range == range && image.color(0, 0) == color, "隐藏后选区或导出像素错误");
            ensure!(image.color(range.w / 2, range.h / 2) & 0xffffff == ed.style.ink, "换图后标注丢失");
            if !hidden {
                render::<Editor>(app, h, &f, Some(&out.join("hide-window.png")))?;
            }
        }
    }
    send(app, h, WM_KEYDOWN, VK_ESCAPE as _, Point::default())?;
    pump(app)?;
    ensure!(
        win::visible(root) && unsafe { IsIconic(root) } == 0 && app.home.page == Page::Settings,
        "取消截图后没有还原设置页"
    );
    app.prefs.hide_moying = hide;
    Ok(())
}

pub(super) fn verify(app: &mut App, f: &Factory, out: &std::path::Path) -> Result<()> {
    annotation_double_click(app, f)?;
    let mut shot = pattern(1200, 740)?;
    let p = Point::new(300, 240);
    shot.solid(Rect::new(p.x, p.y, 1, 1), 0xff367be5);
    let h = picker(app, shot.clone(), 2.)?;
    let key = |a: &mut App, vk: u16| send(a, h, WM_KEYDOWN, vk as _, Point::default());
    send(app, h, WM_MOUSEMOVE, 0, p.shift(-1, 0))?;
    key(app, VK_RIGHT)?;
    let frame = render::<Editor>(app, h, f, None)?;
    // 默认 200% 时，260 px 方形预览从指针右下各 34 px 开始。
    for y in 161..167 {
        for x in 161..167 {
            ensure!(frame.color(p.x + x, p.y + y) == 0xff367be5, "准星遮挡像素或倍率偏移");
        }
    }
    // 复用同一绘制目标，连续经过屏幕四角再回到起点；逐帧新建位图会漏掉背景残留。
    let mut motion = Ok(());
    let after = f.image(shot.size(), |c| {
        motion = (|| -> Result<()> {
            for pt in (0..48).map(|i| Point::new(1199 - i * 25, 390 + (i * 29 % 350))).chain([
                Point::new(1199, 0),
                Point::new(0, 739),
                Point::default(),
                p,
            ]) {
                send(app, h, WM_MOUSEMOVE, 0, pt)?;
                app.with::<Editor, _>(h, |ed, w, a| {
                    w.controls.begin(shot.size(), 1.);
                    ed.draw(c, &mut w.controls, a);
                    w.controls.end();
                })
                .context("取色窗口提前关闭")?;
            }
            Ok(())
        })();
    })?;
    motion?;
    ensure!(after.bytes() == frame.bytes(), "连续移动后取色浮窗残留");
    key(app, VK_C)?;
    settle(app)?;
    let text = Content::text("#367BE5\r\nrgb(54, 123, 229)");
    ensure!(app.delivery.copied.last().unwrap().formats().eq(text.formats()), "微调后复制色值不一致");

    let q = p.shift(600, 310);
    drag(app, h, p, q)?;
    let base = Rect::between(p, q);
    let range = |a: &App| a.panels.get::<Editor>(h).unwrap().range;
    for (vk, dx, dy) in [
        (VK_LEFT, -1, 0),
        (VK_W, -1, -1),
        (VK_RIGHT, 0, -1),
        (VK_S, 0, 0),
        (VK_UP, 0, -1),
        (VK_A, -1, -1),
        (VK_DOWN, -1, 0),
        (VK_D, 0, 0),
    ] {
        key(app, vk)?;
        ensure!(range(app) == base.shift(dx, dy), "选区微调错位 {vk}");
    }
    render::<Editor>(app, h, f, None)?;
    click::<Editor>(app, h, OPTIONS)?;
    key(app, VK_DOWN)?;
    key(app, VK_A)?;
    ensure!(range(app) == base, "菜单导航移动了选区");
    key(app, VK_ESCAPE)?;
    send(app, h, WM_LBUTTONDOWN, 1, p.shift(70, 60))?;
    key(app, VK_W)?;
    ensure!(range(app) == base, "拖动过程中插入了键盘移动");
    send(app, h, WM_LBUTTONUP, 0, p.shift(70, 60))?;
    app.with::<Editor, _>(h, |ed, _, _| ed.prefs.color_key = "D".into());
    let before = app.delivery.copied.len();
    key(app, VK_D)?;
    settle(app)?;
    ensure!(range(app) == base && app.delivery.copied.len() == before + 1, "自定义取色键被选区移动占用");
    app.with::<Editor, _>(h, |ed, _, _| ed.prefs.loupe = false);
    key(app, VK_D)?;
    key(app, VK_D)?;
    key(app, VK_DOWN)?;
    let shifted = base.shift(2, 1);
    let ed = app.panels.get::<Editor>(h).unwrap();
    ensure!(ed.target.is_some_and(|t| t.bounds == shifted), "移动后目标区域未更新");
    let image = ed.doc.as_ref().unwrap().render(f, Default::default())?;
    ensure!(image.bytes() == shot.crop(shifted)?.bytes(), "微调后输出像素错位");
    app.with::<Editor, _>(h, |ed, _, _| {
        let doc = ed.doc.as_mut().unwrap();
        doc.redact(&[Rect::new(50, 50, 8, 8)], doc.revision, false)
    })
    .unwrap()?;
    key(app, VK_RIGHT)?;
    let masked = app.panels.get::<Editor>(h).unwrap().doc.as_ref().unwrap().render(f, Default::default())?;
    ensure!(
        masked.color(49, 50) == 0xff000000 && masked.color(57, 50) == image.color(58, 50),
        "微调后隐私遮盖离开原始内容"
    );
    drag(app, h, shifted.center(), Point::new(0, 0))?;
    key(app, VK_A)?;
    key(app, VK_UP)?;
    ensure!(range(app) == base.at(0, 0), "选区越过左上角");
    drag(app, h, range(app).center(), Point::new(1199, 739))?;
    key(app, VK_RIGHT)?;
    key(app, VK_S)?;
    ensure!(range(app) == base.at(1200 - base.w, 740 - base.h), "选区越过右下角");
    render::<Editor>(app, h, f, None)?;
    click::<Editor>(app, h, RADIUS)?;
    let radius = app.panels.get::<Editor>(h).unwrap().frame.radius;
    key(app, VK_LEFT)?;
    ensure!(
        app.panels.get::<Editor>(h).unwrap().frame.radius == radius - 1
            && range(app) == base.at(1200 - base.w, 740 - base.h),
        "滑杆获得焦点后方向键应调节圆角"
    );
    key(app, VK_ESCAPE)?;
    for (w, height, d) in [(1366, 768, 1.), (1920, 1080, 1.25), (3200, 2000, 2.)] {
        settings_sample(app, f, out, Rect::size(w, height), d)?;
    }
    Ok(())
}

fn annotation_double_click(app: &mut App, f: &Factory) -> Result<()> {
    let shot = pattern(1366, 768)?;
    let archive = app.data.join("标注双击");
    fs::create_dir_all(&archive)?;
    let start = Point::new(240, 230);
    let end = Point::new(480, 310);
    let done = Point::new(690, 350);
    for tool in [SHAPE, TEXT, MARK, PEN, EFFECT, ERASER, ARROW, ELLIPSE, HIGHLIGHT, WATERMARK] {
        let h = picker(app, shot.clone(), if tool == TEXT { 1.25 } else { 1. })?;
        let count = app.delivery.copied.len();
        if tool == SHAPE {
            app.with::<Editor, _>(h, |ed, _, _| {
                ed.archive = Some(library::Archive {
                    root: archive.clone(),
                    group: settings::Grouping::Direct,
                    start: chrono::Local::now().naive_local(),
                })
            });
        }
        let draw = |a: &mut App| render::<Editor>(a, h, f, None).map(|_| ());
        let tap = |a: &mut App, id| -> Result<()> {
            click::<Editor>(a, h, id)?;
            draw(a)
        };
        drag(app, h, Point::new(130, 150), Point::new(1110, 490))?;
        draw(app)?;
        match tool {
            ELLIPSE => tap(app, SHAPE)?,
            TEXT => tap(app, MARK_DOWN)?,
            ERASER => {
                tap(app, EFFECT)?;
                drag(app, h, done.shift(-45, 0), done.shift(45, 0))?;
                tap(app, EFFECT_DOWN)?;
            }
            HIGHLIGHT | WATERMARK => tap(app, EFFECT_DOWN)?,
            _ => {}
        }
        tap(app, tool)?;
        match tool {
            TEXT => {
                drag(app, h, start, start)?;
                draw(app)?;
                input::<Editor>(app, h, IN_PLACE, "保留文字")?;
                let field = app.with::<Editor, _>(h, |_, w, _| w.controls.field(IN_PLACE)).unwrap();
                send(app, field, WM_LBUTTONDBLCLK, 1, Point::new(1, 1))?;
                send(app, field, WM_LBUTTONUP, 0, Point::new(1, 1))?;
                ensure!(!app.delivery.busy(), "在已有文字中选词时误完成");
            }
            MARK => drag(app, h, start, start)?,
            PEN => {
                drag(app, h, start, end)?;
                // 快速回到上一笔起点续画，即使收到双击消息也不能丢掉那一笔。
                send(app, h, WM_LBUTTONDBLCLK, 1, start)?;
                send(app, h, WM_LBUTTONUP, 0, start.shift(0, 90))?;
                let ed = app.panels.get::<Editor>(h).context("续画时提前完成")?;
                ensure!(ed.doc.as_ref().unwrap().revision == 2, "续画丢失笔迹");
            }
            WATERMARK => input::<Editor>(app, h, WM_TEXT, "样张")?,
            ERASER => {}
            _ => drag(app, h, start, end)?,
        }
        let ed = app.panels.get::<Editor>(h).context("标注期间提前完成")?;
        let frame = ed.frame;
        let mut expected = ed.doc.clone().unwrap();
        drag(app, h, done, done)?;
        // 文字和水印在离开输入框时确认。文字工具的第二下会落到新建的空白 EDIT 子窗口。
        if matches!(tool, TEXT | WATERMARK) {
            expected = app.panels.get::<Editor>(h).unwrap().doc.clone().unwrap();
        }
        ensure!(expected.modified(), "未提交标注 {tool}");
        if tool == TEXT {
            draw(app)?;
            let field = app.with::<Editor, _>(h, |_, w, _| w.controls.field(IN_PLACE)).unwrap();
            ensure!(!field.is_null(), "文字工具未生成新输入框");
            send(app, field, WM_LBUTTONDOWN, 1, Point::default())?;
        } else {
            send(app, h, WM_LBUTTONDBLCLK, 1, done)?;
        }
        send(app, h, WM_LBUTTONUP, 0, done)?;
        settle(app)?;
        ensure!(
            !app.panels.has(h) && app.delivery.copied.len() == count + 1,
            "标注双击未完成或重复复制 {tool}"
        );
        let copy = app.delivery.copied.pop().unwrap();
        let png = copy.formats().next().unwrap().1;
        let actual = platform::pixels::decode(png, 0)?;
        let expected = expected.render(f, frame)?;
        ensure!(
            actual.size() == expected.size() && actual.bytes() == expected.bytes(),
            "双击改变成图 {tool}"
        );
        if tool == SHAPE {
            let files = fs::read_dir(&archive)?.collect::<std::io::Result<Vec<_>>>()?;
            ensure!(files.len() == 1 && fs::read(files[0].path())? == png, "标注双击归档与复制结果不符");
        }
    }
    let h = picker(app, shot, 1.)?;
    app.with::<Editor, _>(h, |ed, _, _| ed.prefs.double_click = false);
    drag(app, h, Point::new(130, 150), Point::new(1110, 490))?;
    render::<Editor>(app, h, f, None)?;
    click::<Editor>(app, h, MARK)?;
    drag(app, h, done, done)?;
    send(app, h, WM_LBUTTONDBLCLK, 1, done)?;
    send(app, h, WM_LBUTTONUP, 0, done)?;
    let ed = app.panels.get::<Editor>(h).context("关闭双击完成后仍退出")?;
    ensure!(!ed.busy && ed.doc.as_ref().unwrap().revision == 2, "关闭双击完成后未保留连续序号");
    send(app, h, WM_KEYDOWN, VK_ESCAPE as _, Point::default())
}

/// 在真实设置页的“置”字上验收放大镜。画面与输入来自测试窗口，不读用户屏幕。
fn settings_sample(app: &mut App, f: &Factory, out: &std::path::Path, screen: Rect, d: f32) -> Result<()> {
    let size = Rect::size(672, 622).scaled(d);
    let mut w = Window::popup("验收 · 取色底图", size, false)?;
    app.home.page = Page::Settings;
    app.home.section = 1;
    let page = f.image(size, |c| {
        w.controls.begin(size, d);
        c.transform(d, 0., 0., || app.home.paint(c, &mut w.controls, &app.prefs, &app.keys));
        w.controls.end();
    })?;
    let page = with_fields(page, &w)?;
    let origin = Point::new((screen.w - size.w) / 2, ((screen.h - size.h) / 2).max((98. * d) as i32));
    let mut shot = Pixels::new(screen.w, screen.h)?;
    shot.solid(screen, 0xff34363a);
    shot.blit(&page, size, origin);
    top_selection(app, f, out, shot.clone(), d)?;
    let h = picker(app, shot, d)?;
    let p = origin.shift((130. * d) as i32, (39. * d) as i32);
    drag(app, h, origin, origin.shift(size.w, size.h))?;
    send(app, h, WM_MOUSEMOVE, 0, p)?;
    let frame = render::<Editor>(app, h, f, None)?;
    let detail =
        Rect::new(origin.x - (24. * d) as i32, origin.y - (50. * d) as i32, (360. * d) as _, (345. * d) as _);
    fs::write(
        out.join(format!("loupe-{}.png", (d * 100.) as i32)),
        document::output::encode(&frame.crop(detail)?)?,
    )?;
    send(app, h, WM_KEYDOWN, VK_ESCAPE as _, Point::default())?;
    Ok(())
}

fn top_selection(app: &mut App, f: &Factory, out: &std::path::Path, mut shot: Pixels, d: f32) -> Result<()> {
    shot.solid(Rect::new(0, 0, shot.width(), (42. * d) as i32), 0xffcddfe3);
    let h = picker(app, shot.clone(), d)?;
    let range = Rect::new(shot.width() / 2 - 488, 10, 975, 205);
    let (mut p, mut q) = (range.top_left(), Point::new(range.right(), range.bottom()));
    if d == 1.25 {
        std::mem::swap(&mut p, &mut q);
    }
    send(app, h, WM_MOUSEMOVE, 0, p)?;
    render::<Editor>(app, h, f, None)?;
    let button = |a: &mut App, id| a.with::<Editor, _>(h, |_, w, _| w.controls.rect(id)).unwrap();
    let old = button(app, SHOT);
    ensure!(range.encloses(old) && !old.empty(), "顶部模式条位置错误");
    send(app, h, WM_LBUTTONDOWN, 1, p)?;
    send(app, h, WM_MOUSEMOVE, 1, old.center())?;
    render::<Editor>(app, h, f, None)?;
    ensure!(app.with::<Editor, _>(h, |_, w, _| w.controls.at(old.center())) == Some(0), "原按钮热区挡住拖动");
    send(app, h, WM_MOUSEMOVE, 1, q)?;
    let during = render::<Editor>(app, h, f, Some(&out.join(format!("top-drag-{d}.png"))))?;
    ensure!(button(app, MOVE_BAR).empty() && button(app, SHOT).empty(), "框选时仍有模式条热区");
    let inner = range.inflate(-12);
    ensure!(during.crop(inner)?.bytes() == shot.crop(inner)?.bytes(), "顶部框选仍被浮层遮住");
    send(app, h, WM_LBUTTONUP, 0, q)?;
    let after = render::<Editor>(app, h, f, Some(&out.join(format!("top-selected-{d}.png"))))?;
    ensure!(after.crop(inner)?.bytes() == shot.crop(inner)?.bytes(), "松手后浮层跳回选区");
    ensure!(app.panels.get::<Editor>(h).unwrap().range == range, "顶部选区偏移");
    for id in [MOVE_BAR, SHOT, RECORD, RADIUS, DONE] {
        let r = button(app, id);
        ensure!(!r.empty() && r.intersect(range).empty(), "松手后控件 {id} 消失或遮住选区");
    }
    // 各缩放比例下，模式条和属性条都不能挡住框选后的直径滑杆。
    click::<Editor>(app, h, EFFECT)?;
    render::<Editor>(app, h, f, None)?;
    let dark = Point::new(range.center().x, (70. * d) as i32);
    drag(app, h, dark.shift(-40, 0), dark.shift(40, 0))?;
    let painted = render::<Editor>(app, h, f, None)?;
    ensure!(painted.color(dark.x, dark.y) == 0xff3a3b3d, "深色背景未贴合暖灰近无感 {d}");
    for id in [BOX, DIAMETER] {
        click::<Editor>(app, h, id)?;
        render::<Editor>(app, h, f, None)?;
    }
    let ed = app.panels.get::<Editor>(h).unwrap();
    ensure!(
        ed.style.mosaic == settings::Mosaic::Brush && (64..=65).contains(&ed.style.brush),
        "缩放 {d} 时点击直径滑杆中点未正确切换笔刷"
    );
    send(app, h, WM_MOUSEMOVE, 0, range.center())?;
    render::<Editor>(app, h, f, Some(&out.join(format!("mosaic-{d}.png"))))?;
    click::<Editor>(app, h, MOSAIC_STYLES)?;
    render::<Editor>(app, h, f, Some(&out.join(format!("mosaic-menu-{d}.png"))))?;
    for &style in settings::MosaicStyle::ALL {
        let id = MOSAIC_CHOICE + style.code() as u32;
        let r = button(app, id);
        ensure!(
            shot.size().encloses(r) && !r.empty() && button(app, MOSAIC_STYLES).intersect(r).empty(),
            "缩放 {d} 时打码样式菜单越界"
        );
    }
    send(app, h, WM_KEYDOWN, VK_DOWN as _, Point::default())?;
    send(app, h, WM_KEYDOWN, VK_RETURN as _, Point::default())?;
    ensure!(
        app.panels.get::<Editor>(h).unwrap().style.mosaic_style == settings::MosaicStyle::Mist,
        "键盘选择样式失败"
    );
    send(app, h, WM_KEYDOWN, VK_ESCAPE as _, Point::default())
}
