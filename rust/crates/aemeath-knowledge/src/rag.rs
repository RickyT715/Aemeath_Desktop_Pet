use aemeath_core::{
    build_fts5_or_query, expand_cjk_for_fts, AssistantDatabase, KnowledgeChunk, KnowledgeRoot,
};
use aemeath_memory::{
    is_strict_loopback_http_url, LocalSemanticHashEmbedder, OllamaEmbeddingProvider, VectorMathSq8,
    FALLBACK_MODEL_ID,
};
use anyhow::{bail, Result};
use chrono::Utc;
use regex::Regex;
use rusqlite::{params, OptionalExtension};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::{HashMap, HashSet};
use std::path::Path;
use std::sync::{Arc, LazyLock};
use walkdir::WalkDir;

const MAX_TEXT_FILE_BYTES: u64 = 1_048_576;
const CHUNK_LINES: usize = 24;
const CHUNK_OVERLAP: usize = 4;
const INDEXER_VERSION: &str = "v4.4-trunc-pem";

/// V9 KB lexical MMR trade-off parameter (`λ = 0.75`).
pub const KB_MMR_LAMBDA: f64 = 0.75_f64;
/// V9 maximum lines returned by `kb.expand_lines` per call (`<= 24`).
pub const MAX_EXPAND_LINES: usize = 24;
/// V9 maximum characters returned by `kb.expand_lines` per call (`<= 2,400`).
pub const MAX_EXPAND_CHARS: usize = 2_400;
/// V9 maximum source file size read by `kb.expand_lines` (`<= 256 KiB`).
pub const MAX_EXPAND_SOURCE_BYTES: u64 = 256 * 1024;

const ALLOWED_EXTS: &[&str] = &[
    "md", "txt", "rs", "cs", "py", "json", "yaml", "yml", "xml", "csv", "log", "toml", "ini",
    "html", "htm", "ts", "js", "rst", "sql",
];

static SECRET_PATTERNS: LazyLock<Vec<Regex>> = LazyLock::new(|| {
    vec![
        // Complete PEM private key block (including legacy Proc-Type/DEK-Info headers and blank lines).
        Regex::new(r"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----").unwrap(),
        // NEW-3: Truncated PEM private key block missing an END marker (covers legacy encrypted PEM
        // Proc-Type/DEK-Info headers, blank separator lines, and full-line Base64/Base64url body lines
        // including short unpadded 4+ char lines right after a blank separator, strictly anchored to
        // line-end so trailing prose with spaces/punctuation is untouched).
        Regex::new(r"(?m)-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[ \t]*\r?$(?:\r?\n[ \t]*[A-Za-z][A-Za-z0-9-]*:[ \t]*[^\r\n]+)*(?:\r?\n[ \t]*[A-Za-z0-9+/=_-]+[ \t]*\r?$|\r?\n(?:[ \t]*\r?\n)+[ \t]*(?:[A-Za-z0-9+/=_-]{4,}|[A-Za-z0-9+/=_-]+={1,2})[ \t]*\r?$)*").unwrap(),
        Regex::new(r"\b(?:sk-ant-|sk-proj-|sk-)[A-Za-z0-9\-_]{16,}\b").unwrap(),
        Regex::new(r"\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}\b").unwrap(),
        Regex::new(r"\bAIza[0-9A-Za-z\-_]{25,}\b").unwrap(),
        Regex::new(r"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b").unwrap(),
        Regex::new(r"(?i)(?:api[_-]?key|secret|password|token)\s*[:=]\s*['\x22]?[A-Za-z0-9\-_\.]{12,}['\x22]?").unwrap(),
    ]
});

/// Redacts live secrets/API keys/PEM blocks before text enters SQLite, breadcrumbs, or prompts.
/// Replaces every line inside a multi-line secret with `[REDACTED_SECRET]` so line counts stay
/// exact AND requesting middle lines of a PEM block can never leak raw bytes or empty lines.
pub fn redact_secrets(text: &str) -> (String, i32) {
    // NEW-3: Normalize CRLF and lone CR ('\r') to LF ('\n') BEFORE PEM redaction and line splitting
    // so lone-CR truncated PEM blocks (`-----BEGIN PRIVATE KEY-----\rMIIE...\r`) redact cleanly
    // with exact 1-for-1 line counts across LF, CRLF, and lone CR!
    let mut out = text.replace("\r\n", "\n").replace('\r', "\n");
    let mut count = 0i32;
    for re in SECRET_PATTERNS.iter() {
        let matches = re.find_iter(&out).count() as i32;
        if matches > 0 {
            count += matches;
            out = re
                .replace_all(&out, |caps: &regex::Captures<'_>| {
                    let nl = caps[0].bytes().filter(|&b| b == b'\n').count();
                    if nl == 0 {
                        "[REDACTED_SECRET]".to_string()
                    } else {
                        vec!["[REDACTED_SECRET]"; nl + 1].join("\n")
                    }
                })
                .into_owned();
        }
    }
    (out, count)
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct KnowledgeSearchHit {
    pub chunk_id: String,
    #[serde(default)]
    pub doc_id: String,
    pub relative_path: String,
    pub full_path: String,
    pub start_line: i32,
    pub end_line: i32,
    pub content: String,
    #[serde(default)]
    pub section_breadcrumb: String,
    pub score: f64,
    pub citation: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ExpandedChunkContext {
    pub doc_id: String,
    pub relative_path: String,
    pub start_line: i32,
    pub end_line: i32,
    pub content: String,
    pub citation: String,
}

#[derive(Debug, Clone, Default)]
pub struct IndexReport {
    pub root_id: String,
    pub files_indexed: usize,
    pub files_ignored: usize,
    pub chunks_created: usize,
    pub secrets_redacted: i32,
}

/// Local Knowledge Base (RAG v4): allowlisted folder indexing, `.aemeathignore` filtering,
/// Markdown `# / ## / ###` heading breadcrumbs (`section_breadcrumb`), secret redaction,
/// FTS5 CJK bigram BM25 + SQ8 SIMD vector search + RRF fusion + `expand_chunk_context` (`kb.expand_lines`)
/// + optional strict-loopback Qwen3 reranker.
pub struct LocalKnowledgeService {
    db: Arc<AssistantDatabase>,
    ollama_embed: Option<Arc<OllamaEmbeddingProvider>>,
    reranker_url: Option<String>,
}

impl LocalKnowledgeService {
    pub fn new(
        db: Arc<AssistantDatabase>,
        ollama_embed: Option<Arc<OllamaEmbeddingProvider>>,
        reranker_url: Option<String>,
    ) -> Self {
        let safe_reranker = reranker_url
            .map(|u| u.trim().trim_end_matches('/').to_string())
            .filter(|u| is_strict_loopback_http_url(u));
        Self {
            db,
            ollama_embed,
            reranker_url: safe_reranker,
        }
    }

    pub fn reranker_url(&self) -> Option<&str> {
        self.reranker_url.as_deref()
    }

    pub fn list_roots(&self) -> Result<Vec<KnowledgeRoot>> {
        self.db.with_read_conn(|c| {
            let mut stmt = c.prepare(
                "SELECT id, folder_path, display_name, added_at_utc, last_indexed_utc, doc_count
                 FROM knowledge_roots ORDER BY display_name ASC",
            )?;
            let rows = stmt.query_map([], |r| {
                Ok(KnowledgeRoot {
                    id: r.get(0)?,
                    folder_path: r.get(1)?,
                    display_name: r.get(2)?,
                    added_at_utc: r.get(3)?,
                    last_indexed_utc: r.get(4)?,
                    doc_count: r.get(5)?,
                })
            })?;
            Ok(rows.filter_map(Result::ok).collect())
        })
    }

    pub fn remove_root(&self, root_id: &str) -> Result<bool> {
        self.db.with_conn(|c| {
            c.execute(
                "DELETE FROM knowledge_chunks_fts WHERE chunk_id IN (
                    SELECT kc.id FROM knowledge_chunks kc
                    JOIN knowledge_documents kd ON kd.id = kc.doc_id
                    WHERE kd.root_id = ?1
                 )",
                params![root_id],
            )?;
            let changed = c.execute("DELETE FROM knowledge_roots WHERE id=?1", params![root_id])?;
            Ok(changed > 0)
        })
    }

    /// Indexes an allowlisted local directory (rejects UNC paths & symlink escapes).
    pub fn index_folder(&self, folder: &Path, display_name: Option<&str>) -> Result<IndexReport> {
        let folder_str = folder.to_string_lossy();
        if folder_str.starts_with(r"\\") || folder_str.starts_with("//") {
            bail!("UNC network paths are rejected for Local Knowledge Base");
        }
        let canonical_root = std::fs::canonicalize(folder)?;
        if !canonical_root.is_dir() {
            bail!("Knowledge root must be a directory");
        }

        let now = Utc::now().to_rfc3339();
        let canonical_str = canonical_root.to_string_lossy().into_owned();
        let name = display_name.map(str::to_string).unwrap_or_else(|| {
            canonical_root
                .file_name()
                .and_then(|n| n.to_str())
                .unwrap_or("Knowledge")
                .to_string()
        });

        let root_id: String = self.db.with_conn(|c| {
            let existing: Option<String> = c
                .query_row(
                    "SELECT id FROM knowledge_roots WHERE folder_path=?1",
                    params![canonical_str],
                    |r| r.get(0),
                )
                .ok();
            let id = existing.unwrap_or_else(|| uuid::Uuid::new_v4().to_string());
            c.execute(
                "INSERT INTO knowledge_roots(id, folder_path, display_name, added_at_utc, last_indexed_utc, doc_count)
                 VALUES (?1,?2,?3,?4,?4,0)
                 ON CONFLICT(folder_path) DO UPDATE SET display_name=excluded.display_name, last_indexed_utc=excluded.last_indexed_utc",
                params![id, canonical_str, name, now],
            )?;
            Ok(id)
        })?;

        let mut report = IndexReport {
            root_id: root_id.clone(),
            ..Default::default()
        };

        let ignore_patterns = load_aemeathignore(&canonical_root);

        // Collect & chunk all files in memory first, then commit the entire folder in ONE SQLite WAL transaction!
        let mut prepared_docs = Vec::new();
        for entry in WalkDir::new(&canonical_root)
            .follow_links(false)
            .into_iter()
            .flatten()
        {
            let path = entry.path();
            if !path.is_file() || entry.path_is_symlink() {
                continue;
            }
            let Ok(canon_file) = std::fs::canonicalize(path) else {
                continue;
            };
            if !canon_file.starts_with(&canonical_root) {
                continue;
            }
            let rel_path = canon_file
                .strip_prefix(&canonical_root)
                .unwrap_or(&canon_file)
                .to_string_lossy()
                .replace('\\', "/");
            let file_name = canon_file
                .file_name()
                .and_then(|n| n.to_str())
                .unwrap_or("");
            if is_ignored_path(&rel_path, file_name, &ignore_patterns) {
                report.files_ignored += 1;
                continue;
            }

            let Some(ext) = path
                .extension()
                .and_then(|e| e.to_str())
                .map(|e| e.to_lowercase())
            else {
                continue;
            };
            if !ALLOWED_EXTS.contains(&ext.as_str()) {
                continue;
            }
            let Ok(meta) = entry.metadata() else { continue };
            if meta.len() == 0 || meta.len() > MAX_TEXT_FILE_BYTES {
                continue;
            }
            let Ok(raw_text) = std::fs::read_to_string(&canon_file) else {
                continue;
            };
            let full_path = canon_file.to_string_lossy().into_owned();
            let is_markdown = matches!(ext.as_str(), "md" | "markdown" | "mdx");
            let (doc_id, content_hash, line_count, chunks, redacted) =
                Self::prepare_document_chunks(&raw_text, is_markdown);
            report.files_indexed += 1;
            report.chunks_created += chunks.len();
            report.secrets_redacted += redacted;
            prepared_docs.push((
                doc_id,
                rel_path,
                full_path,
                content_hash,
                line_count,
                chunks,
            ));
        }

        let commit_now = Utc::now().to_rfc3339();
        let seen_paths: HashSet<&str> = prepared_docs
            .iter()
            .map(|(_, _, full_path, _, _, _)| full_path.as_str())
            .collect();
        self.db.with_conn(|c| {
            c.execute_batch("BEGIN IMMEDIATE;")?;
            let res: Result<()> = (|| {
                let mut check_existing = c.prepare(
                    "SELECT id, content_hash FROM knowledge_documents WHERE full_path=?1",
                )?;
                let mut del_fts = c.prepare(
                    "DELETE FROM knowledge_chunks_fts WHERE chunk_id IN (SELECT id FROM knowledge_chunks WHERE doc_id=?1)",
                )?;
                let mut del_doc = c.prepare("DELETE FROM knowledge_documents WHERE id=?1")?;
                let mut ins_doc = c.prepare(
                    "INSERT INTO knowledge_documents(id, root_id, relative_path, full_path, content_hash, line_count, indexed_at_utc)
                     VALUES (?1,?2,?3,?4,?5,?6,?7)",
                )?;
                let mut ins_chunk = c.prepare(
                    "INSERT INTO knowledge_chunks(id, doc_id, start_line, end_line, content, redacted_count, section_breadcrumb)
                     VALUES (?1,?2,?3,?4,?5,?6,?7)",
                )?;
                let mut ins_fts = c.prepare(
                    "INSERT INTO knowledge_chunks_fts(chunk_id, content) VALUES (?1,?2)",
                )?;
                let mut ins_vec = c.prepare(
                    "INSERT INTO knowledge_chunk_vectors(chunk_id, model, dimensions, vector_blob, quantization, scale)
                     VALUES (?1,?2,?3,?4,'sq8',?5)",
                )?;

                // Purge deleted OR newly `.aemeathignore`-excluded documents for this root
                {
                    let mut existing_root_docs = c.prepare(
                        "SELECT id, full_path FROM knowledge_documents WHERE root_id=?1",
                    )?;
                    let stale: Vec<(String, String)> = existing_root_docs
                        .query_map(params![root_id], |r| {
                            Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?))
                        })?
                        .filter_map(Result::ok)
                        .filter(|(_, fp)| !seen_paths.contains(fp.as_str()))
                        .collect();
                    drop(existing_root_docs);
                    for (stale_id, _) in stale {
                        del_fts.execute(params![stale_id])?;
                        del_doc.execute(params![stale_id])?;
                    }
                }

                for (doc_id, rel_path, full_path, content_hash, line_count, chunks) in &prepared_docs {
                    let existing: Option<(String, String)> = check_existing
                        .query_row(params![full_path], |r| Ok((r.get(0)?, r.get(1)?)))
                        .ok();
                    if let Some((old_doc_id, old_hash)) = existing {
                        if old_hash == *content_hash {
                            continue;
                        }
                        del_fts.execute(params![old_doc_id])?;
                        del_doc.execute(params![old_doc_id])?;
                    }
                    ins_doc.execute(params![
                        doc_id, root_id, rel_path, full_path, content_hash, line_count, commit_now
                    ])?;
                    for (ch, expanded_fts, blob, scale) in chunks {
                        ins_chunk.execute(params![
                            ch.id,
                            ch.doc_id,
                            ch.start_line,
                            ch.end_line,
                            ch.content,
                            ch.redacted_count,
                            ch.section_breadcrumb
                        ])?;
                        ins_fts.execute(params![ch.id, expanded_fts])?;
                        ins_vec.execute(params![
                            ch.id, FALLBACK_MODEL_ID, blob.len() as i32, blob, *scale as f64
                        ])?;
                    }
                }
                c.execute(
                    "UPDATE knowledge_roots SET doc_count=?1, last_indexed_utc=?2 WHERE id=?3",
                    params![report.files_indexed as i32, commit_now, root_id],
                )?;
                Ok(())
            })();
            match res {
                Ok(()) => c.execute_batch("COMMIT;")?,
                Err(e) => {
                    let _ = c.execute_batch("ROLLBACK;");
                    return Err(e);
                }
            }
            Ok(())
        })?;

        Ok(report)
    }

    #[allow(clippy::type_complexity)]
    fn prepare_document_chunks(
        raw_text: &str,
        is_markdown: bool,
    ) -> (
        String,
        String,
        i32,
        Vec<(KnowledgeChunk, String, Vec<u8>, f32)>,
        i32,
    ) {
        // Versioned hash forces clean re-indexing of unchanged V7/V8 docs (redacted breadcrumbs + v2 vectors)
        let content_hash = format!(
            "{INDEXER_VERSION}:{}",
            hex::encode(Sha256::digest(raw_text.as_bytes()))
        );
        // P0-09 Fix: Redact document text BEFORE computing Markdown `# / ## / ###` breadcrumbs
        // so secrets inside headings NEVER enter section_breadcrumb, FTS5, vectors, or citations!
        let (redacted_full, total_redacted) = redact_secrets(raw_text);
        let normalized_raw = raw_text.replace("\r\n", "\n").replace('\r', "\n");
        let lines: Vec<&str> = redacted_full.lines().collect();
        let raw_lines: Vec<&str> = normalized_raw.lines().collect();
        let line_count = lines.len() as i32;
        let doc_id = uuid::Uuid::new_v4().to_string();
        let line_breadcrumbs = if is_markdown {
            compute_markdown_breadcrumbs(&lines)
        } else {
            vec![String::new(); lines.len()]
        };
        let mut chunks = Vec::new();

        let step = (CHUNK_LINES - CHUNK_OVERLAP).max(1);
        let mut start = 0usize;
        while start < lines.len() {
            let end = (start + CHUNK_LINES).min(lines.len());
            let clean = lines[start..end].join("\n");
            let chunk_redacted = if start < raw_lines.len() {
                let raw_end = end.min(raw_lines.len());
                redact_secrets(&raw_lines[start..raw_end].join("\n")).1
            } else {
                0
            };
            if !clean.trim().is_empty() {
                let breadcrumb = line_breadcrumbs[start..end]
                    .iter()
                    .rev()
                    .find(|b| !b.is_empty())
                    .cloned()
                    .unwrap_or_default();
                let indexed_text = if breadcrumb.is_empty() {
                    clean.clone()
                } else {
                    format!("{breadcrumb}\n{clean}")
                };
                let vec = LocalSemanticHashEmbedder::embed(&indexed_text);
                let (blob, scale) = VectorMathSq8::quantize_sq8(&vec);
                let expanded = expand_cjk_for_fts(&indexed_text);
                chunks.push((
                    KnowledgeChunk {
                        id: uuid::Uuid::new_v4().to_string(),
                        doc_id: doc_id.clone(),
                        start_line: (start + 1) as i32,
                        end_line: end as i32,
                        content: clean,
                        redacted_count: chunk_redacted,
                        section_breadcrumb: breadcrumb,
                    },
                    expanded,
                    blob,
                    scale,
                ));
            }
            if end == lines.len() {
                break;
            }
            start += step;
        }
        (doc_id, content_hash, line_count, chunks, total_redacted)
    }

    pub fn index_document_text(
        &self,
        root_id: &str,
        relative_path: &str,
        full_path: &str,
        raw_text: &str,
    ) -> Result<(usize, i32)> {
        let is_markdown = relative_path.to_lowercase().ends_with(".md");
        let (doc_id, content_hash, line_count, chunks, total_redacted) =
            Self::prepare_document_chunks(raw_text, is_markdown);
        let now = Utc::now().to_rfc3339();
        let created = chunks.len();

        self.db.with_conn(|c| {
            // Skip unchanged document if hash matches
            let existing: Option<(String, String)> = c
                .query_row(
                    "SELECT id, content_hash FROM knowledge_documents WHERE full_path=?1",
                    params![full_path],
                    |r| Ok((r.get(0)?, r.get(1)?)),
                )
                .ok();
            if let Some((old_doc_id, old_hash)) = existing {
                if old_hash == content_hash {
                    return Ok(());
                }
                c.execute(
                    "DELETE FROM knowledge_chunks_fts WHERE chunk_id IN (SELECT id FROM knowledge_chunks WHERE doc_id=?1)",
                    params![old_doc_id],
                )?;
                c.execute("DELETE FROM knowledge_documents WHERE id=?1", params![old_doc_id])?;
            }

            c.execute(
                "INSERT INTO knowledge_documents(id, root_id, relative_path, full_path, content_hash, line_count, indexed_at_utc)
                 VALUES (?1,?2,?3,?4,?5,?6,?7)",
                params![doc_id, root_id, relative_path, full_path, content_hash, line_count, now],
            )?;

            let mut ins_chunk = c.prepare(
                "INSERT INTO knowledge_chunks(id, doc_id, start_line, end_line, content, redacted_count, section_breadcrumb)
                 VALUES (?1,?2,?3,?4,?5,?6,?7)",
            )?;
            let mut ins_fts = c.prepare(
                "INSERT INTO knowledge_chunks_fts(chunk_id, content) VALUES (?1,?2)",
            )?;
            let mut ins_vec = c.prepare(
                "INSERT INTO knowledge_chunk_vectors(chunk_id, model, dimensions, vector_blob, quantization, scale)
                 VALUES (?1,?2,?3,?4,'sq8',?5)",
            )?;

            for (ch, expanded, blob, scale) in &chunks {
                ins_chunk.execute(params![
                    ch.id,
                    ch.doc_id,
                    ch.start_line,
                    ch.end_line,
                    ch.content,
                    ch.redacted_count,
                    ch.section_breadcrumb
                ])?;
                ins_fts.execute(params![ch.id, expanded])?;
                ins_vec.execute(params![
                    ch.id, FALLBACK_MODEL_ID, blob.len() as i32, blob, *scale as f64
                ])?;
            }
            Ok(())
        })?;

        Ok((created, total_redacted))
    }

    /// ReadAgent / V9 hardened `kb.expand_lines`:
    /// - Enforces live symlink rejection, canonical allowlisted root confinement, and `.aemeathignore` check
    /// - Enforces `<= 256 KiB` source file size cap before reading into memory
    /// - Enforces live `content_hash` staleness check against indexed document version
    /// - Runs whole-document `redact_secrets` BEFORE line slicing (CRLF + lone-CR truncated PEM safe)
    /// - Bounds returned slice to `<= 24` lines and `<= 2,400` chars
    pub fn expand_chunk_context(
        &self,
        doc_id: &str,
        start_line: i32,
        end_line: i32,
        pad_lines: i32,
    ) -> Result<Option<ExpandedChunkContext>> {
        let row: Option<(String, String, String, String)> = self.db.with_read_conn(|c| {
            c.query_row(
                "SELECT kd.relative_path, kd.full_path, kr.folder_path, kd.content_hash
                 FROM knowledge_documents kd
                 JOIN knowledge_roots kr ON kr.id = kd.root_id
                 WHERE kd.id = ?1",
                params![doc_id],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
            )
            .optional()
            .map_err(Into::into)
        })?;
        let Some((rel_path, full_path, root_path, stored_hash)) = row else {
            return Ok(None);
        };

        let file_path_ref = Path::new(&full_path);
        if file_path_ref
            .symlink_metadata()
            .map(|m| m.file_type().is_symlink())
            .unwrap_or(false)
        {
            bail!("Refused to expand symlink document");
        }
        let canon_root = std::fs::canonicalize(&root_path)?;
        let canon_file = std::fs::canonicalize(file_path_ref)?;
        if !canon_file.starts_with(&canon_root) {
            bail!("Refused to expand chunk outside allowlisted knowledge root");
        }
        // Re-check live `.aemeathignore` rules so newly excluded files cannot be expanded
        let live_rel = canon_file
            .strip_prefix(&canon_root)
            .unwrap_or(&canon_file)
            .to_string_lossy()
            .replace('\\', "/");
        let file_name = canon_file
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("");
        let ignore_patterns = load_aemeathignore(&canon_root);
        if is_ignored_path(&live_rel, file_name, &ignore_patterns) {
            bail!("Refused to expand chunk excluded by .aemeathignore");
        }

        // V9 Source File Cap: reject files > 256 KiB before reading into memory
        let file_meta = std::fs::metadata(&canon_file)?;
        if file_meta.len() > MAX_EXPAND_SOURCE_BYTES {
            bail!(
                "Refused to expand chunk: source file ({} bytes) exceeds 256 KiB limit",
                file_meta.len()
            );
        }

        // V9 Staleness Check: verify live `content_hash` matches the indexed document version
        let raw = std::fs::read_to_string(&canon_file)?;
        let live_hash = format!(
            "{INDEXER_VERSION}:{}",
            hex::encode(Sha256::digest(raw.as_bytes()))
        );
        if stored_hash != live_hash {
            bail!(
                "Refused to expand stale document '{rel_path}': file changed on disk (content_hash mismatch); please re-index"
            );
        }

        // NEW-3 Fix: Redact the WHOLE document FIRST so multi-line PEM blocks match even when
        // only interior/middle lines are requested, THEN split, clamp, and slice!
        let (redacted_full, _) = redact_secrets(&raw);
        let lines: Vec<&str> = redacted_full.lines().collect();
        if lines.is_empty() {
            return Ok(None);
        }

        // Safely clamp BOTH start and end line indices AND enforce <= 24 lines per read
        let total_lines = lines.len() as i32;
        let pad = pad_lines.max(0);
        let lo = start_line
            .min(end_line)
            .saturating_sub(pad)
            .clamp(1, total_lines) as usize;
        let requested_hi = start_line
            .max(end_line)
            .saturating_add(pad)
            .clamp(lo as i32, total_lines) as usize;
        let hi = requested_hi
            .min(lo.saturating_add(MAX_EXPAND_LINES - 1))
            .min(lines.len());
        let mut clean = lines[(lo - 1)..hi].join("\n");

        // Enforce <= 2,400 returned chars (without adding extra lines)
        if clean.chars().count() > MAX_EXPAND_CHARS {
            let suffix = " ...[truncated]";
            let keep = MAX_EXPAND_CHARS.saturating_sub(suffix.chars().count());
            let head: String = clean.chars().take(keep).collect();
            clean = format!("{}{}", head.trim_end(), suffix);
        }

        Ok(Some(ExpandedChunkContext {
            doc_id: doc_id.to_string(),
            citation: format!("{rel_path}:L{lo}-L{hi}"),
            relative_path: rel_path,
            start_line: lo as i32,
            end_line: hi as i32,
            content: clean,
        }))
    }

    pub fn expand_by_chunk_id(
        &self,
        chunk_id: &str,
        pad_lines: i32,
    ) -> Result<Option<ExpandedChunkContext>> {
        let info: Option<(String, i32, i32)> = self.db.with_read_conn(|c| {
            c.query_row(
                "SELECT doc_id, start_line, end_line FROM knowledge_chunks WHERE id = ?1",
                params![chunk_id],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
            )
            .optional()
            .map_err(Into::into)
        })?;
        let Some((doc_id, start, end)) = info else {
            return Ok(None);
        };
        self.expand_chunk_context(&doc_id, start, end, pad_lines)
    }

    /// Hybrid RAG v4 search: FTS5 BM25 (w=1.25) + SQ8 SIMD dense vectors (w=1.0) fused via RRF (k=60),
    /// returning structural Markdown `section_breadcrumb` citations via concurrent WAL read pool.
    pub fn search_sync(&self, query: &str, top_k: usize) -> Result<Vec<KnowledgeSearchHit>> {
        let trimmed = query.trim();
        if trimmed.is_empty() {
            return Ok(Vec::new());
        }
        let limit = top_k.max(1);
        let fts_q = build_fts5_or_query(trimmed);
        let qvec = LocalSemanticHashEmbedder::embed(trimmed);

        let (lex_hits, vec_rows) = self.db.with_read_conn(|c| {
            let mut lex = Vec::new();
            if !fts_q.is_empty() {
                let mut stmt = c.prepare(
                    "SELECT chunk_id, bm25(knowledge_chunks_fts) AS rank
                     FROM knowledge_chunks_fts
                     WHERE knowledge_chunks_fts MATCH ?1
                     ORDER BY rank ASC LIMIT 30",
                )?;
                lex = stmt
                    .query_map(params![fts_q], |r| {
                        Ok((r.get::<_, String>(0)?, r.get::<_, f64>(1)?))
                    })?
                    .filter_map(Result::ok)
                    .collect();
            }

            let mut vstmt = c.prepare(
                "SELECT chunk_id, vector_blob, quantization, scale
                 FROM knowledge_chunk_vectors WHERE model=?1",
            )?;
            let vecs: Vec<(String, Vec<u8>, String, f32)> = vstmt
                .query_map(params![FALLBACK_MODEL_ID], |r| {
                    Ok((
                        r.get::<_, String>(0)?,
                        r.get::<_, Vec<u8>>(1)?,
                        r.get::<_, String>(2)?,
                        r.get::<_, f64>(3)? as f32,
                    ))
                })?
                .filter_map(Result::ok)
                .collect();

            Ok((lex, vecs))
        })?;

        let mut sem_hits: Vec<(String, f32)> = vec_rows
            .into_iter()
            .filter_map(|(id, blob, quant, scale)| {
                let s = if quant == "sq8" {
                    VectorMathSq8::dot_f32_sq8(&qvec, &blob, scale)
                } else {
                    VectorMathSq8::dot_f32_f32_bytes(&qvec, &blob)
                };
                if s >= 0.08 {
                    Some((id, s))
                } else {
                    None
                }
            })
            .collect();
        sem_hits.sort_by(|a, b| b.1.total_cmp(&a.1));
        sem_hits.truncate(30);

        const K: f64 = 60.0;
        let mut rrf: HashMap<String, f64> = HashMap::new();
        for (rank, (cid, _)) in lex_hits.iter().enumerate() {
            *rrf.entry(cid.clone()).or_insert(0.0) += 1.25 / (K + (rank + 1) as f64);
        }
        for (rank, (cid, _)) in sem_hits.iter().enumerate() {
            *rrf.entry(cid.clone()).or_insert(0.0) += 1.00 / (K + (rank + 1) as f64);
        }

        let mut ranked: Vec<(String, f64)> = rrf.into_iter().collect();
        ranked.sort_by(|a, b| b.1.total_cmp(&a.1).then_with(|| a.0.cmp(&b.0)));
        let pool_limit = (limit.saturating_mul(4)).clamp(16, 32);
        ranked.truncate(pool_limit);

        let mut raw_hits: Vec<(KnowledgeSearchHit, String)> = Vec::with_capacity(ranked.len());
        self.db.with_read_conn(|c| {
            let mut stmt = c.prepare(
                "SELECT kc.id, kc.doc_id, kd.relative_path, kd.full_path, kc.start_line, kc.end_line,
                        kc.content, kc.section_breadcrumb, kd.content_hash
                 FROM knowledge_chunks kc
                 JOIN knowledge_documents kd ON kd.id = kc.doc_id
                 WHERE kc.id = ?1",
            )?;
            for (cid, score) in ranked {
                if let Ok((mut hit, content_hash)) = stmt.query_row(params![cid], |r| {
                    let rel: String = r.get(2)?;
                    let start: i32 = r.get(4)?;
                    let end: i32 = r.get(5)?;
                    let breadcrumb: String = r.get(7)?;
                    let citation = format_kb_citation(&rel, start, end, &breadcrumb);
                    let content_hash: String = r.get(8)?;
                    Ok((
                        KnowledgeSearchHit {
                            chunk_id: r.get(0)?,
                            doc_id: r.get(1)?,
                            citation,
                            relative_path: rel,
                            full_path: r.get(3)?,
                            start_line: start,
                            end_line: end,
                            content: r.get(6)?,
                            section_breadcrumb: breadcrumb,
                            score: 0.0_f64,
                        },
                        content_hash,
                    ))
                }) {
                    hit.score = score;
                    raw_hits.push((hit, content_hash));
                }
            }
            Ok(())
        })?;

        let coalesced = coalesce_overlapping_hits_by_version(raw_hits);
        Ok(select_kb_mmr(coalesced, limit, KB_MMR_LAMBDA))
    }

    /// Optional async search that leverages Qwen3 reranker when running locally on strict loopback (600ms budget).
    pub async fn search_async(&self, query: &str, top_k: usize) -> Result<Vec<KnowledgeSearchHit>> {
        let _ = &self.ollama_embed;
        let mut hits = self.search_sync(query, top_k.max(8))?;
        if hits.len() >= 2 {
            // Early-exit when top1 dominates top2 by 1.45x + phrase hit
            let q_lower = query.to_lowercase();
            let dominates = hits[0].score >= hits[1].score * 1.45
                && hits[0].content.to_lowercase().contains(&q_lower);
            if !dominates {
                if let Some(url) = &self.reranker_url {
                    if let Ok(reranked) = try_rerank(url, query, &hits).await {
                        hits = reranked;
                    }
                }
            }
        }
        hits.truncate(top_k);
        Ok(hits)
    }
}

/// Computes Markdown `# / ## / ###` heading breadcrumbs for every line (ignoring fenced code blocks).
pub fn compute_markdown_breadcrumbs(lines: &[&str]) -> Vec<String> {
    let mut out = Vec::with_capacity(lines.len());
    let mut h1: Option<String> = None;
    let mut h2: Option<String> = None;
    let mut h3: Option<String> = None;
    let mut in_fence = false;

    for &line in lines {
        let trimmed = line.trim();
        if trimmed.starts_with("```") || trimmed.starts_with("~~~") {
            in_fence = !in_fence;
        } else if !in_fence {
            if let Some(rest) = trimmed.strip_prefix("### ") {
                let title = rest.trim();
                if !title.is_empty() {
                    h3 = Some(format!("### {title}"));
                }
            } else if let Some(rest) = trimmed.strip_prefix("## ") {
                let title = rest.trim();
                if !title.is_empty() {
                    h2 = Some(format!("## {title}"));
                    h3 = None;
                }
            } else if let Some(rest) = trimmed.strip_prefix("# ") {
                let title = rest.trim();
                if !title.is_empty() {
                    h1 = Some(format!("# {title}"));
                    h2 = None;
                    h3 = None;
                }
            }
        }
        let mut parts = Vec::with_capacity(3);
        if let Some(v) = &h1 {
            parts.push(v.as_str());
        }
        if let Some(v) = &h2 {
            parts.push(v.as_str());
        }
        if let Some(v) = &h3 {
            parts.push(v.as_str());
        }
        out.push(parts.join(" > "));
    }
    out
}

fn load_aemeathignore(root: &Path) -> Vec<String> {
    let ignore_path = root.join(".aemeathignore");
    let Ok(raw) = std::fs::read_to_string(ignore_path) else {
        return Vec::new();
    };
    let normalized = raw.replace("\r\n", "\n").replace('\r', "\n");
    normalized
        .lines()
        .map(str::trim)
        .filter(|l| !l.is_empty() && !l.starts_with('#'))
        .map(|l| l.replace('\\', "/"))
        .collect()
}

fn is_ignored_path(rel_path: &str, file_name: &str, patterns: &[String]) -> bool {
    if file_name == ".aemeathignore"
        || rel_path.starts_with(".git/")
        || rel_path.contains("/.git/")
        || rel_path.starts_with("node_modules/")
        || rel_path.contains("/node_modules/")
        || rel_path.starts_with("target/")
        || rel_path.contains("/target/")
    {
        return true;
    }
    patterns
        .iter()
        .any(|pat| matches_ignore_pattern(rel_path, file_name, pat))
}

fn matches_ignore_pattern(rel_path: &str, file_name: &str, pattern: &str) -> bool {
    let p = pattern.trim().trim_start_matches("./");
    if p.is_empty() {
        return false;
    }
    // Directory pattern match (e.g. "private/", "secrets/", "draft-*/", "work/draft-*/", "**/draft-*/")
    if let Some(raw_dir) = p.strip_suffix('/') {
        let anywhere = raw_dir.starts_with("**/");
        let dir = raw_dir.trim_start_matches("**/");
        if dir.is_empty() {
            return false;
        }
        let segments: Vec<&str> = rel_path.split('/').collect();
        // Only match directory segments (excluding the final file name segment)
        if segments.len() < 2 {
            return false;
        }
        let dir_segments = &segments[..segments.len() - 1];
        if dir.contains('/') {
            let start_range = if anywhere {
                0..dir_segments.len()
            } else {
                0..1
            };
            for start in start_range {
                for end in (start + 1)..=dir_segments.len() {
                    let candidate = dir_segments[start..end].join("/");
                    if glob_match(dir, &candidate) {
                        return true;
                    }
                }
            }
            return false;
        }
        return dir_segments.iter().any(|seg| glob_match(dir, seg));
    }
    if p.contains('/') {
        let stripped = p.trim_start_matches("**/");
        glob_match(stripped, rel_path) || glob_match(p, rel_path)
    } else {
        glob_match(p, file_name)
            || glob_match(p, rel_path)
            || rel_path.split('/').any(|seg| glob_match(p, seg))
    }
}

fn glob_match(pattern: &str, text: &str) -> bool {
    let p: Vec<char> = pattern.chars().collect();
    let t: Vec<char> = text.chars().collect();
    let (mut pi, mut ti) = (0usize, 0usize);
    let mut star_pi: Option<usize> = None;
    let mut star_ti = 0usize;

    while ti < t.len() {
        if pi < p.len() && (p[pi] == '?' || p[pi].eq_ignore_ascii_case(&t[ti])) {
            pi += 1;
            ti += 1;
        } else if pi < p.len() && p[pi] == '*' {
            star_pi = Some(pi);
            star_ti = ti;
            pi += 1;
        } else if let Some(sp) = star_pi {
            pi = sp + 1;
            star_ti += 1;
            ti = star_ti;
        } else {
            return false;
        }
    }
    while pi < p.len() && p[pi] == '*' {
        pi += 1;
    }
    pi == p.len()
}

async fn try_rerank(
    base_url: &str,
    query: &str,
    hits: &[KnowledgeSearchHit],
) -> Result<Vec<KnowledgeSearchHit>> {
    #[derive(Deserialize)]
    struct RerankItem {
        index: usize,
        relevance_score: f64,
    }
    #[derive(Deserialize)]
    struct RerankResp {
        results: Vec<RerankItem>,
    }

    if !is_strict_loopback_http_url(base_url) {
        bail!("Reranker URL rejected by strict loopback SSRF guard");
    }

    let client = reqwest::Client::builder()
        .timeout(std::time::Duration::from_millis(600))
        .redirect(reqwest::redirect::Policy::none())
        .build()?;
    let docs: Vec<&str> = hits.iter().map(|h| h.content.as_str()).collect();
    let resp = client
        .post(format!("{}/v1/rerank", base_url.trim_end_matches('/')))
        .json(&serde_json::json!({
            "model": "qwen3-reranker:0.6b",
            "query": query,
            "documents": docs
        }))
        .send()
        .await?
        .error_for_status()?
        .json::<RerankResp>()
        .await?;

    let mut out = Vec::with_capacity(hits.len());
    for r in resp.results {
        if let Some(h) = hits.get(r.index) {
            let mut copy = h.clone();
            copy.score = r.relevance_score;
            out.push(copy);
        }
    }
    out.sort_by(|a, b| b.score.total_cmp(&a.score));
    Ok(out)
}

fn format_kb_citation(rel: &str, start: i32, end: i32, breadcrumb: &str) -> String {
    if breadcrumb.is_empty() {
        format!("{rel}:L{start}-L{end}")
    } else {
        format!("{rel}:L{start}-L{end} ({breadcrumb})")
    }
}

/// Coalesces overlapping/adjacent line ranges belonging to the same `(doc_id, content_hash)` version,
/// keeping the highest-scoring chunk's `chunk_id` and `section_breadcrumb` without duplicating overlap lines.
fn coalesce_overlapping_hits_by_version(
    hits_with_hash: Vec<(KnowledgeSearchHit, String)>,
) -> Vec<KnowledgeSearchHit> {
    if hits_with_hash.len() <= 1 {
        return hits_with_hash.into_iter().map(|(h, _)| h).collect();
    }
    let mut grouped: HashMap<(String, String), Vec<KnowledgeSearchHit>> = HashMap::new();
    for (hit, hash) in hits_with_hash {
        let key = (hit.doc_id.clone(), hash);
        grouped.entry(key).or_default().push(hit);
    }

    let mut coalesced = Vec::new();
    for mut group in grouped.into_values() {
        group.sort_by(|a, b| {
            a.start_line
                .cmp(&b.start_line)
                .then_with(|| a.end_line.cmp(&b.end_line))
                .then_with(|| b.score.total_cmp(&a.score))
        });

        let mut iter = group.into_iter();
        let Some(mut cur) = iter.next() else {
            continue;
        };
        for next in iter {
            if next.start_line <= cur.end_line.saturating_add(1) {
                // Merge content lines cleanly without duplicating overlapping lines
                let merged_content = merge_overlapping_chunk_content(&cur, &next);
                let merged_end = cur.end_line.max(next.end_line);
                let next_wins_meta = next.score > cur.score;
                if next_wins_meta {
                    cur.chunk_id = next.chunk_id;
                    cur.score = next.score;
                    if !next.section_breadcrumb.is_empty() {
                        cur.section_breadcrumb = next.section_breadcrumb;
                    }
                } else if cur.section_breadcrumb.is_empty() && !next.section_breadcrumb.is_empty() {
                    cur.section_breadcrumb = next.section_breadcrumb;
                }
                cur.end_line = merged_end;
                cur.content = merged_content;
                cur.citation = format_kb_citation(
                    &cur.relative_path,
                    cur.start_line,
                    cur.end_line,
                    &cur.section_breadcrumb,
                );
            } else {
                coalesced.push(cur);
                cur = next;
            }
        }
        coalesced.push(cur);
    }

    coalesced.sort_by(|a, b| {
        b.score
            .total_cmp(&a.score)
            .then_with(|| a.chunk_id.cmp(&b.chunk_id))
    });
    coalesced
}

fn merge_overlapping_chunk_content(a: &KnowledgeSearchHit, b: &KnowledgeSearchHit) -> String {
    if b.end_line <= a.end_line {
        return a.content.clone();
    }
    let a_lines: Vec<&str> = a.content.lines().collect();
    let b_lines: Vec<&str> = b.content.lines().collect();
    let overlap_skip = (a.end_line - b.start_line + 1).max(0) as usize;
    let mut combined: Vec<&str> = a_lines;
    if overlap_skip < b_lines.len() {
        combined.extend_from_slice(&b_lines[overlap_skip..]);
    }
    combined.join("\n")
}

/// Coalesces overlapping ranges on the same `doc_id` and selects up to `top_k` KB hits via
/// lexical MMR (`λ = 0.75` default) over at most 16 candidates.
pub fn coalesce_and_select_kb_mmr(
    hits: Vec<KnowledgeSearchHit>,
    top_k: usize,
    lambda: f64,
) -> Vec<KnowledgeSearchHit> {
    let tagged = hits
        .into_iter()
        .map(|h| (h, String::new()))
        .collect::<Vec<_>>();
    let coalesced = coalesce_overlapping_hits_by_version(tagged);
    select_kb_mmr(coalesced, top_k, lambda)
}

fn select_kb_mmr(
    mut candidates: Vec<KnowledgeSearchHit>,
    top_k: usize,
    lambda: f64,
) -> Vec<KnowledgeSearchHit> {
    if candidates.is_empty() || top_k == 0 {
        return Vec::new();
    }
    candidates.truncate(16);
    let n = candidates.len();
    let k = top_k.min(n);
    if k == 1 {
        return vec![candidates.remove(0)];
    }

    let lambda = lambda.clamp(0.0_f64, 1.0_f64);
    let max_score = candidates
        .iter()
        .map(|h| h.score)
        .fold(0.0_f64, f64::max)
        .max(1e-9_f64);
    let norm_rels: Vec<f64> = candidates
        .iter()
        .map(|h| (h.score / max_score).clamp(0.0_f64, 1.0_f64))
        .collect();
    let token_sets: Vec<HashSet<String>> = candidates
        .iter()
        .map(|h| aemeath_core::tokenize_bilingual(&h.content))
        .collect();

    let pair_sim = |i: usize, j: usize| -> f64 {
        let ti = &token_sets[i];
        let tj = &token_sets[j];
        let lex = if ti.is_empty() || tj.is_empty() {
            0.0_f64
        } else {
            let inter = ti.intersection(tj).count() as f64;
            let union = (ti.len() + tj.len()) as f64 - inter;
            if union <= 0.0_f64 {
                0.0_f64
            } else {
                inter / union
            }
        };
        if !candidates[i].doc_id.is_empty() && candidates[i].doc_id == candidates[j].doc_id {
            lex.max(0.35_f64)
        } else {
            lex
        }
    };

    let mut chosen: Vec<usize> = Vec::with_capacity(k);
    let mut used = vec![false; n];
    chosen.push(0);
    used[0] = true;

    while chosen.len() < k {
        let mut best_idx: Option<usize> = None;
        let mut best_mmr = f64::NEG_INFINITY;
        for i in 0..n {
            if used[i] {
                continue;
            }
            let max_sim = chosen
                .iter()
                .map(|&s| pair_sim(i, s))
                .fold(0.0_f64, f64::max);
            let score = lambda * norm_rels[i] - (1.0_f64 - lambda) * max_sim;
            let is_better = match best_idx {
                None => true,
                Some(bi) => {
                    score > best_mmr + 1e-12_f64
                        || ((score - best_mmr).abs() <= 1e-12_f64
                            && norm_rels[i] > norm_rels[bi] + 1e-12_f64)
                }
            };
            if is_better {
                best_mmr = score;
                best_idx = Some(i);
            }
        }
        let Some(next) = best_idx else {
            break;
        };
        used[next] = true;
        chosen.push(next);
    }

    chosen
        .into_iter()
        .map(|idx| candidates[idx].clone())
        .collect()
}
