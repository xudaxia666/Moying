//! 禁用自动重定向、Cookie 和系统凭据。只有公开发行包下载可显式跟随受限的 HTTPS 跳转。
use crate::wide;
use anyhow::{bail, ensure, Context, Result};
use std::{
    ffi::c_void,
    net::IpAddr,
    ptr::{null, null_mut},
    sync::atomic::{AtomicBool, Ordering},
    time::{Duration, Instant},
};
use windows_sys::Win32::Networking::WinHttp::*;

fn check(cancel: &AtomicBool) -> Result<()> {
    ensure!(!cancel.load(Ordering::Acquire), "已取消");
    Ok(())
}

pub struct Url {
    host: String,
    port: u16,
    path: String,
    secure: bool,
    local: bool,
}
impl Url {
    pub fn parse(raw: &str, config: bool) -> Result<Self> {
        let invalid = "请填写不含凭证、查询参数和片段的 HTTPS 地址。本机可用 HTTP。";
        ensure!(
            !raw.contains(['#', '\\'])
                && (!config || !raw.contains('?'))
                && !raw.chars().any(|v| v.is_control() || v.is_whitespace()),
            "{invalid}"
        );
        let (scheme, rest) = raw.split_once("://").context(invalid)?;
        let secure = scheme.eq_ignore_ascii_case("https");
        let (authority, tail) = rest.split_once('/').unwrap_or((rest, ""));
        ensure!(!authority.is_empty() && !authority.contains(['@', '%', '?']), "{invalid}");
        let (host, port) = if authority.starts_with('[') {
            let (host, tail) = authority.strip_prefix('[').unwrap().split_once(']').context(invalid)?;
            ensure!(host.parse::<std::net::Ipv6Addr>().is_ok(), "{invalid}");
            (host, if tail.is_empty() { None } else { Some(tail.strip_prefix(':').context(invalid)?) })
        } else if let Some((host, port)) = authority.split_once(':') {
            (host, Some(port))
        } else {
            (authority, None)
        };
        ensure!(
            !host.is_empty() && (!host.contains(':') || host.parse::<std::net::Ipv6Addr>().is_ok()),
            "{invalid}"
        );
        let port = if let Some(s) = port {
            s.parse::<u16>().context(invalid)?
        } else if secure {
            443
        } else {
            80
        };
        ensure!(port > 0, "{invalid}");
        let local =
            host.eq_ignore_ascii_case("localhost") || host.parse::<IpAddr>().is_ok_and(|ip| ip.is_loopback());
        ensure!(secure || local && scheme.eq_ignore_ascii_case("http"), "{invalid}");
        let path = format!("/{tail}");
        Ok(Self { host: host.into(), port, path, secure, local })
    }
}

struct Internet(*mut c_void);
impl Internet {
    fn new(p: *mut c_void) -> Result<Self> {
        ensure!(!p.is_null(), "无法连接服务，请检查网络和接口地址。");
        Ok(Self(p))
    }
}
impl Drop for Internet {
    fn drop(&mut self) {
        unsafe {
            WinHttpCloseHandle(self.0);
        }
    }
}
pub struct Request {
    pub url: String,
    pub headers: String,
    pub body: Option<Vec<u8>>,
}
impl Request {
    pub fn get(url: String) -> Self {
        Self { url, headers: String::new(), body: None }
    }
    pub fn execute(
        &self,
        max: u64,
        cancel: &AtomicBool,
        mut receive: impl FnMut(&[u8]) -> Result<()>,
    ) -> Result<()> {
        self.send(max, cancel, &mut receive, false)?;
        Ok(())
    }
    fn send(
        &self,
        max: u64,
        cancel: &AtomicBool,
        receive: &mut impl FnMut(&[u8]) -> Result<()>,
        github: bool,
    ) -> Result<Option<String>> {
        let url = Url::parse(&self.url, false)?;
        check(cancel)?;
        let end = Instant::now() + Duration::from_secs(if self.body.is_none() { 180 } else { 90 });
        unsafe {
            let access =
                if url.local { WINHTTP_ACCESS_TYPE_NO_PROXY } else { WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY };
            let session = Internet::new(WinHttpOpen(wide("Moying/2.0").as_ptr(), access, null(), null(), 0))?;
            let timeout = if github { 20000 } else { 90000 };
            ensure!(WinHttpSetTimeouts(session.0, 15000, 15000, 20000, timeout) != 0, "无法设置请求超时。");
            let conn = Internet::new(WinHttpConnect(session.0, wide(&url.host).as_ptr(), url.port, 0))?;
            let method = wide(if self.body.is_some() { "POST" } else { "GET" });
            let req = Internet::new(WinHttpOpenRequest(
                conn.0,
                method.as_ptr(),
                wide(&url.path).as_ptr(),
                null(),
                null(),
                null(),
                if url.secure { WINHTTP_FLAG_SECURE } else { 0 },
            ))?;
            let flags = WINHTTP_DISABLE_AUTHENTICATION | WINHTTP_DISABLE_COOKIES | WINHTTP_DISABLE_REDIRECTS;
            ensure!(
                WinHttpSetOption(req.0, WINHTTP_OPTION_DISABLE_FEATURE, (&flags as *const u32).cast(), 4)
                    != 0,
                "无法禁用自动跳转，请求已取消。"
            );
            let headers = wide(&self.headers);
            let body = self.body.as_deref().unwrap_or(&[]);
            let len = u32::try_from(body.len())?;
            check(cancel)?;
            let sent = WinHttpSendRequest(
                req.0,
                headers.as_ptr(),
                (headers.len() - 1) as u32,
                if len == 0 { null() } else { body.as_ptr().cast() },
                len,
                len,
                0,
            ) != 0;
            if !sent || WinHttpReceiveResponse(req.0, null_mut()) == 0 {
                if github {
                    bail!("暂时无法连接 GitHub，请检查网络后重试。");
                }
                bail!("连接失败或超时，服务端可能已处理，请核实后再重试。");
            }
            let mut status = 0u32;
            let mut n = 4u32;
            ensure!(
                WinHttpQueryHeaders(
                    req.0,
                    WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                    null(),
                    (&mut status as *mut u32).cast(),
                    &mut n,
                    null_mut()
                ) != 0,
                "无法读取服务响应。"
            );
            if github && matches!(status, 301 | 302 | 303 | 307 | 308) {
                let mut location = vec![0u16; 8192];
                let mut size = (location.len() * 2) as u32;
                ensure!(
                    WinHttpQueryHeaders(
                        req.0,
                        WINHTTP_QUERY_LOCATION,
                        null(),
                        location.as_mut_ptr().cast(),
                        &mut size,
                        null_mut()
                    ) != 0,
                    "未能读取 GitHub 下载地址。"
                );
                return Ok(Some(String::from_utf16(&location[..size as usize / 2])?));
            }
            if github {
                ensure!(status == 200, "GitHub 返回 HTTP {status}，请稍后重试。");
            } else if !(200..300).contains(&status) {
                let why = match status {
                    401 | 403 => "请检查密钥和服务权限",
                    429 => "请求过于频繁或额度不足",
                    404 => "请检查接口地址或模型名称",
                    400 | 413 => "请检查语言、文本长度和引擎配置",
                    300..=399 => "出于隐私保护已阻止跳转",
                    _ => "服务未能完成请求",
                };
                bail!("HTTP {status}，{why}。")
            }
            let mut received = 0;
            let mut buffer = vec![0u8; 81920];
            loop {
                check(cancel)?;
                ensure!(Instant::now() < end, "请求超时，请核实结果后再重试。");
                let mut read = 0;
                ensure!(
                    WinHttpReadData(req.0, buffer.as_mut_ptr().cast(), buffer.len() as u32, &mut read) != 0,
                    "未能完整接收响应。"
                );
                if read == 0 {
                    break;
                }
                received += read as u64;
                ensure!(received <= max, "服务响应过大。");
                receive(&buffer[..read as usize])?;
            }
            check(cancel)?;
        }
        Ok(None)
    }
}

fn github_host(raw: &str, redirect: bool) -> Result<()> {
    let url = Url::parse(raw, false)?;
    ensure!(
        url.secure
            && url.port == 443
            && if redirect {
                matches!(
                    url.host.as_str(),
                    "release-assets.githubusercontent.com" | "objects.githubusercontent.com"
                )
            } else {
                matches!(url.host.as_str(), "github.com" | "api.github.com")
            },
        "已阻止非 GitHub 发行地址。"
    );
    Ok(())
}

/// 不接收自定义请求头和凭证。签名下载地址只在内存中使用，不写日志。
pub fn github_get(
    mut url: String,
    max: u64,
    cancel: &AtomicBool,
    mut receive: impl FnMut(&[u8]) -> Result<()>,
) -> Result<()> {
    for hop in 0..=3 {
        github_host(&url, hop != 0)?;
        let req = Request::get(url);
        match req.send(max, cancel, &mut receive, true)? {
            Some(next) => url = next,
            None => return Ok(()),
        }
    }
    bail!("GitHub 下载跳转次数过多。")
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_loopback_can_use_http() {
        for url in [
            "http://127.0.0.1:8080",
            "http://localhost/v1",
            "http://[::1]:8080/v1",
            "https://translate.example.org/v1",
        ] {
            assert!(Url::parse(url, true).is_ok(), "{url}")
        }
        for url in [
            "http://host.invalid",
            "http://localhost.evil.invalid/",
            "https://user@example.org/v1",
            "https://example.org/v1?q=1",
            "http://[::1]oops",
            "file:///hello",
            "https://localhost\r\nX: a",
        ] {
            assert!(Url::parse(url, true).is_err(), "{url}")
        }
    }
    #[test]
    fn release_redirects_are_restricted_to_github_assets() {
        assert!(github_host("https://release-assets.githubusercontent.com/a?x=1", true).is_ok());
        for url in [
            "https://release-assets.githubusercontent.com.test/a",
            "https://release-assets.githubusercontent.com@localhost/a",
            "https://objects.githubusercontent.com:444/a",
            "http://127.0.0.1/a",
            "https://github.com/a",
        ] {
            assert!(github_host(url, true).is_err());
        }
    }
    #[test]
    fn redirection_not_replayed() {
        use std::{
            io::{Read, Write},
            net::TcpListener,
        };
        let socket = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}/translate", socket.local_addr().unwrap());
        let handle = std::thread::spawn(move || {
            let (mut conn, _) = socket.accept().unwrap();
            let mut buffer = [0; 1024];
            let n = conn.read(&mut buffer).unwrap();
            assert!(String::from_utf8_lossy(&buffer[..n]).starts_with("POST /translate"));
            conn.write_all(b"HTTP/1.1 307 Temporary Redirect\r\nContent-Length: 0\r\nLocation: /other\r\nConnection: close\r\n\r\n").unwrap()
        });
        let req = Request { url, headers: String::new(), body: Some(b"sample".to_vec()) };
        assert!(req
            .execute(1024, &AtomicBool::new(false), |_| Ok(()))
            .unwrap_err()
            .to_string()
            .contains("307"));
        handle.join().unwrap();
    }
}
