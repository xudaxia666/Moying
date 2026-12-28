use anyhow::{bail, ensure, Result};
use settings::{Command, Key, Settings};
use std::collections::HashMap;
use windows_sys::Win32::{Foundation::*, UI::Input::KeyboardAndMouse::*};

pub struct Registry {
    owner: HWND,
    bindings: HashMap<Key, (i32, Command)>,
    next: i32,
    pub warning: String,
    pub delegated: Option<Key>,
}
fn register(h: HWND, id: i32, key: Key) -> Result<()> {
    if unsafe { RegisterHotKey(h, id, key.mods | MOD_NOREPEAT, key.vk) } == 0 {
        let code = unsafe { GetLastError() };
        if code == ERROR_HOTKEY_ALREADY_REGISTERED {
            bail!("{key} 已被占用，请换一个快捷键。")
        }
        bail!("{key} 无法注册（Windows {code}）。")
    }
    Ok(())
}
impl Registry {
    pub fn new(owner: HWND) -> Self {
        Self { owner, bindings: Default::default(), next: 0x3100, warning: String::new(), delegated: None }
    }
    pub fn key_for(&self, id: i32) -> Option<(Key, Command)> {
        self.bindings.iter().find(|(_, v)| v.0 == id).map(|(&key, &(_, cmd))| (key, cmd))
    }
    pub fn lookup(&self, id: i32) -> Option<Command> {
        self.bindings.values().find(|p| p.0 == id).map(|p| p.1)
    }
    pub fn shot(&self) -> Option<(Key, Command)> {
        self.bindings.iter().find(|(_, (_, c))| matches!(c, Command::Capture(_))).map(|(k, (_, c))| (*k, *c))
    }
    pub fn active(&self, key: &str) -> bool {
        Key::parse(key, false).is_some_and(|k| self.bindings.contains_key(&k))
    }
    pub fn check(&self, key: Key) -> Result<()> {
        if key.vk == 0 || self.bindings.contains_key(&key) {
            return Ok(());
        }
        register(self.owner, 0xb001, key)?;
        ensure!(unsafe { UnregisterHotKey(self.owner, 0xb001) } != 0, "快捷键试注册释放失败。");
        Ok(())
    }
    /// 新键先占用，原键在配置、启动项都成功提交后释放。失败只撤回本次占用的键。
    pub fn apply<T>(&mut self, p: &Settings, initial: bool, commit: impl FnOnce() -> Result<T>) -> Result<T> {
        let (wanted, mut errors) = p.bindings();
        let mut next = HashMap::new();
        let mut reserved = Vec::new();
        for (key, cmd) in wanted {
            let id = if let Some((id, _)) = self.bindings.get(&key) {
                *id
            } else {
                if next.len() >= 0x6000 {
                    bail!("快捷键数量超出限制")
                }
                loop {
                    self.next = if self.next >= 0xafff { 0x3101 } else { self.next + 1 };
                    if self.lookup(self.next).is_none() && !reserved.contains(&self.next) {
                        break;
                    }
                }
                if let Err(e) = register(self.owner, self.next, key) {
                    errors.push(format!("{}　{e}", cmd.label()));
                    continue;
                }
                reserved.push(self.next);
                self.next
            };
            next.insert(key, (id, cmd));
        }
        let message = errors.join("  ");
        let result =
            if !message.is_empty() && !initial { Err(anyhow::anyhow!("{message}")) } else { commit() };
        if result.is_err() {
            for id in reserved {
                unsafe {
                    UnregisterHotKey(self.owner, id);
                }
            }
            return result;
        }
        for (key, (id, _)) in &self.bindings {
            if !next.contains_key(key) && self.delegated != Some(*key) {
                unsafe {
                    UnregisterHotKey(self.owner, *id);
                }
            }
        }
        self.warning = message;
        self.bindings = next;
        result
    }
    pub fn delegate(&mut self, key: Key) -> Result<()> {
        ensure!(
            self.shot().is_some_and(|p| p.0 == key) && self.delegated.is_none(),
            "截图快捷键已变化，请重新开启。"
        );
        ensure!(unsafe { UnregisterHotKey(self.owner, self.bindings[&key].0) } != 0, "截图快捷键交接失败。");
        self.delegated = Some(key);
        Ok(())
    }
    pub fn restore(&mut self) -> Result<()> {
        if let Some(key) = self.delegated.take() {
            if let Some((id, _)) = self.bindings.get(&key) {
                if let Err(e) = register(self.owner, *id, key) {
                    self.bindings.remove(&key);
                    self.warning = e.to_string();
                    return Err(e);
                }
            }
        }
        Ok(())
    }
}
impl Drop for Registry {
    fn drop(&mut self) {
        for (key, (id, _)) in &self.bindings {
            if self.delegated != Some(*key) {
                unsafe {
                    UnregisterHotKey(self.owner, *id);
                }
            }
        }
    }
}
