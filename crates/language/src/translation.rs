//! 翻译引擎按一个具体语言对创建。选择国内外在线服务、安装模型和使用已有本地资源
//! 是三种不同授权，不能在失败、超时或其它服务不可用时擅自互相替代。
use crate::{
    cancel::{check, Cancel},
    Availability, Kind, Provider,
};
use anyhow::{bail, ensure, Context, Result};

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum Intent {
    LocalOnly,
    DownloadAndTranslate,
    SendText,
}
pub struct Job<'a> {
    pub text: &'a str,
    pub allow_download: bool,
    pub cancel: &'a Cancel,
    pub progress: &'a mut dyn FnMut(i32),
}
pub trait Translator: Send {
    fn info(&self) -> Provider;
    fn status(&self) -> Availability;
    fn translate(&self, job: Job<'_>) -> Result<String>;
}

#[derive(Default)]
pub struct Engines {
    backends: Vec<Box<dyn Translator>>,
}
impl Engines {
    pub fn register(&mut self, p: impl Translator + 'static) -> Result<()> {
        let info = p.info();
        ensure!(
            !info.id.is_empty() && !self.backends.iter().any(|e| e.info().id == info.id),
            "翻译引擎标识无效或重复。"
        );
        self.backends.push(Box::new(p));
        Ok(())
    }
    pub fn available(&self) -> impl Iterator<Item = (Provider, Availability)> + '_ {
        self.backends.iter().map(|p| (p.info(), p.status()))
    }
    /// 先用设备上已经可用的本机能力。同为可用或都要下载时优先系统引擎。
    /// 这一选择只用于本地模式，绝不把未安装的语言对路由到已配置的在线引擎。
    pub fn preferred_local(&self) -> Option<(Provider, Availability)> {
        self.available()
            .filter(|(info, state)| {
                info.kind != Kind::Online && matches!(state, Availability::Ready | Availability::Download(_))
            })
            .min_by_key(|(info, state)| (*state != Availability::Ready, info.kind != Kind::System))
    }
    pub fn local(&self) -> Option<&'static str> {
        self.preferred_local().filter(|(_, s)| *s == Availability::Ready).map(|(p, _)| p.id)
    }
    pub fn run(
        &self,
        id: &str,
        intent: Intent,
        text: &str,
        cancel: &Cancel,
        progress: &mut dyn FnMut(i32),
    ) -> Result<String> {
        let provider = self.backends.iter().find(|e| e.info().id == id).context("所选翻译引擎不可用。")?;
        ensure!(!text.trim().is_empty(), "请输入要翻译的文字。");
        let network = provider.info().kind == Kind::Online;
        ensure!(
            network == (intent == Intent::SendText),
            "只有明确选择「发送并翻译」才能向在线服务提交原文。"
        );
        match provider.status() {
            Availability::Unsupported => bail!("当前语言组合不可用。"),
            Availability::Configure => bail!("请先配置翻译引擎。"),
            Availability::Download(_) if intent != Intent::DownloadAndTranslate => {
                bail!("需先确认下载语言包。")
            }
            _ => {}
        }
        check(cancel)?;
        let value = provider.translate(Job {
            text,
            allow_download: intent == Intent::DownloadAndTranslate,
            cancel,
            progress,
        })?;
        check(cancel)?;
        ensure!(!value.trim().is_empty(), "翻译引擎没有返回译文。");
        Ok(value)
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    use crate::cancel::token;
    struct Driver(&'static str, Kind, Availability);
    impl Translator for Driver {
        fn info(&self) -> Provider {
            Provider { id: self.0, label: self.0, kind: self.1 }
        }
        fn status(&self) -> Availability {
            self.2
        }
        fn translate(&self, job: Job<'_>) -> Result<String> {
            Ok(format!("{}/{}", self.0, job.text))
        }
    }
    #[test]
    fn only_allow_explicit_transfers() {
        let mut e = Engines::default();
        e.register(Driver("cloud", Kind::Online, Availability::Ready)).unwrap();
        assert_eq!(e.local(), None);
        assert!(e.preferred_local().is_none());
        e.register(Driver("missing", Kind::Local, Availability::Download(1234))).unwrap();
        assert_eq!(e.preferred_local().unwrap().0.id, "missing");
        assert_eq!(e.local(), None);
        e.register(Driver("unsupported", Kind::System, Availability::Unsupported)).unwrap();
        e.register(Driver("pack", Kind::Local, Availability::Ready)).unwrap();
        e.register(Driver("native", Kind::System, Availability::Download(123))).unwrap();
        assert_eq!(e.local(), Some("pack"));
        assert!(e.run("cloud", Intent::LocalOnly, "词", &token(), &mut |_| {}).is_err());
        assert!(e.run("native", Intent::LocalOnly, "词", &token(), &mut |_| {}).is_err());
        assert_eq!(e.run("pack", Intent::LocalOnly, "词", &token(), &mut |_| {}).unwrap(), "pack/词");
        e.register(Driver("native2", Kind::System, Availability::Ready)).unwrap();
        assert_eq!(e.local(), Some("native2"));
        let stop = token();
        stop.store(true, std::sync::atomic::Ordering::Release);
        assert!(e.run("native2", Intent::LocalOnly, "词", &stop, &mut |_| {}).is_err())
    }
}
