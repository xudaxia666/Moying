//! 输出队列保证跨窗口的剪贴板顺序。编码、归档、磁盘写入在工作线程执行，
//! 只有窗口仍在且提交成功才能结束相应的工作区。
use crate::app::App;
use anyhow::{ensure, Context, Result};
use document::{output, Document, Frame};
use library::Archive;
use platform::{
    clipboard::{Content, Prepared},
    shell,
    storage::Pending,
    Pixels,
};
use std::{
    collections::VecDeque,
    fs,
    io::{self, Write},
    path::{Path, PathBuf},
    sync::Arc,
    time::SystemTime,
};
use ui::{window as win, Factory};
use windows_sys::Win32::Foundation::HWND;

pub const CLIP_TIMER: usize = 100;
#[derive(Debug, Clone)]
pub struct Destination {
    path: PathBuf,
    previous: Option<(u64, SystemTime)>,
}
fn snapshot(path: &Path) -> Result<Option<(u64, SystemTime)>> {
    match fs::symlink_metadata(path) {
        Ok(m) => {
            ensure!(m.is_file() && !platform::storage::is_link(&m), "不能覆盖目录或链接。");
            Ok(Some((m.len(), m.modified()?)))
        }
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(None),
        Err(e) => Err(e.into()),
    }
}
impl Destination {
    pub fn pick(h: HWND) -> Result<Option<Self>> {
        let name = chrono::Local::now().format("墨影-%Y-%m-%d %H-%M-%S.png").to_string();
        shell::file(h, true, "保存截图", &name, "png", "PNG 图片|*.png")?.map(Self::new).transpose()
    }
    pub fn new(path: PathBuf) -> Result<Self> {
        Ok(Self { previous: snapshot(&path)?, path })
    }
    pub fn write(&self, bytes: &[u8]) -> Result<()> {
        let tmp =
            Pending::create(self.path.parent().context("保存路径无效")?, |f| Ok(f.write_all(bytes)?))?;
        ensure!(snapshot(&self.path)? == self.previous, "文件已变化，请重新选择保存位置。");
        if self.previous.is_none() {
            let mut file = tmp;
            file.commit_new(&self.path)?
        } else {
            tmp.replace(&self.path, false)?
        }
        Ok(())
    }
}
#[derive(Default)]
pub struct Delivered {
    pub image: Option<Pixels>,
    pub png: Option<Arc<Vec<u8>>>,
    pub clip: Option<Content>,
    pub sequence: u32,
    pub archive: Option<Archive>,
}
#[derive(Clone)]
pub struct Export {
    pub doc: Document,
    pub frame: Frame,
    pub save: Option<Destination>,
    pub copy: bool,
    pub image: bool,
    pub archive: Option<Archive>,
    pub share: bool,
}
impl Export {
    pub fn prepare(self) -> Result<Delivered> {
        let _apt = platform::Apartment::mta()?;
        let f = Factory::new()?;
        let image = if self.image || self.copy { Some(self.doc.render(&f, self.frame)?) } else { None };
        let mut png = if self.archive.is_some() || self.copy || self.save.is_some() || self.share {
            Some(match image.as_ref() {
                Some(src) => output::encode(src)?,
                None => self.doc.encode(&f, self.frame)?,
            })
        } else {
            None
        };
        if let Some(dest) = self.save {
            dest.write(png.as_deref().unwrap())?
        }
        let clip = if self.copy {
            let data = if self.archive.is_none() && !self.share {
                png.take().unwrap()
            } else {
                png.as_ref().unwrap().clone()
            };
            Some(Content::image(image.as_ref().unwrap(), data))
        } else {
            None
        };
        Ok(Delivered {
            clip,
            sequence: 0,
            image: if self.image { image } else { None },
            png: png.map(Arc::new),
            archive: self.archive,
        })
    }
}

type Finish = Box<dyn FnOnce(&mut App, Result<Delivered>)>;
struct Item {
    id: u64,
    owner: HWND,
    token: u64,
    finish: Finish,
    result: Option<Result<Delivered>>,
    prepared: Option<Prepared>,
    attempts: u8,
}
#[derive(Default)]
pub struct Queue {
    seq: u64,
    pending: VecDeque<Item>,
    writing: usize,
    #[cfg(any(feature = "qa", test))]
    pub dry_run: bool,
    #[cfg(any(feature = "qa", test))]
    pub copied: Vec<Content>,
    #[cfg(any(feature = "qa", test))]
    pub retry: Option<Box<dyn FnMut() -> bool>>,
}
impl Queue {
    pub fn busy(&self) -> bool {
        !self.pending.is_empty() || self.writing > 0
    }
}
impl App {
    fn delivery(&mut self, h: HWND, finish: Finish) -> u64 {
        self.delivery.seq += 1;
        let id = self.delivery.seq;
        let token = self.panels.token(h).unwrap_or(self.current_serial);
        self.delivery.pending.push_back(Item {
            id,
            owner: h,
            token,
            finish,
            result: None,
            prepared: None,
            attempts: 0,
        });
        id
    }
    pub fn export(
        &mut self,
        h: HWND,
        job: Export,
        finish: impl FnOnce(&mut Self, Result<Delivered>) + 'static,
    ) {
        let id = self.delivery(h, Box::new(finish));
        let bus = self.bus.clone();
        std::thread::spawn(move || {
            let result = job.prepare();
            bus.post(move |app| app.ready(id, result));
        });
    }
    pub fn submit_clip(
        &mut self,
        h: HWND,
        job: impl FnOnce() -> Result<Content> + Send + 'static,
        finish: impl FnOnce(&mut Self, Result<()>) + 'static,
    ) {
        let id = self.delivery(h, Box::new(move |a, r| finish(a, r.map(|_| ()))));
        let bus = self.bus.clone();
        std::thread::spawn(move || {
            let result = job().map(|clip| Delivered { clip: Some(clip), ..Default::default() });
            bus.post(move |a| a.ready(id, result));
        });
    }
    fn ready(&mut self, id: u64, result: Result<Delivered>) {
        if let Some(item) = self.delivery.pending.iter_mut().find(|i| i.id == id) {
            item.result = Some(result)
        }
        self.pump_clipboard()
    }
    fn live_delivery(&self, h: HWND, token: u64) -> bool {
        h == self.root.hwnd || self.panels.token(h) == Some(token)
    }
    // 主动作此时已成功，重试只提交最初的归档目录和同一份合成图。
    fn write_archive(&mut self, seq: u64, h: HWND, token: u64, archive: Archive, png: Arc<Vec<u8>>) {
        self.delivery.writing += 1;
        let owner = h as isize;
        let bus = self.bus.clone();
        std::thread::spawn(move || {
            let saved = archive.save(&png);
            bus.post(move |a| {
                a.delivery.writing -= 1;
                let owner = owner as HWND;
                if !a.live_delivery(owner, token) {
                    a.archives.remove(&seq);
                    return;
                }
                if let Err(err) = saved {
                    if a.retry_archive(owner, &err) {
                        a.write_archive(seq, owner, token, archive, png);
                        return;
                    }
                }
                if let Some((cb, res)) = a.archives.remove(&seq) {
                    cb(a, res)
                }
            })
        });
    }
    fn retry_archive(&mut self, h: HWND, err: &anyhow::Error) -> bool {
        use windows_sys::Win32::UI::WindowsAndMessaging::{IDRETRY, MB_ICONWARNING, MB_RETRYCANCEL};
        #[cfg(any(feature = "qa", test))]
        if self.delivery.dry_run {
            return self.delivery.retry.as_mut().is_some_and(|f| f());
        }
        let owner = if win::visible(h) { h } else { std::ptr::null_mut() };
        platform::message(
            owner,
            "截图并保存",
            &format!("自动保存失败，取消将跳过本次自动保存。\n{err:#}"),
            MB_RETRYCANCEL | MB_ICONWARNING,
        ) == IDRETRY
    }
    pub fn pump_clipboard(&mut self) {
        win::cancel_timer(self.root.hwnd, CLIP_TIMER);
        while let Some(mut item) = self.delivery.pending.pop_front() {
            if !self.live_delivery(item.owner, item.token) {
                continue;
            }
            let Some(mut result) = item.result.take() else {
                self.delivery.pending.push_front(item);
                break;
            };
            if let Ok(data) = &mut result {
                if let Some(content) = data.clip.take() {
                    #[cfg(any(feature = "qa", test))]
                    if self.delivery.dry_run {
                        self.delivery.copied.push(content);
                        data.clip = None
                    } else {
                        match content.prepare() {
                            Ok(mem) => item.prepared = Some(mem),
                            Err(e) => result = Err(e),
                        }
                    }
                    #[cfg(not(any(feature = "qa", test)))]
                    match content.prepare() {
                        Ok(mem) => item.prepared = Some(mem),
                        Err(e) => result = Err(e),
                    }
                }
            }
            if let Some(mem) = &mut item.prepared {
                match mem.try_write(item.owner) {
                    Ok(true) => {
                        if let Ok(data) = &mut result {
                            data.sequence = unsafe {
                                windows_sys::Win32::System::DataExchange::GetClipboardSequenceNumber()
                            };
                        }
                    }
                    Ok(false) if item.attempts < 6 => {
                        item.attempts += 1;
                        item.result = Some(result);
                        self.delivery.pending.push_front(item);
                        win::timer(self.root.hwnd, CLIP_TIMER, 80);
                        break;
                    }
                    Ok(false) => result = Err(anyhow::anyhow!("剪贴板正在被其他程序占用，请稍后重试。")),
                    Err(e) => result = Err(e),
                }
            }
            if let Ok(data) = &mut result {
                if let Some(archive) = data.archive.take() {
                    let png = data.png.as_ref().unwrap().clone();
                    let seq = item.id;
                    self.archives.insert(seq, (item.finish, result));
                    self.write_archive(seq, item.owner, item.token, archive, png);
                    continue;
                }
            }
            (item.finish)(self, result);
        }
    }
}
pub type PendingArchives = std::collections::HashMap<u64, (Finish, Result<Delivered>)>;
