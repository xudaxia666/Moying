//! 仅缓存邻近的缩略图。一个解码线程至多接一张，回传后重新看视口，不排队解码滑过的旧图片。
use super::*;
use std::{ops::Range, sync::mpsc};

const DECODERS: usize = 3;
const BUDGET: usize = 32 * 1024 * 1024;

// 日目录可以乱序返回，日期内的顺序在该轮扫描中固定，全局行号则可能变化。
#[derive(Clone, Copy, PartialEq, Eq, Hash)]
struct Key {
    day: usize,
    ordinal: usize,
}

struct Job {
    key: Key,
    item: Entry,
    size: i32,
    token: Arc<AtomicBool>,
}

struct Decoder {
    send: mpsc::Sender<Job>,
    current: Option<Key>,
}
impl Decoder {
    fn new(app: &App, hwnd: HWND, slot: usize) -> Self {
        let (send, rx) = mpsc::channel::<Job>();
        let bus = app.bus.clone();
        let h = hwnd as isize;
        let serial = app.current_serial;
        std::thread::spawn(move || {
            let _apt = platform::Apartment::mta();
            for job in rx {
                let image = if !job.token.load(Ordering::Acquire) && job.item.unchanged() {
                    platform::pixels::load(&job.item.path, job.size).ok()
                } else {
                    None
                };
                bus.post(move |app| {
                    if app.panels.token(h as HWND) != Some(serial) {
                        return;
                    }
                    app.with::<History, _>(h as HWND, |s, w, a| {
                        s.thumbs.workers[slot].current = None;
                        if Arc::ptr_eq(&s.cancel, &job.token) && job.size == s.thumbs.size {
                            let row = s.dates[job.key.day].start + job.key.ordinal;
                            let visible = s.visible();
                            if s.thumbs.retain_range(&visible).contains(&row) {
                                s.thumbs.cache.insert(job.key, image);
                                // 滚动帧会带上最新图片，预读区的图片不需要刷新当前视口。
                                if visible.contains(&row) && !s.motion.moving() {
                                    w.repaint();
                                }
                            }
                        }
                        s.fill_workers(w.hwnd, a);
                    });
                });
            }
        });
        Self { send, current: None }
    }
}

#[derive(Default)]
pub(super) struct Thumbnails {
    workers: Vec<Decoder>,
    size: i32,
    cache: HashMap<Key, Option<Pixels>>,
    view: Option<(Range<usize>, usize, bool)>,
}
impl Thumbnails {
    pub(super) fn reset(&mut self) {
        self.cache.clear();
        self.size = 0;
        self.view = None;
    }
    pub(super) fn invalidate_view(&mut self) {
        self.view = None;
    }
    #[cfg(feature = "qa")]
    pub(super) fn len(&self) -> usize {
        self.cache.len()
    }
    #[cfg(feature = "qa")]
    pub(super) fn idle(&self) -> bool {
        self.workers.iter().all(|w| w.current.is_none())
    }
    fn retain_range(&self, visible: &Range<usize>) -> Range<usize> {
        // 按最长边的方形上界估算，超高 DPI 时先缩小回看范围，始终保留可见内容。
        let capacity = BUDGET / (self.size as usize).pow(2) / 4;
        let radius = (capacity.saturating_sub(visible.len()) / 2).min(14);
        visible.start.saturating_sub(radius)..visible.end + radius
    }
}

impl History {
    fn key(&self, i: usize) -> Key {
        let day = self.rows[i].day;
        Key { day, ordinal: i - self.dates[day].start }
    }
    pub(super) fn thumbnail(&self, i: usize) -> Option<&Option<Pixels>> {
        self.thumbs.cache.get(&self.key(i))
    }
    pub(super) fn load_thumbs(&mut self, u: &Controls, app: &App) {
        let side = if self.horizontal() { self.row().max(self.view.h) } else { self.view.w.max(self.row()) };
        let size = ((side - 14) as f32 * u.scale).ceil().max(1.) as i32;
        if self.thumbs.size != size {
            self.thumbs.reset();
            self.thumbs.size = size;
        }
        let visible = self.visible();
        let view = (visible, self.active(), self.goal < self.position);
        if self.thumbs.view.as_ref() == Some(&view) {
            return;
        }
        self.request_dates(u, app);
        let keep = self.thumbs.retain_range(&view.0);
        self.thumbs.cache.retain(|k, _| keep.contains(&(self.dates[k.day].start + k.ordinal)));
        self.thumbs.view = Some(view);
        self.fill_workers(u.hwnd, app);
    }
    fn fill_workers(&mut self, h: HWND, app: &App) {
        if self.thumbs.size == 0 || self.rows.is_empty() {
            return;
        }
        let visible = self.visible();
        let keep = self.thumbs.retain_range(&visible);
        let first = visible.start.saturating_sub(4).max(keep.start);
        let last = (visible.end + 4).min(keep.end).min(self.rows.len());
        let mut prior = (first..visible.start).rev();
        let mut next = visible.end..last;
        let reverse = self.goal < self.position;
        // 可见图片优先，然后按滑动方向从近到远预读。
        let near = std::iter::from_fn(|| {
            if reverse {
                prior.next().or_else(|| next.next())
            } else {
                next.next().or_else(|| prior.next())
            }
        });
        for i in visible.chain(near) {
            let key = self.key(i);
            let t = &mut self.thumbs;
            if t.cache.contains_key(&key) || t.workers.iter().any(|d| d.current == Some(key)) {
                continue;
            }
            let slot = t.workers.iter().position(|d| d.current.is_none()).unwrap_or(t.workers.len());
            if slot == DECODERS {
                break;
            }
            if slot == t.workers.len() {
                t.workers.push(Decoder::new(app, h, slot));
            }
            let job = Job { key, item: self.rows[i].entry.clone(), size: t.size, token: self.cancel.clone() };
            if t.workers[slot].send.send(job).is_ok() {
                t.workers[slot].current = Some(key);
            }
        }
    }
}
