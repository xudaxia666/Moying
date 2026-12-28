mod audit;
mod compat;
mod native;
mod package;
mod preview;
mod probe;
mod sign;
mod verify;
use anyhow::{bail, Result};
use sha2::{Digest, Sha256};
use std::{
    env, fs,
    path::{Path, PathBuf},
};
fn hash(path: &Path) -> Result<String> {
    let mut f = fs::File::open(path)?;
    let mut h = Sha256::new();
    std::io::copy(&mut f, &mut h)?;
    Ok(format!("{:X}", h.finalize()))
}
fn main() -> Result<()> {
    let root = PathBuf::from(env!("CARGO_MANIFEST_DIR")).parent().unwrap().to_owned();
    env::set_current_dir(&root)?;
    let args = env::args().skip(1).collect::<Vec<_>>();
    match args.first().map(String::as_str) {
        Some("verify") => verify::run(&root, &args[1..]),
        Some("preview") if args.len() == 1 => preview::shortcut(&root.join("artifacts")),
        Some("audit") if args[1..].iter().all(|a| a == "--dev") => {
            audit::run(!args.iter().any(|a| a == "--dev"))
        }
        Some("smoke") if args.len() == 2 => probe::run(Path::new(&args[1]), None),
        Some("smoke") if args.len() == 4 && args[2] == "--models" => {
            probe::run(Path::new(&args[1]), Some(Path::new(&args[3])))
        }
        Some("package") if args[1..].iter().all(|a| matches!(a.as_str(), "--dev" | "--verify")) => {
            package::package(&root, !args.iter().any(|a| a == "--dev"), args.iter().any(|a| a == "--verify"))
        }
        Some("fingerprints") if args.len() == 2 => compat::collect(Path::new(&args[1])),
        Some("native") => {
            native::prepare(&root.join("target").join(if args.iter().any(|s| s == "--release") {
                "release"
            } else {
                "debug"
            }))
        }
        _ => bail!("用法　cargo xtask native [--release] 或 cargo xtask package [--dev] [--verify]"),
    }
}
