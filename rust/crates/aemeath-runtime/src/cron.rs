use aemeath_core::AutomationRule;
use anyhow::{anyhow, bail, Result};
use chrono::{DateTime, Datelike, Local, NaiveDateTime, Timelike, Utc};

/// Deterministic 5-field standard Cron expression matcher (`min hour dom month dow`)
/// for `automation_rules` (`trigger_kind = 'cron'`).
///
/// Field ranges:
/// - `minute`: `0..=59`
/// - `hour`: `0..=23`
/// - `day_of_month`: `1..=31`
/// - `month`: `1..=12`
/// - `day_of_week`: `0..=6` (0 = Sunday, 1 = Monday .. 6 = Saturday; `7` also accepted as Sunday)
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CronScheduleMatcher {
    minutes: Vec<bool>,
    hours: Vec<bool>,
    days_of_month: Vec<bool>,
    months: Vec<bool>,
    days_of_week: Vec<bool>,
}

impl CronScheduleMatcher {
    pub fn parse(expr: &str) -> Result<Self> {
        let fields: Vec<&str> = expr.split_whitespace().collect();
        if fields.len() != 5 {
            bail!(
                "Cron expression must have exactly 5 fields (min hour dom month dow), got {}",
                fields.len()
            );
        }

        let minutes = parse_field(fields[0], 0, 59, false)?;
        let hours = parse_field(fields[1], 0, 23, false)?;
        let days_of_month = parse_field(fields[2], 1, 31, false)?;
        let months = parse_field(fields[3], 1, 12, false)?;
        let days_of_week = parse_field(fields[4], 0, 6, true)?;

        Ok(Self {
            minutes,
            hours,
            days_of_month,
            months,
            days_of_week,
        })
    }

    pub fn matches(&self, dt: DateTime<Utc>) -> bool {
        self.matches_naive(dt.naive_utc())
    }

    /// Evaluates the 5-field cron schedule against local wall-clock time (matching C# ProactiveAutomationService).
    pub fn matches_local(&self, dt: DateTime<Local>) -> bool {
        self.matches_naive(dt.naive_local())
    }

    pub fn matches_naive(&self, dt: NaiveDateTime) -> bool {
        let min = dt.minute() as usize;
        let hour = dt.hour() as usize;
        let dom = dt.day() as usize;
        let month = dt.month() as usize;
        let dow = dt.weekday().num_days_from_sunday() as usize;

        self.minutes.get(min).copied().unwrap_or(false)
            && self.hours.get(hour).copied().unwrap_or(false)
            && self.days_of_month.get(dom).copied().unwrap_or(false)
            && self.months.get(month).copied().unwrap_or(false)
            && self.days_of_week.get(dow).copied().unwrap_or(false)
    }

    pub fn is_match(expr: &str, dt: DateTime<Utc>) -> Result<bool> {
        Ok(Self::parse(expr)?.matches(dt))
    }

    /// Evaluates whether an enabled `cron` `AutomationRule` should fire at `now_local`,
    /// enforcing per-minute deduplication against `rule.last_run_utc`.
    pub fn should_fire_rule(rule: &AutomationRule, now_local: DateTime<Local>) -> bool {
        if !rule.enabled || !rule.trigger_kind.eq_ignore_ascii_case("cron") {
            return false;
        }
        let Ok(matcher) = Self::parse(&rule.schedule_expr) else {
            return false;
        };
        if !matcher.matches_local(now_local) {
            return false;
        }
        if let Some(last_str) = rule.last_run_utc.as_deref() {
            if let Ok(last_dt) = DateTime::parse_from_rfc3339(last_str) {
                let last_local = last_dt.with_timezone(&Local);
                if last_local.year() == now_local.year()
                    && last_local.month() == now_local.month()
                    && last_local.day() == now_local.day()
                    && last_local.hour() == now_local.hour()
                    && last_local.minute() == now_local.minute()
                {
                    return false;
                }
            }
        }
        true
    }
}

fn parse_field(field: &str, min: u32, max: u32, allow_dow_seven: bool) -> Result<Vec<bool>> {
    let mut table = vec![false; (max as usize) + 1];
    let effective_max = if allow_dow_seven { 7 } else { max };

    for part in field.split(',') {
        let part = part.trim();
        if part.is_empty() {
            bail!("Empty cron token in field '{field}'");
        }
        let (range_part, step) = if let Some((lhs, rhs)) = part.split_once('/') {
            let s: u32 = rhs
                .trim()
                .parse()
                .map_err(|_| anyhow!("Invalid cron step '{rhs}'"))?;
            if s == 0 {
                bail!("Cron step must be > 0");
            }
            (lhs.trim(), s)
        } else {
            (part, 1u32)
        };

        let (start, end) = if range_part == "*" {
            (min, max)
        } else if let Some((a_str, b_str)) = range_part.split_once('-') {
            let a = parse_bound(a_str, min, effective_max)?;
            let b = parse_bound(b_str, min, effective_max)?;
            if a > b {
                bail!("Cron range start {a} > end {b} in '{part}'");
            }
            (a, b)
        } else {
            let v = parse_bound(range_part, min, effective_max)?;
            if part.contains('/') {
                (v, max)
            } else {
                (v, v)
            }
        };

        let mut cur = start;
        while cur <= end {
            let normalized = if allow_dow_seven && cur == 7 { 0 } else { cur };
            if let Some(slot) = table.get_mut(normalized as usize) {
                *slot = true;
            }
            match cur.checked_add(step) {
                Some(next) => cur = next,
                None => break,
            }
        }
    }

    Ok(table)
}

fn parse_bound(raw: &str, min: u32, max: u32) -> Result<u32> {
    let v: u32 = raw
        .trim()
        .parse()
        .map_err(|_| anyhow!("Invalid cron integer '{raw}'"))?;
    if v < min || v > max {
        bail!("Cron value {v} out of range {min}..={max}");
    }
    Ok(v)
}
