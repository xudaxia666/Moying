//! 只管理当前用户专属、无触发器的墨影任务。普通进程只检查和按需运行，
//! 创建和撤销只由用户发起并经过系统管理员确认。
use anyhow::{bail, ensure, Context, Result};
use platform::{
    security::*,
    storage::{is_link, Pending},
    wide,
};
use std::{
    fs,
    io::Write,
    os::windows::io::AsRawHandle,
    path::{Path, PathBuf},
    ptr::{null, null_mut},
};
use windows::{
    core::{Interface, BSTR},
    Win32::{
        Foundation::VARIANT_TRUE,
        System::{
            Com::{CoCreateInstance, CLSCTX_INPROC_SERVER},
            TaskScheduler::*,
            Variant::VARIANT,
        },
    },
};
use windows_sys::Win32::{
    Foundation::*,
    Security::{Authorization::*, *},
    Storage::FileSystem::*,
    System::Threading::*,
    UI::Shell::FOLDERID_ProgramFiles,
};
const ARGS: &str = "--listen $(Arg0)";
const INVALID: &str = "同名任务与墨影不匹配，已停止操作。";
const CORE: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/helper.bin"));
pub struct Task {
    pub name: String,
    pub sid: String,
    pub path: PathBuf,
}
pub fn process_path(handle: HANDLE) -> Result<PathBuf> {
    let mut text = vec![0u16; 32768];
    let mut n = text.len() as u32;
    ensure!(
        unsafe { QueryFullProcessImageNameW(handle, 0, text.as_mut_ptr(), &mut n) } != 0,
        "无法读取进程信息。"
    );
    Ok(platform::os_string(&text[..n as usize]).into())
}
pub fn verify_parent(pid: u32) -> Result<()> {
    ensure!(pid != 0 && pid != std::process::id() && same_session(pid) && elevated(), "无效的授权请求");
    let parent = unsafe { owned(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid))? };
    let raw = parent.as_raw_handle();
    ensure!(
        process_sid(raw)? == user_sid()? && process_path(raw)? == std::env::current_exe()?,
        "授权必须由当前用户的墨影提出。"
    );
    Ok(())
}
struct Descriptor(PSECURITY_DESCRIPTOR);
impl Drop for Descriptor {
    fn drop(&mut self) {
        unsafe {
            LocalFree(self.0);
        }
    }
}
fn protected(path: &Path) -> Result<()> {
    ensure!(!is_link(&path.symlink_metadata()?), "助手位置不能是链接。");
    unsafe {
        let (mut owner, mut dacl, mut sd) = (null_mut(), null_mut(), null_mut());
        ensure!(
            GetNamedSecurityInfoW(
                wide(path).as_ptr(),
                SE_FILE_OBJECT,
                OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
                &mut owner,
                null_mut(),
                &mut dacl,
                null_mut(),
                &mut sd
            ) == ERROR_SUCCESS,
            "助手文件权限不可读。"
        );
        let _sd = Descriptor(sd);
        let trusted = |sid| {
            IsWellKnownSid(sid, WinLocalSystemSid) != 0
                || IsWellKnownSid(sid, WinBuiltinAdministratorsSid) != 0
        };
        ensure!(
            !owner.is_null() && trusted(owner) && !dacl.is_null() && IsValidAcl(dacl) != 0,
            "助手位置所有者或权限不可信。"
        );
        let write = FILE_WRITE_DATA
            | FILE_APPEND_DATA
            | FILE_WRITE_EA
            | FILE_WRITE_ATTRIBUTES
            | DELETE
            | FILE_DELETE_CHILD
            | WRITE_DAC
            | WRITE_OWNER
            | GENERIC_WRITE
            | GENERIC_ALL;
        for i in 0..(*dacl).AceCount {
            let mut p = null_mut();
            ensure!(GetAce(dacl, i as u32, &mut p) != 0, "无法确认助手权限。");
            let header = &*(p as *const ACE_HEADER);
            if header.AceType == 1 {
                continue;
            }
            ensure!(
                header.AceType == 0 && header.AceSize as usize >= size_of::<ACCESS_ALLOWED_ACE>(),
                "不支持此助手目录权限。"
            );
            let ace = &*(p as *const ACCESS_ALLOWED_ACE);
            let sid = std::ptr::addr_of!(ace.SidStart) as PSID;
            ensure!(ace.Mask & write == 0 || trusted(sid), "助手位置可由普通账户写入，已拒绝授权。");
        }
    }
    Ok(())
}
fn make_dir(path: &Path, user: &str) -> Result<()> {
    let sddl = wide(format!("O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FRFX;;;{user})"));
    unsafe {
        let mut sd = null_mut();
        ensure!(
            ConvertStringSecurityDescriptorToSecurityDescriptorW(
                sddl.as_ptr(),
                SDDL_REVISION_1,
                &mut sd,
                null_mut()
            ) != 0,
            "助手目录权限无效"
        );
        let _guard = Descriptor(sd);
        let attributes = SECURITY_ATTRIBUTES {
            nLength: size_of::<SECURITY_ATTRIBUTES>() as _,
            lpSecurityDescriptor: sd,
            bInheritHandle: 0,
        };
        if CreateDirectoryW(wide(path).as_ptr(), &attributes) == 0 {
            return Err(platform::last_error().into());
        }
    }
    protected(path)
}
fn account_matches(name: &str, sid: &str) -> bool {
    if name == sid {
        return true;
    }
    if name.is_empty() {
        return false;
    }
    unsafe {
        let (mut a, mut b, mut kind) = ([0u64; 32], [0u16; 512], 0);
        let (mut n, mut m) = (size_of_val(&a) as u32, b.len() as u32);
        let mut expected = null_mut();
        if ConvertStringSidToSidW(wide(sid).as_ptr(), &mut expected) == 0 {
            return false;
        }
        let _guard = Descriptor(expected);
        LookupAccountNameW(
            null(),
            wide(name).as_ptr(),
            a.as_mut_ptr().cast(),
            &mut n,
            b.as_mut_ptr(),
            &mut m,
            &mut kind,
        ) != 0
            && EqualSid(expected, a.as_mut_ptr().cast()) != 0
    }
}
fn scheduler() -> Result<ITaskFolder> {
    unsafe {
        let service: ITaskService = CoCreateInstance(&TaskScheduler, None, CLSCTX_INPROC_SERVER)?;
        let none = VARIANT::default();
        for i in 0..4 {
            match service.Connect(&none, &none, &none, &none) {
                Ok(()) => return Ok(service.GetFolder(&BSTR::from("\\"))?),
                Err(e) if i < 3 && matches!(e.code().0 as u32, 0x800706ba | 0x80041315) => {
                    std::thread::sleep(std::time::Duration::from_millis(500 << i))
                }
                Err(e) => return Err(e.into()),
            }
        }
    }
    bail!("任务计划程序不可用。")
}
impl Task {
    pub fn new() -> Result<Self> {
        let sid = user_sid()?;
        let name = moying_hotkey::task_name(&sid);
        let path = platform::known_folder(&FOLDERID_ProgramFiles)
            .context("无法找到系统程序目录")?
            .join(&name)
            .join("HotKey.exe");
        Ok(Self { sid, name, path })
    }
    fn expected(&self) -> Result<Vec<u8>> {
        ensure!(!CORE.is_empty(), "开发副本未嵌入助手，请使用完整安装包。");
        moying_hotkey::authorize_image(CORE, &std::env::current_exe()?)
            .context("墨影主程序签名不完整，无法启用长期授权。")
    }
    fn registered(&self, root: &ITaskFolder) -> Result<Option<IRegisteredTask>> {
        unsafe {
            let task = match root.GetTask(&BSTR::from(self.name.as_str())) {
                Ok(t) => t,
                Err(e) if e.code().0 as u32 == 0x80070002 => return Ok(None),
                Err(e) => return Err(e.into()),
            };
            let def = task.Definition()?;
            let actions = def.Actions()?;
            let mut count = 0;
            actions.Count(&mut count)?;
            ensure!(count == 1, "{INVALID}");
            def.Triggers()?.Count(&mut count)?;
            ensure!(count == 0, "{INVALID}");
            let principal = def.Principal()?;
            let mut user = BSTR::new();
            let mut level = TASK_RUNLEVEL_TYPE::default();
            let mut logon = TASK_LOGON_TYPE::default();
            principal.UserId(&mut user)?;
            principal.RunLevel(&mut level)?;
            principal.LogonType(&mut logon)?;
            ensure!(
                level == TASK_RUNLEVEL_HIGHEST
                    && logon == TASK_LOGON_INTERACTIVE_TOKEN
                    && account_matches(&user.to_string(), &self.sid),
                "{INVALID}"
            );
            let item = actions.get_Item(1)?;
            let mut kind = TASK_ACTION_TYPE::default();
            item.Type(&mut kind)?;
            ensure!(kind == TASK_ACTION_EXEC, "{INVALID}");
            let exec: IExecAction = item.cast()?;
            let (mut path, mut args, mut dir) = (BSTR::new(), BSTR::new(), BSTR::new());
            exec.Path(&mut path)?;
            exec.Arguments(&mut args)?;
            exec.WorkingDirectory(&mut dir)?;
            ensure!(Path::new(&path.to_string()) == self.path && args == ARGS && dir.is_empty(), "{INVALID}");
            Ok(Some(task))
        }
    }
    fn matches(&self) -> Result<bool> {
        if !self.path.try_exists()? {
            return Ok(false);
        }
        protected(self.path.parent().unwrap())?;
        protected(&self.path)?;
        let expected = self.expected()?;
        Ok(self.path.metadata()?.len() == expected.len() as u64 && fs::read(&self.path)? == expected)
    }
    pub fn ready(&self) -> Result<bool> {
        if !self.path.try_exists()? {
            return Ok(false);
        }
        let Some(task) = self.registered(&scheduler()?)? else { return Ok(false) };
        Ok(unsafe { task.Enabled()?.0 != 0 } && self.matches()?)
    }
    pub fn run(&self, pipe: &str) -> Result<()> {
        ensure!(
            pipe.len() == 32 && pipe.bytes().all(|b| b.is_ascii_hexdigit()) && self.matches()?,
            "请先在通用设置中授权，普通截图仍可用。"
        );
        let task = self.registered(&scheduler()?)?.context("未找到有效的截图快捷键授权。")?;
        unsafe {
            ensure!(task.Enabled()?.0 != 0, "授权任务已停用。");
            task.Run(&VARIANT::from(pipe))?;
        }
        Ok(())
    }
    fn xml(&self) -> String {
        let command =
            self.path.to_string_lossy().replace('&', "&amp;").replace('<', "&lt;").replace('>', "&gt;");
        let sid = &self.sid;
        format!(
            r#"<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
<RegistrationInfo><Description>墨影截图快捷键助手，仅随当前用户的墨影按需运行。</Description></RegistrationInfo>
<Principals><Principal id="User"><UserId>{sid}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
<Settings><MultipleInstancesPolicy>Parallel</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><AllowStartOnDemand>true</AllowStartOnDemand><ExecutionTimeLimit>PT0S</ExecutionTimeLimit></Settings>
<Actions Context="User"><Exec><Command>{command}</Command><Arguments>{ARGS}</Arguments></Exec></Actions></Task>"#
        )
    }
    pub fn change(&self, install: bool) -> Result<()> {
        ensure!(elevated(), "需要当前用户的管理员授权。");
        let root = scheduler()?;
        let existing = self.registered(&root)?;
        let folder = self.path.parent().unwrap();
        let exists = folder.try_exists()?;
        if exists {
            protected(folder)?
        }
        let present = self.path.try_exists()?;
        if present {
            protected(&self.path)?;
            ensure!(existing.is_some() || self.matches()?, "同名助手文件已存在。")
        }
        let taskname = BSTR::from(self.name.as_str());
        if !install {
            if existing.is_some() {
                unsafe {
                    root.DeleteTask(&taskname, 0)?;
                }
            }
            if present {
                fs::remove_file(&self.path)?;
            }
            if exists && folder.read_dir()?.next().is_none() {
                fs::remove_dir(folder)?
            }
            return Ok(());
        }
        let expected = self.expected()?;
        if !exists {
            make_dir(folder, &self.sid)?
        }
        let replace = !self.matches()?;
        let previous = if replace && present {
            ensure!(fs::metadata(&self.path)?.len() < 8 << 20, "助手大小异常。");
            Some(fs::read(&self.path)?)
        } else {
            None
        };
        let write = |data: &[u8]| -> Result<()> {
            let file = Pending::create(folder, |f| Ok(f.write_all(data)?))?;
            protected(file.path())?;
            file.replace(&self.path, false)?;
            protected(&self.path)
        };
        if replace {
            write(&expected)?
        }
        let outcome = (|| -> Result<()> {
            if let Some(t) = existing {
                unsafe {
                    t.SetEnabled(VARIANT_TRUE)?;
                }
            } else {
                let acl = format!("O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;{})", self.sid);
                let result = unsafe {
                    root.RegisterTask(
                        &taskname,
                        &BSTR::from(self.xml()),
                        TASK_CREATE.0 | TASK_DONT_ADD_PRINCIPAL_ACE.0,
                        &VARIANT::from(self.sid.as_str()),
                        &VARIANT::default(),
                        TASK_LOGON_INTERACTIVE_TOKEN,
                        &VARIANT::from(acl.as_str()),
                    )
                };
                if let Err(err) = result {
                    if self.registered(&root)?.is_none() {
                        return Err(err.into());
                    }
                }
            }
            ensure!(self.ready()?, "热键授权未生效。");
            Ok(())
        })();
        if outcome.is_err() && replace {
            if let Some(data) = previous {
                write(&data)?
            } else if self.registered(&root)?.is_none() {
                fs::remove_file(&self.path)?;
                if !exists {
                    let _ = fs::remove_dir(folder);
                }
            }
        }
        outcome
    }
}
