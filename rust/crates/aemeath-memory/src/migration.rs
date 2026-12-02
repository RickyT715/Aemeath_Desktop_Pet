use crate::manager::CanonicalMemoryManager;
use anyhow::Result;
use serde_json::Value;
use std::path::Path;
use std::sync::Arc;

pub const V7_MIGRATION_MARKER: &str = "v7_legacy_json_to_sqlite";

#[derive(Debug, Clone, Default)]
pub struct MigrationReport {
    pub already_completed: bool,
    pub imported_items: usize,
    pub backed_up_files: Vec<String>,
}

/// One-time idempotent migration from legacy pre-V7 JSON memory files into single-track `assistant.db` (Schema v7).
/// Automatically classifies & encrypts L2 fields and backs up legacy files as `*.migrated.bak`.
pub struct LegacyMemoryMigrationService {
    memory: Arc<CanonicalMemoryManager>,
}

impl LegacyMemoryMigrationService {
    pub fn new(memory: Arc<CanonicalMemoryManager>) -> Self {
        Self { memory }
    }

    pub fn run_once(&self, data_dir: &Path) -> Result<MigrationReport> {
        let mut report = MigrationReport::default();
        if self.memory.db().has_migration_marker(V7_MIGRATION_MARKER)? {
            report.already_completed = true;
            return Ok(report);
        }

        let legacy_files = [
            ("core_memory.json", "fact", "semantic"),
            ("procedural_memory.json", "habit", "procedural"),
            ("observation_buffer.json", "observation", "episodic"),
            ("memory_store.json", "fact", "semantic"),
            ("memory_blocks.json", "profile", "semantic"),
        ];

        for (file_name, default_cat, default_type) in legacy_files {
            let path = data_dir.join(file_name);
            if !path.is_file() {
                continue;
            }
            if let Ok(raw) = std::fs::read_to_string(&path) {
                if let Ok(json) = serde_json::from_str::<Value>(&raw) {
                    let extracted = extract_strings_from_legacy_json(&json);
                    for (key, text) in extracted {
                        if let Ok(Some(_)) = self.memory.add_or_evolve_memory(
                            &text,
                            default_cat,
                            default_type,
                            &key,
                            None,
                            &format!("legacy_migration:{file_name}"),
                            0.80,
                            0.65,
                        ) {
                            report.imported_items += 1;
                        }
                    }
                }
            }
            let bak = data_dir.join(format!("{file_name}.migrated.bak"));
            if std::fs::rename(&path, &bak).is_ok() {
                report.backed_up_files.push(file_name.to_string());
            }
        }

        self.memory.db().record_migration_marker(
            V7_MIGRATION_MARKER,
            &format!(
                "imported={} backed_up={:?}",
                report.imported_items, report.backed_up_files
            ),
        )?;
        Ok(report)
    }
}

fn extract_strings_from_legacy_json(val: &Value) -> Vec<(String, String)> {
    let mut out = Vec::new();
    match val {
        Value::Object(map) => {
            for (k, v) in map {
                match v {
                    Value::String(s) if s.trim().len() >= 3 => {
                        out.push((k.clone(), s.trim().to_string()));
                    }
                    Value::Array(arr) => {
                        for elem in arr {
                            if let Some(s) = elem.as_str() {
                                if s.trim().len() >= 3 {
                                    out.push((String::new(), s.trim().to_string()));
                                }
                            } else if let Some(obj) = elem.as_object() {
                                if let Some(content) = obj
                                    .get("content")
                                    .or_else(|| obj.get("text"))
                                    .or_else(|| obj.get("fact"))
                                    .and_then(|x| x.as_str())
                                {
                                    if content.trim().len() >= 3 {
                                        out.push((String::new(), content.trim().to_string()));
                                    }
                                }
                            }
                        }
                    }
                    Value::Object(_) => {
                        out.extend(extract_strings_from_legacy_json(v));
                    }
                    _ => {}
                }
            }
        }
        Value::Array(arr) => {
            for elem in arr {
                out.extend(extract_strings_from_legacy_json(elem));
            }
        }
        _ => {}
    }
    out
}
