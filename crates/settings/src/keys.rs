use std::fmt;
use windows_sys::Win32::UI::Input::KeyboardAndMouse::*;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Hash)]
pub struct Key {
    pub mods: u32,
    pub vk: u32,
}

const KEYS: &[(u32, &str)] = &[
    (0x21, "PageUp"),
    (0x22, "PageDown"),
    (0x2d, "Insert"),
    (0x24, "Home"),
    (0x23, "End"),
    (0x20, "Space"),
    (0x25, "Left"),
    (0x26, "Up"),
    (0x27, "Right"),
    (0x28, "Down"),
    (0x2c, "PrintScreen"),
    (0x6a, "Multiply"),
    (0x6b, "Add"),
    (0x6c, "Separator"),
    (0x6d, "Subtract"),
    (0x6e, "Decimal"),
    (0x6f, "Divide"),
    (0xbd, "OemMinus"),
    (0xbb, "Oemplus"),
    (0xbc, "Oemcomma"),
    (0xbe, "OemPeriod"),
    (0xbf, "OemQuestion"),
    (0xdb, "OemOpenBrackets"),
    (0xdd, "OemCloseBrackets"),
    (0xba, "OemSemicolon"),
    (0xde, "OemQuotes"),
    (0xdc, "OemPipe"),
    (0xc0, "Oemtilde"),
    (0x21, "Prior"),
    (0x22, "Next"),
    (0x2c, "Snapshot"),
    (0xba, "Oem1"),
    (0xbf, "Oem2"),
    (0xc0, "Oem3"),
    (0xdb, "Oem4"),
    (0xdc, "Oem5"),
    (0xdd, "Oem6"),
    (0xde, "Oem7"),
];

fn vk_name(v: u32) -> Option<String> {
    match v {
        0x30..=0x39 | 0x41..=0x5a => Some((v as u8 as char).to_string()),
        0x60..=0x69 => Some(format!("NumPad{}", v - 0x60)),
        0x70..=0x87 => Some(format!("F{}", v - 0x6f)),
        _ => KEYS.iter().find(|e| e.0 == v).map(|e| e.1.to_owned()),
    }
}
fn vk_code(key: &str) -> Option<u32> {
    let upper = key.to_ascii_uppercase();
    match upper.as_bytes() {
        [v @ (b'0'..=b'9' | b'A'..=b'Z')] | [b'D', v @ b'0'..=b'9'] => Some(*v as u32),
        [b'F', ..] => upper[1..].parse::<u32>().ok().filter(|v| (1..=24).contains(v)).map(|v| v + 0x6f),
        [b'N', b'U', b'M', b'P', b'A', b'D', v @ b'0'..=b'9'] => Some((*v - b'0') as u32 + 0x60),
        _ => KEYS
            .iter()
            .find(|e| e.1.eq_ignore_ascii_case(key))
            .map(|e| e.0)
            .or_else(|| key.parse::<u32>().ok().filter(|v| vk_name(*v).is_some())),
    }
}
pub fn down(v: u16) -> bool {
    unsafe { GetKeyState(v as i32) < 0 }
}
pub fn modifiers() -> u32 {
    let mut mods = 0;
    if down(VK_CONTROL) {
        mods |= MOD_CONTROL
    }
    if down(VK_SHIFT) {
        mods |= MOD_SHIFT
    }
    if down(VK_MENU) {
        mods |= MOD_ALT
    }
    if down(VK_LWIN) || down(VK_RWIN) {
        mods |= MOD_WIN
    }
    mods
}
impl Key {
    pub fn pressed(vk: u32) -> Self {
        Self { mods: modifiers(), vk }
    }
    pub fn valid(self, selection: bool) -> bool {
        if self.mods & !15 != 0 || vk_name(self.vk).is_none() {
            return false;
        }
        if selection {
            self.mods & MOD_WIN == 0
                && !matches!((self.mods, self.vk), (MOD_CONTROL, 0x43 | 0x53 | 0x5a) | (MOD_ALT, 0x73 | 0x20))
        } else {
            self.mods != 0 || matches!(self.vk, 0x70..=0x87 | 0x2c)
        }
    }
    pub fn parse(value: &str, selection: bool) -> Option<Self> {
        if value.trim().is_empty() {
            return Some(Self::default());
        }
        let mut iter = value.split('+').map(str::trim);
        let vk = vk_code(iter.next_back()?)?;
        let mut mods = 0u32;
        for part in iter {
            let flag = match part.to_ascii_lowercase().as_str() {
                "ctrl" | "control" => MOD_CONTROL,
                "alt" => MOD_ALT,
                "shift" => MOD_SHIFT,
                "windows" | "win" => MOD_WIN,
                _ => return None,
            };
            if mods & flag != 0 {
                return None;
            }
            mods |= flag;
        }
        let result = Self { mods, vk };
        result.valid(selection).then_some(result)
    }
    pub fn canonical(value: &str) -> String {
        Self::parse(value, false).map(|k| k.to_string()).unwrap_or_else(|| value.trim().into())
    }
}
impl fmt::Display for Key {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        if self.vk == 0 {
            return Ok(());
        }
        for (m, name) in [(MOD_CONTROL, "Ctrl"), (MOD_ALT, "Alt"), (MOD_SHIFT, "Shift"), (MOD_WIN, "Win")] {
            if self.mods & m != 0 {
                write!(f, "{name}+")?;
            }
        }
        write!(f, "{}", vk_name(self.vk).unwrap_or_default())
    }
}

#[derive(Debug, Clone, Copy, Eq, PartialEq, Hash)]
pub enum Command {
    Capture(Option<usize>),
    Archive(usize),
    History(usize),
    Record,
    Pause,
    Search,
}
impl Command {
    pub fn label(self) -> &'static str {
        match self {
            Self::Capture(_) => "截图",
            Self::Archive(_) => "截图并保存",
            Self::History(_) => "历史图片组",
            Self::Record => "录屏 / 开始 / 停止",
            Self::Pause => "暂停 / 继续",
            Self::Search => "文件搜索",
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn shortcuts() {
        assert_eq!(Key::canonical("ALT + CONTROL + 1"), "Ctrl+Alt+1");
        for e in ["", "F24", "PrintScreen", "Win+A", "Ctrl+Shift+NumPad3", "Shift+PageUp"] {
            assert_eq!(Key::parse(e, false).unwrap().to_string(), e)
        }
        for e in ["Ctrl+Ctrl+A", "C", "Ctrl", "F25"] {
            assert!(Key::parse(e, false).is_none())
        }
        assert!(Key::parse("C", true).is_some());
        for e in ["Ctrl+S", "Ctrl+Z", "Ctrl+C", "Win+C", "Alt+Space", "Alt+F4"] {
            assert!(Key::parse(e, true).is_none())
        }
    }
}
