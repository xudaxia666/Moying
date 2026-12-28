//! 从固定摘要的上游包中只提取 x64 原生库。无需包管理器或任何托管构建工具。
use super::hash;
use anyhow::{bail, ensure, Context, Result};
use std::{
    env, fs, io,
    path::{Path, PathBuf},
    process::Command,
};
const LOCK: &str = include_str!("../../assets/native-lock.txt");
fn cache() -> Result<PathBuf> {
    if let Some(p) = env::var_os("MOYING_NATIVE_CACHE") {
        return Ok(p.into());
    }
    if let Some(base) = env::var_os("NUGET_PACKAGES").map(PathBuf::from) {
        if let Some(root) = base.parent().and_then(Path::parent) {
            return Ok(root.join("moying-native"));
        }
    }
    bail!("请设置 MOYING_NATIVE_CACHE，指向可复用的依赖缓存目录。")
}
fn fetch(name: &str, url: &str, expected: &str) -> Result<PathBuf> {
    let folder = cache()?;
    fs::create_dir_all(&folder)?;
    let path = folder.join(name);
    if !path.try_exists()? {
        let part = folder.join(format!("{name}.{}.partial", std::process::id()));
        let result = (|| -> Result<()> {
            let status = Command::new("curl.exe")
                .args([
                    "--fail",
                    "--silent",
                    "--show-error",
                    "--location",
                    "--proto",
                    "=https",
                    "--proto-redir",
                    "=https",
                    "--max-time",
                    "240",
                    "--output",
                ])
                .arg(&part)
                .arg(url)
                .status()?;
            ensure!(status.success() && hash(&part)? == expected, "下载或校验失败 {name}");
            fs::rename(&part, &path)?;
            Ok(())
        })();
        if result.is_err() {
            let _ = fs::remove_file(&part);
        }
        result?;
    }
    ensure!(hash(&path)? == expected, "本地缓存已变化，未使用 {name}");
    Ok(path)
}
fn extract(archive: &Path, file: &str, dest: &Path) -> Result<()> {
    let mut pkg = zip::ZipArchive::new(fs::File::open(archive)?)?;
    let mut source = pkg.by_name(file)?;
    io::copy(&mut source, &mut fs::File::create(dest)?)?;
    Ok(())
}
fn redist() -> Result<PathBuf> {
    if let Some(p) = env::var_os("MOYING_VC_REDIST") {
        return Ok(p.into());
    }
    let vswhere = PathBuf::from(env::var_os("ProgramFiles(x86)").context("未找到 VS 安装器")?)
        .join(r"Microsoft Visual Studio\Installer\vswhere.exe");
    let vs = Command::new(vswhere)
        .args([
            "-latest",
            "-products",
            "*",
            "-requires",
            "Microsoft.VisualStudio.Component.VC.Redist.14.Latest",
            "-property",
            "installationPath",
            "-utf8",
        ])
        .output()?;
    ensure!(vs.status.success(), "未找到 x64 VC++ 运行库");
    Ok(PathBuf::from(String::from_utf8(vs.stdout)?.trim())
        .join(r"VC\Redist\MSVC\14.44.35112\x64\Microsoft.VC143.CRT"))
}
pub fn prepare(dest: &Path) -> Result<()> {
    let native = dest.join("native");
    fs::create_dir_all(&native)?;
    let notices = dest.join("licenses");
    fs::create_dir_all(&notices)?;
    let tess = fetch(
        "tesseract.5.2.0.nupkg",
        "https://api.nuget.org/v3-flatcontainer/tesseract/5.2.0/tesseract.5.2.0.nupkg",
        "202D82FC7C7D8384DF7DA57206D5E1F456CCDABD648C46E67CDFAA3A911D4795",
    )?;
    let berg = "bergamottranslatorsharp.0.7.0.nupkg";
    let expected = "E5726C239305D6E867F183F6C96A16A25C9B86C5ECF258615AD47006C3CA2228";
    let berg=match env::var_os("NUGET_PACKAGES").map(|p|PathBuf::from(p).join("bergamottranslatorsharp/0.7.0").join(berg)){
        Some(path)if path.is_file()=>{ensure!(hash(&path)?==expected,"翻译引擎归档校验失败");path}
        _=>fetch(berg,"https://api.nuget.org/v3-flatcontainer/bergamottranslatorsharp/0.7.0/bergamottranslatorsharp.0.7.0.nupkg",expected)?
    };
    let crt = redist()?;
    for line in LOCK.lines() {
        let (sha, name) = line.split_once("  ").context("原生依赖清单无效")?;
        let path = native.join(name);
        if path.is_file() && hash(&path)? == sha {
            continue;
        }
        match name {
            "bergamot.dll" => extract(&berg, "runtimes/win-x64/native/bergamot.dll", &path)?,
            "leptonica-1.82.0.dll" | "tesseract50.dll" => extract(&tess, &format!("x64/{name}"), &path)?,
            _ if name.ends_with(".traineddata") => {
                let data = fetch(
                    name,
                    &format!("https://raw.githubusercontent.com/tesseract-ocr/tessdata_fast/4.1.0/{name}"),
                    sha,
                )?;
                fs::copy(data, &path)?;
            }
            _ => {
                fs::copy(crt.join(name), &path)
                    .with_context(|| format!("需要 MSVC 14.44.35112 x64 运行库 {name}"))?;
            }
        }
        ensure!(hash(&path)? == sha, "{name} 摘要不符");
    }
    fs::copy(
        fetch(
            "tess-license",
            "https://raw.githubusercontent.com/tesseract-ocr/tesseract/5.2.0/LICENSE",
            "CFC7749B96F63BD31C3C42B5C471BF756814053E847C10F3EB003417BC523D30",
        )?,
        notices.join("Tesseract-Apache-2.0.txt"),
    )?;
    fs::copy(
        fetch(
            "lept-license",
            "https://raw.githubusercontent.com/DanBloomberg/leptonica/1.82.0/leptonica-license.txt",
            "87829ABB5BBB00B55A107365DA89E9A33F86C4250169E5A1E5588505BE7D5806",
        )?,
        notices.join("Leptonica.txt"),
    )?;
    fs::copy("installer/MPL-2.0.txt", notices.join("Bergamot-MPL-2.0.txt"))?;
    println!("已校验原生 OCR、翻译引擎及运行库。");
    Ok(())
}
