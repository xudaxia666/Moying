//! 只收录由发布归档和配套 SHA-256 双重确认的旧文件。路径和内容共同参与指纹，
//! 不能只凭扩展名、目录名或同名文件推断所有权。
use anyhow::{ensure, Context, Result};
use sha2::{Digest, Sha256};
use std::{collections::BTreeSet, fs, io, path::Path};
pub fn collect(dir: &Path) -> Result<()> {
    let mut records = BTreeSet::new();
    let mut service = BTreeSet::new();
    let mut packages = Vec::new();
    for e in fs::read_dir(dir)? {
        let path = e?.path();
        let Some(name) = path.file_name().and_then(|s| s.to_str()) else { continue };
        if !name.starts_with("Moying-1.") || !name.ends_with("-win-x64-Portable.zip") {
            continue;
        }
        let expected = fs::read_to_string(dir.join(format!("{name}.sha256")))?;
        ensure!(
            expected
                .split_whitespace()
                .next()
                .context("缺少发布摘要")?
                .eq_ignore_ascii_case(&crate::hash(&path)?),
            "旧包摘要不符　{name}"
        );
        let mut zip = zip::ZipArchive::new(fs::File::open(&path)?)?;
        for i in 0..zip.len() {
            let mut file = zip.by_index(i)?;
            if file.is_dir() {
                continue;
            }
            let name = file.name().strip_prefix("Moying/").context("归档路径异常")?.replace('/', "\\");
            if name.eq_ignore_ascii_case("config.ini") {
                continue;
            }
            ensure!(
                !name.contains("..") && !name.contains(':') && !name.contains(['\n', '\r', '\t']),
                "归档路径异常"
            );
            let mut h = Sha256::new();
            if name == "Moying.IndexSetup.exe" {
                let mut data = Vec::new();
                io::copy(&mut file, &mut data)?;
                h.update(&data);
                service_files(&data, &mut service)?;
            } else {
                io::copy(&mut file, &mut h)?;
            }
            records.insert(format!("{} {:X}", name, h.finalize()));
        }
        packages.push(name.to_owned());
    }
    ensure!(!packages.is_empty(), "没有找到可验证的旧版本。");
    packages.sort();
    let count = records.len();
    let result = records.into_iter().collect::<Vec<_>>().join("\n");
    fs::write("installer/upgrade.sha256", format!("{result}\n"))?;
    ensure!(!service.is_empty(), "没有可验证的旧服务文件。");
    let service_count = service.len();
    fs::write(
        "installer/service-upgrade.sha256",
        format!("{}\n", service.into_iter().collect::<Vec<_>>().join("\n")),
    )?;
    println!("{} 份旧版本，{} 条已核实指纹，独立服务 {} 条。", packages.len(), count, service_count);
    Ok(())
}

/// 7-Zip 只在维护旧版指纹清单时使用。不执行旧安装程序。
fn service_files(bytes: &[u8], out: &mut BTreeSet<String>) -> Result<()> {
    let base = std::env::current_dir()?.join("artifacts/qa");
    fs::create_dir_all(&base)?;
    let temp = base.join(format!("old-index-{}", std::process::id()));
    fs::create_dir(&temp)?;
    let result = (|| -> Result<()> {
        let setup = temp.join("IndexSetup.exe");
        fs::write(&setup, bytes)?;
        let archive = std::process::Command::new("7z")
            .args(["x", "-y", "-bso0", "-bsp0"])
            .arg(&setup)
            .arg(format!("-o{}", temp.display()))
            .arg(r"$_0_\*")
            .output()
            .context("生成索引服务指纹需要 7-Zip")?;
        ensure!(archive.status.success(), "无法读取已验证服务安装包");
        let root = temp.join("$_0_");
        let mut paths = vec![root.clone()];
        while let Some(path) = paths.pop() {
            for item in fs::read_dir(path)? {
                let entry = item?;
                let ty = entry.file_type()?;
                let p = entry.path();
                let name = p.strip_prefix(&root)?.to_str().context("不支持的文件名")?;
                if ty.is_dir() {
                    ensure!(name == "licenses", "服务子目录不符 {name}");
                    paths.push(p);
                    continue;
                }
                ensure!(
                    ty.is_file() && !name.contains(['\t', '\r', '\n', ':']) && !name.contains(".."),
                    "服务文件类型不符"
                );
                if matches!(name, "Moying.IndexService.exe" | "LICENSE" | r"licenses\NSIS.txt") {
                    continue;
                }
                out.insert(format!("{} {}", name, crate::hash(&p)?));
            }
        }
        Ok(())
    })();
    ensure!(temp.parent() == Some(&base) && !temp.is_symlink(), "旧版核验目录不符");
    fs::remove_dir_all(&temp)?;
    result
}
