//! 一个图片组窗口只等待一帧。连续输入修改目的位置，不推迟已经发出的帧请求。
use super::*;
use std::sync::mpsc::{self, Sender};

#[derive(Default)]
pub(super) struct Motion {
    requests: Option<Sender<Instant>>,
    since: Option<Instant>,
    pub(super) follow: f64,
    pub(super) restore_hover: bool,
}

impl Motion {
    pub(super) fn moving(&self) -> bool {
        self.since.is_some()
    }
    pub(super) fn stop(&mut self) {
        self.since = None;
        self.restore_hover = false;
    }
    fn request(&mut self, w: &Window, app: &App) -> bool {
        if self.requests.is_none() {
            let (tx, rx) = mpsc::channel::<Instant>();
            let bus = app.bus.clone();
            let h = w.hwnd as isize;
            let serial = app.current_serial;
            // 合成等待不能占用 UI 线程。闲置时阻塞在通道，关闭窗口即释放。
            let worker = std::thread::Builder::new().spawn(move || {
                for since in rx {
                    win::flush();
                    if since.elapsed() < Duration::from_millis(2) {
                        // 远程桌面等环境可能立即返回，避免空转。
                        std::thread::sleep(Duration::from_millis(8));
                    }
                    bus.post(move |app| {
                        if app.panels.token(h as HWND) == Some(serial) {
                            app.with::<History, _>(h as HWND, |s, w, a| s.advance(w, a, since));
                        }
                    });
                }
            });
            if worker.is_err() {
                return false;
            }
            self.requests = Some(tx);
        }
        let now = Instant::now();
        self.since = Some(now);
        self.requests.as_ref().unwrap().send(now).is_ok()
    }
}

fn animations_enabled() -> bool {
    let mut enabled = 1i32;
    unsafe {
        SystemParametersInfoW(SPI_GETMENUANIMATION, 0, (&mut enabled as *mut i32).cast(), 0);
    }
    enabled != 0
}

fn destination(at: f64, goal: f64, delta: f64, limit: f64) -> f64 {
    // 反向滚动从当前位置起算，避免先走完上一次积累的惯性。
    let base = if (goal - at) * delta < 0. { at } else { goal };
    (base + delta).clamp(0., limit)
}

fn approach(at: f64, target: f64, elapsed_ms: f64, tau_ms: f64, snap: f64) -> f64 {
    let gap = target - at;
    if gap.abs() <= snap {
        target
    } else {
        at + gap * (1. - (-elapsed_ms / tau_ms).exp())
    }
}

impl History {
    pub(super) fn scroll_by(&mut self, w: &Window, app: &mut App, delta: f64) {
        let to = destination(self.position, self.goal, delta, self.limit as f64);
        self.scroll(w, app, to, true);
    }
    pub(super) fn scroll(&mut self, w: &Window, app: &mut App, pos: f64, smooth: bool) {
        self.reset_preview(w, app);
        if !self.motion.moving() || self.timeline.is_some() {
            self.motion.follow = self.active() as f64;
        }
        self.timeline = None;
        self.date_goal = None;
        self.goal = pos.clamp(0., self.limit as f64);
        self.start_motion(w, app, smooth && self.position != self.goal);
    }
    pub(super) fn scroll_dates(&mut self, w: &Window, app: &mut App, delta: f64) {
        self.reset_preview(w, app);
        self.goal = self.position;
        let start = self.date_start();
        let target = destination(start, self.date_goal.unwrap_or(start), delta, self.date_limit());
        self.timeline = Some(start);
        self.date_goal = Some(target);
        self.start_motion(w, app, start != target);
    }
    fn start_motion(&mut self, w: &Window, app: &App, animate: bool) {
        if animate && (self.motion.moving() || animations_enabled() && self.motion.request(w, app)) {
            return;
        }
        self.finish_motion(w);
    }
    fn finish_motion(&mut self, w: &Window) {
        self.motion.stop();
        self.position = self.goal;
        self.offset = self.position.round() as i32;
        self.timeline = self.date_goal;
        self.motion.restore_hover = true;
        w.repaint();
    }
    fn advance(&mut self, w: &Window, app: &App, since: Instant) {
        // 点击、切组、跳转或重新开始滚动后，旧帧不能改变当前的命中对象。
        if self.motion.since != Some(since) {
            return;
        }
        let ms = (since.elapsed().as_secs_f64() * 1000.).min(50.);
        let before = (self.offset, self.rail_offset());
        let done = if let Some(target) = self.date_goal {
            self.timeline = Some(approach(self.date_start(), target, ms, 38., 0.01));
            self.timeline == self.date_goal
        } else {
            self.position = approach(self.position, self.goal, ms, 42., 3. / w.scale as f64);
            self.offset = self.position.round() as i32;
            let day = self.active() as f64;
            self.motion.follow = approach(self.motion.follow, day, ms, 30., 0.015);
            self.position == self.goal && self.motion.follow == day
        };
        if done || !self.motion.request(w, app) {
            self.finish_motion(w);
        } else if before != (self.offset, self.rail_offset()) {
            w.repaint();
        }
    }
    fn rail_offset(&self) -> i32 {
        (self.date_start() * self.step() as f64).round() as i32
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn wheel_accumulates_and_reverses_at_current_position() {
        assert_eq!(destination(20., 63., 63., 300.), 126.);
        assert_eq!(destination(80., 180., -63., 300.), 17.);
        assert_eq!(destination(30., 8., -63., 300.), 0.);
        assert_eq!(destination(2., 5., 3., 6.), 6.);
    }
    #[test]
    fn elapsed_time_drives_both_axes() {
        for tau in [42., 38., 30.] {
            let step = |n, dt| approach(n, 100., dt, tau, 0.01);
            assert!((step(step(0., 8.), 8.) - step(0., 16.)).abs() < 1e-9);
            assert_eq!(step(99.995, 8.), 100.);
        }
    }
}
