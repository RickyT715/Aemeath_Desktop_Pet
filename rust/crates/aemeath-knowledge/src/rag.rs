use aemeath_core::{
    build_fts5_or_query, expand_cjk_for_fts, AssistantDatabase, KnowledgeChunk, KnowledgeRoot,
};
use aemeath_memory::{
    LocalSemanticHashEmbedder, OllamaEmbeddingProvider, VectorMathSq8, FALLBACK_MODEL_ID,
};
use anyhow::{bail, Result};
use chrono::Utc;
use regex::Regex;
use rusqlite::params;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::HashMap;
use std::path::Path;
use std::sync::{Arc, LazyLock};
use walkdir::WalkDir;

const MAX_TEXT_FILE_BYTES: u64 = 1_048_576;
const CHUNK_LINES: usize = 24;
const CHUNK_OVERLAP: usize = 4;

const ALLOWED_EXTS: &[&str] = &[
    "md", "txt", "rs", "cs", "py", "json", "yaml", "yml", "xml", "csv", "log", "toml", "ini",
    "html", "htm", "ts", "js", "rst", "sql",
];

static SECRET_PATTERNS: LazyLock<Vec<Regex>> = LazyLock::new(|| {
    vec![
        Regex::new(r"-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----[\s\S]*?-----END [^-]+-----").unwrap(),
        Regex::new(r"\b(?:sk-ant-|sk-proj-|sk-)[A-Za-z0-9\-_]{16,}\b").unwrap(),
        Regex::new(r"\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}\b").unwrap(),
        Regex::new(r"\bAIza[0-9A-Za-z\-_]{25,}\b").unwrap(),
        Regex::new(r"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b").unwrap(),
        Regex::new(r"(?i)(?:api[_-]?key|secret|password|token)\s*[:=]\s*['\x22]?[A-Za-z0-9\-_\.]{12,}['\x22]?").unwrap(),
    ]
});

/// Redacts live secrets/API keys/PEM blocks before text enters SQLite or prompts.
pub fn redact_secrets(text: &str) -> (String, i32) {
    let mut out = text.to_string();
    let mut count = 0i32;
    for re in SECRET_PATTERNS.iter() {
        let matches = re.find_iter(&out).count() as i32;
        if matches > 0 {
            count += matches;
            out = re.replace_all(&out, "[REDACTED_SECRET]").into_owned();
        }
    }
    (out, count)
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct KnowledgeSearchHit {
    pub chunk_id: String,
    pub relative_path: String,
    pub full_path: String,
    pub start_line: i32,
    pub end_line: i32,
    pub content: String,
    pub score: f64,
    pub citation: String,
}

#[derive(Debug, Clone, Default)]
pub struct IndexReport {
    pub root_id: String,
    pub files_indexed: usize,
    pub chunks_created: usize,
    pub secrets_redacted: i32,
}

/// Local Knowledge Base (RAG v3): allowlisted folder indexing, secret redaction,
/// FTS5 CJK bigram BM25 + SQ8 SIMD vector search + RRF fusion + optional Qwen3 reranker.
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
        let safe_reranker = reranker_url.filter(|u| {
            let t = u.trim();
            t.starts_with("http://127.0.0.1") || t.starts_with("http://localhost")
        });
        Self {
            db,
            ollama_embed,
            reranker_url: safe_reranker,
        }
    }

    pub fn list_roots(&self) -> Result<Vec<KnowledgeRoot>> {
        self.db.with_conn(|c| {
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
            let Ok(canon_file) = std::fs::canonicalize(path) else {
                continue;
            };
            if !canon_file.starts_with(&canonical_root) {
                continue;
            }
            let Ok(raw_text) = std::fs::read_to_string(&canon_file) else {
                continue;
            };
            let rel_path = canon_file
                .strip_prefix(&canonical_root)
                .unwrap_or(&canon_file)
                .to_string_lossy()
                .replace('\\', "/");
            let full_path = canon_file.to_string_lossy().into_owned();
            let (doc_id, content_hash, line_count, chunks, redacted) =
                Self::prepare_document_chunks(&raw_text);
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
                    "INSERT INTO knowledge_chunks(id, doc_id, start_line, end_line, content, redacted_count)
                     VALUES (?1,?2,?3,?4,?5,?6)",
                )?;
                let mut ins_fts = c.prepare(
                    "INSERT INTO knowledge_chunks_fts(chunk_id, content) VALUES (?1,?2)",
                )?;
                let mut ins_vec = c.prepare(
                    "INSERT INTO knowledge_chunk_vectors(chunk_id, model, dimensions, vector_blob, quantization, scale)
                     VALUES (?1,?2,?3,?4,'sq8',?5)",
                )?;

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
                            ch.id, ch.doc_id, ch.start_line, ch.end_line, ch.content, ch.redacted_count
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
    ) -> (
        String,
        String,
        i32,
        Vec<(KnowledgeChunk, String, Vec<u8>, f32)>,
        i32,
    ) {
        let content_hash = hex::encode(Sha256::digest(raw_text.as_bytes()));
        let lines: Vec<&str> = raw_text.lines().collect();
        let line_count = lines.len() as i32;
        let doc_id = uuid::Uuid::new_v4().to_string();
        let mut chunks = Vec::new();
        let mut total_redacted = 0i32;

        let step = (CHUNK_LINES - CHUNK_OVERLAP).max(1);
        let mut start = 0usize;
        while start < lines.len() {
            let end = (start + CHUNK_LINES).min(lines.len());
            let slice = lines[start..end].join("\n");
            let (clean, redacted) = redact_secrets(&slice);
            total_redacted += redacted;
            if !clean.trim().is_empty() {
                let vec = LocalSemanticHashEmbedder::embed(&clean);
                let (blob, scale) = VectorMathSq8::quantize_sq8(&vec);
                let expanded = expand_cjk_for_fts(&clean);
                chunks.push((
                    KnowledgeChunk {
                        id: uuid::Uuid::new_v4().to_string(),
                        doc_id: doc_id.clone(),
                        start_line: (start + 1) as i32,
                        end_line: end as i32,
                        content: clean,
                        redacted_count: redacted,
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
        let content_hash = hex::encode(Sha256::digest(raw_text.as_bytes()));
        let lines: Vec<&str> = raw_text.lines().collect();
        let line_count = lines.len() as i32;
        let now = Utc::now().to_rfc3339();

        // Build sliding 24-line chunks with 4-line overlap + secret redaction
        let mut chunks: Vec<(KnowledgeChunk, Vec<u8>, f32)> = Vec::new();
        let mut total_redacted = 0i32;
        let doc_id = uuid::Uuid::new_v4().to_string();

        let step = (CHUNK_LINES - CHUNK_OVERLAP).max(1);
        let mut start = 0usize;
        while start < lines.len() {
            let end = (start + CHUNK_LINES).min(lines.len());
            let slice = lines[start..end].join("\n");
            let (clean, redacted) = redact_secrets(&slice);
            total_redacted += redacted;
            if !clean.trim().is_empty() {
                let vec = LocalSemanticHashEmbedder::embed(&clean);
                let (blob, scale) = VectorMathSq8::quantize_sq8(&vec);
                chunks.push((
                    KnowledgeChunk {
                        id: uuid::Uuid::new_v4().to_string(),
                        doc_id: doc_id.clone(),
                        start_line: (start + 1) as i32,
                        end_line: end as i32,
                        content: clean,
                        redacted_count: redacted,
                    },
                    blob,
                    scale,
                ));
            }
            if end == lines.len() {
                break;
            }
            start += step;
        }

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
                "INSERT INTO knowledge_chunks(id, doc_id, start_line, end_line, content, redacted_count)
                 VALUES (?1,?2,?3,?4,?5,?6)",
            )?;
            let mut ins_fts = c.prepare(
                "INSERT INTO knowledge_chunks_fts(chunk_id, content) VALUES (?1,?2)",
            )?;
            let mut ins_vec = c.prepare(
                "INSERT INTO knowledge_chunk_vectors(chunk_id, model, dimensions, vector_blob, quantization, scale)
                 VALUES (?1,?2,?3,?4,'sq8',?5)",
            )?;

            for (ch, blob, scale) in &chunks {
                ins_chunk.execute(params![
                    ch.id, ch.doc_id, ch.start_line, ch.end_line, ch.content, ch.redacted_count
                ])?;
                let expanded = expand_cjk_for_fts(&ch.content);
                ins_fts.execute(params![ch.id, expanded])?;
                ins_vec.execute(params![
                    ch.id, FALLBACK_MODEL_ID, blob.len() as i32, blob, *scale as f64
                ])?;
            }
            Ok(())
        })?;

        Ok((created, total_redacted))
    }

    /// Hybrid RAG v3 search: FTS5 BM25 (w=1.25) + SQ8 SIMD dense vectors (w=1.0) fused via RRF (k=60).
    pub fn search_sync(&self, query: &str, top_k: usize) -> Result<Vec<KnowledgeSearchHit>> {
        let trimmed = query.trim();
        if trimmed.is_empty() {
            return Ok(Vec::new());
        }
        let limit = top_k.max(1);
        let fts_q = build_fts5_or_query(trimmed);
        let qvec = LocalSemanticHashEmbedder::embed(trimmed);

        let (lex_hits, vec_rows) = self.db.with_conn(|c| {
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
        ranked.sort_by(|a, b| b.1.total_cmp(&a.1));
        ranked.truncate(limit);

        let mut out = Vec::with_capacity(ranked.len());
        self.db.with_conn(|c| {
            let mut stmt = c.prepare(
                "SELECT kc.id, kd.relative_path, kd.full_path, kc.start_line, kc.end_line, kc.content
                 FROM knowledge_chunks kc
                 JOIN knowledge_documents kd ON kd.id = kc.doc_id
                 WHERE kc.id = ?1",
            )?;
            for (cid, score) in ranked {
                if let Ok(mut hit) = stmt.query_row(params![cid], |r| {
                    let rel: String = r.get(1)?;
                    let start: i32 = r.get(3)?;
                    let end: i32 = r.get(4)?;
                    Ok(KnowledgeSearchHit {
                        chunk_id: r.get(0)?,
                        citation: format!("{rel}:L{start}-L{end}"),
                        relative_path: rel,
                        full_path: r.get(2)?,
                        start_line: start,
                        end_line: end,
                        content: r.get(5)?,
                        score: 0.0,
                    })
                }) {
                    hit.score = score;
                    out.push(hit);
                }
            }
            Ok(())
        })?;

        Ok(out)
    }

    /// Optional async search that leverages Qwen3 reranker when running locally on loopback (600ms budget).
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

    let client = reqwest::Client::builder()
        .timeout(std::time::Duration::from_millis(600))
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
