//! 与 C# `System.Net.WebUtility.HtmlDecode` 行为对齐的最小 HTML 实体解码。
//!
//! 只覆盖门户页面里会出现的命名实体和十进制 / 十六进制数字实体；不认识的实体原样保留，
//! 和 .NET 的实现一致。

pub fn decode(input: &str) -> String {
    if !input.contains('&') {
        return input.to_string();
    }

    let mut out = String::with_capacity(input.len());
    let mut chars = input.char_indices().peekable();
    while let Some((i, ch)) = chars.next() {
        if ch != '&' {
            out.push(ch);
            continue;
        }

        let rest = &input[i + 1..];
        let Some(semi) = rest.find(';') else {
            out.push('&');
            continue;
        };
        if semi == 0 || semi > 12 {
            out.push('&');
            continue;
        }

        let entity = &rest[..semi];
        let decoded = if let Some(num) = entity.strip_prefix('#') {
            let code = if let Some(hex) = num.strip_prefix('x').or_else(|| num.strip_prefix('X')) {
                u32::from_str_radix(hex, 16).ok()
            } else {
                num.parse::<u32>().ok()
            };
            code.and_then(char::from_u32)
        } else {
            named_entity(entity)
        };

        match decoded {
            Some(c) => {
                out.push(c);
                let consumed = semi + 1;
                for _ in 0..consumed {
                    chars.next();
                }
            }
            None => out.push('&'),
        }
    }
    out
}

fn named_entity(name: &str) -> Option<char> {
    match name {
        "amp" => Some('&'),
        "lt" => Some('<'),
        "gt" => Some('>'),
        "quot" => Some('"'),
        "apos" => Some('\''),
        "nbsp" => Some('\u{00A0}'),
        "copy" => Some('\u{00A9}'),
        "reg" => Some('\u{00AE}'),
        "hellip" => Some('\u{2026}'),
        "mdash" => Some('\u{2014}'),
        "ndash" => Some('\u{2013}'),
        "ldquo" => Some('\u{201C}'),
        "rdquo" => Some('\u{201D}'),
        "lsquo" => Some('\u{2018}'),
        "rsquo" => Some('\u{2019}'),
        "middot" => Some('\u{00B7}'),
        "times" => Some('\u{00D7}'),
        "divide" => Some('\u{00F7}'),
        "deg" => Some('\u{00B0}'),
        "plusmn" => Some('\u{00B1}'),
        "laquo" => Some('\u{00AB}'),
        "raquo" => Some('\u{00BB}'),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::decode;

    #[test]
    fn decodes_named_and_numeric_entities() {
        assert_eq!(decode("a&amp;b"), "a&b");
        assert_eq!(decode("&lt;td&gt;"), "<td>");
        assert_eq!(decode("&#19978;&#x6D77;"), "上海");
        assert_eq!(decode("&nbsp;"), "\u{00A0}");
        assert_eq!(decode("&unknown;"), "&unknown;");
        assert_eq!(decode("1 < 2"), "1 < 2");
    }
}
