#![windows_subsystem = "windows"]
mod app;
mod authority;
mod delivery;
mod editor;
mod find;
mod history;
mod home;
mod hotkeys;
mod instance;
mod long;
mod panels;
mod pin;
mod privacy;
#[cfg(feature = "qa")]
mod qa;
mod record;
mod share;
mod startup;
mod update;
mod words;
use anyhow::Result;
use std::{env, ptr::null_mut};
use windows_sys::Win32::System::Ole::{OleInitialize, OleUninitialize};

fn run() -> Result<()> {
    let args: Vec<_> = env::args().skip(1).collect();
    if args.first().is_some_and(|a| a == text::ocr::WORKER) {
        return text::ocr::serve();
    }
    if args.first().is_some_and(|a| a == text::local::WORKER) {
        return text::local::serve();
    }
    if let Some(code) = authority::auxiliary(&args) {
        std::process::exit(code)
    }
    let silent = args.iter().any(|s| s.eq_ignore_ascii_case("--tray"));
    let preview = args.iter().any(|s| s == "--preview");
    let updated = matches!(args.as_slice(), [arg, stage] if arg == "--after-update" && moying_update::stage_name(stage));
    #[cfg(feature = "qa")]
    let _desktop = if args.first().is_some_and(|s| s == "--verify")
        // 长图编辑用空格加左键平移，回放画布点击时隔离用户当前的按键和鼠标捕获。
        && matches!(args.get(2).map(String::as_str), Some("windows" | "history-scroll" | "long"))
    {
        Some(qa::Desktop::create()?)
    } else {
        None
    };
    let initialized = unsafe { OleInitialize(std::ptr::null()) };
    windows::core::HRESULT(initialized).ok()?;
    struct Ole;
    impl Drop for Ole {
        fn drop(&mut self) {
            unsafe {
                OleUninitialize();
            }
        }
    }
    let _ole = Ole;
    ui::window::register()?;
    #[cfg(feature = "qa")]
    if args.first().is_some_and(|a| a == "--verify") {
        return qa::verify(&args[1..]);
    }
    // 更新期间若用户已经启动另一个副本，不打断那个窗口。
    let instance = instance::Instance::claim(preview, silent || updated)?;
    if updated {
        update::cleanup(&args[1], instance.is_some());
    }
    let Some(instance) = instance else { return Ok(()) };
    let mut app = app::App::new(preview)?;
    app.start(silent)?;
    app.run(instance)
}
fn main() {
    if let Err(e) = run() {
        let error = format!("{e:#}");
        if env::args()
            .any(|s| s == "--verify" || s == "--tray" || s == text::ocr::WORKER || s == text::local::WORKER)
        {
            eprintln!("{error}")
        } else {
            platform::warn(null_mut(), "墨影", &error)
        }
        std::process::exit(1)
    }
}
