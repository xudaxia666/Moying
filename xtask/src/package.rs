//! 两个发行物只从同一次原生构建的干净暂存目录产生。默认签名，不覆盖未知的本机发布身份。
use crate::{hash, native, sign};
use anyhow::{ensure, Context, Result};
use std::{
    collections::BTreeMap,
    env, fs,
    io::{self, Write},
    path::{Path, PathBuf},
    process::Command,
};

const VERSION: &str = env!("CARGO_PKG_VERSION");

/// 长期授权逐字节核对助手。即使源码不变，重新链接产生的时间戳和调试标识也会变化。
/// 只在正式打包和审计时允许显式复用已核验的 2.0.3 助手，不改变运行时身份校验。
pub(super) fn hotkey_image(signed: bool) -> Result<PathBuf> {
    if signed {
        if let Some(path) = env::var_os("MOYING_RELEASE_HOTKEY") {
            let path = fs::canonicalize(path)?;
            ensure!(
                hash(&path)? == "49B675FCA6CE92EDFD6D62281E4F7872E6D149E377F61C3D915931043C544C3B",
                "指定的热键助手不是已核验的发布版本。"
            );
            return Ok(path);
        }
    }
    Ok(env::current_dir()?.join("target/release/moying-hotkey.exe"))
}

fn build(names: &[&str], pairs: &[(&str, &str)]) -> Result<()> {
    let mut cmd = Command::new(env::var_os("CARGO").unwrap_or_else(|| "cargo".into()));
    cmd.args(["build", "--release", "--locked", "--offline"]);
    for name in names {
        cmd.args(["-p", name]);
    }
    for (key, value) in pairs {
        cmd.env(key, value);
    }
    ensure!(cmd.status()?.success(), "原生构建失败。");
    Ok(())
}
fn nsis() -> Result<PathBuf> {
    let mut dirs = Vec::new();
    if let Some(path) = env::var_os("MOYING_MAKENSIS").map(PathBuf::from) {
        return Ok(path);
    }
    for v in ["ProgramFiles(x86)", "ProgramFiles"] {
        if let Some(dir) = env::var_os(v) {
            dirs.push(PathBuf::from(dir).join("NSIS"))
        }
    }
    if let Some(path) = env::var_os("ELECTRON_BUILDER_CACHE") {
        dirs.push(PathBuf::from(path).join("nsis/nsis-3.0.4.1"))
    }
    if let Some(path) = env::var_os("PATH") {
        dirs.extend(env::split_paths(&path))
    }
    dirs.into_iter()
        .map(|p| p.join("makensis.exe"))
        .find(|p| p.is_file())
        .context("需要 Unicode NSIS 3，可通过 MOYING_MAKENSIS 指定。")
}
fn compile(script: &str, files: &[(&str, &Path)]) -> Result<()> {
    let mut cmd = Command::new(nsis()?);
    cmd.args(["/V2", "/INPUTCHARSET", "UTF8"]).arg(format!("/DVERSION={VERSION}"));
    for (name, p) in files {
        cmd.arg(format!("/D{name}={}", p.display()));
    }
    ensure!(cmd.arg(format!("installer/{script}.nsi")).status()?.success(), "{script} 打包失败。");
    Ok(())
}
fn files(root: &Path) -> Result<Vec<String>> {
    let mut stack = vec![root.to_owned()];
    let mut names = vec![];
    while let Some(p) = stack.pop() {
        for e in fs::read_dir(p)? {
            let e = e?;
            let ty = e.file_type()?;
            ensure!(!ty.is_symlink(), "暂存目录中出现链接。");
            if ty.is_dir() {
                stack.push(e.path())
            } else if ty.is_file() {
                names.push(e.path().strip_prefix(root)?.to_string_lossy().replace('/', "\\"))
            }
        }
    }
    names.sort();
    Ok(names)
}
fn list(folder: &Path, manifest: &Path, base: &str) -> Result<()> {
    let mut source = String::from("\u{feff}");
    let mut dirs = std::collections::BTreeSet::new();
    for name in files(folder)? {
        if name == "config.ini" {
            continue;
        }
        ensure!(!name.contains(['$', '"', '\n', '\r']), "发行路径包含特殊字符。");
        source.push_str(&format!("  Delete \"{base}\\{name}\"\r\n"));
        if let Some((dir, _)) = name.rsplit_once('\\') {
            dirs.insert(dir.to_owned());
        }
    }
    for dir in dirs.iter().rev() {
        source.push_str(&format!("  RMDir \"{base}\\{dir}\"\r\n"))
    }
    fs::write(manifest, source)?;
    Ok(())
}
fn archive(payload: &Path, out: &Path) -> Result<()> {
    let mut zip = zip::ZipWriter::new(fs::File::create(out)?);
    let opt = zip::write::SimpleFileOptions::default()
        .compression_method(zip::CompressionMethod::Deflated)
        .compression_level(Some(9));
    for file in files(payload)? {
        zip.start_file(format!("Moying/{}", file.replace('\\', "/")), opt)?;
        io::copy(&mut fs::File::open(payload.join(file))?, &mut zip)?;
    }
    zip.finish()?.sync_all()?;
    Ok(())
}
fn notices(dest: &Path) -> Result<()> {
    fs::create_dir_all(dest)?;
    let nsis = nsis()?;
    let home = nsis.parent().unwrap();
    let license = if home.join("COPYING").is_file() { home.join("COPYING") } else { home.join("../COPYING") };
    fs::copy(license, dest.join("NSIS.txt"))?;
    let meta = Command::new(env::var_os("CARGO").unwrap_or_else(|| "cargo".into()))
        .args([
            "metadata",
            "--locked",
            "--offline",
            "--format-version",
            "1",
            "--filter-platform",
            "x86_64-pc-windows-msvc",
        ])
        .output()?;
    ensure!(meta.status.success(), "读取依赖声明失败。");
    let metadata: serde_json::Value = serde_json::from_slice(&meta.stdout)?;
    let mut license = fs::File::create(dest.join("Rust.txt"))?;
    writeln!(license, "墨影及原生配套工具的 Rust 依赖声明（含构建工具）")?;
    for package in metadata["packages"].as_array().context("依赖格式不符")? {
        if package["source"].is_null() {
            continue;
        }
        let dir = Path::new(package["manifest_path"].as_str().unwrap()).parent().unwrap();
        let mut paths = Vec::new();
        for entry in fs::read_dir(dir)? {
            let entry = entry?;
            let name = entry.file_name().to_string_lossy().to_uppercase();
            if ["LICENSE", "LICENCE", "COPYING", "UNLICENSE", "NOTICE"]
                .iter()
                .any(|prefix| name.starts_with(prefix))
                && entry.file_type()?.is_file()
            {
                paths.push(entry.path());
            }
        }
        ensure!(!paths.is_empty(), "未找到第三方组件许可文件　{}", package["name"]);
        paths.sort();
        writeln!(
            license,
            "\n------------------------------\n{} {}    {}\n{}\n",
            package["name"], package["version"], package["license"], package["repository"]
        )?;
        for p in paths {
            writeln!(license, "{}\n", String::from_utf8_lossy(&fs::read(p)?))?
        }
    }
    Ok(())
}
fn publish(file: &Path, dir: &Path) -> Result<()> {
    let name = file.file_name().unwrap().to_string_lossy();
    let sum = hash(file)?.to_ascii_lowercase();
    let copy = dir.join(name.as_ref());
    fs::copy(file, &copy)?;
    ensure!(hash(&copy)?.eq_ignore_ascii_case(&sum), "复制发行物失败。");
    fs::write(dir.join(format!("{name}.sha256")), format!("{sum}  {name}\n"))?;
    println!("{}    {:.2} MiB    {sum}", name, file.metadata()?.len() as f64 / 1048576.);
    Ok(())
}

pub fn package(root: &Path, signed: bool, verify: bool) -> Result<()> {
    let release = root.join("target/release");
    let artifacts = root.join("artifacts");
    fs::create_dir_all(&artifacts)?;
    let name = format!("Moying-{VERSION}-win-x64{}", if signed { "" } else { "-dev" });
    let work = artifacts.join(format!("stage-{}", std::process::id()));
    fs::create_dir(&work)?;
    let payload = work.join("Moying");
    let service = work.join("service");
    fs::create_dir(&service)?;
    let helper = hotkey_image(signed)?;
    let recorder = release.join("moying-recorder.exe");
    let deploy = release.join("moying-deploy.exe");
    build(&["moying-index-service", "moying-hotkey", "moying-recorder", "moying-deploy"], &[])?;
    native::prepare(&payload)?;
    notices(&payload.join("licenses"))?;
    fs::create_dir_all(service.join("licenses"))?;
    for file in ["Rust.txt", "NSIS.txt"] {
        fs::copy(payload.join("licenses").join(file), service.join("licenses").join(file))?;
    }
    fs::copy("LICENSE", service.join("LICENSE"))?;
    fs::copy(release.join("moying-index-service.exe"), service.join("Moying.IndexService.exe"))?;
    let cleanup = work.join("service-files.nsh");
    list(&service, &cleanup, r"$INSTDIR\$Slot")?;
    let setup = payload.join("Moying.IndexSetup.exe");
    compile("IndexService", &[("SERVICE", &service), ("OUTPUT", &setup), ("DELETE_LIST", &cleanup)])?;
    let service_hash = hash(&setup)?;
    let recorder_hash = hash(&recorder)?;
    build(
        &["moying"],
        &[
            ("MOYING_HOTKEY_EXE", helper.to_str().context("路径编码不支持")?),
            ("MOYING_INDEX_HASH", &service_hash),
            ("MOYING_RECORDER_HASH", &recorder_hash),
        ],
    )?;
    let app = payload.join("Moying.exe");
    fs::copy(release.join("Moying.exe"), &app)?;
    fs::copy(recorder, payload.join("Moying.Recorder.exe"))?;
    if signed {
        sign::sign(&app)?;
    }
    for file in ["LICENSE", "THIRD-PARTY-NOTICES.md"] {
        fs::copy(file, payload.join(file))?;
    }
    let manifest: BTreeMap<_, _> = files(&payload)?
        .into_iter()
        .map(|name| Ok((name.clone(), hash(&payload.join(name))?)))
        .collect::<Result<_>>()?;
    fs::write(payload.join("Moying.files.json"), serde_json::to_vec_pretty(&manifest)?)?;
    fs::copy("assets/config.ini", payload.join("config.ini"))?;
    let uninstall = work.join("files.nsh");
    list(&payload, &uninstall, "$INSTDIR")?;
    let installer = work.join(format!("{name}-Setup.exe"));
    compile(
        "Moying",
        &[("OUTPUT", &installer), ("PAYLOAD", &payload), ("DEPLOY", &deploy), ("DELETE_LIST", &uninstall)],
    )?;
    if verify {
        let test = work.join("verify-only.exe");
        compile(
            "Moying",
            &[
                ("VERIFY_ONLY", Path::new("1")),
                ("OUTPUT", &test),
                ("PAYLOAD", &payload),
                ("DEPLOY", &deploy),
                ("DELETE_LIST", &uninstall),
            ],
        )?;
        let code = Command::new(&test).arg("/S").status()?;
        ensure!(code.success(), "隔离的安装与卸载验收未通过 {code}。");
        println!("临时目录安装、卸载和数据保留验收通过。");
    }
    fs::copy("installer/Portable-Readme.txt", payload.join("免安装版说明.txt"))?;
    let portable = work.join(format!("{name}-Portable.zip"));
    archive(&payload, &portable)?;
    let proof = signed.then(|| sign::installer(&installer)).transpose()?;
    publish(&installer, &artifacts)?;
    publish(&portable, &artifacts)?;
    if let Some(proof) = proof {
        let file = format!("{name}-Setup.exe.sig");
        fs::write(artifacts.join(&file), proof)?;
        println!("GitHub Releases 在线更新签名    {file}");
    }
    let next = artifacts.join(if signed { "Moying" } else { "Moying-dev" });
    if next.try_exists()? {
        // 不覆盖用户可能已运行或个性化的免安装副本。先把整个副本保存在独立目录。
        let previous = artifacts.join(format!("previous-{}", std::process::id()));
        ensure!(
            next.parent() == Some(artifacts.as_path())
                && previous.parent() == Some(artifacts.as_path())
                && !next.is_symlink(),
            "输出目录无效"
        );
        fs::rename(&next, &previous)?;
    }
    fs::rename(&payload, next)?;
    ensure!(work.parent() == Some(artifacts.as_path()) && !work.is_symlink(), "临时目录不符");
    fs::remove_dir_all(work)?;
    Ok(())
}
