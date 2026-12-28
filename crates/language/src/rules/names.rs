//! 字段内沿用宽松匹配。没有标签时，只判断完整词段，不从连续的中文句子中截取姓名。
use super::Run;
use bitmap::Rect;
use regex::Regex;
use std::ops::Range;

const SURNAMES: &str = concat!(
    "王李张刘陈杨黄赵吴周徐孙马朱胡郭何林罗高郑梁谢宋唐许邓冯韩曹曾彭萧肖田董袁潘于蒋蔡余杜叶",
    "程苏魏吕丁任沈姚卢姜崔钟谭陆汪范金石廖贾夏韦付方白邹孟熊秦邱江尹薛闫段雷侯龙史陶黎贺顾毛",
    "郝龚邵万钱严覃武戴莫孔向汤安易乔文温康施柳邢邝赖梅洪翟齐傅常殷单郁欧蓝关樊葛苗颜岳凌季路",
    "俞霍甘庄曲童邸阮燕包鲁章滕鲍邬阎宁闻卓辛毕聂左景成庞裴伍翁浦舒祁祝隋骆尤倪",
);
const COMPOUND: &[&str] = &[
    "欧阳", "司马", "上官", "诸葛", "夏侯", "东方", "皇甫", "尉迟", "公孙", "慕容", "司徒", "令狐", "司空",
    "长孙", "宇文", "南宫", "端木", "独孤", "西门", "闻人",
];
// 无标签的短词很容易与菜单、日期、普通名词重合，用常见的名字末字再筛一次。
const GIVEN_ENDINGS: &str = concat!(
    "伟芳娜敏静丽强磊洋艳勇军杰娟涛明超秀霞平刚桂英华红梅丹鹏辉波斌宇浩然涵悦博欣婷晨鑫文佳雪",
    "宁阳东云飞亮豪凯林帅颖倩峰健龙翔睿玲慧燕蓉洁琳萍媛琦晶薇瑞君航俊娴妍雅璐琴莉兰琪蕾旭露珊",
    "蓓彬坤凡彤瑜远威皓天帆恒辰蕊泽维铭庆雨聪哲楠春松秋冬志忠胜锋喜旺生民彪壮虎兵建国德富贵海",
    "江山荣政成兴康安清祥友光昌达贤武星彭奇元福良烽乐潇轩晗尧栋毅昊韬昕冰洲锦伦玥桐萱伊萌月妤",
    "怡姗凤芝雯晴溪凝甜青婧柳美岚嫣晖卓钧一二三四五六七八九十丰石理新力骏剑震雷风曼依嘉田泰宏",
    "芸诚茜欢越菁彩钰玮爱家城南尘珂程润茹晟茗源婕澜菲娅翠竹可熙瑶宜双迪蔚诗捷顺晓宝花信宸",
);
const TRANSCRIPTION: &str = concat!(
    "阿艾爱安奥巴拜白贝比布博波达大戴丹德迪蒂杜多尔法菲弗福盖格古哈海汗赫胡华吉加杰金卡凯克库",
    "拉莱兰勒雷里丽莉利力林洛卢鲁罗马玛麦买曼梅美米明穆木默娜纳尼宁努诺帕普齐热日萨沙山什斯苏",
    "塔泰特提图托瓦维乌西希夏肖亚伊依耶尤玉扎泽哲兹祖娅香江赛吐合卜丁",
);

fn han(c: char) -> bool {
    ('\u{3400}'..='\u{9fff}').contains(&c)
}

fn next_field(s: &str) -> bool {
    ["手机", "电话", "地址", "联系", "性别", "身份", "邮箱", "年龄"].iter().any(|p| s.starts_with(p))
}

fn gap(run: &Run, i: usize) -> bool {
    let (a, b) = (run.positions[i - 1], run.positions[i]);
    run.spaces.binary_search(&i).is_ok() || (b.x - a.right()) * 2 >= a.h.max(b.h)
}

// Windows OCR 常按单字分框，不能把每个词框都当成姓名边界。逗号丢失时用字间距拆分名单。
fn parts(run: &Run, region: Range<usize>) -> Vec<Range<usize>> {
    let mut out = Vec::new();
    let mut start = region.start;
    let mut count = 0;
    for (offset, c) in run.text[region.clone()].char_indices() {
        let i = region.start + offset;
        if !han(c) {
            if start < i {
                out.push(start..i);
            }
            start = i + c.len_utf8();
            count = 0;
            continue;
        }
        let rest = &run.text[i..region.end];
        // 字字有空格时优先保留姓名整体，避免将复姓、音译名拦腰拆开。
        let separated = || {
            gap(run, i)
                && rest.chars().nth(1).is_some_and(han)
                && (SURNAMES.contains(c) || !gap(run, i + c.len_utf8()))
        };
        if count >= 2 && (next_field(rest) || separated()) {
            out.push(start..i);
            start = i;
            count = 0;
        }
        count += 1;
    }
    if start < region.end {
        out.push(start..region.end);
    }
    out
}

fn short(s: &str, list: bool) -> bool {
    let n = s.chars().count();
    if matches!(s, "周一" | "周二" | "周三" | "周四" | "周五" | "周六" | "高亮" | "高光" | "单元" | "夏天")
    {
        return false;
    }
    if (3..=4).contains(&n) && COMPOUND.iter().any(|p| s.starts_with(p)) {
        return true;
    }
    (2..=3).contains(&n)
        && s.starts_with(|c: char| SURNAMES.contains(c))
        && (s.ends_with(|c: char| GIVEN_ENDINGS.contains(c)) || list)
}

fn transliterated(s: &str, missing_dot: bool) -> bool {
    let n = s.chars().count();
    if !(2..=20).contains(&n) {
        return false;
    }
    let common = s.chars().filter(|&c| TRANSCRIPTION.contains(c)).count();
    if missing_dot {
        // 小字号下 OCR 有时完全漏掉间隔号，只接受高度符合音译用字的长词。
        n >= 6 && common + 1 >= n && !s.chars().all(|c| s.starts_with(c))
    } else {
        n <= 12 && common * 2 >= n
    }
}

fn mask(run: &Run, span: Range<usize>) -> Rect {
    let first = run.positions[span.start];
    let next = span.start + run.text[span.clone()].chars().next().unwrap().len_utf8();
    let rest = run.bounds(next..span.end);
    // 随包引擎有时把下一字左侧笔画算进首字，或把首字的左半边分给了逗号。
    // 只校正姓名遮盖的左缘，取字、关键词和其他规则继续使用原词框。
    let mut left = rest.x;
    if rest.x - first.right() > first.h / 4 {
        left = first.right();
    }
    let mut origin = first.x;
    if run.text[..span.start].ends_with([',', '、']) {
        let prev = run.positions[span.start - 1];
        if prev.h * 3 >= first.h * 2 && (0..=first.h / 2).contains(&(first.x - prev.x)) {
            origin = prev.x;
        }
    }
    if origin != first.x || first.w * 2 > first.h * 3 {
        left = left.min(origin + first.h * 11 / 10);
    }
    Rect::edges(left, rest.y, rest.right(), rest.bottom())
}

fn scan(run: &Run, region: Range<usize>, add: &mut impl FnMut(Rect)) {
    let text = &run.text;
    let words = parts(run, region.clone());
    let mut i = 0;
    while i < words.len() {
        let mut span = words[i].clone();
        let s = &text[span.clone()];
        let labeled = region.start != 0 && span.start == region.start;
        // 相邻两人都符合常见姓名时，允许名单中间的名字出现 OCR 错字。
        let list = i > 0
            && i + 1 < words.len()
            && matches!(&text[words[i - 1].end..span.start], "" | "," | "、" | ";")
            && matches!(&text[span.end..words[i + 1].start], "" | "," | "、" | ";")
            && short(&text[words[i - 1].clone()], false)
            && short(&text[words[i + 1].clone()], false);
        i += 1;
        let tagged = labeled && (2..=4).contains(&s.chars().count());
        let mut dotted = false;
        if labeled && s.chars().count() <= 12 || transliterated(s, false) {
            while let Some(next) = words.get(i) {
                let sep = &text[span.end..next.start];
                let part = &text[next.clone()];
                // 两种本地引擎会把间隔号读作半角点、星号或撇号。
                let dot = matches!(sep, "·" | "•" | "・" | "‧" | "∙" | "⋅" | "●");
                let joined = sep.is_empty() && transliterated(&text[span.start..next.end], true)
                    || labeled && dot && part.chars().count() <= 12
                    || (dot || matches!(sep, "." | "*" | "'" | ":")) && transliterated(part, false);
                if !joined || next_field(part) {
                    break;
                }
                span.end = next.end;
                dotted = true;
                i += 1;
            }
        }
        if dotted || tagged || short(s, list) || transliterated(s, true) {
            // 姓名无论分成多少个 OCR 词框，都只留首字，间隔号和后半段属于同一个可撤销区域。
            add(mask(run, span));
        }
    }
}

pub(super) fn find(run: &Run, labels: &Regex, mut add: impl FnMut(Rect)) {
    let mut start = 0;
    for m in labels.find_iter(&run.text) {
        if !m.as_str().ends_with([':', '=']) && run.text[..m.start()].ends_with(han) && !gap(run, m.start()) {
            continue;
        }
        scan(run, start..m.start(), &mut add);
        start = m.end();
    }
    scan(run, start..run.text.len(), &mut add);
}
