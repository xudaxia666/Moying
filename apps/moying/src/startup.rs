use anyhow::{bail, ensure, Context, Result};
use std::{io, path::PathBuf};
use winreg::{enums::*, RegKey, RegValue};
const RUN: &str = r"Software\Microsoft\Windows\CurrentVersion\Run";
const NAME: &str = "墨影";
fn raw(key: &RegKey) -> io::Result<Option<RegValue<'static>>> {
    match key.get_raw_value(NAME) {
        Ok(v) => Ok(Some(v)),
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(None),
        Err(e) => Err(e),
    }
}
fn equal(a: &Option<RegValue<'static>>, b: &Option<RegValue<'static>>) -> bool {
    match (a, b) {
        (None, None) => true,
        (Some(a), Some(b)) => a.bytes == b.bytes && a.vtype == b.vtype,
        _ => false,
    }
}
fn command_text(value: &RegValue<'_>) -> Result<String> {
    ensure!(
        matches!(value.vtype, REG_SZ | REG_EXPAND_SZ) && value.bytes.len().is_multiple_of(2),
        "启动项类型无效。"
    );
    let mut words = value.bytes.as_chunks::<2>().0.iter().map(|w| u16::from_le_bytes(*w)).collect::<Vec<_>>();
    while words.last() == Some(&0) {
        words.pop();
    }
    ensure!(!words.contains(&0), "启动项格式无效。");
    if value.vtype == REG_EXPAND_SZ {
        use windows_sys::Win32::System::Environment::ExpandEnvironmentStringsW;
        words.push(0);
        let mut expanded = vec![0; 32768];
        let n =
            unsafe { ExpandEnvironmentStringsW(words.as_ptr(), expanded.as_mut_ptr(), expanded.len() as _) };
        ensure!(n != 0 && n as usize <= expanded.len(), "启动路径过长。");
        words = expanded[..n as usize - 1].to_vec()
    }
    Ok(String::from_utf16(&words)?)
}
fn matches_path(value: &str, path: &std::path::Path) -> bool {
    let value = value.trim();
    let Some(prefix) = value.get(..value.len().saturating_sub(6)) else { return false };
    if !value.to_ascii_lowercase().ends_with("--tray") || !prefix.ends_with(char::is_whitespace) {
        return false;
    }
    let prefix = prefix.trim_end();
    let candidate = if let Some(s) = prefix.strip_prefix('"').and_then(|s| s.strip_suffix('"')) {
        s
    } else if !prefix.contains(char::is_whitespace) {
        prefix
    } else {
        return false;
    };
    !candidate.contains('"') && candidate.to_uppercase() == path.to_string_lossy().to_uppercase()
}

#[derive(Default)]
pub struct Startup {
    pub current: bool,
    pub editable: bool,
    pub hint: String,
    command: String,
    old: Option<RegValue<'static>>,
}
impl Startup {
    pub fn load(isolate: bool) -> Self {
        let exe = std::env::current_exe().unwrap_or_default();
        if isolate
            || exe.ancestors().any(|p| {
                p.file_name().is_some_and(|s| s == "target")
                    && p.parent().is_some_and(|d| d.join("Cargo.toml").is_file())
            })
        {
            return Self {
                hint: "开发与预览副本不修改系统启动项。".into(), ..Default::default()
            };
        }
        match Self::read(exe) {
            Ok(v) => v,
            Err(_) => Self {
                hint: "无法读取启动项，其他设置仍可保存。".into(), ..Default::default()
            },
        }
    }
    fn read(exe: PathBuf) -> Result<Self> {
        let (old, current) = match RegKey::predef(HKEY_CURRENT_USER).open_subkey(RUN) {
            Ok(key) => {
                let old = raw(&key)?;
                let current =
                    old.as_ref().map(command_text).transpose()?.is_some_and(|v| matches_path(&v, &exe));
                (old, current)
            }
            Err(e) if e.kind() == io::ErrorKind::NotFound => (None, false),
            Err(e) => return Err(e.into()),
        };
        let hint = if old.is_some() && !current {
            "启动项与当前目录不符，勾选并保存可改用当前程序。"
        } else {
            ""
        };
        Ok(Self {
            command: format!("\"{}\" --tray", exe.display()),
            old,
            current,
            editable: true,
            hint: hint.into(),
        })
    }
    pub fn commit<T>(&self, enabled: bool, write: impl FnOnce() -> Result<T>) -> Result<T> {
        if !self.editable {
            return write();
        }
        let changed = self.current != enabled;
        let hkcu = RegKey::predef(HKEY_CURRENT_USER);
        let key = match hkcu.open_subkey_with_flags(RUN, KEY_READ | if changed { KEY_SET_VALUE } else { 0 }) {
            Ok(k) => k,
            Err(e) if e.kind() == io::ErrorKind::NotFound && self.old.is_none() => {
                if !changed {
                    return write();
                }
                hkcu.create_subkey_with_flags(RUN, KEY_READ | KEY_SET_VALUE)?.0
            }
            Err(e) => return Err(e.into()),
        };
        ensure!(equal(&self.old, &raw(&key)?), "启动项已变化，请重新打开通用设置。");
        if !changed {
            return write();
        }
        if enabled {
            key.set_value(NAME, &self.command)?
        } else {
            key.delete_value(NAME)?
        }
        let result = write();
        if result.is_err() {
            // 只撤回仍归本次保存的值，不覆盖同时由其他副本写入的启动项。
            let ours = if enabled {
                key.get_value::<String, _>(NAME).is_ok_and(|v| v == self.command)
            } else {
                raw(&key)?.is_none()
            };
            if !ours {
                bail!("配置保存失败，启动项已被其他程序修改，请重新核对。")
            }
            match &self.old {
                Some(v) => key.set_raw_value(NAME, v),
                None => key.delete_value(NAME),
            }
            .context("配置未保存，恢复启动项失败")?;
        }
        result
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn read_expandable_but_not_multi_command() {
        let raw = |s: &str| RegValue {
            vtype: REG_EXPAND_SZ,
            bytes: s.encode_utf16().flat_map(u16::to_le_bytes).collect::<Vec<u8>>().into(),
        };
        let v = command_text(&raw(r#""%SystemRoot%\Moying.exe" --tray"#)).unwrap();
        let path = PathBuf::from(std::env::var_os("SystemRoot").unwrap()).join("Moying.exe");
        assert!(matches_path(&v, &path));
        assert!(command_text(&raw("a\0b")).is_err());
    }
    #[test]
    fn only_the_exact_command_is_ours() {
        let p = std::path::Path::new(r"D:\测试 文件\Moying.exe");
        assert!(matches_path(r#""D:\测试 文件\Moying.exe" --tray"#, p));
        assert!(!matches_path(r#"D:\测试 文件\Moying.exe --tray"#, p));
        assert!(!matches_path(r#""D:\测试 文件\Moying.exe" --extra --tray"#, p));
    }
}
