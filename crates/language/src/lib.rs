//! 平台无关的图文接口。宿主只在启动时注册信任的系统桥接与本地引擎。
//! 识别结果一律是原图像素坐标，翻译授权只对当前一次动作有效。
pub mod cancel;
pub mod ocr;
pub mod rules;
pub mod translation;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Kind {
    System,
    Local,
    Online,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Availability {
    Ready,
    Download(u64),
    Configure,
    Unsupported,
}

#[derive(Clone, Copy, Debug)]
pub struct Provider {
    pub id: &'static str,
    pub label: &'static str,
    pub kind: Kind,
}
