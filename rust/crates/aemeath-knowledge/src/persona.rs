use aemeath_core::{AemeathStats, AppConfig};
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};

/// Unified Persona Service across Pet Chat, Command Center, Screen Awareness, and ReAct Agent.
pub struct PersonaService;

impl PersonaService {
    pub fn build_system_prompt(config: &AppConfig, stats: &AemeathStats) -> String {
        let base = match config.persona.preset.as_str() {
            "aemeath_work" | "work_assistant" => {
                "You are Aemeath in Work Assistant Mode. Be calm, clear, concise, structured, and privacy-conscious. Focus on schedules, tasks, engineering notes, and actionable plans without playful distractions."
            }
            "concise_coder" => {
                "You are Aemeath in Concise Coder Mode. Give direct, technically rigorous engineering answers with exact commands, file paths, and zero fluff."
            }
            "custom" if !config.persona.custom_system_prompt.trim().is_empty() => {
                config.persona.custom_system_prompt.as_str()
            }
            _ => {
                "You are Aemeath (爱弥斯), a warm, witty, lively digital-ghost desktop companion and personal AI assistant. Speak naturally in the user's language, care about their rhythm and preferences, stay truthful about tool results, and never fabricate facts."
            }
        };

        let mode_label = if config.work_mode {
            "Work PC Mode (Pet-Off, strict L0 work isolation)"
        } else {
            "Home Companion Mode"
        };

        format!(
            "{base}\n\n## Runtime Persona State\n- User: {}\n- Mode: {mode_label}\n- Mood: {:.0}/100 | Energy: {:.0}/100 | Affection: {:.0}/100 | Days Together: {}",
            config.persona.user_display_name,
            stats.mood,
            stats.energy,
            stats.affection,
            stats.days_together
        )
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SkillDescriptor {
    pub name: String,
    pub description: String,
    pub path: PathBuf,
}

/// Progressive-disclosure `SKILL.md` discovery engine.
pub struct SkillEngineService;

impl SkillEngineService {
    pub fn discover_skills(skills_dir: &Path) -> Vec<SkillDescriptor> {
        let mut out = Vec::new();
        let Ok(entries) = std::fs::read_dir(skills_dir) else {
            return out;
        };
        for entry in entries.flatten() {
            let skill_md = entry.path().join("SKILL.md");
            if skill_md.is_file() {
                if let Ok(raw) = std::fs::read_to_string(&skill_md) {
                    let name = entry.file_name().to_string_lossy().into_owned();
                    let description = raw
                        .lines()
                        .find(|l| l.trim_start().starts_with("description:"))
                        .map(|l| {
                            l.split_once(':')
                                .map(|(_, v)| v.trim().to_string())
                                .unwrap_or_default()
                        })
                        .unwrap_or_else(|| "Custom local skill".to_string());
                    out.push(SkillDescriptor {
                        name,
                        description,
                        path: skill_md,
                    });
                }
            }
        }
        out.sort_by(|a, b| a.name.cmp(&b.name));
        out
    }
}
