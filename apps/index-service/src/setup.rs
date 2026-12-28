use anyhow::{bail, ensure, Context, Result};
use platform::{last_error, pipe::Pipe, wide};
use search::protocol::{service_pid, MAGIC, PIPE, SERVICE};
use std::{
    io::{Read, Write},
    path::Path,
    ptr::{null, null_mut},
    sync::atomic::AtomicBool,
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    System::{Pipes::GetNamedPipeServerProcessId, Services::*},
    UI::Shell::FOLDERID_ProgramFiles,
};
use winreg::{enums::HKEY_LOCAL_MACHINE, RegKey};

struct Handle(SC_HANDLE);
impl Drop for Handle {
    fn drop(&mut self) {
        unsafe {
            CloseServiceHandle(self.0);
        }
    }
}
impl Handle {
    fn new(raw: SC_HANDLE) -> Result<Self> {
        if raw.is_null() {
            return Err(last_error().into());
        }
        Ok(Self(raw))
    }
    fn state(&self) -> Result<u32> {
        let mut status = SERVICE_STATUS::default();
        if unsafe { QueryServiceStatus(self.0, &mut status) } == 0 {
            return Err(last_error().into());
        }
        Ok(status.dwCurrentState)
    }
    fn wait(&self, state: u32) -> Result<()> {
        let start = Instant::now();
        while self.state()? != state {
            ensure!(start.elapsed() < Duration::from_secs(25), "等待系统服务状态超时。");
            std::thread::sleep(Duration::from_millis(160))
        }
        Ok(())
    }
    fn stop(&self) -> Result<()> {
        match self.state()? {
            SERVICE_STOPPED => return Ok(()),
            SERVICE_STOP_PENDING => {}
            _ => {
                if unsafe { ControlService(self.0, SERVICE_CONTROL_STOP, &mut SERVICE_STATUS::default()) }
                    == 0
                {
                    return Err(last_error().into());
                }
            }
        }
        self.wait(SERVICE_STOPPED)
    }
    fn change(&self, bin: &str) -> Result<()> {
        if unsafe {
            ChangeServiceConfigW(
                self.0,
                SERVICE_NO_CHANGE,
                SERVICE_NO_CHANGE,
                SERVICE_NO_CHANGE,
                wide(bin).as_ptr(),
                null(),
                null_mut(),
                null(),
                null(),
                null(),
                null(),
            )
        } == 0
        {
            return Err(last_error().into());
        }
        Ok(())
    }
    fn start(&self) -> Result<()> {
        if unsafe { StartServiceW(self.0, 0, null()) } == 0 {
            return Err(last_error().into());
        }
        self.wait(SERVICE_RUNNING)
    }
    fn remove(&self) -> Result<()> {
        self.stop()?;
        if unsafe { DeleteService(self.0) } == 0 {
            return Err(last_error().into());
        }
        Ok(())
    }
}
fn probe() -> Result<()> {
    let cancel = AtomicBool::new(false);
    let limit = Instant::now() + Duration::from_secs(10);
    let pipe = Pipe::client(PIPE, limit, &cancel)?;
    let mut pid = 0;
    ensure!(
        unsafe { GetNamedPipeServerProcessId(pipe.raw(), &mut pid) } != 0 && pid != 0 && pid == service_pid(),
        "服务身份校验失败。"
    );
    let mut io = pipe.io(&cancel, limit)?;
    let mut req = [0; 37];
    req[..4].copy_from_slice(&MAGIC.to_le_bytes());
    io.write_all(&req)?;
    let mut reply = [0u8; 4];
    io.read_exact(&mut reply)?;
    ensure!(reply == MAGIC.to_le_bytes(), "服务协议不兼容。");
    io.write_all(&[1])?;
    Ok(())
}
fn allowed(root: &Path, command: &str) -> bool {
    ["A", "B"].iter().any(|slot| {
        format!("\"{}\"", root.join(slot).join("Moying.IndexService.exe").display())
            .eq_ignore_ascii_case(command)
    })
}
pub fn apply(args: &[String]) -> Result<()> {
    ensure!(args.len() == 1 && matches!(args[0].as_str(), "--install" | "--remove"), "参数错误。");
    ensure!(platform::security::elevated(), "需由独立安装程序请求管理员授权。");
    let root =
        platform::known_folder(&FOLDERID_ProgramFiles).context("无法确定系统程序目录。")?.join("MoyingIndex");
    let exe = std::env::current_exe()?;
    let current = format!("\"{}\"", exe.display());
    ensure!(allowed(&root, &current), "安装位置无效。");
    for path in exe.ancestors().take(3) {
        ensure!(!platform::storage::is_link(&path.symlink_metadata()?), "安装位置为链接。")
    }
    let previous = match RegKey::predef(HKEY_LOCAL_MACHINE)
        .open_subkey(format!(r"SYSTEM\CurrentControlSet\Services\{SERVICE}"))
    {
        Ok(k) => {
            let v: String = k.get_value("ImagePath")?;
            ensure!(allowed(&root, &v), "同名服务属于其他程序。");
            Some(v)
        }
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => None,
        Err(e) => return Err(e.into()),
    };
    let remove = args[0] == "--remove";
    if remove && previous.is_none() {
        return Ok(());
    }
    let access = SERVICE_QUERY_STATUS | SERVICE_START | SERVICE_STOP | SERVICE_CHANGE_CONFIG | 0x10000;
    let scm = Handle::new(unsafe {
        OpenSCManagerW(null(), null(), SC_MANAGER_CONNECT | SC_MANAGER_CREATE_SERVICE)
    })?;
    let svc = if previous.is_some() {
        Handle::new(unsafe { OpenServiceW(scm.0, wide(SERVICE).as_ptr(), access) })?
    } else {
        Handle::new(unsafe {
            CreateServiceW(
                scm.0,
                wide(SERVICE).as_ptr(),
                wide("墨影 NTFS 快速索引").as_ptr(),
                access,
                SERVICE_WIN32_OWN_PROCESS,
                SERVICE_AUTO_START,
                SERVICE_ERROR_NORMAL,
                wide(&current).as_ptr(),
                null(),
                null_mut(),
                null(),
                null(),
                null(),
            )
        })?
    };
    if remove {
        svc.remove()?;
        clear_previous(&root);
        return Ok(());
    }
    let running = svc.state()? == SERVICE_RUNNING;
    let install = (|| -> Result<()> {
        if previous.is_some() {
            svc.stop()?;
            svc.change(&current)?
        }
        svc.start()?;
        probe()
    })();
    if let Err(error) = install {
        if let Some(old) = previous {
            svc.stop()?;
            svc.change(&old)?;
            if running {
                svc.start()?
            }
        } else {
            svc.remove()?
        }
        bail!("快速索引安装失败，已恢复原登记。{error}")
    }
    // 在新服务完成握手之前保留完整旧槽，失败可直接恢复原服务。
    if previous.is_some() {
        clear_previous(&root)
    }
    Ok(())
}

fn clear_previous(root: &Path) {
    for slot in ["A", "B"] {
        if let Err(error) =
            remove_known(&root.join(slot), include_str!("../../../installer/service-upgrade.sha256"))
        {
            eprintln!("旧版服务组件未全部移出，保留未确认或占用的文件。{error}")
        }
    }
}
/// 只处理受保护槽位内经归档核实的旧组件。许可与程序之外的文件、链接、未知版本全部原样保留。
fn remove_known(slot: &Path, manifest: &str) -> Result<usize> {
    use platform::storage::{hex, is_link, sha256_reader};
    use std::{
        collections::{BTreeMap, BTreeSet},
        fs,
        os::windows::{fs::OpenOptionsExt, io::AsRawHandle},
    };
    use windows_sys::Win32::Storage::FileSystem::*;
    if !slot.try_exists()? {
        return Ok(0);
    }
    let info = slot.symlink_metadata()?;
    ensure!(info.is_dir() && !is_link(&info), "服务目录类型异常。");
    let mut files: BTreeMap<&str, BTreeSet<&str>> = BTreeMap::new();
    for line in manifest.lines() {
        let (name, hash) = line.rsplit_once(' ').context("服务组件清单无效。")?;
        let leaf = name.strip_prefix(r"licenses\").unwrap_or(name);
        ensure!(
            !leaf.contains(['/', ':', '\\', '\0']) && !leaf.ends_with(['.', ' ']) && !leaf.is_empty(),
            "无效的组件路径。"
        );
        ensure!(hash.len() == 64 && hash.bytes().all(|b| b.is_ascii_hexdigit()), "无效的组件指纹。");
        files.entry(name).or_default().insert(hash);
    }
    let mut count = 0;
    for (name, valid) in files {
        let path = slot.join(name);
        if name.contains('\\') {
            let Ok(folder) = slot.join("licenses").symlink_metadata() else { continue };
            if !folder.is_dir() || is_link(&folder) {
                continue;
            }
        }
        let Ok(file) = fs::OpenOptions::new()
            .access_mode(FILE_GENERIC_READ | DELETE)
            .share_mode(FILE_SHARE_READ)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
            .open(&path)
        else {
            continue;
        };
        let meta = file.metadata()?;
        if !meta.is_file() || is_link(&meta) || meta.len() > 128 << 20 {
            continue;
        }
        let digest = hex(&sha256_reader(&file)?);
        if !valid.contains(digest.as_str()) {
            continue;
        }
        // 校验及移除通过同一个已锁定的文件句柄完成，期间不按名称重新打开。
        let info = FILE_DISPOSITION_INFO { DeleteFile: true };
        if unsafe {
            SetFileInformationByHandle(
                file.as_raw_handle(),
                FileDispositionInfo,
                (&info as *const FILE_DISPOSITION_INFO).cast(),
                size_of::<FILE_DISPOSITION_INFO>() as _,
            )
        } == 0
        {
            return Err(last_error().into());
        }
        count += 1;
    }
    Ok(count)
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn slot_cleanup_uses_only_confirmed_images() {
        use std::fs;
        let slot = platform::storage::temporary(&std::env::temp_dir(), "index-upgrade");
        fs::create_dir_all(slot.join("licenses")).unwrap();
        for name in ["owned.dll", "modified.dll", "other.dll", r"licenses\old.txt"] {
            fs::write(slot.join(name), b"old").unwrap()
        }
        let hash = platform::storage::hex(&platform::storage::sha256(&slot.join("owned.dll")).unwrap());
        let known = format!("owned.dll {hash}\nmodified.dll {hash}\nlicenses\\old.txt {hash}\n");
        fs::write(slot.join("modified.dll"), b"changed").unwrap();
        assert!(remove_known(&slot, &format!("..\\other.dll {hash}")).is_err());
        assert_eq!(remove_known(&slot, &known).unwrap(), 2);
        assert_eq!(remove_known(&slot, &known).unwrap(), 0);
        assert_eq!(fs::read(slot.join("other.dll")).unwrap(), b"old");
        assert_eq!(fs::read(slot.join("modified.dll")).unwrap(), b"changed");
        fs::remove_dir_all(slot).unwrap();
    }
    #[test]
    fn do_not_replace_another_service() {
        let root = Path::new(r"Q:\Protected\MoyingIndex");
        assert!(allowed(root, r#""Q:\Protected\MoyingIndex\A\Moying.IndexService.exe""#));
        assert!(!allowed(root, r#""Q:\Protected\MoyingIndex\A\Moying.IndexService.exe" --extra"#));
        assert!(!allowed(root, r#""Q:\Protected\MoyingIndex\C\Moying.IndexService.exe""#))
    }
}
