//! 本地识别和翻译只通过本机匿名管道传输原文。外部引擎由单独的显式发送动作调用。
use platform::http;
pub mod local;
mod native;
pub mod ocr;
pub mod online;
pub mod rules;
mod tess;
pub mod worker;

use language::{
    translation::{Engines, Job, Translator},
    Availability, Kind, Provider,
};
use online::{Engine, Profile};
impl Translator for local::Route {
    fn info(&self) -> Provider {
        Provider { id: "bergamot", label: "本地离线", kind: Kind::Local }
    }
    fn status(&self) -> Availability {
        match self.missing() {
            0 => Availability::Ready,
            n => Availability::Download(n),
        }
    }
    fn translate(&self, job: Job<'_>) -> anyhow::Result<String> {
        self.translate(job.text, job.allow_download, job.cancel, job.progress)
    }
}
struct Remote {
    profile: Profile,
    source: String,
    target: String,
}
impl Translator for Remote {
    fn info(&self) -> Provider {
        let e = self.profile.kind();
        Provider { id: e.key(), label: e.name(), kind: Kind::Online }
    }
    fn status(&self) -> Availability {
        if self.profile.validate().is_ok() {
            Availability::Ready
        } else {
            Availability::Configure
        }
    }
    fn translate(&self, job: Job<'_>) -> anyhow::Result<String> {
        self.profile.translate(&self.source, &self.target, job.text, job.cancel)
    }
}
/// Windows 组装点。系统适配器在这里注册，界面不能绕过引擎策略直接创建网络请求。
pub fn translation_engines(
    source: &str,
    target: &str,
    dir: &std::path::Path,
    profile: Option<Profile>,
) -> anyhow::Result<Engines> {
    let mut plugins = Engines::default();
    plugins.register(local::Route::new(source, target, dir)?)?;
    if let Some(p) = profile.filter(|p| p.kind() != Engine::Local) {
        plugins.register(Remote { profile: p, source: source.into(), target: target.into() })?;
    }
    Ok(plugins)
}
