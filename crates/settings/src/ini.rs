use super::*;
use anyhow::{bail, ensure, Context, Result};
use platform::storage::Pending;
use std::{
    fs,
    io::{self, Write},
    path::PathBuf,
    ptr,
};
use windows_sys::Win32::Globalization::*;

const TEMPLATE: &[u8] = include_bytes!("../../../assets/config.ini");
const G: &str = "General";
const S: &str = "Screenshot";
const R: &str = "Recording";
const F: &str = "FileSearch";
type Entries = std::collections::BTreeMap<(&'static str, &'static str), String>;

#[derive(Debug)]
enum Encoding {
    Utf8(bool),
    Unicode(bool),
    Ansi,
}
impl Encoding {
    fn decode(b: &[u8]) -> Result<(Self, String)> {
        for (mark, be) in [([0xff, 0xfe], false), ([0xfe, 0xff], true)] {
            if let Some(rest) = b.strip_prefix(&mark) {
                ensure!(rest.len() % 2 == 0, "配置文件编码不完整");
                let utf16 =
                    rest.as_chunks::<2>()
                        .0
                        .iter()
                        .map(|v| {
                            if be {
                                u16::from_be_bytes([v[0], v[1]])
                            } else {
                                u16::from_le_bytes([v[0], v[1]])
                            }
                        })
                        .collect::<Vec<_>>();
                return Ok((Self::Unicode(be), String::from_utf16(&utf16)?));
            }
        }
        if let Some(rest) = b.strip_prefix(&[239, 187, 191]) {
            return Ok((Self::Utf8(true), String::from_utf8(rest.into())?));
        }
        if let Ok(s) = std::str::from_utf8(b) {
            return Ok((Self::Utf8(false), s.into()));
        }
        unsafe {
            let len = i32::try_from(b.len())?;
            let n = MultiByteToWideChar(CP_ACP, MB_ERR_INVALID_CHARS, b.as_ptr(), len, ptr::null_mut(), 0);
            ensure!(n > 0, "无法识别配置文件的编码");
            let mut buf = vec![0; n as usize];
            ensure!(
                MultiByteToWideChar(CP_ACP, MB_ERR_INVALID_CHARS, b.as_ptr(), len, buf.as_mut_ptr(), n) == n,
                "配置文件解码失败"
            );
            Ok((Self::Ansi, String::from_utf16(&buf)?))
        }
    }
    fn encode(&self, s: &str) -> Result<Vec<u8>> {
        match self {
            Self::Utf8(bom) => {
                let mut v = if *bom { vec![239, 187, 191] } else { vec![] };
                v.extend_from_slice(s.as_bytes());
                Ok(v)
            }
            Self::Unicode(be) => Ok(std::iter::once(0xfeff)
                .chain(s.encode_utf16())
                .flat_map(|u| if *be { u.to_be_bytes() } else { u.to_le_bytes() })
                .collect()),
            Self::Ansi => unsafe {
                let input = s.encode_utf16().collect::<Vec<_>>();
                let n = i32::try_from(input.len())?;
                let mut lost = 0;
                let len = WideCharToMultiByte(
                    CP_ACP,
                    WC_NO_BEST_FIT_CHARS,
                    input.as_ptr(),
                    n,
                    ptr::null_mut(),
                    0,
                    ptr::null(),
                    &mut lost,
                );
                ensure!(len > 0 && lost == 0, "当前配置编码无法保存这些字符");
                let mut buf = vec![0; len as usize];
                ensure!(
                    WideCharToMultiByte(
                        CP_ACP,
                        WC_NO_BEST_FIT_CHARS,
                        input.as_ptr(),
                        n,
                        buf.as_mut_ptr(),
                        len,
                        ptr::null(),
                        &mut lost
                    ) == len
                        && lost == 0,
                    "配置编码失败"
                );
                Ok(buf)
            },
        }
    }
}

struct Ini {
    lines: Vec<String>,
    newline: &'static str,
    encoding: Encoding,
}
impl Ini {
    fn from_bytes(b: &[u8]) -> Result<Self> {
        let (encoding, s) = Encoding::decode(b)?;
        let newline = if s.contains("\r\n") || s.is_empty() { "\r\n" } else { "\n" };
        let lines = s.replace("\r\n", "\n").split('\n').map(str::to_owned).collect();
        Ok(Self { lines, newline, encoding })
    }
    fn locate(&self, section: &str, key: &str) -> (usize, bool, bool) {
        let mut inside = false;
        for (i, line) in self.lines.iter().enumerate() {
            let l = line.trim();
            if let Some(s) = l.strip_prefix('[').and_then(|s| s.strip_suffix(']')) {
                if inside {
                    return (i, true, false);
                }
                inside = s.trim().eq_ignore_ascii_case(section);
            } else if inside && l.split_once('=').is_some_and(|(k, _)| k.trim().eq_ignore_ascii_case(key)) {
                return (i, true, true);
            }
        }
        (self.lines.len() - usize::from(self.lines.last().is_some_and(String::is_empty)), inside, false)
    }
    fn get<'a>(&'a self, section: &str, key: &str, default: &'a str) -> &'a str {
        let (i, _, found) = self.locate(section, key);
        if found {
            self.lines[i].split_once('=').unwrap().1.trim()
        } else {
            default
        }
    }
    fn set(&mut self, section: &str, key: &str, value: &str) -> Result<()> {
        ensure!(!value.contains(['\r', '\n', '\0']), "设置值不能包含换行或空字符。");
        let (mut i, inside, found) = self.locate(section, key);
        if found {
            let end = self.lines[i].find('=').unwrap() + 1;
            self.lines[i].truncate(end);
            self.lines[i].push_str(value);
        } else {
            if !inside {
                self.lines.insert(i, format!("[{section}]"));
                i += 1
            }
            self.lines.insert(i, format!("{key}={value}"));
        }
        Ok(())
    }
    fn bytes(&self) -> Result<Vec<u8>> {
        self.encoding.encode(&self.lines.join(self.newline))
    }
    fn read(&self) -> Settings {
        let flag = |s, k, default| self.get(s, k, "").to_ascii_lowercase().parse().unwrap_or(default);
        let number = |k, d, min, max| {
            self.get(S, k, "").parse::<i32>().ok().filter(|x| *x >= min && *x <= max).unwrap_or(d)
        };
        let hotkey = |s, k, default| Key::canonical(self.get(s, k, default));
        let mut presets = vec![Preset {
            auto_save_key: hotkey(S, "AutoSaveHotKey", ""),
            folder: self.get(S, "Folder", "").into(),
            name: self.get(S, "PresetName", "").into(),
            history_key: hotkey(S, "HistoryHotKey", ""),
            grouping: Grouping::parse(self.get(S, "FolderGrouping", "")),
        }];
        if let Ok(additional) =
            serde_json::from_str::<Vec<serde_json::Value>>(self.get(S, "AdditionalPresets", ""))
        {
            for value in additional {
                if let Ok(mut p) = serde_json::from_value::<Preset>(value) {
                    p.normalize();
                    presets.push(p)
                }
            }
        }
        let last = serde_json::from_str::<HistorySelection>(self.get(S, "LastHistoryPreset", ""))
            .ok()
            .filter(|p| !p.folder.is_empty() && !p.auto_save_key.is_empty());
        let font = self
            .get(G, "UiFontSize", "")
            .parse::<i32>()
            .ok()
            .filter(|v| matches!(v, 13 | 14 | 16 | 18))
            .unwrap_or(14);
        let fps = self
            .get(R, "FrameRate", "")
            .parse::<u32>()
            .ok()
            .filter(|v| matches!(v, 15 | 30 | 60))
            .unwrap_or(30);
        let ink = self
            .get(S, "InkColor", "")
            .strip_prefix('#')
            .filter(|s| s.len() == 6)
            .and_then(|v| u32::from_str_radix(v, 16).ok())
            .unwrap_or(0xf93b3a);
        let color_key = Key::parse(self.get(S, "CopyColorKey", "C"), true)
            .map(|k| k.to_string())
            .unwrap_or_else(|| "C".into());
        let default_folder = platform::videos();
        // 无配置的新副本使用模板。已有旧配置缺少搜索键时留空，不抢占系统按键。
        Settings {
            font,
            hotkeys: flag(G, "EnableHotKey", true),
            auto_elevate: flag(G, "AutoElevateScreenshotHotKey", false),
            screenshot: flag(G, "EnableScreenShot", true),
            search: flag(F, "Enabled", true),
            auto_run: flag(G, "AutoRun", false),
            run_tip: flag(G, "RunTip", true),
            check_updates: flag(G, "CheckForUpdates", true),
            tray_shot: flag(G, "TrayClickScreenshot", false),
            hide_moying: flag(S, "HideMoying", true),
            loupe: flag(S, "ShowPixelLoupe", true),
            double_click: flag(S, "DoubleClickToFinish", true),
            pin_zoom: flag(S, "PinnedZoomEnabled", false),
            zoom_step: number("ZoomStepPercent", 8, 1, 30),
            shot_key: hotkey(G, "HotKey", "Ctrl+Alt+A"),
            record_key: hotkey(R, "HotKey", "Ctrl+Alt+S"),
            pause_key: hotkey(R, "PauseHotKey", "Ctrl+Alt+P"),
            search_key: hotkey(F, "HotKey", ""),
            color_key,
            presets,
            last,
            layout: HistoryLayout::parse(self.get(S, "HistoryLayout", "")),
            time: TimeDisplay::parse(self.get(S, "HistoryTime", "")),
            style: Style {
                shape: number("ShapeWidth", 5, 1, 32),
                stroke: number("StrokeWidth", 2, 1, 32),
                text_size: number("TextSize", 18, 12, 96),
                ink,
                radius: number("CornerRadius", 0, 0, 48),
                shadow: flag(S, "Shadow", false),
                mosaic: Mosaic::parse(self.get(S, "MosaicMode", "")),
                mosaic_style: MosaicStyle::parse(self.get(S, "MosaicStyle", "")),
                brush: number("MosaicBrushSize", 24, 1, 128),
                numbers: Numbers::parse(self.get(S, "NumberStyle", "")),
                watermark: Watermark {
                    font_size: number("WatermarkFontSize", 0, 12, 96),
                    density: number("WatermarkDensity", 3, 1, 5),
                    angle: number("WatermarkAngle", -23, -90, 90),
                    transparency: number("WatermarkTransparency", 68, 0, 100),
                },
            },
            recording: Recording {
                folder: self.get(R, "Folder", &default_folder.to_string_lossy()).into(),
                fps,
                rate: FrameRate::parse(self.get(R, "WindowFrameRateMode", "")),
                speaker: flag(R, "SystemSound", true),
                mic: flag(R, "Microphone", false),
                cursor: flag(R, "Cursor", true),
                clicks: flag(R, "ClickHighlight", false),
                auto_copy: flag(R, "AutoCopyVideo", false),
                hide_after_copy: flag(R, "HideToolbarAfterCopy", false),
            },
        }
    }
}
pub(crate) fn defaults() -> Settings {
    Ini::from_bytes(TEMPLATE).expect("默认配置编码").read()
}

fn values(p: &Settings) -> Result<Entries> {
    let mut entries = Entries::new();
    macro_rules! group { ($s:ident,$($key:literal=>$value:expr),+ $(,)?)=>{$(entries.insert(($s,$key),($value).to_string());)+}; }
    let a = p.presets.first().context("至少保留一个图片组位置")?;
    let v = &p.recording;
    let t = &p.style;
    group!(G,"UiFontSize"=>p.font, "EnableHotKey"=>p.hotkeys,"AutoElevateScreenshotHotKey"=>p.auto_elevate,
        "EnableScreenShot"=>p.screenshot,"HotKey"=>p.shot_key,"AutoRun"=>p.auto_run,"RunTip"=>p.run_tip,
        "CheckForUpdates"=>p.check_updates,"TrayClickScreenshot"=>p.tray_shot);
    group!(F,"HotKey"=>p.search_key,"Enabled"=>p.search);
    group!(R,"HotKey"=>p.record_key,"PauseHotKey"=>p.pause_key,"Folder"=>v.folder,"FrameRate"=>v.fps,
        "WindowFrameRateMode"=>v.rate.code(),"SystemSound"=>v.speaker,"Microphone"=>v.mic,"Cursor"=>v.cursor,"ClickHighlight"=>v.clicks,
        "AutoCopyVideo"=>v.auto_copy,"HideToolbarAfterCopy"=>v.hide_after_copy);
    group!(S,"AutoSaveHotKey"=>a.auto_save_key,"Folder"=>a.folder,"FolderGrouping"=>a.grouping.name(),"HistoryHotKey"=>a.history_key,"PresetName"=>a.name,
        "AdditionalPresets"=>serde_json::to_string(&p.presets[1..])?,"LastHistoryPreset"=>p.last.as_ref().map(serde_json::to_string).transpose()?.unwrap_or_default(),
        "HistoryLayout"=>p.layout.name(),"HistoryTime"=>p.time.name(),"PinnedZoomEnabled"=>p.pin_zoom,"ZoomStepPercent"=>p.zoom_step,
        "CopyColorKey"=>p.color_key,"ShowPixelLoupe"=>p.loupe,"HideMoying"=>p.hide_moying,"DoubleClickToFinish"=>p.double_click,
        "ShapeWidth"=>t.shape,"StrokeWidth"=>t.stroke,"MosaicMode"=>t.mosaic.code(),"MosaicStyle"=>t.mosaic_style.code(),"MosaicBrushSize"=>t.brush,
        "NumberStyle"=>t.numbers.code(),"TextSize"=>t.text_size,"InkColor"=>format!("#{:06X}",t.ink&0xffffff),
        "CornerRadius"=>t.radius,"Shadow"=>t.shadow,"WatermarkFontSize"=>t.watermark.font_size,"WatermarkDensity"=>t.watermark.density,
        "WatermarkAngle"=>t.watermark.angle,"WatermarkTransparency"=>t.watermark.transparency);
    Ok(entries)
}
#[derive(Clone)]
pub struct ConfigFile(pub PathBuf);
fn load(path: &Path) -> Result<Option<Vec<u8>>> {
    match fs::read(path) {
        Ok(data) => Ok(Some(data)),
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(None),
        Err(e) => Err(e.into()),
    }
}
impl ConfigFile {
    pub fn read(&self) -> Result<Settings> {
        Ok(Ini::from_bytes(load(&self.0)?.as_deref().unwrap_or(TEMPLATE))?.read())
    }
    pub fn prepare(&self, before: &Settings, edited: &Settings) -> Result<Change> {
        let original = load(&self.0)?;
        let mut doc = Ini::from_bytes(original.as_deref().unwrap_or(TEMPLATE))?;
        let current = doc.read();
        let changed = edited.presets != before.presets;
        if changed && current.presets != before.presets && current.presets != edited.presets {
            bail!("截图与历史设置刚被修改，请重新打开通用设置。")
        }
        let old = values(before)?;
        let now = values(&current)?;
        let mut dirty = false;
        for (k, v) in values(edited)? {
            if v == old[&k] {
                continue;
            }
            if now[&k] != old[&k] && now[&k] != v {
                bail!("此设置刚被修改，请重新打开通用设置。")
            }
            doc.set(k.0, k.1, &v)?;
            dirty = true;
        }
        // 历史窗口可能在草稿打开后切组。只移除已经不存在的选择。
        if changed && doc.read().last.is_some_and(|s| s.find(&edited.presets).is_none()) {
            doc.set(S, "LastHistoryPreset", "")?;
            dirty = true;
        }
        Ok(Change {
            path: self.0.clone(),
            next: doc.read(),
            original,
            bytes: if dirty { Some(doc.bytes()?) } else { None },
        })
    }
    pub fn save(&self, before: &Settings, next: &Settings) -> Result<Settings> {
        self.prepare(before, next)?.commit()
    }
}
pub struct Change {
    path: PathBuf,
    pub next: Settings,
    original: Option<Vec<u8>>,
    bytes: Option<Vec<u8>>,
}
impl Change {
    pub fn commit(self) -> Result<Settings> {
        if let Some(data) = self.bytes {
            let dir = self.path.parent().context("配置目录无效")?;
            let pending = Pending::create(dir, |f| Ok(f.write_all(&data)?))?;
            ensure!(load(&self.path)? == self.original, "配置文件已变化，请重新打开设置。");
            pending.replace(&self.path, true)?;
        }
        Ok(self.next)
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn new_and_upgrade_defaults() {
        let d = Settings::default();
        assert!(!d.hotkeys && d.search && d.loupe && d.double_click && !d.pin_zoom);
        assert_eq!(d.search_key, "Ctrl+Alt+F");
        let old = Ini::from_bytes(b"[General]\nHotKey=F3\n").unwrap().read();
        assert!(old.hotkeys && old.search_key.is_empty() && old.shot_key == "F3");
        assert_eq!(d.style, Style::default());
        let old = Ini::from_bytes(b"[Screenshot]\nMosaicMode=1\nMosaicBrushSize=48\n").unwrap().read();
        assert_eq!(old.style.mosaic, Mosaic::Rectangle);
        assert_eq!(old.style.brush, 48);
        assert_eq!(old.style.mosaic_style, MosaicStyle::WarmQuiet);
        assert_eq!(MosaicStyle::ALL, &[MosaicStyle::WarmQuiet, MosaicStyle::Mist, MosaicStyle::Ice]);
        for old_code in ["1", "2", "5", "6", "unknown"] {
            assert_eq!(MosaicStyle::parse(old_code), MosaicStyle::WarmQuiet);
        }
        assert_eq!(MosaicStyle::parse("3"), MosaicStyle::Mist);
        assert_eq!(MosaicStyle::parse("4"), MosaicStyle::Ice);
        for &style in MosaicStyle::ALL {
            let mut p = old.clone();
            p.style.mosaic_style = style;
            let code = &values(&p).unwrap()[&(S, "MosaicStyle")];
            let raw = format!("[Screenshot]\nMosaicStyle={code}\n");
            assert_eq!(Ini::from_bytes(raw.as_bytes()).unwrap().read().style.mosaic_style, style);
        }
    }
    #[test]
    fn preset_defaults_and_explicit_nulls() {
        let p=Ini::from_bytes(br#"[Screenshot]
AdditionalPresets=[{"Folder":"D:\\a","Name":null},{"AutoSaveKey":null,"Folder":"ignored"},{"HistoryKey":null},{"Folder":null},{"Name":" default "}]
"#).unwrap().read();
        assert_eq!(p.presets.len(), 3);
        assert_eq!(p.presets[1].display(1), "a");
        assert_eq!(p.presets[2].name, "default");
    }
    #[test]
    fn round_trip_encoding_and_conflict() {
        for enc in
            [Encoding::Utf8(true), Encoding::Utf8(false), Encoding::Unicode(true), Encoding::Unicode(false)]
        {
            let dir = platform::storage::temporary(&std::env::temp_dir(), "settings");
            fs::create_dir(&dir).unwrap();
            let cfg = ConfigFile(dir.join("config.ini"));
            let original =
                ";批注\n[General]\nEnableHotKey=false\nUnmanaged=yes\n[Screenshot]\nAdditionalPresets=bad\n";
            let data = enc.encode(original).unwrap();
            fs::write(&cfg.0, &data).unwrap();
            let before = cfg.read().unwrap();
            assert!(before.check_updates);
            let mut a = before.clone();
            a.check_updates = false;
            a.font = 16;
            let change = cfg.prepare(&before, &a).unwrap();
            fs::write(&cfg.0, enc.encode(&original.replace("=yes", "=changed")).unwrap()).unwrap();
            assert!(change.commit().is_err());
            let saved = cfg.save(&before, &a).unwrap();
            let now = fs::read(&cfg.0).unwrap();
            let (_, s) = Encoding::decode(&now).unwrap();
            assert!(
                s.contains(";批注\n")
                    && s.contains("Unmanaged=changed\n")
                    && s.contains("AdditionalPresets=bad\n")
            );
            assert_eq!(enc.encode(&s).unwrap(), now);
            assert_eq!(saved.font, 16);
            assert!(!cfg.read().unwrap().check_updates);
            a.font = 18;
            assert!(cfg.save(&before, &a).is_err());
            a.font = 14;
            a.pin_zoom = true;
            assert_eq!(cfg.save(&before, &a).unwrap().font, 16);
            assert!(dir.join("config.ini.bak").exists());
            fs::remove_dir_all(dir).unwrap();
        }
    }
    #[test]
    fn history_and_shared_key() {
        let mut p = Settings { hotkeys: true, ..Default::default() };
        let folder = std::env::temp_dir().to_string_lossy().into_owned();
        p.presets = vec![
            Preset {
                auto_save_key: p.shot_key.clone(),
                history_key: "F8".into(),
                folder: folder.clone(),
                ..Default::default()
            },
            Preset {
                auto_save_key: "F2".into(),
                history_key: "F9".into(),
                folder,
                grouping: Grouping::Month,
                ..Default::default()
            },
        ];
        let (bindings, errors) = p.bindings();
        assert!(errors.is_empty());
        assert_eq!(bindings[0].1, Command::Capture(Some(0)));
        p.last = Some(HistorySelection::new(&p.presets[1], "F8"));
        assert_eq!(p.history_index(0, "F8", &[0, 1]), 1);
        assert_eq!(p.history_index(0, "F9", &[0, 1]), 0);
        assert!(values(&p).unwrap()[&(S, "AdditionalPresets")].contains("\"Grouping\":3"));
        p.presets[1].auto_save_key = p.shot_key.clone();
        assert!(!p.bindings().1.is_empty());
    }
}
