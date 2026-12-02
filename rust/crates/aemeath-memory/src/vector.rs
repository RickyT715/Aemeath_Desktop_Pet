use aemeath_core::{
    AssistantDatabase, CanonicalMemoryItem, MemorySensitivityTier, MemoryVectorRecord,
};
use anyhow::Result;
use serde::Deserialize;
use std::sync::Arc;

pub const FALLBACK_MODEL_ID: &str = "local-semantic-hash-v1";
pub const FALLBACK_DIMENSIONS: usize = 256;
const CONCEPT_BUCKET_COUNT: usize = 32;
const HASH_BUCKET_OFFSET: usize = CONCEPT_BUCKET_COUNT;
const HASH_BUCKET_COUNT: usize = FALLBACK_DIMENSIONS - CONCEPT_BUCKET_COUNT;

/// Exact 24 bilingual concept anchors matching C# `LocalSemanticHashEmbedder`.
const CONCEPT_ANCHORS: &[(usize, &[&str])] = &[
    (
        0,
        &[
            "吃",
            "菜",
            "餐",
            "饭",
            "点菜",
            "聚餐",
            "外卖",
            "火锅",
            "烧烤",
            "日料",
            "餐厅",
            "美食",
            "饮食",
            "早餐",
            "午餐",
            "晚餐",
            "food",
            "eat",
            "dinner",
            "lunch",
            "breakfast",
            "restaurant",
            "meal",
            "menu",
            "diet",
        ],
    ),
    (
        1,
        &[
            "辣",
            "清淡",
            "甜",
            "酸",
            "咸",
            "素食",
            "忌口",
            "口味",
            "爱吃",
            "不吃",
            "微辣",
            "重辣",
            "spicy",
            "sweet",
            "mild",
            "vegetarian",
            "vegan",
            "taste",
            "flavor",
        ],
    ),
    (
        2,
        &[
            "过敏", "花生", "海鲜", "乳糖", "麸质", "坚果", "禁忌", "allergy", "allergic",
            "peanut", "seafood", "lactose", "gluten", "nut",
        ],
    ),
    (
        3,
        &[
            "咖啡", "奶茶", "茶", "拿铁", "美式", "无糖", "少糖", "饮品", "喝", "coffee", "tea",
            "latte", "espresso", "drink", "sugar", "boba",
        ],
    ),
    (
        4,
        &[
            "健康", "医疗", "医院", "医生", "病", "药", "体检", "血压", "胃", "头痛", "感冒",
            "health", "medical", "doctor", "hospital", "medicine", "symptom",
        ],
    ),
    (
        5,
        &[
            "睡眠",
            "失眠",
            "早睡",
            "早起",
            "熬夜",
            "作息",
            "午休",
            "起床",
            "夜猫子",
            "sleep",
            "insomnia",
            "morning",
            "night",
            "wake",
            "rest",
        ],
    ),
    (
        6,
        &[
            "焦虑", "压力", "心情", "情绪", "难过", "开心", "放松", "心理", "累", "疲惫", "stress",
            "anxiety", "mood", "emotion", "relax", "tired",
        ],
    ),
    (
        7,
        &[
            "运动", "健身", "跑步", "游泳", "瑜伽", "散步", "锻炼", "体重", "减脂", "workout",
            "gym", "run", "exercise", "fitness", "yoga",
        ],
    ),
    (
        8,
        &[
            "钱",
            "预算",
            "工资",
            "月薪",
            "年薪",
            "存款",
            "花钱",
            "省钱",
            "房贷",
            "理财",
            "买",
            "贵",
            "便宜",
            "性价比",
            "budget",
            "salary",
            "money",
            "finance",
            "cost",
            "price",
            "savings",
            "buy",
        ],
    ),
    (
        9,
        &[
            "日程",
            "计划",
            "规划",
            "安排",
            "时间表",
            "待办",
            "提醒",
            "会议",
            "今天",
            "明天",
            "周末",
            "schedule",
            "plan",
            "planner",
            "agenda",
            "todo",
            "reminder",
            "meeting",
            "calendar",
        ],
    ),
    (
        10,
        &[
            "工作",
            "上班",
            "职场",
            "公司",
            "同事",
            "老板",
            "周报",
            "飞书",
            "项目",
            "需求",
            "上线",
            "work",
            "office",
            "company",
            "colleague",
            "feishu",
            "project",
            "sprint",
            "deadline",
        ],
    ),
    (
        11,
        &[
            "代码",
            "编程",
            "开发",
            "架构",
            "调试",
            "测试",
            "部署",
            "git",
            "ci",
            "c#",
            "wpf",
            "python",
            "rust",
            "typescript",
            "sql",
            "code",
            "coding",
            "dev",
            "programming",
            "software",
            "debug",
            "test",
        ],
    ),
    (
        12,
        &[
            "游戏",
            "打游戏",
            "鸣潮",
            "原神",
            "steam",
            "主机",
            "通关",
            "二次元",
            "game",
            "gaming",
            "play",
            "rpg",
        ],
    ),
    (
        13,
        &[
            "音乐",
            "歌",
            "听歌",
            "歌手",
            "专辑",
            "演唱会",
            "歌单",
            "music",
            "song",
            "album",
            "concert",
            "playlist",
            "listen",
        ],
    ),
    (
        14,
        &[
            "电影", "动漫", "番剧", "剧集", "看书", "小说", "阅读", "movie", "film", "anime",
            "series", "book", "novel", "read",
        ],
    ),
    (
        15,
        &[
            "家",
            "住址",
            "住在",
            "小区",
            "街道",
            "城市",
            "通勤",
            "地址",
            "搬家",
            "home",
            "address",
            "live",
            "city",
            "commute",
            "apartment",
        ],
    ),
    (
        16,
        &[
            "家人", "父母", "爸爸", "妈妈", "妻子", "丈夫", "老婆", "老公", "伴侣", "朋友", "女儿",
            "儿子", "family", "parents", "wife", "husband", "partner", "friend", "kids",
        ],
    ),
    (
        17,
        &[
            "旅行", "旅游", "出差", "机票", "酒店", "景点", "假期", "出行", "travel", "trip",
            "flight", "hotel", "vacation", "tour",
        ],
    ),
    (
        18,
        &[
            "宠物", "猫", "狗", "养猫", "养狗", "pet", "cat", "dog", "puppy", "kitten",
        ],
    ),
    (
        19,
        &[
            "学习", "读书", "论文", "课程", "考试", "英语", "日语", "研究", "笔记", "study",
            "learn", "paper", "course", "exam", "research", "notes",
        ],
    ),
    (
        20,
        &[
            "习惯",
            "偏好",
            "喜欢",
            "讨厌",
            "风格",
            "简洁",
            "详细",
            "habit",
            "prefer",
            "preference",
            "favorite",
            "style",
            "concise",
        ],
    ),
    (
        21,
        &[
            "礼物",
            "生日",
            "纪念日",
            "惊喜",
            "庆祝",
            "gift",
            "birthday",
            "anniversary",
            "celebrate",
        ],
    ),
    (
        22,
        &[
            "天气", "下雨", "冷", "热", "穿衣", "防晒", "weather", "rain", "cold", "hot",
            "umbrella",
        ],
    ),
    (
        23,
        &[
            "ai",
            "大模型",
            "模型",
            "向量",
            "记忆",
            "语音",
            "tts",
            "ollama",
            "gemini",
            "claude",
            "llm",
            "agent",
            "memory",
            "vector",
            "embedding",
        ],
    ),
];

/// High-performance SQ8 scalar quantization and SIMD-auto-vectorizable dot product engine.
pub struct VectorMathSq8;

impl VectorMathSq8 {
    pub fn truncate_mrl_and_normalize(vec: &[f32], target_dims: usize) -> Vec<f32> {
        let len = vec.len().min(target_dims);
        let mut out = vec[..len].to_vec();
        let norm_sq: f32 = out.iter().map(|v| v * v).sum();
        if norm_sq > 1e-12 {
            let inv = norm_sq.sqrt().recip();
            for v in &mut out {
                *v *= inv;
            }
        }
        out
    }

    pub fn quantize_sq8(vec: &[f32]) -> (Vec<u8>, f32) {
        let max_abs = vec.iter().fold(0.0f32, |acc, &v| acc.max(v.abs()));
        if max_abs <= 1e-12 {
            return (vec![0u8; vec.len()], 1.0);
        }
        let scale = max_abs / 127.0;
        let inv_scale = 127.0 / max_abs;
        let mut blob = Vec::with_capacity(vec.len());
        for &v in vec {
            let q = (v * inv_scale).round().clamp(-127.0, 127.0) as i8;
            blob.push(q as u8);
        }
        (blob, scale)
    }

    /// 8-way unrolled inner loop engineered for LLVM AVX2/SSE auto-vectorization on x86_64.
    #[inline]
    pub fn dot_f32_sq8(query_norm: &[f32], doc_sq8: &[u8], scale: f32) -> f32 {
        let len = query_norm.len().min(doc_sq8.len());
        let q = &query_norm[..len];
        let d = &doc_sq8[..len];

        let mut acc0 = 0.0f32;
        let mut acc1 = 0.0f32;
        let mut acc2 = 0.0f32;
        let mut acc3 = 0.0f32;

        let chunks = len / 4;
        for i in 0..chunks {
            let base = i * 4;
            acc0 += q[base] * (d[base] as i8 as f32);
            acc1 += q[base + 1] * (d[base + 1] as i8 as f32);
            acc2 += q[base + 2] * (d[base + 2] as i8 as f32);
            acc3 += q[base + 3] * (d[base + 3] as i8 as f32);
        }
        let mut sum = (acc0 + acc1) + (acc2 + acc3);
        for i in (chunks * 4)..len {
            sum += q[i] * (d[i] as i8 as f32);
        }
        sum * scale
    }

    #[inline]
    pub fn dot_f32_f32_bytes(query_norm: &[f32], doc_f32_bytes: &[u8]) -> f32 {
        let len = query_norm.len().min(doc_f32_bytes.len() / 4);
        let mut sum = 0.0f32;
        for i in 0..len {
            let b = [
                doc_f32_bytes[i * 4],
                doc_f32_bytes[i * 4 + 1],
                doc_f32_bytes[i * 4 + 2],
                doc_f32_bytes[i * 4 + 3],
            ];
            sum += query_norm[i] * f32::from_le_bytes(b);
        }
        sum
    }
}

/// Zero-dependency deterministic bilingual (ZH/EN) semantic hash embedder (256-dim L2-norm).
/// Exact parity with C# `LocalSemanticHashEmbedder`.
pub struct LocalSemanticHashEmbedder;

impl LocalSemanticHashEmbedder {
    pub fn embed(text: &str) -> Vec<f32> {
        let mut vec = vec![0.0f32; FALLBACK_DIMENSIONS];
        let trimmed = text.trim();
        if trimmed.is_empty() {
            return vec;
        }
        let lower = trimmed.to_lowercase();

        for &(bucket, keywords) in CONCEPT_ANCHORS {
            let mut hits = 0usize;
            for kw in keywords {
                if lower.contains(kw) {
                    hits += 1;
                }
            }
            if hits > 0 {
                vec[bucket] += 1.6 + (hits.min(4) as f32) * 0.45;
            }
        }

        // Cross-domain food <-> allergy bridge
        if vec[0] > 0.0 {
            vec[1] += 0.55;
            vec[2] += 0.65;
        }
        if vec[2] > 0.0 {
            vec[0] += 0.50;
            vec[4] += 0.45;
        }

        let chars: Vec<char> = lower.chars().collect();
        let mut token_buf = String::new();
        for i in 0..chars.len() {
            let ch = chars[i];
            if ('\u{4E00}'..='\u{9FFF}').contains(&ch) {
                flush_ascii_token(&mut token_buf, &mut vec);
                let mut unigram = [0u8; 4];
                add_feature(&mut vec, ch.encode_utf8(&mut unigram), 0.35);
                if i + 1 < chars.len() && ('\u{4E00}'..='\u{9FFF}').contains(&chars[i + 1]) {
                    let mut bg = String::with_capacity(8);
                    bg.push(ch);
                    bg.push(chars[i + 1]);
                    add_feature(&mut vec, &bg, 0.90);
                }
            } else if ch.is_alphanumeric() {
                token_buf.push(ch);
            } else {
                flush_ascii_token(&mut token_buf, &mut vec);
            }
        }
        flush_ascii_token(&mut token_buf, &mut vec);

        VectorMathSq8::truncate_mrl_and_normalize(&vec, FALLBACK_DIMENSIONS)
    }
}

fn flush_ascii_token(buf: &mut String, vec: &mut [f32]) {
    if buf.is_empty() {
        return;
    }
    if buf.len() >= 2 {
        add_feature(vec, buf, 0.85);
        if buf.len() >= 4 {
            let chars: Vec<char> = buf.chars().collect();
            if chars.len() >= 4 {
                for i in 0..=(chars.len() - 3) {
                    let trigram: String = chars[i..i + 3].iter().collect();
                    add_feature(vec, &trigram, 0.25);
                }
            }
        }
    }
    buf.clear();
}

#[inline]
fn add_feature(vec: &mut [f32], feature: &str, weight: f32) {
    let mut hash: u32 = 2166136261;
    for ch in feature.chars() {
        hash ^= ch as u32;
        hash = hash.wrapping_mul(16777619);
    }
    let bucket = HASH_BUCKET_OFFSET + (hash as usize % HASH_BUCKET_COUNT);
    let sign = if (hash & 1) == 0 { 1.0f32 } else { -1.0f32 };
    vec[bucket] += sign * weight;
}

/// Optional local Ollama embedding client (`qwen3-embedding:0.6b`, MRL-512 SQ8, loopback-only).
pub struct OllamaEmbeddingProvider {
    base_url: String,
    model_id: String,
    target_dims: usize,
    http: reqwest::Client,
}

impl OllamaEmbeddingProvider {
    pub fn new(base_url: &str, model_id: &str, target_dims: usize) -> Option<Self> {
        let trimmed = base_url.trim().trim_end_matches('/');
        if !trimmed.starts_with("http://127.0.0.1") && !trimmed.starts_with("http://localhost") {
            return None; // Loopback-only guard: never send memory embeddings over external networks
        }
        let http = reqwest::Client::builder()
            .timeout(std::time::Duration::from_secs(6))
            .build()
            .ok()?;
        Some(Self {
            base_url: trimmed.to_string(),
            model_id: model_id.to_string(),
            target_dims: target_dims.max(64),
            http,
        })
    }

    pub fn model_id(&self) -> &str {
        &self.model_id
    }

    pub async fn embed_query(&self, query: &str) -> Result<Vec<f32>> {
        let formatted = format!(
            "Instruct: Given a search query, retrieve relevant personal notes, documents, or memories\nQuery:{query}"
        );
        self.embed_single(&formatted).await
    }

    pub async fn embed_single(&self, text: &str) -> Result<Vec<f32>> {
        #[derive(Deserialize)]
        struct EmbedResp {
            embeddings: Option<Vec<Vec<f32>>>,
            embedding: Option<Vec<f32>>,
        }

        let url = format!("{}/api/embed", self.base_url);
        let resp = self
            .http
            .post(&url)
            .json(&serde_json::json!({
                "model": self.model_id,
                "input": [text]
            }))
            .send()
            .await?
            .error_for_status()?
            .json::<EmbedResp>()
            .await?;

        let raw = resp
            .embeddings
            .and_then(|mut v| {
                if v.is_empty() {
                    None
                } else {
                    Some(v.remove(0))
                }
            })
            .or(resp.embedding)
            .ok_or_else(|| anyhow::anyhow!("Ollama returned empty embedding"))?;

        Ok(VectorMathSq8::truncate_mrl_and_normalize(
            &raw,
            self.target_dims,
        ))
    }
}

/// Embedded V7 Memory Vector Database (`assistant.db -> memory_vectors`).
pub struct MemoryVectorIndexService {
    db: Arc<AssistantDatabase>,
    ollama: Option<Arc<OllamaEmbeddingProvider>>,
}

impl MemoryVectorIndexService {
    pub fn new(db: Arc<AssistantDatabase>, ollama: Option<Arc<OllamaEmbeddingProvider>>) -> Self {
        Self { db, ollama }
    }

    pub fn active_model_id(&self) -> &str {
        self.ollama
            .as_deref()
            .map(|o| o.model_id())
            .unwrap_or(FALLBACK_MODEL_ID)
    }

    pub fn build_embeddable_text(item: &CanonicalMemoryItem) -> String {
        if item.is_encrypted {
            format!(
                "{} {} {}",
                item.memory_key, item.category, item.search_summary
            )
        } else {
            format!("{} {} {}", item.memory_key, item.category, item.content)
        }
    }

    /// Synchronously indexes the deterministic local SQ8 vector (sub-millisecond).
    pub fn index_memory_sync(&self, item: &CanonicalMemoryItem) -> Result<bool> {
        if item.status != "active" {
            return Ok(false);
        }
        if MemorySensitivityTier::parse(&item.sensitivity_tier)
            == MemorySensitivityTier::L3VaultSecret
        {
            self.db.delete_memory_vectors(&item.id)?;
            return Ok(false);
        }
        let text = Self::build_embeddable_text(item);
        if text.trim().is_empty() {
            return Ok(false);
        }
        let vec = LocalSemanticHashEmbedder::embed(&text);
        let (blob, scale) = VectorMathSq8::quantize_sq8(&vec);
        let rec = MemoryVectorRecord {
            memory_id: item.id.clone(),
            model: FALLBACK_MODEL_ID.to_string(),
            dimensions: vec.len() as i32,
            vector_blob: blob,
            quantization: "sq8".to_string(),
            scale,
        };
        self.db.upsert_memory_vectors(&[rec])?;
        Ok(true)
    }

    /// Indexes deterministic SQ8 vector + optional Ollama neural MRL-512 SQ8 vector.
    pub async fn index_memory_async(&self, item: &CanonicalMemoryItem) -> Result<bool> {
        if !self.index_memory_sync(item)? {
            return Ok(false);
        }
        if let Some(ollama) = &self.ollama {
            let text = Self::build_embeddable_text(item);
            if let Ok(neural) = ollama.embed_single(&text).await {
                let (blob, scale) = VectorMathSq8::quantize_sq8(&neural);
                let rec = MemoryVectorRecord {
                    memory_id: item.id.clone(),
                    model: ollama.model_id().to_string(),
                    dimensions: neural.len() as i32,
                    vector_blob: blob,
                    quantization: "sq8".to_string(),
                    scale,
                };
                self.db.upsert_memory_vectors(&[rec])?;
            }
        }
        Ok(true)
    }

    pub fn reindex_all_sync(&self) -> Result<usize> {
        let active = self.db.list_memories(true)?;
        let mut batch = Vec::with_capacity(active.len());
        for item in &active {
            if MemorySensitivityTier::parse(&item.sensitivity_tier)
                == MemorySensitivityTier::L3VaultSecret
            {
                let _ = self.db.delete_memory_vectors(&item.id);
                continue;
            }
            let text = Self::build_embeddable_text(item);
            if text.trim().is_empty() {
                continue;
            }
            let vec = LocalSemanticHashEmbedder::embed(&text);
            let (blob, scale) = VectorMathSq8::quantize_sq8(&vec);
            batch.push(MemoryVectorRecord {
                memory_id: item.id.clone(),
                model: FALLBACK_MODEL_ID.to_string(),
                dimensions: vec.len() as i32,
                vector_blob: blob,
                quantization: "sq8".to_string(),
                scale,
            });
        }
        let count = batch.len();
        self.db.upsert_memory_vectors(&batch)?;
        Ok(count)
    }

    /// Synchronous cosine top-K vector search over SQ8 vectors.
    pub fn search_sync(
        &self,
        query: &str,
        top_k: usize,
        min_score: f32,
    ) -> Result<Vec<(String, f32)>> {
        if query.trim().is_empty() {
            return Ok(Vec::new());
        }
        let qvec = LocalSemanticHashEmbedder::embed(query);
        self.score_vectors_for_model(FALLBACK_MODEL_ID, &qvec, top_k, min_score)
    }

    pub async fn search_async(
        &self,
        query: &str,
        top_k: usize,
    ) -> Result<(Vec<(String, f32)>, String)> {
        if let Some(ollama) = &self.ollama {
            if let Ok(qvec) = ollama.embed_query(query).await {
                let hits = self.score_vectors_for_model(ollama.model_id(), &qvec, top_k, 0.12)?;
                if !hits.is_empty() {
                    return Ok((hits, ollama.model_id().to_string()));
                }
            }
        }
        let hits = self.search_sync(query, top_k, 0.08)?;
        Ok((hits, FALLBACK_MODEL_ID.to_string()))
    }

    fn score_vectors_for_model(
        &self,
        model: &str,
        qvec: &[f32],
        top_k: usize,
        min_score: f32,
    ) -> Result<Vec<(String, f32)>> {
        let rows = self.db.list_memory_vectors_by_model(model)?;
        let mut scored: Vec<(String, f32)> = Vec::with_capacity(rows.len());
        for row in rows {
            let score = if row.quantization == "sq8" {
                VectorMathSq8::dot_f32_sq8(qvec, &row.vector_blob, row.scale)
            } else {
                VectorMathSq8::dot_f32_f32_bytes(qvec, &row.vector_blob)
            };
            if score >= min_score {
                scored.push((row.memory_id, score));
            }
        }
        scored.sort_by(|a, b| b.1.total_cmp(&a.1));
        scored.truncate(top_k);
        Ok(scored)
    }
}
