use crate::MosaicPaint;
use platform::{Point, Rect};
use settings::{Mosaic, Numbers, Style, Watermark};
use ui::{alpha, Canvas, Font, BLACK, BLUE, WHITE};

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum Tool {
    #[default]
    Select,
    Rectangle,
    Ellipse,
    Arrow,
    Pen,
    Highlight,
    Text,
    Number,
    Mosaic,
    Erase,
    Watermark,
}
impl Tool {
    pub fn label(self) -> &'static str {
        match self {
            Self::Select => "选择",
            Self::Rectangle => "矩形",
            Self::Ellipse => "椭圆",
            Self::Arrow => "箭头",
            Self::Pen => "画笔",
            Self::Highlight => "高亮",
            Self::Text => "文本",
            Self::Number => "序号",
            Self::Mosaic => "马赛克",
            Self::Erase => "消除打码",
            Self::Watermark => "水印",
        }
    }
}
pub fn number(mut n: usize, style: Numbers) -> String {
    if style == Numbers::Decimal {
        return n.to_string();
    }
    let mut s = String::new();
    while n > 0 {
        n -= 1;
        s.insert(0, (b'A' + (n % 26) as u8) as char);
        n /= 26
    }
    s
}
#[derive(Debug, Clone)]
pub struct Stroke {
    pub tool: Tool,
    pub points: Vec<Point>,
    pub color: u32,
    pub width: i32,
    pub size: i32,
    pub filled: bool,
    pub text: String,
    pub style: Numbers,
    pub mosaic: Mosaic,
    pub(crate) mosaic_paint: MosaicPaint,
}
impl Stroke {
    pub fn new(tool: Tool, p: Point, style: &Style, filled: bool) -> Self {
        let width = match tool {
            Tool::Rectangle | Tool::Ellipse => style.shape,
            Tool::Mosaic => style.brush,
            _ => style.stroke,
        };
        Self {
            tool,
            points: vec![p],
            color: style.ink,
            width,
            size: style.text_size,
            filled,
            text: String::new(),
            style: style.numbers,
            mosaic: style.mosaic,
            mosaic_paint: MosaicPaint::sample(style.mosaic_style, false),
        }
    }
    pub fn first(&self) -> Point {
        self.points.first().copied().unwrap_or_default()
    }
    pub fn last(&self) -> Point {
        self.points.last().copied().unwrap_or_default()
    }
    pub fn extend(&mut self, p: Point) {
        if matches!(self.tool, Tool::Number | Tool::Text) || self.last() == p {
            return;
        }
        if !matches!(self.tool, Tool::Pen | Tool::Highlight)
            && !(self.tool == Tool::Mosaic && self.mosaic == Mosaic::Brush)
        {
            self.points.truncate(1)
        }
        self.points.push(p)
    }
    pub fn valid(&self) -> bool {
        if self.points.is_empty() {
            return false;
        }
        match self.tool {
            Tool::Rectangle | Tool::Ellipse => !Rect::between(self.first(), self.last()).empty(),
            Tool::Arrow => self.first() != self.last(),
            Tool::Text | Tool::Number => !self.text.trim().is_empty(),
            Tool::Watermark | Tool::Erase | Tool::Select => false,
            _ => true,
        }
    }
    fn box_bounds(&self) -> Rect {
        let mut r = Rect::between(self.first(), self.last());
        r.w += 1;
        r.h += 1;
        r
    }
    pub fn bounds(&self) -> Rect {
        let p = self.first();
        match self.tool {
            Tool::Text => {
                let (mut w, mut h) = (0, 0);
                for line in self.text.lines() {
                    let units = line.chars().map(|v| if v.is_ascii() { 6 } else { 10 }).sum::<i32>();
                    w = w.max(self.size * units / 10 + self.size);
                    h += self.size * 3 / 2;
                }
                Rect::new(p.x, p.y, w, h.max(self.size + 2))
            }
            Tool::Number => {
                let radius = (self.size as f32 * (0.85f32).max(self.text.len() as f32 * 0.35)) as i32;
                Rect::new(p.x - radius, p.y - radius, radius * 2, radius * 2)
            }
            Tool::Mosaic if self.mosaic == Mosaic::Rectangle => self.box_bounds(),
            _ => {
                let mut r = Rect::new(p.x, p.y, 1, 1);
                for q in &self.points {
                    r = r.union(Rect::new(q.x, q.y, 1, 1))
                }
                r.inflate(match self.tool {
                    Tool::Arrow => self.width * 6,
                    Tool::Highlight => (self.width * 2).max(5),
                    Tool::Mosaic => (self.width + 1) / 2,
                    _ => self.width,
                })
            }
        }
    }
    pub fn hit_mosaic(&self, p: Point, tolerance: i32) -> bool {
        if self.tool != Tool::Mosaic {
            return false;
        }
        if self.mosaic == Mosaic::Rectangle {
            return self.box_bounds().inflate(tolerance).contains(p);
        }
        let radius = self.width as f32 * 0.5 + tolerance as f32;
        self.first().distance(p) <= radius
            || self.points.windows(2).any(|pair| {
                let a = pair[0];
                let b = pair[1];
                let (x, y) = ((b.x - a.x) as f32, (b.y - a.y) as f32);
                let (u, v) = ((p.x - a.x) as f32, (p.y - a.y) as f32);
                let t = ((u * x + v * y) / (x * x + y * y).max(1.)).clamp(0., 1.);
                (u - x * t).hypot(v - y * t) <= radius
            })
    }
    pub fn draw(&self, c: &Canvas) {
        if self.tool == Tool::Mosaic {
            self.draw_mosaic(c, self.mosaic_paint)
        } else {
            self.draw_color(c, self.color)
        }
    }
    pub(super) fn draw_mosaic(&self, c: &Canvas, paint: MosaicPaint) {
        match self.mosaic {
            Mosaic::Rectangle => paint.draw_box(c, self.box_bounds()),
            Mosaic::Brush => paint.draw_brush(c, &self.points, self.width),
        }
    }
    pub fn highlight(&self, c: &Canvas) {
        self.draw_color(c, alpha(BLUE, 168))
    }
    fn draw_color(&self, c: &Canvas, ink: u32) {
        let a = self.first();
        let b = self.last();
        let r = Rect::between(a, b);
        let width = self.width as f32;
        match self.tool {
            Tool::Rectangle => {
                if self.filled {
                    c.fill(r, ink)
                } else {
                    c.border(r.inflate(self.width / 2), ink, width)
                }
            }
            Tool::Ellipse => c.oval(r, ink, if self.filled { 0. } else { width }),
            Tool::Arrow => {
                let len = a.distance(b);
                if len < 1. {
                    return;
                }
                let dx = (b.x - a.x) as f32 / len;
                let dy = (b.y - a.y) as f32 / len;
                let d = (5. * width).min(len * 0.82);
                let x = b.x as f32 - dx * d;
                let y = b.y as f32 - dy * d;
                let p = |k: f32| Point::new((x - dy * k).round() as i32, (y + dx * k).round() as i32);
                c.line(a, p(0.), ink, width);
                let side = (2. * width).min(len * 0.6);
                c.polygon(&[p(-side), b, p(side)], ink)
            }
            Tool::Pen => c.stroke(&self.points, width, ink),
            Tool::Highlight => c.stroke(&self.points, (4. * width).max(10.), alpha(ink, 90)),
            Tool::Text => {
                let f = Font::body(self.size).wrap();
                let (w, h) = c.measure(&self.text, f, 65535);
                c.text(&self.text, Rect::new(a.x, a.y, w + 4, h + 4), f, ink)
            }
            Tool::Number => {
                let f = Font::body(self.size).bold().center();
                let diameter =
                    (c.measure(&self.text, f, 16000).0 + 6).max((self.size as f32 * 1.6).round() as _);
                let box_r = Rect::new(a.x - diameter / 2, a.y - diameter / 2, diameter, diameter);
                c.oval(box_r, ink, 0.);
                let rgb = [ink >> 16 & 255, ink >> 8 & 255, ink & 255];
                c.text(
                    &self.text,
                    box_r,
                    f,
                    if rgb.iter().max().unwrap() + rgb.iter().min().unwrap() > 316 { BLACK } else { WHITE },
                )
            }
            Tool::Mosaic if self.mosaic == Mosaic::Rectangle => {
                let r = self.box_bounds();
                c.fill(r, ink);
                c.border(r, BLUE, 1.)
            }
            Tool::Mosaic => c.stroke(&self.points, width, ink),
            _ => {}
        }
    }
}
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Stamp {
    pub text: String,
    pub color: u32,
    pub style: Watermark,
    pub frame: Rect,
}
impl Stamp {
    pub fn size(&self) -> i32 {
        if self.style.font_size > 0 {
            self.style.font_size
        } else {
            (self.frame.w / 24).clamp(16, 52)
        }
    }
    pub fn draw(&self, c: &Canvas, visible: Rect) {
        if self.text.trim().is_empty() || self.style.transparency == 100 || visible.empty() {
            return;
        }
        let px = self.size();
        let font = Font::body(px).bold();
        let (w, h) = c.measure(&self.text, font, 60000);
        let (w, h) = ((w + 6).max(1), (h + 5).max(1));
        let gap = (px as f32
            * match self.style.density {
                1 => 3.,
                2 => 1.75,
                4 => 0.55,
                5 => 0.2,
                _ => 1.,
            })
        .round() as i32;
        let step_x = w + gap * 3;
        let step_y = h + gap * 2;
        let alpha_value = (((100 - self.style.transparency) * 255 + 50) / 100) as u8;
        let angle = self.style.angle as f32;
        let (sin, cos) = angle.to_radians().sin_cos();
        let center = self.frame.center();
        // 在字样坐标系内限定可见行列，避免 3 万像素长图每一帧都遍历全文。
        let inv = |x: i32, y: i32| (cos * x as f32 + sin * y as f32, -sin * x as f32 + cos * y as f32);
        let (cx, cy) = (center.x as f32, center.y as f32);
        let mut min_x = f32::MAX;
        let mut min_y = f32::MAX;
        let mut max_x = f32::MIN;
        let mut max_y = f32::MIN;
        for x in [visible.x, visible.right()] {
            for y in [visible.y, visible.bottom()] {
                let (dx, dy) = inv(x - center.x, y - center.y);
                min_x = min_x.min(dx);
                min_y = min_y.min(dy);
                max_x = max_x.max(dx);
                max_y = max_y.max(dy);
            }
        }
        c.rotate(angle, cx, cy, || {
            for row in (min_y as i32 / step_y - 2)..=(max_y as i32 / step_y + 2) {
                let y = center.y + row * step_y - h / 2;
                for col in (min_x as i32 / step_x - 2)..=(max_x as i32 / step_x + 2) {
                    let x = center.x + col * step_x - w / 2 + (row & 1) * step_x / 2;
                    let r = Rect::new(x, y, w, h);
                    c.text(&self.text, r.shift(1, 1), font, alpha(0, alpha_value / 3));
                    c.text(&self.text, r, font, alpha(self.color, alpha_value));
                }
            }
        })
    }
}
