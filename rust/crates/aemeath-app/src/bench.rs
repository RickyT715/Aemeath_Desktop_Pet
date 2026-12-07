use crate::runtime_host::{current_process_memory, AppHost};
use aemeath_core::{
    resolve_sprites_directory, AemeathStats, CanonicalMemoryItem, MemoryEgressDestination,
    MemorySensitivityTier, PetState,
};
use aemeath_engine::{AnimationEngine, BehaviorEngine, ParticleSystem, PhysicsEngine};
use aemeath_memory::{
    select_memories_mmr, LocalSemanticHashEmbedder, PseudonymMap, ReversiblePseudonymizer,
    VectorMathSq8, MEMORY_MMR_LAMBDA,
};
use aemeath_server::JsonRpcRequest;
use anyhow::Result;
use serde::Serialize;
use std::time::Instant;

#[derive(Debug, Serialize)]
pub struct RustBenchmarkSuite {
    pub runtime: &'static str,
    pub rust_version: &'static str,
    pub cold_boot_and_schema_v8_ms: f64,
    pub idle_working_set_mb: f64,
    pub idle_private_bytes_mb: f64,
    pub memory_insert_1000_ms: f64,
    pub recall_4way_rrf_500x_over_1000_avg_us: f64,
    pub recall_4way_rrf_500x_over_1000_p95_us: f64,
    pub v9_mmr_incremental_avg_us: f64,
    pub v9_mmr_incremental_p95_us: f64,
    pub v9_greeting_bypass_avg_us: f64,
    pub sq8_simd_dot_100k_x_512d_ms: f64,
    pub aes256_gcm_10k_roundtrips_ms: f64,
    pub option_b_pseudonymize_restore_5k_ms: f64,
    pub rag_v3_index_100_docs_ms: f64,
    pub rag_v3_search_200x_avg_us: f64,
    pub pet_engine_10k_ticks_ms: f64,
    pub gif_decode_all_sprites_ms: f64,
    pub http_loopback_500x_avg_us: f64,
    pub mcp_jsonrpc_2000x_avg_us: f64,
    pub peak_working_set_mb: f64,
}

/// Runs a comprehensive, reproducible benchmark suite covering every hot path of Aemeath.
pub async fn run_full_benchmark() -> Result<RustBenchmarkSuite> {
    let temp = std::env::temp_dir().join(format!(
        "aemeath-rust-bench-{}",
        uuid::Uuid::new_v4().simple()
    ));
    std::fs::create_dir_all(&temp)?;

    // 1. Cold boot + Schema v7 WAL initialization
    let t0 = Instant::now();
    let host = AppHost::initialize(Some(&temp), true)?;
    let cold_boot_ms = t0.elapsed().as_secs_f64() * 1000.0;
    let idle_mem = current_process_memory();

    // 2. Insert 1,000 bilingual memories (mix of L0, L1, encrypted L2) with FTS5 + SQ8 vectors
    let t_ins = Instant::now();
    for i in 0..1000 {
        let (text, cat, tier) = match i % 5 {
            0 => (
                format!("第{i}条工作记录：项目采用 Rust 与 SQLite WAL 架构，注重高性能与零警告构建"),
                "work",
                Some(MemorySensitivityTier::L0General),
            ),
            1 => (
                format!("第{i}条个人偏好：周末喜欢喝无糖冰美式咖啡和看动漫"),
                "preference",
                Some(MemorySensitivityTier::L1PersonalPreference),
            ),
            2 => (
                format!("第{i}条饮食健康：我叫林晓明，住在朝阳区建国路{i}号，对花生和海鲜严重过敏，预算{i}00元"),
                "health",
                Some(MemorySensitivityTier::L2SensitivePrivate),
            ),
            3 => (
                format!("Entry {i}: Daily focus schedule prefers morning deep work from 09:00 to 11:30"),
                "schedule",
                Some(MemorySensitivityTier::L1PersonalPreference),
            ),
            _ => (
                format!("Note {i}: Qwen3-Embedding-0.6B MRL-512 SQ8 hybrid recall with RRF fusion"),
                "fact",
                Some(MemorySensitivityTier::L0General),
            ),
        };
        let key = format!("bench_{i}");
        let _ = host
            .memory
            .add_or_evolve_memory(&text, cat, "semantic", &key, tier, "bench", 0.85, 0.70)?;
    }
    let memory_insert_1000_ms = t_ins.elapsed().as_secs_f64() * 1000.0;

    // 3. 500x 4-Way RRF Hybrid Recall over 1,000 memories
    let queries = [
        "今晚聚餐点什么菜好，有没有过敏忌口？",
        "Rust SQLite WAL 架构设计",
        "周末喝什么咖啡",
        "morning deep work schedule",
        "Qwen3 embedding SQ8 recall",
    ];
    let mut recall_latencies = Vec::with_capacity(500);
    for i in 0..500 {
        let q = queries[i % queries.len()];
        let s = Instant::now();
        let res = host.memory.recall_sync(q, 6)?;
        std::hint::black_box(&res.items);
        recall_latencies.push(s.elapsed().as_secs_f64() * 1_000_000.0);
    }
    recall_latencies.sort_by(|a, b| a.total_cmp(b));
    let recall_avg_us = recall_latencies.iter().sum::<f64>() / recall_latencies.len() as f64;
    let recall_p95_us = recall_latencies[(recall_latencies.len() as f64 * 0.95_f64) as usize];

    // 3b. V9 Incremental Lexical MMR (1,000x over 16-candidate duplicate-heavy pool) & Greeting Bypass (500x)
    let mmr_items: Vec<CanonicalMemoryItem> = (0..16)
        .map(|i| {
            let content = match i {
                0..=4 => format!(
                    "Rust Cargo Workspace architecture uses SQLite WAL mode with zero warnings variant {i}"
                ),
                5..=7 => format!(
                    "User prefers iced Americano coffee without sugar on weekday mornings note {i}"
                ),
                8 => "User is allergic to peanuts at team dinners".to_string(),
                9 => "User does NOT eat cilantro or spicy hotpot".to_string(),
                10 => "Sprint milestone release target is 2026-05-01".to_string(),
                11 => "Follow-up audit milestone target is 2026-05-15".to_string(),
                12..=13 => "[health] allergic to shellfish".to_string(),
                _ => format!("Daily deep work block runs from 09:00 to 11:30 slot {i}"),
            };
            CanonicalMemoryItem {
                id: format!("mmr-bench-{i}"),
                content: content.clone(),
                search_summary: content,
                polarity: if i == 9 { -1 } else { 1 },
                sensitivity_tier: if (12..=13).contains(&i) {
                    "L2".to_string()
                } else {
                    "L0".to_string()
                },
                is_encrypted: (12..=13).contains(&i),
                ..Default::default()
            }
        })
        .collect();
    let mmr_pool: Vec<(&CanonicalMemoryItem, f64)> = mmr_items
        .iter()
        .enumerate()
        .map(|(idx, item)| (item, 1.0_f64 - (idx as f64) * 0.03_f64))
        .collect();
    let mut mmr_latencies = Vec::with_capacity(1000);
    for _ in 0..1000 {
        let s = Instant::now();
        let selected = select_memories_mmr(&mmr_pool, 6, MEMORY_MMR_LAMBDA);
        std::hint::black_box(&selected);
        mmr_latencies.push(s.elapsed().as_secs_f64() * 1_000_000.0_f64);
    }
    mmr_latencies.sort_by(|a, b| a.total_cmp(b));
    let v9_mmr_avg_us = mmr_latencies.iter().sum::<f64>() / mmr_latencies.len() as f64;
    let v9_mmr_p95_us = mmr_latencies[(mmr_latencies.len() as f64 * 0.95_f64) as usize];

    let greetings = [
        "hi", "hello", "thanks", "ok", "你好", "谢谢", "好的", "晚安",
    ];
    let t_greet = Instant::now();
    for i in 0..500 {
        let g = greetings[i % greetings.len()];
        let (blk, _) =
            host.memory
                .recall_for_destination(g, 6, MemoryEgressDestination::CloudLlm, false)?;
        std::hint::black_box(&blk.prompt_text);
    }
    let v9_greeting_bypass_avg_us = (t_greet.elapsed().as_secs_f64() * 1_000_000.0_f64) / 500.0_f64;

    // 4. Raw SQ8 SIMD dot product throughput: 100,000 x 512-dim vectors
    let q512: Vec<f32> = (0..512).map(|i| ((i as f32) * 0.013).sin()).collect();
    let q512_norm = VectorMathSq8::truncate_mrl_and_normalize(&q512, 512);
    let (doc_blob, doc_scale) = VectorMathSq8::quantize_sq8(&q512_norm);
    let t_dot = Instant::now();
    let mut dot_acc = 0.0f32;
    for _ in 0..100_000 {
        dot_acc += VectorMathSq8::dot_f32_sq8(&q512_norm, &doc_blob, doc_scale);
    }
    std::hint::black_box(dot_acc);
    let sq8_dot_ms = t_dot.elapsed().as_secs_f64() * 1000.0;

    // 5. 10,000x AES-256-GCM AAD v1 Encrypt + Decrypt roundtrips
    let sample_secret = "我叫林晓明，住在上海市浦东新区世纪大道100号，对花生严重过敏，月薪35000元";
    let t_aes = Instant::now();
    for i in 0..10_000 {
        let row_id = format!("row-{i}");
        let (ct, nonce, tag) =
            host.crypto
                .encrypt_with_aad(sample_secret, "memory_items", &row_id)?;
        let dec = host
            .crypto
            .decrypt_with_aad(Some(&ct), &nonce, &tag, "memory_items", &row_id, 1)
            .unwrap();
        std::hint::black_box(dec);
    }
    let aes_10k_ms = t_aes.elapsed().as_secs_f64() * 1000.0;

    // 6. 5,000x Option B Reversible Pseudonymization + Restore
    let t_pseudo = Instant::now();
    for _ in 0..5_000 {
        let mut map = PseudonymMap::default();
        let masked = ReversiblePseudonymizer::pseudonymize(sample_secret, &mut map);
        let restored = map.restore(&masked);
        std::hint::black_box(restored);
    }
    let pseudo_5k_ms = t_pseudo.elapsed().as_secs_f64() * 1000.0;

    // 7. RAG v3 indexing (100 docs) + 200x hybrid search
    let kb_dir = temp.join("kb_bench");
    std::fs::create_dir_all(&kb_dir)?;
    for i in 0..100 {
        let content = format!(
            "# Document {i}\nArchitecture notes on Rust, Tokio, Axum, SQLite WAL, FTS5, and SQ8 vectors.\nSection {i}: 本地知识库检索支持中文双字切片与行号引用。\nTOKEN=sk-proj-fakekey{i:06}abcdef1234567890\nLine 5..24 filler for chunking benchmark.\n{}\n",
            "Repeated engineering telemetry paragraph for realistic chunk sizing.\n".repeat(12)
        );
        std::fs::write(kb_dir.join(format!("doc_{i:03}.md")), content)?;
    }
    let t_rag_idx = Instant::now();
    let idx_rep = host.rag.index_folder(&kb_dir, Some("BenchKB"))?;
    let rag_idx_ms = t_rag_idx.elapsed().as_secs_f64() * 1000.0;
    std::hint::black_box(idx_rep.chunks_created);

    let t_rag_search = Instant::now();
    for i in 0..200 {
        let q = if i % 2 == 0 {
            "中文双字切片 行号引用"
        } else {
            "Rust SQLite WAL SQ8 vectors"
        };
        let hits = host.rag.search_sync(q, 5)?;
        std::hint::black_box(hits);
    }
    let rag_search_avg_us = (t_rag_search.elapsed().as_secs_f64() * 1_000_000.0) / 200.0;

    // 8. 10,000-tick Pet Physics + FSM + Particle simulation + Real GIF sprite decode
    let t_pet = Instant::now();
    let mut phys = PhysicsEngine::default();
    let mut beh = BehaviorEngine::default();
    let mut particles = ParticleSystem::default();
    let stats = AemeathStats::default();
    for tick in 0..10_000 {
        let _ = beh.tick(0.016, &stats);
        let _ = phys.step(beh.state, 0.016);
        if tick % 30 == 0 {
            particles.spawn(phys.x, phys.y, "♪");
        }
        particles.step(0.016);
    }
    std::hint::black_box((phys.x, phys.y, particles.particles.len()));
    let pet_10k_ms = t_pet.elapsed().as_secs_f64() * 1000.0;

    let t_gif = Instant::now();
    if let Some(sdir) = resolve_sprites_directory() {
        let mut anim = AnimationEngine::new(Some(sdir));
        for st in [
            PetState::Idle,
            PetState::FlyRight,
            PetState::Landing,
            PetState::Wave,
            PetState::Laugh,
            PetState::Sigh,
            PetState::Sing,
        ] {
            anim.set_state(st);
            let _ = anim.tick_and_current_frame(0.016);
        }
        std::hint::black_box(anim.cached_gif_count());
    }
    let gif_decode_ms = t_gif.elapsed().as_secs_f64() * 1000.0;

    // 9. 500x Loopback Axum HTTP `/health` & `/memory/retrieve` + 2,000x MCP JSON-RPC 2.0
    let addr = host.spawn_http_server(0).await?;
    let client = reqwest::Client::new();
    let url = format!("http://{addr}/memory/retrieve?q=Rust&top_k=5");
    let t_http = Instant::now();
    for _ in 0..500 {
        let resp = client
            .get(&url)
            .bearer_auth(&host.auth_token)
            .send()
            .await?
            .bytes()
            .await?;
        std::hint::black_box(resp);
    }
    let http_avg_us = (t_http.elapsed().as_secs_f64() * 1_000_000.0) / 500.0;

    let mcp = host.build_mcp_server();
    let req = JsonRpcRequest {
        jsonrpc: "2.0".into(),
        id: Some(serde_json::json!(1)),
        method: "tools/call".into(),
        params: serde_json::json!({"name": "get_pet_status", "arguments": {}}),
    };
    let t_mcp = Instant::now();
    for _ in 0..2000 {
        let r = mcp.handle_request(&req);
        std::hint::black_box(r);
    }
    let mcp_avg_us = (t_mcp.elapsed().as_secs_f64() * 1_000_000.0) / 2000.0;

    // Ensure embedder isn't dead-code stripped
    std::hint::black_box(LocalSemanticHashEmbedder::embed("warmup"));

    let peak_mem = current_process_memory();
    let _ = std::fs::remove_dir_all(&temp);

    Ok(RustBenchmarkSuite {
        runtime: "Rust 1.93 (native release, zero GC)",
        rust_version: env!("CARGO_PKG_VERSION"),
        cold_boot_and_schema_v8_ms: round2(cold_boot_ms),
        idle_working_set_mb: round2(idle_mem.working_set_mb),
        idle_private_bytes_mb: round2(idle_mem.private_bytes_mb),
        memory_insert_1000_ms: round2(memory_insert_1000_ms),
        recall_4way_rrf_500x_over_1000_avg_us: round2(recall_avg_us),
        recall_4way_rrf_500x_over_1000_p95_us: round2(recall_p95_us),
        v9_mmr_incremental_avg_us: round2(v9_mmr_avg_us),
        v9_mmr_incremental_p95_us: round2(v9_mmr_p95_us),
        v9_greeting_bypass_avg_us: round2(v9_greeting_bypass_avg_us),
        sq8_simd_dot_100k_x_512d_ms: round2(sq8_dot_ms),
        aes256_gcm_10k_roundtrips_ms: round2(aes_10k_ms),
        option_b_pseudonymize_restore_5k_ms: round2(pseudo_5k_ms),
        rag_v3_index_100_docs_ms: round2(rag_idx_ms),
        rag_v3_search_200x_avg_us: round2(rag_search_avg_us),
        pet_engine_10k_ticks_ms: round2(pet_10k_ms),
        gif_decode_all_sprites_ms: round2(gif_decode_ms),
        http_loopback_500x_avg_us: round2(http_avg_us),
        mcp_jsonrpc_2000x_avg_us: round2(mcp_avg_us),
        peak_working_set_mb: round2(peak_mem.working_set_mb),
    })
}

fn round2(v: f64) -> f64 {
    (v * 100.0).round() / 100.0
}
