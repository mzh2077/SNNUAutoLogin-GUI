//! 连接规则校验（对应 `ConnectionRuleSet.Validate`）。
//!
//! C# 侧把规则序列化成 JSON 传进来，Rust 返回「空串 = 合法，否则是给用户看的中文原因」。
//! 校验顺序、提示文案与 C# 原实现逐条对齐。

use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct Rule {
    pub id: String,
    pub match_type: i32,
    pub ssid: String,
    pub account: String,
    pub operator: i32,
    pub enabled: bool,
    pub password_ref: String,
}

#[derive(Debug, Serialize)]
pub struct ValidateOutcome {
    pub ok: bool,
    pub error: String,
}

fn utf16_len(s: &str) -> usize {
    s.encode_utf16().count()
}

pub fn validate_rule(rule: Option<&Rule>, all: &[Rule]) -> ValidateOutcome {
    let outcome = |error: &str| ValidateOutcome {
        ok: error.is_empty(),
        error: error.to_string(),
    };

    let Some(rule) = rule else {
        return outcome("规则为空");
    };

    if rule.id.trim().is_empty() {
        return outcome("规则缺少标识");
    }

    if !(0..=2).contains(&rule.match_type) {
        return outcome("匹配方式无效");
    }

    if rule.match_type == 2 {
        let ssid = rule.ssid.trim();
        if ssid.is_empty() {
            return outcome("指定 SSID 的规则必须填写 SSID");
        }
        if utf16_len(ssid) > 32 {
            return outcome("SSID 不能超过 32 个字符");
        }
    } else if !rule.ssid.trim().is_empty() {
        return outcome("只有「无线（指定 SSID）」才能填写 SSID");
    }

    let account = rule.account.trim();
    if account.is_empty() {
        return outcome("账号不能为空");
    }
    if utf16_len(account) > 64 {
        return outcome("账号不能超过 64 个字符");
    }

    if !(0..=3).contains(&rule.operator) {
        return outcome("出口无效");
    }

    for other in all {
        if other.id == rule.id {
            continue;
        }
        if other.match_type != rule.match_type {
            continue;
        }

        match rule.match_type {
            0 => return outcome("有线只能配置一条规则"),
            1 => return outcome("无线（任意 SSID）只能配置一条规则"),
            _ => {
                let a = other.ssid.trim();
                let b = rule.ssid.trim();
                if a.eq_ignore_ascii_case(b) {
                    return outcome(&format!("SSID「{b}」已经有一条规则了"));
                }
            }
        }
    }

    outcome("")
}

#[cfg(test)]
mod tests {
    use super::*;

    fn rule(id: &str, mt: i32, ssid: &str, account: &str, op: i32) -> Rule {
        Rule {
            id: id.into(),
            match_type: mt,
            ssid: ssid.into(),
            account: account.into(),
            operator: op,
            enabled: true,
            password_ref: String::new(),
        }
    }

    #[test]
    fn validates_basic_fields() {
        assert!(validate_rule(Some(&rule("w", 0, "", "a", 1)), &[]).ok);
        assert_eq!(
            validate_rule(Some(&rule("", 0, "", "a", 1)), &[]).error,
            "规则缺少标识"
        );
        assert_eq!(
            validate_rule(Some(&rule("x", 9, "", "a", 1)), &[]).error,
            "匹配方式无效"
        );
        assert_eq!(
            validate_rule(Some(&rule("x", 2, " ", "a", 1)), &[]).error,
            "指定 SSID 的规则必须填写 SSID"
        );
        assert_eq!(
            validate_rule(Some(&rule("x", 1, "校园网", "a", 1)), &[]).error,
            "只有「无线（指定 SSID）」才能填写 SSID"
        );
        assert_eq!(
            validate_rule(Some(&rule("x", 0, "", " ", 1)), &[]).error,
            "账号不能为空"
        );
        assert_eq!(
            validate_rule(Some(&rule("x", 0, "", "a", 99)), &[]).error,
            "出口无效"
        );
        assert_eq!(
            validate_rule(Some(&rule("x", 2, "a".repeat(33).as_str(), "a", 1)), &[]).error,
            "SSID 不能超过 32 个字符"
        );
    }

    #[test]
    fn enforces_uniqueness_per_match_type() {
        let wired = rule("w1", 0, "", "a", 1);
        let wired2 = rule("w2", 0, "", "b", 1);
        assert_eq!(
            validate_rule(Some(&wired2), &[wired.clone()]).error,
            "有线只能配置一条规则"
        );

        let any = rule("a1", 1, "", "a", 1);
        let any2 = rule("a2", 1, "", "b", 1);
        assert_eq!(
            validate_rule(Some(&any2), &[any]).error,
            "无线（任意 SSID）只能配置一条规则"
        );

        let ssid1 = rule("s1", 2, "SNNU", "a", 1);
        let ssid2 = rule("s2", 2, "snnu", "b", 1);
        assert_eq!(
            validate_rule(Some(&ssid2), &[ssid1.clone()]).error,
            "SSID「snnu」已经有一条规则了"
        );
        // 同一条规则自身不参与唯一性比对
        assert!(validate_rule(Some(&ssid1), &[ssid1.clone()]).ok);
        // 不同匹配方式之间互不冲突
        assert!(validate_rule(Some(&wired), &[ssid1]).ok);
    }
}
