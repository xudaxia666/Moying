//! 原生翻译进程。按方向加载模型，二次翻译只复用同一组已经核验的模型。
use crate::{
    http::Request,
    native,
    worker::{self, Cancel, Worker},
};
use anyhow::{bail, ensure, Context, Result};
use platform::storage::{hex, sha256, Pending};
use serde::{Deserialize, Serialize};
use std::{
    collections::{HashMap, HashSet},
    ffi::{c_char, c_void, CStr, CString},
    fs,
    io::Write,
    path::{Path, PathBuf},
    sync::{LazyLock, Mutex, OnceLock},
};

pub const LANGUAGES: [(&str, &str); 11] = [
    ("zh-Hans", "简体中文"),
    ("en", "英语"),
    ("zh-Hant", "繁体中文"),
    ("ja", "日语"),
    ("ko", "韩语"),
    ("fr", "法语"),
    ("de", "德语"),
    ("ru", "俄语"),
    ("es", "西班牙语"),
    ("it", "意大利语"),
    ("pt", "葡萄牙语"),
];
pub fn name(code: &str) -> &'static str {
    LANGUAGES.iter().find(|p| p.0 == code).map_or("", |v| v.1)
}
pub fn suggest(s: &str) -> &'static str {
    let (mut han, mut latin, mut ru) = (0, 0, 0);
    for c in s.chars() {
        match c {
            '\u{3041}'..='\u{30fa}' => return "ja",
            '\u{ac00}'..='\u{d7a3}' => return "ko",
            '\u{400}'..='\u{4ff}' => ru += 1,
            '\u{3400}'..='\u{9fff}' => han += 1,
            'A'..='Z' | 'a'..='z' => latin += 1,
            _ => {}
        }
    }
    if ru > han.max(latin) {
        "ru"
    } else if han * 2 > latin {
        "zh-Hans"
    } else {
        "en"
    }
}
#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Asset {
    kind: String,
    file: String,
    bytes: u64,
    sha256: String,
}
static PACKS: LazyLock<HashMap<String, Vec<Asset>>> = LazyLock::new(|| {
    serde_json::from_str(include_str!("../../../assets/translation-models.json")).expect("翻译清单损坏")
});
static MODEL_IO: Mutex<()> = Mutex::new(());
impl Asset {
    fn path(&self, root: &Path) -> PathBuf {
        root.join(format!("{}.{}", self.sha256, self.file.rsplit_once('.').unwrap().1))
    }
    fn size_ok(&self, path: &Path) -> bool {
        fs::metadata(path).is_ok_and(|v| v.is_file() && v.len() == self.bytes)
    }
    fn valid(&self, path: &Path) -> bool {
        self.size_ok(path) && sha256(path).is_ok_and(|hash| hex(&hash).eq_ignore_ascii_case(&self.sha256))
    }
    fn download(&self, folder: &Path, cancel: &Cancel, mut update: impl FnMut(u64)) -> Result<PathBuf> {
        fs::create_dir_all(folder)?;
        let path = self.path(folder);
        let url = format!(
            "https://firefox-settings-attachments.cdn.mozilla.net/main-workspace/translations-models/{}",
            self.file
        );
        let tmp = Pending::create(folder, |file| {
            Request::get(url).execute(self.bytes, cancel, |chunk| {
                file.write_all(chunk)?;
                update(chunk.len() as u64);
                Ok(())
            })
        })?;
        ensure!(self.valid(tmp.path()), "语言包校验失败，请重新下载。");
        worker::check(cancel)?;
        tmp.replace(&path, false)?;
        Ok(path)
    }
}
pub struct Route {
    packs: Vec<&'static [Asset]>,
    roots: [PathBuf; 2],
}
#[derive(Serialize, Deserialize, PartialEq, Eq)]
struct Pack(Vec<(String, PathBuf)>);
impl Route {
    pub fn new(from: &str, to: &str, models: &Path) -> Result<Self> {
        ensure!(from != to && !name(from).is_empty() && !name(to).is_empty(), "请选择不同的语言。");
        let get = |src: &str, dst: &str| {
            PACKS.get(&format!("{src}_{dst}")).map(|p| p.as_slice()).context("缺少语言模型清单。")
        };
        let packs = if from == "en" || to == "en" {
            vec![get(from, to)?]
        } else {
            vec![get(from, "en")?, get("en", to)?]
        };
        Ok(Self { packs, roots: [platform::exe_dir().join("TranslationModels"), models.into()] })
    }
    pub fn missing(&self) -> u64 {
        let mut seen = HashSet::new();
        self.packs
            .iter()
            .flat_map(|p| p.iter())
            .filter(|a| seen.insert(&a.sha256) && !self.roots.iter().any(|root| a.size_ok(&a.path(root))))
            .map(|a| a.bytes)
            .sum()
    }
    fn resolve(&self, allow: bool, cancel: &Cancel, mut update: impl FnMut(i32)) -> Result<Vec<Pack>> {
        let _guard = MODEL_IO.lock().unwrap_or_else(|e| e.into_inner());
        let total = self.missing().max(1);
        let (mut done, mut last) = (0u64, -1);
        let mut result = vec![];
        for p in &self.packs {
            let mut list = vec![];
            for asset in *p {
                worker::check(cancel)?;
                let path = if let Some(path) =
                    self.roots.iter().map(|root| asset.path(root)).find(|p| asset.valid(p))
                {
                    path
                } else if allow {
                    asset.download(&self.roots[1], cancel, |n| {
                        done += n;
                        let progress = (100 * done / total).min(100) as i32;
                        if last != progress {
                            update(progress);
                            last = progress
                        }
                    })?
                } else {
                    bail!("语言包缺失或已损坏，请点击「下载并翻译」修复。")
                };
                list.push((asset.kind.clone(), path));
            }
            result.push(Pack(list))
        }
        Ok(result)
    }
    pub fn translate(
        &self,
        s: &str,
        allow: bool,
        cancel: &Cancel,
        mut progress: impl FnMut(i32),
    ) -> Result<String> {
        static INSTANCE: OnceLock<Worker> = OnceLock::new();
        let packs = self.resolve(allow, cancel, &mut progress)?;
        progress(-1);
        worker::check(cancel)?;
        let data = serde_json::to_vec(&(packs, s))?;
        let result = INSTANCE.get_or_init(|| Worker::start(WORKER, 120, 10)).call(data, cancel)?;
        let value = String::from_utf8(result)?;
        ensure!(!value.trim().is_empty(), "离线翻译未返回译文。");
        Ok(value)
    }
}
fn config(pack: &Pack) -> Result<String> {
    let get = |kind: &str| -> Result<String> {
        let p = &pack.0.iter().find(|v| v.0 == kind).context("模型清单缺少文件")?.1;
        ensure!(p.is_absolute() && !p.to_string_lossy().contains(['\r', '\n']), "模型路径无效");
        let raw = p.to_str().context("模型路径无法转换为 UTF-8。")?;
        // 只剥离本地盘符路径的 Win32 长路径前缀，避免写成无效的 //?/…。
        let clean = raw.strip_prefix(r"\\?\").filter(|s| s.as_bytes().get(1) == Some(&b':')).unwrap_or(raw);
        Ok(format!("'{}'", clean.replace('\\', "/").replace('\'', "''")))
    };
    let shared = pack.0.iter().any(|v| v.0 == "vocab");
    Ok(format!("models:\n- {}\nvocabs:\n- {}\n- {}\nshortlist:\n- {}\n- false\nbeam-size: 1\nnormalize: 1.0\nmax-length-break: 128\nmini-batch-words: 1024\nworkspace: 128\nmax-length-factor: 2.0\nskip-cost: true\ncpu-threads: 0\nquiet: true\nquiet-translation: true\ngemm-precision: int8shiftAlphaAll\n",
        get("model")?,get(if shared{"vocab"}else{"srcvocab"})?,get(if shared{"vocab"}else{"trgvocab"})?,get("lex")?))
}
type Handle = *mut c_void;
type Translate = unsafe extern "C" fn(Handle, *const *const c_char, usize, u8) -> *mut *mut c_char;
type Free = unsafe extern "C" fn(*mut *mut c_char);
type Delete = unsafe extern "C" fn(Handle);
struct Translator {
    packs: Vec<Pack>,
    service: Handle,
    translate: Translate,
    free: Free,
    delete: Delete,
    _lib: libloading::Library,
}
impl Translator {
    fn new(packs: Vec<Pack>) -> Result<Self> {
        ensure!((1..=2).contains(&packs.len()), "无效的翻译方向。");
        native::verify(false)?;
        let lib = native::load("bergamot.dll")?;
        let mut temps = vec![];
        let mut names = Vec::new();
        for pack in &packs {
            let cfg = config(pack)?;
            // 临时 YAML 只有已核验的模型位置，不包含待译文字。加载后立即回收。
            let file = Pending::create(&std::env::temp_dir(), |out| Ok(out.write_all(cfg.as_bytes())?))?;
            names.push(CString::new(file.path().to_string_lossy().as_bytes())?);
            temps.push(file);
        }
        let refs: Vec<_> = names.iter().map(|n| n.as_ptr()).collect();
        unsafe {
            let create = lib
                .get::<unsafe extern "C" fn(*const *const c_char, i32) -> Handle>(b"translator_initialize")?;
            let translate = *lib.get::<Translate>(b"translator_translate_multiple")?;
            let free = *lib.get::<Free>(b"translator_free_translations")?;
            let delete = *lib.get::<Delete>(b"translator_free")?;
            let service = create(refs.as_ptr(), refs.len() as i32);
            ensure!(!service.is_null(), "离线引擎无法加载语言包。");
            Ok(Self { packs, service, translate, free, delete, _lib: lib })
        }
    }
    fn translate_lines(&self, source: &str) -> Result<String> {
        let value = source.replace("\r\n", "\n").replace('\r', "\n");
        let mut lut = HashMap::new();
        let mut result = Vec::new();
        for line in value.split('\n') {
            if line.trim().is_empty() {
                result.push(line.into());
                continue;
            }
            if let Some(v) = lut.get(line) {
                result.push(String::clone(v));
                continue;
            }
            let input = CString::new(line)?;
            // 原生批次接口同时提供配对的释放函数，避免不同运行库跨堆释放。
            let text = unsafe {
                let ptr = (self.translate)(self.service, &input.as_ptr(), 1, 0);
                ensure!(!ptr.is_null(), "离线翻译失败。");
                let s = if (*ptr).is_null() {
                    None
                } else {
                    CStr::from_ptr(*ptr).to_str().ok().map(String::from)
                };
                (self.free)(ptr);
                s.context("未收到有效译文。")?
            };
            ensure!(!text.trim().is_empty(), "离线翻译失败。");
            lut.insert(line, text.clone());
            result.push(text);
        }
        Ok(result.join("\r\n"))
    }
}
impl Drop for Translator {
    fn drop(&mut self) {
        unsafe { (self.delete)(self.service) }
    }
}
pub const WORKER: &str = "--translate-local";
pub fn serve() -> Result<()> {
    let mut previous: Option<Translator> = None;
    worker::serve(move |packet| {
        let (packs, text): (Vec<Pack>, String) =
            serde_json::from_slice(packet).context("离线翻译请求不完整。")?;
        if previous.as_ref().is_none_or(|v| v.packs != packs) {
            drop(previous.take());
            previous = Some(Translator::new(packs)?)
        }
        Ok(previous.as_ref().unwrap().translate_lines(&text)?.into_bytes())
    })
}
