//! 验证发行物和安装负载。NSIS 仅解包，绝不启动正式安装程序或高权限服务。
use crate::hash;
use anyhow::{ensure, Context, Result};
use std::{
    collections::{BTreeMap, BTreeSet},
    fs,
    path::Path,
    process::Command,
};

fn verify_pe(path: &Path, amd64: bool) -> Result<()> {
    let raw = fs::read(path)?;
    let four = |i: usize| -> Result<u32> {
        Ok(u32::from_le_bytes(raw.get(i..i + 4).context("PE 头截断")?.try_into()?))
    };
    let two = |i: usize| -> Result<u16> {
        Ok(u16::from_le_bytes(raw.get(i..i + 2).context("PE 类型截断")?.try_into()?))
    };
    ensure!(two(0)? == 0x5a4d, "不是可执行文件");
    let pe = four(60)? as usize;
    ensure!(four(pe)? == 0x4550, "PE 格式错误");
    let opt = pe + 24;
    let offset = match two(opt)? {
        0x20b => 112,
        0x10b if !amd64 => 96,
        _ => anyhow::bail!("可执行文件位数不符"),
    };
    if amd64 {
        ensure!(two(pe + 4)? == 0x8664, "应用必须是 x86-64 原生程序")
    }
    let cli = opt + offset + 14 * 8;
    if four(opt + offset - 4)? > 14 {
        ensure!(four(cli)? == 0 && four(cli + 4)? == 0, "包含托管入口 {}", path.display())
    }
    Ok(())
}
fn read_tree(root: &Path) -> Result<BTreeSet<String>> {
    let mut dirs = vec![root.to_owned()];
    let mut files = BTreeSet::new();
    while let Some(d) = dirs.pop() {
        for entry in fs::read_dir(d)? {
            let e = entry?;
            let p = e.path();
            let ty = e.file_type()?;
            ensure!(!ty.is_symlink(), "归档中出现链接。");
            if ty.is_dir() {
                dirs.push(p);
                continue;
            }
            let name = p.strip_prefix(root)?.to_str().context("无效路径")?.to_owned();
            let ext = p.extension().and_then(|s| s.to_str()).unwrap_or("").to_lowercase();
            if (ext == "exe" || ext == "dll") && e.metadata()?.len() > 0 {
                verify_pe(
                    &p,
                    !name.ends_with("IndexSetup.exe")
                        && !name.contains("Uninstall-")
                        && (!name.starts_with("$PLUGINSDIR\\") || name.contains("Moying")),
                )?;
            }
            ensure!(
                !matches!(ext.as_str(), "ps1" | "cmd" | "bat" | "cs" | "csproj" | "pdb")
                    && !name.to_ascii_lowercase().ends_with(".deps.json")
                    && !name.to_ascii_lowercase().ends_with(".runtimeconfig.json"),
                "非交付文件 {name}"
            );
            files.insert(name);
        }
    }
    Ok(files)
}
fn unpack(file: &Path, to: &Path) -> Result<()> {
    let result = Command::new("7z")
        .args(["x", "-y", "-bso0", "-bsp0"])
        .arg(file)
        .arg(format!("-o{}", to.display()))
        .output()
        .context("嵌套安装包验收需要 7-Zip")?;
    ensure!(result.status.success(), "安装包解压失败 {}", String::from_utf8_lossy(&result.stderr));
    Ok(())
}
fn compare(dir: &Path, stage: &Path, signed: bool) -> Result<String> {
    let name = format!("Moying-{}-win-x64{}", env!("CARGO_PKG_VERSION"), if signed { "" } else { "-dev" });
    let setup = dir.join(format!("{name}-Setup.exe"));
    let portable = dir.join(format!("{name}-Portable.zip"));
    for file in [&portable, &setup] {
        let expected =
            fs::read_to_string(dir.join(format!("{}.sha256", file.file_name().unwrap().to_string_lossy())))?;
        ensure!(
            hash(file)?.eq_ignore_ascii_case(expected.split_whitespace().next().unwrap_or("")),
            "制品摘要错误"
        );
    }
    verify_pe(&setup, false)?;
    if signed {
        let proof = fs::read(dir.join(format!("{name}-Setup.exe.sig")))?;
        let check =
            |version, proof: &[u8]| moying_update::verify_setup(version, fs::File::open(&setup)?, proof);
        check(moying_update::VERSION, &proof)?;
        ensure!(check("0.0.0", &proof).is_err(), "更新签名未绑定目标版本");
        let mut edited = proof;
        edited[90] ^= 1;
        ensure!(check(moying_update::VERSION, &edited).is_err(), "错误更新签名未被拒绝");
        println!("在线更新安装包签名、版本和篡改拒绝检查通过。");
    }
    let zip = stage.join("zip");
    let nsis = stage.join("nsis");
    let service = stage.join("service");
    zip::ZipArchive::new(fs::File::open(&portable)?)?.extract(&zip)?;
    unpack(&setup, &nsis)?;
    let zip = zip.join("Moying");
    let main = nsis.join(r"$PLUGINSDIR\Moying");
    let mut names = read_tree(&zip)?;
    ensure!(names.remove("免安装版说明.txt"), "缺少免安装版说明。");
    let mut installed = read_tree(&main)?;
    installed.remove("Uninstall-Moying.exe");
    ensure!(names == installed, "安装版和 ZIP 内容不同。");
    let mut table: BTreeMap<String, String> =
        serde_json::from_slice(&fs::read(zip.join("Moying.files.json"))?)?;
    for file in &names {
        let fingerprint = hash(&zip.join(file))?;
        ensure!(hash(&main.join(file))? == fingerprint, "双包文件不一致 {file}");
        if !matches!(file.as_str(), "Moying.files.json" | "config.ini") {
            ensure!(table.remove(file).as_ref() == Some(&fingerprint), "清单校验失败 {file}");
        }
    }
    ensure!(table.is_empty(), "存在清单已列出但包内缺少的文件");
    for file in [
        "Moying.exe",
        "Moying.IndexSetup.exe",
        "Moying.Recorder.exe",
        "config.ini",
        "LICENSE",
        "THIRD-PARTY-NOTICES.md",
    ] {
        ensure!(names.contains(file), "缺少 {file}");
    }
    for line in include_str!("../../assets/native-lock.txt").lines() {
        let (sum, name) = line.split_once("  ").context("原生组件清单无效")?;
        ensure!(hash(&zip.join("native").join(name))?.eq_ignore_ascii_case(sum), "原生依赖错误 {name}");
    }
    let host = zip.join("Moying.exe");
    if signed {
        moying_update::verify_host(&zip)?;
        let signature = fs::read(zip.join("Moying.sig"))?;
        let mut digest = moying_hotkey::signing_hash(&host).context("未能读取宿主")?;
        ensure!(moying_hotkey::verify_signature(&signature, &digest), "热键身份签名无效");
        let mut other = signature.clone();
        other[110] ^= 1;
        ensure!(!moying_hotkey::verify_signature(&other, &digest), "错误签名未被拒绝");
        digest[0] ^= 1;
        ensure!(!moying_hotkey::verify_signature(&signature, &digest), "错误宿主未被拒绝");
    } else {
        ensure!(!names.contains("Moying.sig"), "开发版签名未隔离")
    }
    let helper_path = crate::package::hotkey_image(signed)?;
    let helper = fs::read(&helper_path)?;
    let image = fs::read(&host)?;
    ensure!(
        helper.starts_with(b"MZ") && image.windows(helper.len()).any(|s| s == helper),
        "缺少原生热键助手"
    );
    ensure!(moying_hotkey::authorize_image(&helper, &host).is_some(), "离线验证授权映像失败");
    verify_pe(&nsis.join(r"$PLUGINSDIR\Moying.Deploy.exe"), true)?;
    verify_pe(&helper_path, true)?;
    unpack(&main.join("Moying.IndexSetup.exe"), &service)?;
    let svc = read_tree(&service.join("$_0_"))?;
    ensure!(
        svc == BTreeSet::from([
            "LICENSE".to_owned(),
            "Moying.IndexService.exe".into(),
            r"licenses\NSIS.txt".into(),
            r"licenses\Rust.txt".into()
        ]),
        "服务安装器带有多余文件"
    );
    Ok(format!(
        "{} 个共享文件一致。嵌套服务、原生 PE、助手和组件摘要通过。热键发布签名 {signed}。\n",
        names.len()
    ))
}
pub fn run(signed: bool) -> Result<()> {
    let dir = std::env::current_dir()?.join("artifacts");
    let qa = dir.join("qa");
    fs::create_dir_all(&qa)?;
    let stage = qa.join(format!("package-check-{}", std::process::id()));
    fs::create_dir(&stage)?;
    let r = compare(&dir, &stage, signed);
    ensure!(stage.parent() == Some(&qa) && !stage.is_symlink(), "验收目录无效");
    fs::remove_dir_all(stage)?;
    let report = r?;
    print!("{report}");
    fs::write(qa.join(if signed { "bundle.txt" } else { "bundle-dev.txt" }), report)?;
    Ok(())
}
