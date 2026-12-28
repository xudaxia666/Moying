//! 所有匹配在本机完成。OCR 结果和正则输入不进入日志，按 UTF-8 字节位置回映原图。
mod names;

use crate::{
    cancel::{check, Cancel},
    ocr::{Line, Recognition, Word},
};
use anyhow::{bail, ensure, Context, Result};
use bitmap::Rect;
use regex::{Regex, RegexBuilder};
use serde::{Deserialize, Serialize};
use std::{collections::HashSet, fs, path::Path, sync::LazyLock};
const BUILTINS: [(&str, &str, &str); 6] = [
    ("手机号", "遮住最后 4 位", r"(?:\+?86[-一]?)?1[3-9][0-9][-一]?[0-9]{4}[-一]?(?<mask>[0-9]{4})"),
    (
        "身份证",
        "遮住 18 位号码中的 8 位出生日期",
        r"[1-9][0-9]{5}[-一]?(?<mask>(?:18|19|20)[0-9]{6})[-一]?[0-9]{3}[0-9Xx×]",
    ),
    ("银行卡", "遮住最后 4 位", r"[1-9](?:[-一]?[0-9]){8,14}[-一]?(?<mask>[0-9](?:[-一]?[0-9]){3})"),
    (
        "姓名",
        "识别姓名字段和独立人名，仅保留首字",
        r"(?:真实|用户|客户|紧急)?(?:姓名|联系[.·]?人|收件人|收货人|寄件人|持卡人|开户人|户名|申请人|经办人|客户名|患者)[:=]?",
    ),
    (
        "邮箱",
        "遮住 @ 前的账号，保留域名",
        r"(?<mask>[A-Za-z0-9_+%-]+(?:[.·。][A-Za-z0-9_+%-]+)*)@(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?[.·。,°])+?[A-Za-z]{2,63}",
    ),
    (
        "验证码",
        "遮住验证码、动态码等字段的 4–8 位数字",
        r"(?:验(?:证|讠正)码|动态码|校验码|安全码|(?i:OTP|verificationcode))[为是]?[:=]?(?<mask>[0-9]{4,8})",
    ),
];
const PREVIEW: [(&str, &str); 3] = [
    ("身份证样式", r"[1-9][0-9]{16}[0-9Xx]"),
    ("手机号", r"(?:\+?86-?)?1[3-9][0-9]-?[0-9]{4}-?[0-9]{4}"),
    (
        "邮箱",
        r"[A-Za-z0-9_+%-]+(?:\.[A-Za-z0-9_+%-]+)*@(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?[.·。])+[A-Za-z]{2,63}",
    ),
];
fn regex(s: &str) -> Regex {
    Regex::new(s).expect("内置匹配式")
}
static ORDER: LazyLock<Regex> =
    LazyLock::new(|| regex(r"(?:订单|流水|运单|快递|合同|交易|单据)(?:编号|号码|号)?[:=《]?$"));
static CARD: LazyLock<Regex> = LazyLock::new(|| {
    regex(r"(?:卡号|银行卡|信用卡|借记卡|银行账号|收款账号|储蓄卡|(?i:bankcard|cardnumber))[:=《]?$")
});
static OTHER: LazyLock<Regex> = LazyLock::new(|| regex(r"号[^0-9]?$"));
static BANK_HINT: LazyLock<Regex> = LazyLock::new(|| regex(r"(?:银|钅艮|卡|账户|账号)[^0-9]{0,6}$"));
static DIGITS: LazyLock<Regex> = LazyLock::new(|| regex(r"[0-9SOIl]{4,}"));
static ID: LazyLock<Regex> = LazyLock::new(|| regex(BUILTINS[1].2));

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Rule {
    pub name: String,
    #[serde(default = "enabled")]
    pub enabled: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub keyword: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub pattern: Option<String>,
}
fn enabled() -> bool {
    true
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct File {
    version: i32,
    rules: Vec<Rule>,
}
impl Rule {
    pub fn keyword(s: &str) -> Self {
        Self { name: s.into(), enabled: true, keyword: Some(s.into()), pattern: None }
    }
    pub fn builtin(&self) -> bool {
        BUILTINS.iter().any(|e| e.0 == self.name)
    }
    pub fn hint(&self) -> String {
        if let Some(v) = BUILTINS.iter().find(|e| e.0 == self.name) {
            return v.1.into();
        }
        if let Some(keyword) = &self.keyword {
            format!("关键词　{keyword}")
        } else {
            format!("正则　{}", self.pattern.as_deref().unwrap_or(""))
        }
    }
    fn numeric(&self) -> bool {
        matches!(self.name.as_str(), "手机号" | "身份证" | "银行卡" | "验证码")
    }
    fn compile(&self) -> Result<Regex> {
        if let Some(b) = BUILTINS.iter().find(|b| self.name == b.0) {
            ensure!(
                self.keyword.is_none() && self.pattern.is_none(),
                "“{}”是内置规则，请为自定义规则换一个名称。",
                self.name
            );
            return Ok(regex(b.2));
        }
        let raw = match (&self.keyword, &self.pattern) {
            (Some(s), None) | (None, Some(s)) => s,
            _ => bail!("“{}”需填写 keyword 或 pattern 中的一项。", self.name),
        };
        ensure!(
            !raw.trim().is_empty() && raw.encode_utf16().count() <= 256,
            "“{}”内容长度应为 1–256 个字符。",
            self.name
        );
        let pattern = if self.keyword.is_some() {
            regex::escape(&normalize(raw).split_whitespace().collect::<String>())
        } else {
            // 兼容旧格式中的命名捕获。既不执行用户脚本，也不把不支持的表达式降为关键词。
            raw.replace("(?'mask'", "(?<mask>").replace(r"\p{IsCJKUnifiedIdeographs}", r"[\x{4e00}-\x{9fff}]")
        };
        let r = RegexBuilder::new(&pattern)
            .size_limit(2 * 1024 * 1024)
            .dfa_size_limit(512 * 1024)
            .build()
            .map_err(|_| {
                anyhow::anyhow!(
                    "“{}”的正则格式有误或过于复杂。请使用非回溯正则，可用 (?<mask>…) 指定遮盖部分。",
                    self.name
                )
            })?;
        ensure!(!r.is_match(""), "“{}”不能匹配空字符串。", self.name);
        Ok(r)
    }
}
pub fn defaults() -> Vec<Rule> {
    BUILTINS.iter().map(|b| Rule { name: b.0.into(), enabled: true, keyword: None, pattern: None }).collect()
}
fn validate(rules: &[Rule]) -> Result<()> {
    ensure!(!rules.is_empty() && rules.len() <= 128, "请提供 1–128 条打码规则。");
    let mut names = HashSet::new();
    for item in rules {
        let n = &item.name;
        ensure!(
            !n.is_empty()
                && n.trim() == n
                && n.encode_utf16().count() <= 64
                && !n.chars().any(char::is_control)
                && names.insert(n),
            "规则名应为 1–64 个字符，不能重复或带有首尾空格、换行。"
        );
        item.compile()?;
    }
    Ok(())
}
pub fn merge(existing: &[Rule], incoming: Vec<Rule>) -> Result<Vec<Rule>> {
    validate(&incoming)?;
    let mut result = existing.to_vec();
    for r in incoming {
        if let Some(p) = result.iter_mut().find(|item| item.name == r.name) {
            *p = r
        } else {
            result.push(r)
        }
    }
    ensure!(result.len() <= 128, "合并后最多支持 128 条打码规则。");
    Ok(result)
}
pub fn import(path: &Path, current: &[Rule]) -> Result<Vec<Rule>> {
    use std::io::Read;
    let mut bytes = Vec::new();
    fs::File::open(path)?.take(65537).read_to_end(&mut bytes)?;
    ensure!(bytes.len() <= 65536, "打码规则文件不能超过 64 KB。");
    let s = std::str::from_utf8(&bytes)
        .context("请使用 UTF-8 编码的打码规则文件。")?
        .trim_start_matches('\u{feff}');
    let incoming = if path.extension().is_some_and(|e| e.eq_ignore_ascii_case("txt")) {
        let mut seen = HashSet::new();
        s.split(['\r', '\n'])
            .map(str::trim)
            .filter(|v| !v.is_empty() && seen.insert(*v))
            .map(Rule::keyword)
            .collect()
    } else {
        let file: File = serde_json::from_str(s)
            .map_err(|e| anyhow::anyhow!("规则文件第 {} 行格式有误，请检查字段和 JSON 语法。", e.line()))?;
        ensure!(file.version == 1, "请使用 version 为 1 且包含 rules 列表的 JSON 规则文件。");
        file.rules
    };
    merge(current, incoming)
}
pub fn load(path: &Path) -> Result<Vec<Rule>> {
    if path.try_exists()? {
        import(path, &defaults())
    } else {
        Ok(defaults())
    }
}
pub fn serialize(rules: &[Rule]) -> Result<Vec<u8>> {
    validate(rules)?;
    let data = serde_json::to_vec_pretty(&File { version: 1, rules: rules.to_vec() })?;
    ensure!(data.len() <= 65536, "合并后的规则超过 64 KB，请减少规则后再保存。");
    Ok(data)
}
fn normalize(s: &str) -> String {
    use unicode_normalization::UnicodeNormalization;
    s.nfkc().collect()
}

#[derive(Debug, Clone)]
pub struct Candidate {
    pub name: String,
    pub bounds: Rect,
}

fn advance(c: char) -> i32 {
    match c {
        '\u{3000}'.. | '@' | 'W' | 'M' | 'm' | 'w' => 10,
        '.' | ':' | '-' | ' ' | 'i' | 'l' | 'I' | 'j' => 3,
        _ => 6,
    }
}
#[derive(Default)]
struct Run {
    text: String,
    positions: Vec<Rect>,
    spaces: Vec<usize>,
}
impl Run {
    fn bounds(&self, span: std::ops::Range<usize>) -> Rect {
        self.positions[span].iter().copied().fold(Rect::default(), Rect::union)
    }
}
fn runs(line: &Line, partial: bool) -> Vec<Run> {
    let mut result = vec![];
    let mut run = Run::default();
    let mut previous: Option<Rect> = None;
    for word in &line.words {
        let b = word.bounds;
        let sep = partial
            && (matches!(word.text.as_str(), ":" | "：" | "《") || run.text.ends_with([':', '=', '《']));
        if let Some(last) = previous {
            if b.x - last.right() > last.h.max(b.h) * (if sep { 16 } else { 10 }) / 10 && !run.text.is_empty()
            {
                result.push(std::mem::take(&mut run))
            }
        }
        let text = normalize(&word.text);
        let total = text.chars().map(advance).sum::<i32>().max(1);
        let split = partial && text.chars().count() <= b.w as usize;
        let mut offset = 0;
        for mut ch in text.chars() {
            let mut r = b;
            if split {
                let left = b.x + (b.w as i64 * offset as i64 / total as i64) as i32;
                offset += advance(ch);
                let right = b.x + ((b.w as i64 * offset as i64 + total as i64 - 1) / total as i64) as i32;
                r = Rect::edges(left, b.y, right, b.bottom());
            }
            if ch.is_whitespace() {
                if partial {
                    run.spaces.push(run.text.len());
                }
                continue;
            }
            if partial && matches!(ch, '–' | '—' | '−' | '‐') {
                ch = '-'
            }
            run.text.push(ch);
            // regex 返回 UTF-8 字节下标。分词拆箱按 Unicode 字符，不以字节数估算宽度。
            run.positions.extend(std::iter::repeat_n(r, ch.len_utf8()));
        }
        previous = Some(b);
    }
    if !run.text.is_empty() {
        result.push(run)
    }
    result
}
fn repair(raw: &str) -> String {
    DIGITS
        .replace_all(raw, |c: &regex::Captures<'_>| {
            let n = &c[0];
            let errors = n.bytes().filter(|b| !b.is_ascii_digit()).count();
            if errors == 0 || errors > 3.min(n.len() / 4) {
                return n.to_owned();
            }
            n.replace('S', "5").replace('O', "0").replace(['I', 'l'], "1")
        })
        .into()
}
fn is_bank(prefix: &str, value: &str) -> bool {
    if CARD.is_match(prefix) {
        return true;
    }
    if ORDER.is_match(prefix) || ID.is_match(value) || OTHER.is_match(prefix) && !BANK_HINT.is_match(prefix) {
        return false;
    }
    let digits: Vec<_> = value.bytes().filter(u8::is_ascii_digit).map(|c| c - b'0').collect();
    if digits.len() >= 16 && digits.starts_with(&[6, 2]) {
        return true;
    }
    if !matches!(digits.first(), Some(3..=6)) {
        return false;
    }
    let sum: usize = digits
        .iter()
        .rev()
        .enumerate()
        .map(|(i, &n)| {
            let v = if i % 2 == 1 { n * 2 } else { n };
            if v > 9 {
                v as usize - 9
            } else {
                v as usize
            }
        })
        .sum();
    sum.is_multiple_of(10)
}
struct Matcher {
    name: String,
    re: Regex,
    numeric: bool,
    has_mask: bool,
}
impl Matcher {
    fn apply(
        &self,
        run: &Run,
        value: &str,
        partial: bool,
        size: Rect,
        hits: &mut Vec<Candidate>,
        seen: &mut HashSet<Rect>,
    ) {
        let mut add = |b: Rect| {
            let dy = 3.max((b.h * 12 + 99) / 100);
            let dx = if partial { 1.max((b.h * 8 + 99) / 100) } else { dy };
            let rect = Rect::new(b.x - dx, b.y - dy, b.w + dx * 2, b.h + dy * 2).intersect(size);
            if !rect.empty() && seen.insert(rect) {
                hits.push(Candidate { name: self.name.clone(), bounds: rect })
            }
        };
        if self.name == "姓名" {
            names::find(run, &self.re, add);
            return;
        }
        for g in self.re.captures_iter(value) {
            let found = g.get(0).unwrap();
            let prefix = &value[..found.start()];
            let suffix = &value[found.end()..];
            let digit = |c: char| c.is_ascii_digit();
            match self.name.as_str() {
                "手机号" | "身份证" | "身份证样式" | "银行卡"
                    if prefix.ends_with(digit) || suffix.starts_with(digit) =>
                {
                    continue
                }
                "验证码" if suffix.starts_with(digit) => continue,
                _ => {}
            }
            if partial {
                match self.name.as_str() {
                    "手机号" if ORDER.is_match(prefix) => continue,
                    "银行卡" if !is_bank(prefix, found.as_str()) => continue,
                    "身份证"
                        if ORDER.is_match(prefix)
                            || CARD.is_match(prefix)
                            || chrono::NaiveDate::parse_from_str(&g["mask"], "%Y%m%d").is_err() =>
                    {
                        continue
                    }
                    _ => {}
                }
            }
            let selected = if self.has_mask { g.name("mask") } else { Some(found) };
            if let Some(m) = selected.filter(|m| !m.is_empty() && m.end() <= run.positions.len()) {
                add(run.bounds(m.range()));
            }
        }
    }
}

fn labeled(primary: &[Line], numbers: &[Line]) -> Vec<Line> {
    let mut out = Vec::new();
    for row in numbers {
        let mut start = 0;
        while start < row.words.len() {
            let b = row.words[start].bounds;
            let mut end = start + 1;
            while end < row.words.len() && row.words[end].bounds.x - row.words[end - 1].bounds.right() <= b.h
            {
                end += 1
            }
            let mut left: &[Word] = &[];
            let mut best = i32::MIN;
            for line in primary {
                for (i, w) in line.words.iter().enumerate() {
                    let r = w.bounds;
                    if r.right() <= b.x + 2
                        && b.x - r.right() <= 2 * b.h
                        && r.y < b.bottom()
                        && b.y < r.bottom()
                        && r.right() > best
                    {
                        left = &line.words[..=i];
                        best = r.right()
                    }
                }
            }
            let mut words = left.to_vec();
            words.extend_from_slice(&row.words[start..end]);
            out.push(Line { text: String::new(), words });
            start = end;
        }
    }
    out
}
pub fn detect(
    data: &Recognition,
    size: Rect,
    rules: Option<&[Rule]>,
    cancel: &Cancel,
) -> Result<Vec<Candidate>> {
    let partial = rules.is_some();
    let mut matchers = vec![];
    if let Some(rules) = rules {
        for rule in rules.iter().filter(|r| r.enabled) {
            let re = rule.compile()?;
            let has_mask = re.capture_names().flatten().any(|v| v == "mask");
            matchers.push(Matcher { name: rule.name.clone(), re, numeric: rule.numeric(), has_mask })
        }
        ensure!(!matchers.is_empty(), "请在「打码规则」中至少启用一条规则。")
    } else {
        for (n, expr) in PREVIEW {
            matchers.push(Matcher { name: n.into(), re: regex(expr), numeric: false, has_mask: false })
        }
    }
    let mut seen = HashSet::new();
    let mut result: Vec<Candidate> = vec![];
    for pass in 0..2 {
        if pass == 1 && (!partial || data.numbers.is_empty()) {
            continue;
        }
        let combined;
        let lines = if pass == 0 {
            &data.lines
        } else {
            combined = labeled(&data.lines, &data.numbers);
            &combined
        };
        let mut current = vec![];
        for line in lines {
            for run in runs(line, partial) {
                let repaired = repair(&run.text);
                for m in &matchers {
                    check(cancel)?;
                    if pass == 1 && !m.numeric {
                        continue;
                    }
                    m.apply(
                        &run,
                        if m.numeric { &repaired } else { &run.text },
                        partial,
                        size,
                        &mut current,
                        &mut seen,
                    )
                }
            }
        }
        if pass == 1 {
            current.retain(|v| !result.iter().any(|e| !e.bounds.intersect(v.bounds).empty()))
        }
        result.extend(current);
    }
    Ok(result)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::cancel::token;
    fn recognized(s: &str) -> Recognition {
        Recognition {
            lines: vec![Line {
                text: s.to_string(),
                words: vec![Word {
                    text: s.to_string(),
                    bounds: Rect::new(0, 5, s.chars().count() as i32 * 10, 21),
                }],
            }],
            ..Default::default()
        }
    }
    fn matches(s: &str) -> Vec<Candidate> {
        detect(&recognized(s), Rect::size(1500, 85), Some(&defaults()), &token()).unwrap()
    }
    #[test]
    fn positive_and_negative_samples() {
        for (s, name, x, end) in [
            ("13812345678", "手机号", 70, 110),
            ("１３９００１２３４５６", "手机号", 70, 110),
            ("1381234S678", "手机号", 70, 110),
            ("11010519491231002X", "身份证", 60, 140),
            ("11010520000229002x", "身份证", 60, 140),
            ("11010S19491231002×", "身份证", 60, 140),
            ("6222020123456789012", "银行卡", 150, 190),
            ("4111111111111111", "银行卡", 120, 160),
            ("姓名张三", "姓名", 30, 40),
            ("联系人李晓明", "姓名", 40, 60),
            ("收件人欧阳小明", "姓名", 40, 70),
            ("李大壮", "姓名", 10, 30),
            ("张磊", "姓名", 10, 20),
            ("王强", "姓名", 10, 20),
            ("欧阳明", "姓名", 10, 30),
            ("阿里布鲁•迪丽热巴", "姓名", 10, 90),
            ("姓名阿里布鲁·迪丽热巴", "姓名", 30, 110),
        ] {
            let found = matches(s);
            assert_eq!(found.len(), 1, "{s}");
            let b = found[0].bounds;
            assert_eq!(found[0].name, name);
            assert!((b.x - x).abs() <= 3 && (b.right() - end).abs() <= 3, "{s}: {b:?}");
        }
        for s in [
            "时间2026-12-27",
            "订单号6222020123456789012",
            "交易号4111111111111111",
            "1234567890123456",
            "11010520250231002X",
            "12812345678",
            "请核实姓名和详细地址",
            "张贴",
            "王者",
            "李子",
            "周末",
            "联系人",
            "手机号码",
            "周一",
            "高亮",
            "单元",
            "王者荣耀",
            "张贴公告",
            "明天上午开会",
            "设置·隐私",
            "订单.详情",
            "用户信息·个人设置",
            "哈哈哈哈哈哈",
            "138****1234",
            "姓名:张",
            "版本1.3.0",
        ] {
            assert!(matches(s).is_empty(), "{s}")
        }
        assert_eq!(matches("姓名：张小明，联系人：赵明，收件人：钱宁").len(), 3);
        assert_eq!(matches("邮箱：a+b@163.com，b.test@x.org").len(), 2);
        assert_eq!(matches("support@example℃om").len(), 1);
        assert_eq!(matches("短信验证码为61S9").len(), 1)
    }
    #[test]
    fn names_respect_boundaries_and_rule_selection() {
        let s = "李大壮，张磊，王强，阿里布鲁•迪丽热巴";
        let mut data = recognized(s);
        data.lines[0].words = s
            .chars()
            .enumerate()
            .map(|(i, ch)| Word { text: ch.to_string(), bounds: Rect::new(i as i32 * 10, 5, 10, 21) })
            .collect();
        let hits = detect(&data, Rect::size(1500, 85), Some(&defaults()), &token()).unwrap();
        assert_eq!(hits.len(), 4);
        for (hit, (start, end)) in hits.iter().zip([(10, 30), (50, 60), (80, 90), (110, 190)]) {
            assert_eq!(hit.name, "姓名");
            assert_eq!(hit.bounds, Rect::edges(start - 2, 2, end + 2, 29));
        }
        assert_eq!(matches("张磊、王强；李大壮").len(), 3);
        assert_eq!(matches("姓名：李大壮，联系人：王强").len(), 2);
        assert_eq!(matches("姓名：阿里布鲁·迪丽热巴电话13812345678").len(), 2);
        let mut rules = defaults();
        rules.iter_mut().find(|r| r.name == "姓名").unwrap().enabled = false;
        for selected in [None, Some(rules.as_slice())] {
            assert!(detect(&data, Rect::size(1500, 85), selected, &token()).unwrap().is_empty());
        }
    }
    #[test]
    fn names_survive_ocr_spacing_and_separator_errors() {
        for sep in ["·", "•", "・", "．", "*", "'", ""] {
            let text = format!("阿里布鲁 {sep} 迪丽热巴");
            let hits = matches(&text);
            assert_eq!(hits.len(), 1, "{text}");
            assert!(hits[0].bounds.x < 15 && hits[0].bounds.right() >= text.chars().count() as i32 * 10);
        }
        assert_eq!(matches("买买提·艾力").len(), 1);
        for text in ["阿 里 布 鲁 • 迪 丽 热 巴", "姓 名：欧 阳 小 明"] {
            let hits = matches(text);
            assert_eq!(hits.len(), 1, "{text}");
            assert!(hits[0].bounds.right() >= text.chars().count() as i32 * 10);
        }
        assert_eq!(matches("张 磊，王 强").len(), 2);
        assert_eq!(matches("李大壮 张磊 王强").len(), 3);
        assert_eq!(matches("李大壮，张舌，王强").len(), 3);
        assert_eq!(matches("联系人：郗钰筠").len(), 1);
        let mut data = recognized("张磊王强");
        data.lines[0].words = vec![
            Word { text: "张磊".into(), bounds: Rect::new(10, 5, 40, 20) },
            Word { text: "王".into(), bounds: Rect::new(64, 5, 20, 20) },
            Word { text: "强".into(), bounds: Rect::new(84, 5, 20, 20) },
        ];
        let hits = detect(&data, Rect::size(140, 85), Some(&defaults()), &token()).unwrap();
        assert_eq!(hits.len(), 2);
        assert_eq!(hits[0].bounds, Rect::edges(28, 2, 52, 28));
        assert_eq!(hits[1].bounds, Rect::edges(82, 2, 106, 28));
    }
    #[test]
    fn custom_nonbacktracking_and_import() {
        let dir = std::env::temp_dir().join(format!(
            "moying-rules-{}-{}",
            std::process::id(),
            std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap().as_nanos()
        ));
        std::fs::create_dir(&dir).unwrap();
        let example = dir.join("rules.json");
        fs::write(&example, include_bytes!("../../../docs/redaction-rules.example.json")).unwrap();
        let rules = import(&example, &defaults()).unwrap();
        assert_eq!(rules.len(), 8);
        let r = rules[6].compile().unwrap();
        assert_eq!(&r.captures("EMP-123456").unwrap()["mask"], "123456");
        let txt = dir.join("rules.txt");
        fs::write(&txt, "客服+01\n 客服+01\n\n样本").unwrap();
        let list = import(&txt, &rules).unwrap();
        assert_eq!(list.len(), 10);
        assert!(list[8].compile().unwrap().is_match("客服+01"));
        fs::write(&example, serialize(&list).unwrap()).unwrap();
        assert_eq!(list, load(&example).unwrap());
        for s in ["", "a*", "(?=x)", "(X)\\1"] {
            let rule = Rule { name: "测试".into(), enabled: true, keyword: None, pattern: Some(s.into()) };
            assert!(validate(&[rule]).is_err())
        }
        fs::remove_dir_all(dir).unwrap();
    }
}
