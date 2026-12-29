use super::*;
use crate::update::Phase;

pub(crate) const SIZE: (i32, i32) = (520, 404);
pub(crate) const CHECK: u32 = 110;
const INSTALL: u32 = 111;
pub(crate) const STOP: u32 = 112;
pub(crate) const LATER: u32 = 113;
pub(crate) const SKIP: u32 = 114;
pub(super) const NOTES: u32 = 115;

pub(super) fn action(id: u32) -> Option<Action> {
    Some(match id {
        CHECK => Action::Check,
        INSTALL => Action::Install,
        STOP => Action::Cancel,
        LATER => Action::Later,
        SKIP => Action::Skip,
        NOTES => Action::Notes,
        _ => return None,
    })
}

// 保留完整行，长发行说明交给右侧的原文链接，避免在小屏上切掉半行字。
fn fit(c: &Canvas, text: &str, font: Font, rect: Rect) -> String {
    if c.measure(text, font, rect.w).1 <= rect.h {
        return text.into();
    }
    let chars: Vec<_> = text.chars().collect();
    let (mut lo, mut hi) = (0, chars.len());
    let prefix = |n: usize| format!("{}…", chars[..n].iter().collect::<String>().trim_end());
    while lo < hi {
        let mid = (lo + hi).div_ceil(2);
        if c.measure(&prefix(mid), font, rect.w).1 <= rect.h {
            lo = mid;
        } else {
            hi = mid - 1;
        }
    }
    prefix(lo)
}

impl Home {
    pub(super) fn about(&self, c: &Canvas, u: &mut Controls, px: i32, auto: bool) {
        let (w, h) = (u.area.w, u.area.h);
        let compact = h < 398;
        let start = if compact { 119 } else { 150 };
        let row = if compact { 35 } else { 46 };
        let bottom = h - row * 2 - if compact { 6 } else { 12 };
        let right = w - 28;
        self.art.header(c, u, self.page, 62, px, "关于墨影");
        let side = if compact { 40 } else { 54 };
        let mid = (start + 62) / 2;
        if let Some(logo) = &self.art.logo {
            c.image(logo, Rect::new(26, mid - side / 2, side, side));
        }
        let x = 40 + side;
        c.text(
            "墨影",
            Rect::new(x, mid - if compact { 18 } else { 31 }, 120, 36),
            Font::body(px + 6).bold(),
            INK,
        );
        if !compact {
            c.label("截图与录屏", Rect::new(x, mid + 4, 140, 26), px - 1, MUTED);
        }
        c.text(
            concat!("v", env!("CARGO_PKG_VERSION")),
            Rect::new(w - 190, mid - 21, 162, 42),
            Font::body(px).right(),
            MUTED,
        );
        c.fill(Rect::new(20, start, w - 40, 1), DIVIDER);
        let state = &self.updates;
        let info = state.release.as_ref();
        let phase = &state.phase;
        let title = match phase {
            Phase::Idle => "软件更新".into(),
            Phase::Current => "暂无可用更新".into(),
            Phase::Failed => "暂时无法检查更新".into(),
            Phase::Checking => "正在检查更新…".into(),
            Phase::Downloading(100) => "正在验证安装包…".into(),
            Phase::Downloading(p) => format!("正在下载  {p}%"),
            Phase::Preparing => "正在准备安装…".into(),
            Phase::Ready => "已下载并验证更新".into(),
            Phase::Available => format!("发现新版本  v{}", info.unwrap().version),
        };
        let y = start + if compact { 3 } else { 10 };
        let bh = if compact { 32 } else { 36 };
        let by = bottom - bh - if compact { 8 } else { 16 };
        c.text(&title, Rect::new(28, y, w - 240, 34), Font::body(px + 1).bold(), INK);
        let link = Rect::new(right - 98, y, 102, 34);
        let color = if u.hot(link) || u.focus == NOTES { RED } else { MUTED };
        c.text("更新说明", Rect::new(link.x, y, 79, 34), Font::body(px - 1).right(), color);
        c.icon(0xe8a7, Rect::new(right - 17, y, 19, 34), 12, color);
        u.tip(NOTES, link, "在 GitHub 查看完整发行说明");
        if let Some(v) = info {
            c.text(
                &format!("{:.1} MB", v.size as f64 / 1_000_000.),
                Rect::new(right - 208, y, 106, 34),
                Font::body(px - 1).right(),
                MUTED,
            );
        }
        let details = if !state.message.is_empty() {
            state.message.as_str()
        } else if let Some(v) = info {
            match phase {
                Phase::Downloading(_) => "下载完成后将验证签名并重启墨影。",
                Phase::Preparing => "正在核对本地文件，完成后将自动重启。",
                Phase::Ready => "更新已就绪，重启后生效。",
                _ if self.preview => "预览模式仅检查版本，请在正式副本中安装。",
                _ => &v.notes,
            }
        } else if self.preview {
            "预览模式仅支持手动检查，不会安装更新。"
        } else if auto {
            "自动检查已开启，确认更新后才会下载。"
        } else {
            "自动检查已关闭，仍可手动检查 GitHub 最新版。"
        };
        let downloading = matches!(phase, Phase::Downloading(_));
        let rect = Rect::new(28, y + 34, w - 56, by - y - 34 - if downloading { 16 } else { 4 });
        let font = Font::body((px - 1).min(if compact { 14 } else { 16 })).wrap();
        let detail = fit(c, details, font, rect);
        c.text(&detail, rect, font, if *phase == Phase::Failed { RED } else { MUTED });
        if let Phase::Downloading(p) = phase {
            c.round(Rect::new(28, by - 13, w - 56, 4), 2., EDGE);
            c.round(Rect::new(28, by - 13, (w - 56) * i32::from(*p) / 100, 4), 2., RED);
        }
        let button = Rect::new(right - 132, by, 132, bh);
        match phase {
            Phase::Checking | Phase::Downloading(_) => u.button(c, STOP, button, "取消", px, false),
            Phase::Preparing => u.button(c, 0, button, "准备中…", px, false),
            Phase::Available | Phase::Ready if !self.preview => {
                let skip = Rect::new(24, by, 112, bh);
                c.center(
                    "跳过此版本",
                    skip,
                    px - 1,
                    if u.hot(skip) || u.focus == SKIP { RED } else { MUTED },
                );
                u.hit(SKIP, skip);
                u.button(c, LATER, Rect::new(right - 246, by, 102, bh), "稍后提醒", px, false);
                u.button(
                    c,
                    INSTALL,
                    button,
                    if *phase == Phase::Ready { "安装并重启" } else { "更新并重启" },
                    px,
                    true,
                );
            }
            _ => u.button(
                c,
                CHECK,
                button,
                if *phase == Phase::Failed { "重新检查" } else { "检查更新" },
                px,
                true,
            ),
        }
        for (i, (id, label, value)) in
            [(AUTHOR, "原作者", "xudaxia666"), (REPO, "项目仓库", REPOSITORY)].into_iter().enumerate()
        {
            let r = Rect::new(20, bottom + i as i32 * row, w - 40, row);
            if u.hot(r) {
                c.fill(r, HOVER);
            }
            c.fill(Rect::new(r.x, r.y, r.w, 1), DIVIDER);
            c.label(label, Rect::new(28, r.y, 96, row), px, INK);
            c.text(
                value,
                Rect::new(120, r.y, r.w - 140, row),
                Font::body(px - 1).right(),
                if u.hot(r) || u.focus == id { RED } else { INK },
            );
            c.icon(0xe8a7, Rect::new(r.right() - 31, r.y, 27, row), 12, MUTED);
            u.tip(id, r, value);
        }
    }
}
