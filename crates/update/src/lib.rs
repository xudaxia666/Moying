//! 正式打包器、主程序和部署工具共用的更新协议。发布信息只用于展示和定位，
//! 能否执行由内置发布公钥指纹和实际下载内容决定。
use anyhow::{ensure, Context, Result};
use platform::{
    http::github_get,
    storage::{hex, sha256_reader},
};
use serde::Deserialize;
use sha2::{Digest, Sha256};
use std::{fs, io::Read, path::Path, sync::atomic::AtomicBool};

const LATEST: &str = "https://api.github.com/repos/xudaxia666/Moying/releases/latest";
const REPO: &str = env!("CARGO_PKG_REPOSITORY");
const MAX_PACKAGE: u64 = 256 << 20;
const SIGNATURE_SIZE: usize = 136;
// 取自 2.0.4 正式版已核验的发布身份。不能用远端附带的公钥自行建立信任。
const PUBLISHER: &str = "691901CDD6D5E8B4D69C2F1C62816D86B4B580EF21750B324602D19837C066CD";
pub const SETUP: &str = "Moying.Update.exe";
pub const VERSION: &str = env!("CARGO_PKG_VERSION");

fn version(s: &str) -> Result<[u16; 3]> {
    let mut parts = s.split('.');
    let mut fields = [0; 3];
    for value in &mut fields {
        let part = parts.next().context("版本号不完整")?;
        *value = part.parse().context("版本号格式无效")?;
        ensure!(value.to_string() == part, "版本号格式无效");
    }
    ensure!(parts.next().is_none(), "仅支持三段正式版本号");
    Ok(fields)
}

fn name(v: &str) -> String {
    format!("Moying-{v}-win-x64-Setup.exe")
}

pub fn signing_hash(v: &str, file: impl Read) -> Result<[u8; 32]> {
    version(v)?;
    // 区分热键宿主与更新安装包的签名用途，并将版本、平台和制品类型纳入签名。
    Ok(Sha256::new()
        .chain_update(b"Moying.Update.v1\0")
        .chain_update(name(v))
        .chain_update([0])
        .chain_update(sha256_reader(file)?)
        .finalize()
        .into())
}

fn verify(proof: &[u8], hash: &[u8; 32]) -> bool {
    proof.len() == SIGNATURE_SIZE
        && hex(&Sha256::digest(&proof[..72])) == PUBLISHER
        && moying_hotkey::verify_signature(proof, hash)
}

pub fn verify_setup(v: &str, file: impl Read, proof: &[u8]) -> Result<()> {
    ensure!(verify(proof, &signing_hash(v, file)?), "更新包签名无效，已取消安装。");
    Ok(())
}

pub fn verify_host(dir: &Path) -> Result<()> {
    let proof = fs::File::open(dir.join("Moying.sig"))?;
    let mut bytes = Vec::new();
    proof.take(SIGNATURE_SIZE as u64 + 1).read_to_end(&mut bytes)?;
    let hash = moying_hotkey::signing_hash(&dir.join("Moying.exe")).context("无法核对墨影主程序")?;
    ensure!(verify(&bytes, &hash), "当前程序未通过墨影发布身份验证。");
    Ok(())
}

#[derive(Deserialize)]
struct Asset {
    name: String,
    state: String,
    size: u64,
}
#[derive(Deserialize)]
struct Release {
    tag_name: String,
    draft: bool,
    prerelease: bool,
    body: Option<String>,
    assets: Vec<Asset>,
}
#[derive(Clone, Debug)]
pub struct Update {
    pub version: String,
    pub notes: String,
    pub size: u64,
}

fn summary(body: &str) -> String {
    let lines = body
        .lines()
        .map(str::trim)
        .filter(|s| !s.is_empty() && !s.starts_with(['#', '[', '|', '!', '<']) && !s.contains("://"))
        .take(3)
        .map(|s| s.trim_start_matches("- ").replace("**", ""))
        .collect::<Vec<_>>();
    let text = lines.join("  ").split_whitespace().collect::<Vec<_>>().join(" ");
    if text.is_empty() {
        return "查看 GitHub 发行说明了解本次更新。".into();
    }
    text.chars()
        .filter(|c| !c.is_control() && !matches!(*c, '\u{202a}'..='\u{202e}' | '\u{2066}'..='\u{2069}'))
        .take(400)
        .collect()
}

fn parse(bytes: &[u8], current: &str) -> Result<Option<Update>> {
    let release: Release = serde_json::from_slice(bytes).context("GitHub 版本信息不完整。")?;
    ensure!(!release.draft && !release.prerelease, "未获取到正式版本。");
    let next = release.tag_name.strip_prefix('v').context("发行标签无效")?;
    if version(next)? <= version(current)? {
        return Ok(None);
    }
    let size = |name: &str| -> Result<u64> {
        let mut files = release.assets.iter().filter(|a| a.name == name);
        let asset = files.next().context("新版安装包或签名尚未上传，请稍后重试。")?;
        ensure!(files.next().is_none() && asset.state == "uploaded", "发行文件状态异常。");
        Ok(asset.size)
    };
    let file = name(next);
    let bytes = size(&file)?;
    ensure!(
        (1..=MAX_PACKAGE).contains(&bytes) && size(&format!("{file}.sig"))? == SIGNATURE_SIZE as u64,
        "更新包或签名大小异常。"
    );
    Ok(Some(Update {
        version: next.into(),
        size: bytes,
        notes: summary(release.body.as_deref().unwrap_or_default()),
    }))
}

pub fn latest(cancel: &AtomicBool) -> Result<Option<Update>> {
    let mut bytes = Vec::new();
    github_get(LATEST.into(), 512 << 10, cancel, |chunk| {
        bytes.extend_from_slice(chunk);
        Ok(())
    })?;
    parse(&bytes, VERSION)
}

impl Update {
    pub fn page(&self) -> String {
        format!("{REPO}/releases/tag/v{}", self.version)
    }

    pub fn download(&self, cancel: &AtomicBool, receive: impl FnMut(&[u8]) -> Result<()>) -> Result<Vec<u8>> {
        ensure!(
            version(&self.version)? > version(VERSION)? && (1..=MAX_PACKAGE).contains(&self.size),
            "无效的更新目标。"
        );
        // 不使用响应中的任意 URL，严格从当前项目、精确标签和制品名构造请求。
        let url = format!("{REPO}/releases/download/v{}/{}", self.version, name(&self.version));
        let mut proof = Vec::new();
        github_get(format!("{url}.sig"), SIGNATURE_SIZE as u64, cancel, |chunk| {
            proof.extend_from_slice(chunk);
            Ok(())
        })?;
        ensure!(proof.len() == SIGNATURE_SIZE, "未获取到完整签名。");
        github_get(url, self.size, cancel, receive)?;
        Ok(proof)
    }
}

pub fn stage_name(s: &str) -> bool {
    let Some(id) = s.strip_prefix(".moying-").and_then(|s| s.strip_suffix(".update")) else {
        return false;
    };
    id.split('-').count() == 3
        && id.split('-').all(|n| !n.is_empty() && n.bytes().all(|b| b.is_ascii_digit()))
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn stable_windows_release_only() {
        let mut json = json!({"tag_name":"v2.0.10","draft":false,"prerelease":false,
            "body":"# 墨影\n- **修复** 录屏\n[说明](https://example.com)",
            "assets":[{"name":name("2.0.10"),"size":1024,"state":"uploaded"},
                      {"name":format!("{}.sig",name("2.0.10")),"size":136,"state":"uploaded"}]});
        let get = |v: &serde_json::Value, current: &str| parse(&serde_json::to_vec(v).unwrap(), current);
        let u = get(&json, "2.0.9").unwrap().unwrap();
        assert_eq!(u.notes, "修复 录屏");
        assert_eq!(u.size, 1024);
        assert!(get(&json, "2.0.10").unwrap().is_none());
        assert!(get(&json, "2.1.0").unwrap().is_none());
        for flag in ["draft", "prerelease"] {
            json[flag] = json!(true);
            assert!(get(&json, "2.0.9").is_err());
            json[flag] = json!(false);
        }
        json["assets"][0]["state"] = json!("open");
        assert!(get(&json, "2.0.9").is_err());
        json["assets"][0]["state"] = json!("uploaded");
        json["assets"][1]["size"] = json!(1);
        assert!(get(&json, "2.0.9").is_err());
        json["assets"] = json!([]);
        assert!(get(&json, "2.0.9").is_err());
        assert!(get(&json, "2.0.10").unwrap().is_none());
    }
    #[test]
    fn reject_bad_versions_signatures_and_paths() {
        for s in ["1.2.3-beta", "2.0", "2.0.4.5", "2.0.4/other", "2.00.4", "2.0.+4", "2.0.65536"] {
            assert!(version(s).is_err(), "{s}");
        }
        let bytes = b"sample".as_slice();
        assert_ne!(signing_hash("1.2.3", bytes).unwrap(), signing_hash("1.2.4", bytes).unwrap());
        assert!(verify_setup(VERSION, bytes, &[0; 136]).is_err());
        assert!(verify_setup(VERSION, bytes, &[0; 16]).is_err());
        assert!(stage_name(".moying-12-345-0.update"));
        for s in ["other", ".moying-1-2-3.update\\x", ".moying---.update", ".moying-0-8-0.tmp"] {
            assert!(!stage_name(s));
        }
    }
    #[test]
    #[ignore = "访问公开发行信息，不下载或运行安装包"]
    fn live_latest() {
        let v = latest(&AtomicBool::new(false)).unwrap();
        println!("GitHub 最新正式版检查成功，发现新版本 {}", v.is_some());
    }
    #[test]
    #[ignore = "读取 GitHub 最新正式版的小型摘要文件，验证实际 CDN 跳转"]
    fn live_github_asset() {
        let cancel = AtomicBool::new(false);
        let mut data = Vec::new();
        github_get(LATEST.into(), 512 << 10, &cancel, |chunk| {
            data.extend_from_slice(chunk);
            Ok(())
        })
        .unwrap();
        let release: Release = serde_json::from_slice(&data).unwrap();
        let v = release.tag_name.strip_prefix('v').unwrap();
        version(v).unwrap();
        let file = name(v);
        let mut sum = Vec::new();
        github_get(format!("{REPO}/releases/download/v{v}/{file}.sha256"), 256, &cancel, |part| {
            sum.extend_from_slice(part);
            Ok(())
        })
        .unwrap();
        let value = String::from_utf8(sum).unwrap();
        let (digest, path) = value.trim().split_once("  ").unwrap();
        assert_eq!(file, path);
        assert!(digest.len() == 64 && digest.bytes().all(|v| v.is_ascii_hexdigit()));
        println!("已通过 GitHub 下载并解析 {file}.sha256");
    }
}
