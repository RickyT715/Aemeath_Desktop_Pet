use aemeath_core::{AssistantDatabase, Reminder};
use anyhow::Result;
use chrono::{DateTime, Duration, Local, NaiveTime, TimeZone, Utc};
use regex::Regex;
use serde::{Deserialize, Serialize};
use std::sync::{Arc, LazyLock};

static REL_EN_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(?i)remind\s+me\s+in\s+(\d+)\s*(m|min|mins|minutes|h|hr|hrs|hours)\s+(?:to\s+)?(.+)",
    )
    .unwrap()
});
static REL_ZH_RE: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(\d+)\s*(分钟|小时)后?提醒我(.+)").unwrap());
static DAILY_ZH_RE: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"(每天|明天|今天)(?:早上|上午|下午|晚上)?\s*(\d{1,2})[:：点](\d{0,2})分?\s*提醒我(.+)",
    )
    .unwrap()
});

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DailyPlanItem {
    pub priority: String, // "P0" | "P1"
    pub time_label: String,
    pub title: String,
    pub source: String,
    pub conflict: bool,
    #[serde(default)]
    pub is_overdue: bool,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct RolloverReport {
    pub overdue_found: usize,
    pub rolled_over_ids: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DailyPlan {
    pub date_label: String,
    pub items: Vec<DailyPlanItem>,
    pub free_focus_slots: Vec<String>,
    pub summary_markdown: String,
}

/// Natural-language reminder parser + Daily Brief + AI/Local Daily Schedule Planner + Recipes.
pub struct DailyPlannerService {
    db: Arc<AssistantDatabase>,
}

impl DailyPlannerService {
    pub fn new(db: Arc<AssistantDatabase>) -> Self {
        Self { db }
    }

    /// Parses natural-language English or Chinese reminder expressions and persists to `assistant.db`.
    pub fn parse_and_create_reminder(&self, input: &str, source: &str) -> Result<Option<Reminder>> {
        let trimmed = input.trim();
        let now = Utc::now();

        let (title, due_utc, recurrence) = if let Some(caps) = REL_EN_RE.captures(trimmed) {
            let n: i64 = caps[1].parse().unwrap_or(15);
            let unit = caps[2].to_lowercase();
            let mins = if unit.starts_with('h') { n * 60 } else { n };
            (
                caps[3].trim().to_string(),
                now + Duration::minutes(mins),
                String::new(),
            )
        } else if let Some(caps) = REL_ZH_RE.captures(trimmed) {
            let n: i64 = caps[1].parse().unwrap_or(15);
            let mins = if &caps[2] == "小时" { n * 60 } else { n };
            (
                caps[3].trim().to_string(),
                now + Duration::minutes(mins),
                String::new(),
            )
        } else if let Some(caps) = DAILY_ZH_RE.captures(trimmed) {
            let day_word = &caps[1];
            let mut hour: u32 = caps[2].parse().unwrap_or(9);
            let min: u32 = caps[3].parse().unwrap_or(0);
            if (trimmed.contains("下午") || trimmed.contains("晚上")) && hour < 12 {
                hour += 12;
            }
            let today_local = Local::now().date_naive();
            let target_date = if day_word == "明天" {
                today_local + Duration::days(1)
            } else {
                today_local
            };
            let nt = NaiveTime::from_hms_opt(hour.min(23), min.min(59), 0).unwrap();
            let dt_local = Local
                .from_local_datetime(&target_date.and_time(nt))
                .single()
                .unwrap_or_else(Local::now);
            let rec = if day_word == "每天" {
                "daily".to_string()
            } else {
                String::new()
            };
            (
                caps[4].trim().to_string(),
                dt_local.with_timezone(&Utc),
                rec,
            )
        } else {
            return Ok(None);
        };

        let now_iso = now.to_rfc3339();
        let rem = Reminder {
            id: uuid::Uuid::new_v4().to_string(),
            title,
            notes: String::new(),
            due_at_utc: due_utc.to_rfc3339(),
            recurrence,
            status: "pending".to_string(),
            snoozed_until_utc: None,
            source: source.to_string(),
            created_at_utc: now_iso.clone(),
            updated_at_utc: now_iso,
        };
        self.db.upsert_reminder(&rem)?;
        Ok(Some(rem))
    }

    /// Lists pending reminders whose `due_at_utc` is strictly earlier than `now`.
    pub fn list_overdue_reminders(&self, now: DateTime<Utc>) -> Result<Vec<Reminder>> {
        let reminders = self.db.list_reminders(false)?;
        Ok(reminders
            .into_iter()
            .filter(|r| {
                r.status == "pending"
                    && DateTime::parse_from_rfc3339(&r.due_at_utc)
                        .map(|dt| dt.with_timezone(&Utc) < now)
                        .unwrap_or(false)
            })
            .collect())
    }

    /// Rolls overdue pending reminders forward to today in-place (zero duplicate rows, idempotent).
    pub fn rollover_overdue_reminders(&self) -> Result<RolloverReport> {
        self.rollover_overdue_reminders_at(Utc::now())
    }

    pub fn rollover_overdue_reminders_at(&self, now: DateTime<Utc>) -> Result<RolloverReport> {
        let overdue = self.list_overdue_reminders(now)?;
        let mut report = RolloverReport {
            overdue_found: overdue.len(),
            rolled_over_ids: Vec::new(),
        };
        if overdue.is_empty() {
            return Ok(report);
        }

        let local_now = now.with_timezone(&Local);
        let today_local = local_now.date_naive();
        let morning_local = Local
            .from_local_datetime(&today_local.and_time(NaiveTime::from_hms_opt(9, 0, 0).unwrap()))
            .single()
            .unwrap_or(local_now);
        let end_of_today_local = Local
            .from_local_datetime(&today_local.and_time(NaiveTime::from_hms_opt(23, 59, 0).unwrap()))
            .single()
            .unwrap_or(local_now);
        let candidate = (now + Duration::minutes(30)).max(morning_local.with_timezone(&Utc));
        let target_due_utc = candidate.min(end_of_today_local.with_timezone(&Utc));
        let target_iso = target_due_utc.to_rfc3339();
        let now_iso = now.to_rfc3339();

        for mut rem in overdue {
            rem.due_at_utc = target_iso.clone();
            if !rem.notes.contains("[Rolled over]") {
                if rem.notes.trim().is_empty() {
                    rem.notes = "[Rolled over]".to_string();
                } else {
                    rem.notes = format!("{} [Rolled over]", rem.notes.trim());
                }
            }
            rem.updated_at_utc = now_iso.clone();
            self.db.upsert_reminder(&rem)?;
            report.rolled_over_ids.push(rem.id);
        }

        Ok(report)
    }

    pub fn build_daily_brief(&self) -> Result<String> {
        let reminders = self.db.list_reminders(false)?;
        let overdue = self.list_overdue_reminders(Utc::now())?;
        let events = self.db.list_connector_items(Some("calendar_event"), 12)?;
        let recent_activity = self.db.list_recent_activity_sessions(5)?;
        let pending_tasks = self.db.list_tasks(Some("pending_approval"))?;

        let mut out = format!("## Daily Brief ({})\n", Local::now().format("%Y-%m-%d"));
        out.push_str(&format!(
            "- Active Reminders: **{}** (Overdue: **{}**)\n",
            reminders.len(),
            overdue.len()
        ));
        for r in reminders.iter().take(6) {
            let is_od = overdue.iter().any(|o| o.id == r.id);
            let tag = if is_od { " [OVERDUE]" } else { "" };
            out.push_str(&format!(
                "  - [ ] {} (due {}){tag}\n",
                r.title, r.due_at_utc
            ));
        }
        out.push_str(&format!("- Calendar Events: **{}**\n", events.len()));
        for e in events.iter().take(5) {
            out.push_str(&format!("  - {} @ {}\n", e.title, e.timestamp_utc));
        }
        out.push_str(&format!(
            "- Pending Approvals: **{}** | Recent Activity Sessions: **{}**\n",
            pending_tasks.len(),
            recent_activity.len()
        ));
        Ok(out)
    }

    /// Synthesizes reminders + `.ics`/Feishu calendar events into a prioritized timeline with conflict detection,
    /// overdue flagging, & free focus slots.
    pub fn build_daily_plan(&self) -> Result<DailyPlan> {
        let now = Utc::now();
        let reminders = self.db.list_reminders(false)?;
        let events = self.db.list_connector_items(Some("calendar_event"), 20)?;
        let date_label = Local::now().format("%Y-%m-%d").to_string();

        let mut timed: Vec<(u32, DailyPlanItem)> = Vec::new();
        for ev in &events {
            let mins = extract_local_minutes(&ev.timestamp_utc).unwrap_or(10 * 60);
            timed.push((
                mins,
                DailyPlanItem {
                    priority: "P0".to_string(),
                    time_label: format_hm(mins),
                    title: ev.title.clone(),
                    source: "calendar".to_string(),
                    conflict: false,
                    is_overdue: false,
                },
            ));
        }
        for rem in &reminders {
            let mins = extract_local_minutes(&rem.due_at_utc).unwrap_or(14 * 60);
            let is_overdue = rem.status == "pending"
                && DateTime::parse_from_rfc3339(&rem.due_at_utc)
                    .map(|dt| dt.with_timezone(&Utc) < now)
                    .unwrap_or(false);
            timed.push((
                mins,
                DailyPlanItem {
                    priority: if is_overdue {
                        "P0".to_string()
                    } else {
                        "P1".to_string()
                    },
                    time_label: format_hm(mins),
                    title: rem.title.clone(),
                    source: rem.source.clone(),
                    conflict: false,
                    is_overdue,
                },
            ));
        }

        timed.sort_by_key(|(m, _)| *m);

        // Detect conflicts within 30 minutes
        for i in 1..timed.len() {
            if timed[i].0.saturating_sub(timed[i - 1].0) < 30 {
                timed[i - 1].1.conflict = true;
                timed[i].1.conflict = true;
            }
        }

        // Compute free focus blocks (>=30m) between 09:00 (540) and 21:00 (1260)
        let mut cursor = 9 * 60u32;
        let end_of_day = 21 * 60u32;
        let mut free_slots = Vec::new();
        for &(m, _) in &timed {
            let clamped = m.clamp(cursor, end_of_day);
            if clamped.saturating_sub(cursor) >= 30 {
                free_slots.push(format!("{} - {}", format_hm(cursor), format_hm(clamped)));
            }
            cursor = (clamped + 45).min(end_of_day);
        }
        if end_of_day.saturating_sub(cursor) >= 30 {
            free_slots.push(format!("{} - {}", format_hm(cursor), format_hm(end_of_day)));
        }

        let items: Vec<DailyPlanItem> = timed.into_iter().map(|(_, it)| it).collect();
        let mut md = format!("# Daily Schedule Plan ({date_label})\n\n## Timeline\n");
        if items.is_empty() {
            md.push_str("- No scheduled items yet. Great day for deep focus!\n");
        } else {
            for it in &items {
                let conflict_flag = if it.conflict { " [CONFLICT]" } else { "" };
                let overdue_flag = if it.is_overdue { " [OVERDUE]" } else { "" };
                md.push_str(&format!(
                    "- **{}** [{}] {} ({}){overdue_flag}{conflict_flag}\n",
                    it.time_label, it.priority, it.title, it.source
                ));
            }
        }
        md.push_str("\n## Suggested Focus Slots\n");
        for slot in &free_slots {
            md.push_str(&format!("- {slot}\n"));
        }

        Ok(DailyPlan {
            date_label,
            items,
            free_focus_slots: free_slots,
            summary_markdown: md,
        })
    }

    /// Runs one of the 3 built-in workflow recipes (`morning-standup`, `inbox-triage`, `evening-retro`).
    pub fn run_workflow_recipe(&self, recipe_id: &str) -> Result<String> {
        match recipe_id {
            "morning-standup" => {
                let plan = self.build_daily_plan()?;
                Ok(format!("### Morning Standup\n{}", plan.summary_markdown))
            }
            "inbox-triage" => {
                let mails = self.db.list_connector_items(Some("email"), 10)?;
                let mut out = format!("### Inbox Triage ({} items)\n", mails.len());
                for m in mails {
                    out.push_str(&format!(
                        "- **{}** from `{}`: {}\n",
                        m.title,
                        m.sender,
                        m.preview_text.chars().take(100).collect::<String>()
                    ));
                }
                Ok(out)
            }
            "evening-retro" => {
                let sessions = self.db.list_recent_activity_sessions(12)?;
                let total_mins: f64 = sessions.iter().map(|s| s.duration_seconds / 60.0).sum();
                let completed = self
                    .db
                    .list_reminders(true)?
                    .into_iter()
                    .filter(|r| r.status == "completed")
                    .count();
                Ok(format!(
                    "### Evening Retro\n- Completed reminders: **{completed}**\n- Tracked focus time: **{total_mins:.1} min** across **{}** sessions\n",
                    sessions.len()
                ))
            }
            _ => self.build_daily_brief(),
        }
    }
}

fn extract_local_minutes(iso: &str) -> Option<u32> {
    let dt = DateTime::parse_from_rfc3339(iso).ok()?;
    let local = dt.with_timezone(&Local);
    use chrono::Timelike;
    Some(local.hour() * 60 + local.minute())
}

fn format_hm(mins: u32) -> String {
    format!("{:02}:{:02}", (mins / 60).min(23), mins % 60)
}
