//! 只信任授权时固定的发布身份。管道地址、进程名和可写的用户设置都不是授权依据。
use std::{
    fs::OpenOptions,
    io::Read,
    os::windows::{
        fs::OpenOptionsExt,
        io::{AsRawHandle, FromRawHandle, OwnedHandle},
    },
    path::{Path, PathBuf},
    ptr::{null, null_mut},
};
use windows_sys::Win32::{
    Foundation::*,
    Security::{Authorization::ConvertSidToStringSidW, Cryptography::*, *},
    Storage::FileSystem::*,
    System::{Com::CoTaskMemFree, RemoteDesktop::ProcessIdToSessionId, Threading::*},
    UI::Shell::{FOLDERID_ProgramFiles, SHGetKnownFolderPath},
};

unsafe fn wide(value: *const u16) -> Option<String> {
    let mut len = 0;
    while *value.add(len) != 0 {
        len += 1;
    }
    String::from_utf16(std::slice::from_raw_parts(value, len)).ok()
}

fn sid(process: HANDLE) -> Option<String> {
    unsafe {
        let mut token = null_mut();
        if OpenProcessToken(process, TOKEN_QUERY, &mut token) == 0 {
            return None;
        }
        let token = OwnedHandle::from_raw_handle(token);
        let mut buf = [0usize; 32];
        let mut size = 0;
        if GetTokenInformation(
            token.as_raw_handle(),
            TokenUser,
            buf.as_mut_ptr().cast(),
            size_of_val(&buf) as u32,
            &mut size,
        ) == 0
        {
            return None;
        }
        let user = &*buf.as_ptr().cast::<TOKEN_USER>();
        let mut text = null_mut();
        if ConvertSidToStringSidW(user.User.Sid, &mut text) == 0 {
            return None;
        }
        let id = wide(text);
        LocalFree(text.cast());
        id
    }
}

fn installed(user: &str) -> Option<PathBuf> {
    unsafe {
        let mut path = null_mut();
        if SHGetKnownFolderPath(&FOLDERID_ProgramFiles, 0, null_mut(), &mut path) < 0 {
            return None;
        }
        let root = wide(path);
        CoTaskMemFree(path.cast());
        Some(PathBuf::from(root?).join(task_name(user)).join("HotKey.exe"))
    }
}

fn read(path: &Path, limit: u64) -> Option<Vec<u8>> {
    let file = OpenOptions::new()
        .read(true)
        .share_mode(FILE_SHARE_READ)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)
        .ok()?;
    let info = file.metadata().ok()?;
    if !info.is_file() || !(1..=limit).contains(&info.len()) {
        return None;
    }
    let mut bytes = Vec::with_capacity(info.len() as usize);
    file.take(limit + 1).read_to_end(&mut bytes).ok()?;
    (bytes.len() as u64 == info.len()).then_some(bytes)
}

fn digest(data: &[u8]) -> Option<[u8; 32]> {
    let mut hash = [0; 32];
    let result = unsafe {
        BCryptHash(
            BCRYPT_SHA256_ALG_HANDLE,
            null(),
            0,
            data.as_ptr(),
            data.len() as u32,
            hash.as_mut_ptr(),
            32,
        )
    };
    (result == 0).then_some(hash)
}

// v2 原生宿主包含助手、资源和受信索引安装器摘要。计划任务不加载用户目录中的动态组件。
const MARKER: &[u8] = b"Moying.HotKey.v2";
pub fn task_name(user: &str) -> String {
    format!("Moying.HotKey.v2.{user}")
}
pub fn signing_hash(app: &Path) -> Option<[u8; 32]> {
    let mut message = Vec::from(MARKER);
    message.extend_from_slice(&digest(&read(app, 64 << 20)?)?);
    digest(&message)
}
pub fn verify_signature(proof: &[u8], hash: &[u8; 32]) -> bool {
    if proof.len() != 136 {
        return false;
    }
    unsafe {
        let mut key = null_mut();
        if BCryptImportKeyPair(
            BCRYPT_ECDSA_P256_ALG_HANDLE,
            null_mut(),
            BCRYPT_ECCPUBLIC_BLOB,
            &mut key,
            proof.as_ptr(),
            72,
            0,
        ) != 0
        {
            return false;
        }
        let result = BCryptVerifySignature(key, null(), hash.as_ptr(), 32, proof[72..].as_ptr(), 64, 0);
        BCryptDestroyKey(key);
        result == 0
    }
}
fn record(app: &Path) -> Option<[u8; 73]> {
    let hash = signing_hash(app)?;
    let mut record = [0u8; 73];
    let signature = app.with_extension("sig");
    if signature.try_exists().ok()? {
        let proof = read(&signature, 136)?;
        if !verify_signature(&proof, &hash) {
            return None;
        }
        record[0] = 2;
        record[1..].copy_from_slice(&proof[..72]);
    } else {
        // 不带发布身份的开发副本只能授权本次精确构建，升级后不会自动接管新程序。
        record[0] = 1;
        record[1..33].copy_from_slice(&hash)
    }
    Some(record)
}
pub fn authorize_image(image: &[u8], app: &Path) -> Option<Vec<u8>> {
    if !image.starts_with(b"MZ") || image.len() >= (8 << 20) - 100 {
        return None;
    }
    let mut bytes = image.to_vec();
    bytes.extend_from_slice(&record(app)?);
    bytes.extend_from_slice(MARKER);
    Some(bytes)
}
fn trusted(helper: &Path, app: &Path) -> Option<()> {
    let image = read(helper, 8 << 20)?;
    let data = image.strip_suffix(MARKER)?;
    let actual = data.get(data.len().checked_sub(73)?..)?;
    (actual == record(app)?).then_some(())
}

pub fn verify(pid: u32, session: bool) -> Option<OwnedHandle> {
    unsafe {
        let mut own = 0;
        let mut other = 0;
        if ProcessIdToSessionId(std::process::id(), &mut own) == 0
            || ProcessIdToSessionId(pid, &mut other) == 0
            || own != other
        {
            return None;
        }
        let raw = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SYNCHRONIZE, 0, pid);
        if raw.is_null() {
            return None;
        }
        let owner = OwnedHandle::from_raw_handle(raw);
        let user = sid(GetCurrentProcess())?;
        if sid(raw)? != user {
            return None;
        }
        let mut path = [0u16; 32768];
        let mut size = path.len() as u32;
        if QueryFullProcessImageNameW(raw, 0, path.as_mut_ptr(), &mut size) == 0
            || size < 4
            || path[1..3] != [58, 92]
            || GetDriveTypeW([path[0], 58, 92, 0].as_ptr()) != 3
        {
            return None;
        }
        let app = PathBuf::from(String::from_utf16(&path[..size as usize]).ok()?);
        if !app.file_name()?.eq_ignore_ascii_case("Moying.exe") {
            return None;
        }
        if session {
            if std::env::current_exe().ok()? != app {
                return None;
            }
        } else {
            let helper = installed(&user)?;
            if std::env::current_exe().ok()? != helper {
                return None;
            }
            trusted(&helper, &app)?;
        }
        Some(owner)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    #[test]
    fn session_identity_cannot_accept_unsigned_replacements() {
        let root = std::env::temp_dir().join(format!(
            "Moying-identity-{}-{}",
            std::process::id(),
            std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap().as_nanos()
        ));
        fs::create_dir(&root).unwrap();
        let program = root.join("Moying.exe");
        let helper = root.join("HotKey.exe");
        fs::write(&program, b"MZ test host").unwrap();
        let image = authorize_image(b"MZ helper", &program).unwrap();
        fs::write(&helper, &image).unwrap();
        assert!(trusted(&helper, &program).is_some());
        fs::write(&program, b"MZ another").unwrap();
        assert!(trusted(&helper, &program).is_none());
        fs::write(&program, b"MZ test host").unwrap();
        fs::write(program.with_extension("sig"), [0; 136]).unwrap();
        assert!(trusted(&helper, &program).is_none());
        assert!(authorize_image(b"MZ helper", &program).is_none());
        assert!(!verify_signature(&[1; 72], &[0; 32]));
        assert!(verify(std::process::id(), true).is_none());
        assert!(root.parent() == Some(std::env::temp_dir().as_path()));
        fs::remove_dir_all(root).unwrap();
    }
}
