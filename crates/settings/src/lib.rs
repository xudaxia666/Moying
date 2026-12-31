//! 2.0 直接使用原有 INI 文档。新增字段、预设与引擎配置均保持既定编码和默认值。
mod ini;
pub mod keys;
pub use ini::{Change, ConfigFile};
pub use keys::{Command, Key};
use serde::{Deserialize, Serialize};
use std::{collections::HashMap, path::Path};

macro_rules! coded {
    ($name:ident: $first:ident=$def:literal, $($var:ident=$n:literal),+) => {
        #[derive(Debug,Clone,Copy,Default,PartialEq,Eq)]
        #[repr(i32)]
        pub enum $name {#[default]$first=$def,$($var=$n),+}
        impl $name {
            pub const ALL:&'static [Self]=&[Self::$first,$(Self::$var),+];
            pub fn code(self)->i32{self as i32}
            pub fn name(self)->&'static str{match self{Self::$first=>stringify!($first),$(Self::$var=>stringify!($var)),+}}
            pub fn parse(value:&str)->Self{
                Self::ALL.iter().copied().find(|x| x.name().eq_ignore_ascii_case(value)||value.parse().ok()==Some(x.code())).unwrap_or_default()
            }
        }
    }
}
coded!(Grouping: Day=0,CompactDay=1,ChineseDay=2,Month=3,Year=4,Direct=5);
coded!(HistoryLayout: Vertical=0,Horizontal=1);
coded!(TimeDisplay: PastDays=0,Always=1,OnHover=2);
coded!(FrameRate: Auto=0,Fixed=1,Variable=2);
coded!(Mosaic: Brush=0,Rectangle=1);
// 样式独立于笔刷 / 框选。保留试用版编码，已移除的样式与缺省值都回到近无感暖灰。
coded!(MosaicStyle: WarmQuiet=0,Mist=3,Ice=4);
coded!(Numbers: Decimal=0,Alphabetic=1);
impl Serialize for Grouping {
    fn serialize<S: serde::Serializer>(&self, s: S) -> Result<S::Ok, S::Error> {
        s.serialize_i32(self.code())
    }
}
impl<'de> Deserialize<'de> for Grouping {
    fn deserialize<D: serde::Deserializer<'de>>(d: D) -> Result<Self, D::Error> {
        let v = serde_json::Value::deserialize(d)?;
        Ok(Self::parse(&v.as_str().map(String::from).unwrap_or_else(|| v.to_string())))
    }
}
fn preset_name<'de, D: serde::Deserializer<'de>>(d: D) -> Result<String, D::Error> {
    Ok(Option::<String>::deserialize(d)?.unwrap_or_default())
}
#[derive(Debug, Clone, Default, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct Preset {
    pub auto_save_key: String,
    pub folder: String,
    #[serde(default)]
    pub grouping: Grouping,
    #[serde(default)]
    pub history_key: String,
    #[serde(default, deserialize_with = "preset_name")]
    pub name: String,
}
impl Preset {
    pub fn empty(&self) -> bool {
        self.auto_save_key.is_empty()
            && self.history_key.is_empty()
            && self.folder.is_empty()
            && self.name.is_empty()
    }
    pub fn normalize(&mut self) {
        self.auto_save_key = Key::canonical(&self.auto_save_key);
        self.history_key = Key::canonical(&self.history_key);
        self.folder = self.folder.trim().to_owned();
        self.name = self.name.trim().to_owned();
    }
    pub fn issue(&self) -> Option<&'static str> {
        if self.empty() {
            None
        } else if self.auto_save_key.is_empty() || self.folder.is_empty() {
            Some("请同时设置「截图并保存」快捷键和截图目录。")
        } else if !Path::new(&self.folder).is_absolute() || !Path::new(&self.folder).is_dir() {
            Some("请选择可访问的截图目录，或清除截图存储设置。")
        } else {
            None
        }
    }
    pub fn display(&self, index: usize) -> String {
        if !self.name.trim().is_empty() {
            return self.name.clone();
        }
        if self.folder.is_empty() {
            return format!("预设 {}", index + 1);
        }
        Path::new(&self.folder)
            .file_name()
            .map_or_else(|| self.folder.clone(), |s| s.to_string_lossy().into())
    }
}
#[derive(Clone, Debug, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "PascalCase")]
pub struct HistorySelection {
    pub folder: String,
    pub auto_save_key: String,
    pub entry_key: String,
}
impl HistorySelection {
    pub fn new(p: &Preset, entry: &str) -> Self {
        Self { folder: p.folder.clone(), auto_save_key: p.auto_save_key.clone(), entry_key: entry.to_owned() }
    }
    pub fn find(&self, presets: &[Preset]) -> Option<usize> {
        let mut candidates =
            presets.iter().enumerate().filter(|(_, p)| p.folder.to_uppercase() == self.folder.to_uppercase());
        let (i, _) = candidates.next()?;
        if candidates.next().is_none() {
            return Some(i);
        }
        presets.iter().position(|p| {
            p.folder.to_uppercase() == self.folder.to_uppercase() && p.auto_save_key == self.auto_save_key
        })
    }
}
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Watermark {
    pub font_size: i32,
    pub density: i32,
    pub angle: i32,
    pub transparency: i32,
}
impl Default for Watermark {
    fn default() -> Self {
        Self { font_size: 0, density: 3, angle: -23, transparency: 68 }
    }
}
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Style {
    pub shape: i32,
    pub stroke: i32,
    pub text_size: i32,
    pub ink: u32,
    pub radius: i32,
    pub shadow: bool,
    pub mosaic: Mosaic,
    pub mosaic_style: MosaicStyle,
    pub brush: i32,
    pub numbers: Numbers,
    pub watermark: Watermark,
}
impl Default for Style {
    fn default() -> Self {
        Self {
            shape: 5,
            stroke: 2,
            text_size: 18,
            ink: 0xf93b3a,
            radius: 0,
            shadow: false,
            mosaic: Mosaic::Brush,
            mosaic_style: MosaicStyle::default(),
            brush: 24,
            numbers: Numbers::Decimal,
            watermark: Watermark::default(),
        }
    }
}
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Recording {
    pub folder: String,
    pub fps: u32,
    pub rate: FrameRate,
    pub speaker: bool,
    pub mic: bool,
    pub cursor: bool,
    pub clicks: bool,
    pub auto_copy: bool,
    pub hide_after_copy: bool,
}
impl Recording {
    pub fn fixed(&self, window: bool) -> bool {
        !window
            || match self.rate {
                FrameRate::Fixed => true,
                FrameRate::Variable => false,
                FrameRate::Auto => self.speaker || self.mic,
            }
    }
}
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Settings {
    pub font: i32,
    pub hotkeys: bool,
    pub auto_elevate: bool,
    pub screenshot: bool,
    pub search: bool,
    pub auto_run: bool,
    pub run_tip: bool,
    pub check_updates: bool,
    pub tray_shot: bool,
    pub hide_moying: bool,
    pub loupe: bool,
    pub double_click: bool,
    pub pin_zoom: bool,
    pub zoom_step: i32,
    pub shot_key: String,
    pub record_key: String,
    pub pause_key: String,
    pub search_key: String,
    pub color_key: String,
    pub presets: Vec<Preset>,
    pub last: Option<HistorySelection>,
    pub layout: HistoryLayout,
    pub time: TimeDisplay,
    pub style: Style,
    pub recording: Recording,
}
impl Default for Settings {
    fn default() -> Self {
        ini::defaults()
    }
}
impl Settings {
    pub fn valid_presets(&self) -> Vec<usize> {
        self.presets
            .iter()
            .enumerate()
            .filter(|(_, p)| !p.empty() && p.issue().is_none())
            .map(|e| e.0)
            .collect()
    }
    /// 从首页选组或同一历史键再次唤起时才恢复上次选择；独立键仍直达绑定组。
    pub fn history_index(&self, bound: usize, entry_key: &str, valid: &[usize]) -> usize {
        if !entry_key.is_empty() {
            if let Some(last) = &self.last {
                if last.entry_key.is_empty()
                    || last.entry_key == entry_key
                    || !valid.iter().any(|&i| self.presets[i].history_key == last.entry_key)
                {
                    if let Some(i) = last.find(&self.presets).filter(|i| valid.contains(i)) {
                        return i;
                    }
                }
            }
        }
        bound
    }

    /// 只允许一个预设共用普通截图键。已配置的历史入口不因关闭截图而消失。
    pub fn bindings(&self) -> (Vec<(Key, Command)>, Vec<String>) {
        let mut errors = Vec::new();
        let mut valid = vec![];
        for (i, p) in self.presets.iter().enumerate() {
            if p.empty() {
                continue;
            }
            if let Some(msg) = p.issue() {
                errors.push(format!("预设 {}　{msg}", i + 1))
            } else {
                valid.push(i)
            }
        }
        if !self.hotkeys {
            return (vec![], errors);
        }
        let mut keys = vec![];
        let mut used = HashMap::new();
        let mut bind = |raw: &str, cmd: Command| {
            if raw.is_empty() {
                return;
            }
            let Some(key) = Key::parse(raw, false).filter(|k| k.vk != 0) else {
                errors.push(format!("{} 的组合键 {raw} 无效", cmd.label()));
                return;
            };
            if let Some(label) = used.get(&key) {
                errors.push(format!("{} 与{}的组合键 {key} 重复", cmd.label(), label));
                return;
            }
            used.insert(key, cmd.label());
            keys.push((key, cmd));
        };
        let shared = valid
            .iter()
            .copied()
            .find(|&i| !self.shot_key.is_empty() && self.presets[i].auto_save_key == self.shot_key);
        if self.screenshot {
            bind(&self.shot_key, Command::Capture(shared))
        }
        bind(&self.record_key, Command::Record);
        bind(&self.pause_key, Command::Pause);
        if self.search {
            bind(&self.search_key, Command::Search)
        }
        for i in valid {
            if self.screenshot && Some(i) != shared {
                bind(&self.presets[i].auto_save_key, Command::Archive(i))
            }
            bind(&self.presets[i].history_key, Command::History(i));
        }
        (keys, errors)
    }
}
