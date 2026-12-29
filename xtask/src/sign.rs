//! 沿用当前发布用户已有的不可导出签名身份。任何查找或校验失败都中止打包，不换签、不生成新密钥。
use anyhow::{ensure, Result};
use std::{fs, path::Path, ptr::null};
use windows_sys::Win32::Security::Cryptography::*;

struct Object(NCRYPT_HANDLE);
impl Drop for Object {
    fn drop(&mut self) {
        unsafe {
            NCryptFreeObject(self.0);
        }
    }
}
fn number(key: NCRYPT_KEY_HANDLE, property: *const u16) -> Result<u32> {
    let mut value = 0u32;
    let mut size = 0;
    ensure!(
        unsafe { NCryptGetProperty(key, property, (&mut value as *mut u32).cast(), 4, &mut size, 0) } == 0
            && size == 4,
        "无法核实本地发布身份。"
    );
    Ok(value)
}
pub fn sign(app: &Path) -> Result<()> {
    let hash = moying_hotkey::signing_hash(app).ok_or_else(|| anyhow::anyhow!("无法读取原生宿主。"))?;
    fs::write(app.with_extension("sig"), sign_hash(&hash)?)?;
    Ok(())
}

pub fn installer(setup: &Path) -> Result<[u8; 136]> {
    let hash = moying_update::signing_hash(moying_update::VERSION, fs::File::open(setup)?)?;
    let proof = sign_hash(&hash)?;
    moying_update::verify_setup(moying_update::VERSION, fs::File::open(setup)?, &proof)?;
    Ok(proof)
}

fn sign_hash(hash: &[u8; 32]) -> Result<[u8; 136]> {
    let mut bytes = [0u8; 136];
    unsafe {
        let mut provider = 0;
        ensure!(
            NCryptOpenStorageProvider(&mut provider, MS_KEY_STORAGE_PROVIDER, 0) == 0,
            "Windows 密钥存储服务不可用。"
        );
        let _provider = Object(provider);
        let mut key = 0;
        let name: Vec<u16> = "Moying.HotKey.Release.v1\0".encode_utf16().collect();
        ensure!(
            NCryptOpenKey(provider, &mut key, name.as_ptr(), 0, NCRYPT_SILENT_FLAG) == 0,
            "当前用户未持有墨影原发布身份，未生成正式签名。"
        );
        let _key = Object(key);
        ensure!(
            number(key, NCRYPT_LENGTH_PROPERTY)? == 256
                && number(key, NCRYPT_EXPORT_POLICY_PROPERTY)? == 0
                && number(key, NCRYPT_KEY_USAGE_PROPERTY)? == NCRYPT_ALLOW_SIGNING_FLAG
                && number(key, NCRYPT_KEY_TYPE_PROPERTY)? & NCRYPT_MACHINE_KEY_FLAG == 0,
            "发布身份规格或归属不符。"
        );
        let mut n = 0;
        ensure!(
            NCryptExportKey(
                key,
                0,
                BCRYPT_ECCPUBLIC_BLOB,
                null(),
                bytes.as_mut_ptr(),
                72,
                &mut n,
                NCRYPT_SILENT_FLAG
            ) == 0
                && n == 72,
            "无法读取发布公钥。"
        );
        ensure!(
            NCryptSignHash(
                key,
                null(),
                hash.as_ptr(),
                32,
                bytes[72..].as_mut_ptr(),
                64,
                &mut n,
                NCRYPT_SILENT_FLAG
            ) == 0
                && n == 64,
            "发布签名失败。"
        );
        ensure!(moying_hotkey::verify_signature(&bytes, hash), "发布签名与制品摘要不匹配。");
    }
    Ok(bytes)
}
