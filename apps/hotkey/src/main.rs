#![windows_subsystem = "windows"]
fn main() {
    let args = std::env::args_os().skip(1).collect::<Vec<_>>();
    if let [action, token] = args.as_slice() {
        if action == "--listen" && token.to_str().is_some_and(moying_hotkey::scheduled) {
            return;
        }
    }
    std::process::exit(1);
}
