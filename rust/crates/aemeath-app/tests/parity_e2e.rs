use std::io::{BufRead, BufReader, Write};
use std::process::{Command, Stdio};
use tempfile::tempdir;

fn bin_path() -> &'static str {
    env!("CARGO_BIN_EXE_aemeath-rust")
}

#[test]
fn e2e_compiled_exe_mcp_server_stdio_jsonrpc_protocol() {
    let dir = tempdir().unwrap();
    let mut child = Command::new(bin_path())
        .arg("--mcp-server")
        .env("AEMEATH_DATA_DIR", dir.path())
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .spawn()
        .expect("Failed to spawn aemeath-rust --mcp-server");

    let mut stdin = child.stdin.take().unwrap();
    let stdout = child.stdout.take().unwrap();
    let mut reader = BufReader::new(stdout);

    let send_and_read = |stdin: &mut std::process::ChildStdin,
                         reader: &mut BufReader<std::process::ChildStdout>,
                         req: serde_json::Value|
     -> serde_json::Value {
        writeln!(stdin, "{req}").unwrap();
        stdin.flush().unwrap();
        let mut line = String::new();
        reader.read_line(&mut line).unwrap();
        serde_json::from_str(&line).expect("Valid JSON-RPC 2.0 response")
    };

    // 1. initialize
    let init = send_and_read(
        &mut stdin,
        &mut reader,
        serde_json::json!({"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}),
    );
    assert_eq!(init["result"]["protocolVersion"], "2024-11-05");
    assert_eq!(init["result"]["serverInfo"]["name"], "aemeath-rust-mcp");

    // 2. tools/list (all 8 tools)
    let list = send_and_read(
        &mut stdin,
        &mut reader,
        serde_json::json!({"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}),
    );
    assert_eq!(list["result"]["tools"].as_array().unwrap().len(), 8);

    // 3. feed_pet + get_pet_status + play_animation
    let feed = send_and_read(
        &mut stdin,
        &mut reader,
        serde_json::json!({"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"feed_pet","arguments":{}}}),
    );
    assert!(feed["result"]["content"][0]["text"]
        .as_str()
        .unwrap()
        .contains("fed"));

    let anim = send_and_read(
        &mut stdin,
        &mut reader,
        serde_json::json!({"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"play_animation","arguments":{"state":"Sing"}}}),
    );
    assert!(anim["result"]["content"][0]["text"]
        .as_str()
        .unwrap()
        .contains("Sing"));

    let anim_alias = send_and_read(
        &mut stdin,
        &mut reader,
        serde_json::json!({"jsonrpc":"2.0","id":41,"method":"tools/call","params":{"name":"play_animation","arguments":{"state":"dance"}}}),
    );
    assert!(anim_alias["result"]["content"][0]["text"]
        .as_str()
        .unwrap()
        .contains("IdolDance"));

    let anim_new = send_and_read(
        &mut stdin,
        &mut reader,
        serde_json::json!({"jsonrpc":"2.0","id":42,"method":"tools/call","params":{"name":"play_animation","arguments":{"state":"Celebrate"}}}),
    );
    assert!(anim_new["result"]["content"][0]["text"]
        .as_str()
        .unwrap()
        .contains("Celebrate"));

    let note = send_and_read(
        &mut stdin,
        &mut reader,
        serde_json::json!({"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"propose_scratch_note","arguments":{"title":"MCP Test","content":"Body"}}}),
    );
    assert!(note["result"]["content"][0]["text"]
        .as_str()
        .unwrap()
        .contains("pending_approval"));

    drop(stdin);
    let status = child.wait().unwrap();
    assert!(status.success());
}

#[tokio::test]
async fn e2e_compiled_exe_server_only_http_sse_and_bearer_auth() {
    let dir = tempdir().unwrap();
    let token = "e2e-rust-bearer-token-99887766";
    let mut child = Command::new(bin_path())
        .args(["--server-only", "--port", "0"])
        .env("AEMEATH_DATA_DIR", dir.path())
        .env("AEMEATH_AUTH_TOKEN", token)
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .spawn()
        .expect("Failed to spawn aemeath-rust --server-only");

    let stdout = child.stdout.take().unwrap();
    let mut reader = BufReader::new(stdout);
    let mut ready_line = String::new();
    reader.read_line(&mut ready_line).unwrap();
    assert!(
        ready_line.starts_with("READY:"),
        "Expected READY:<port>, got {ready_line}"
    );
    let port: u16 = ready_line
        .trim_start_matches("READY:")
        .trim()
        .parse()
        .unwrap();

    let client = reqwest::Client::new();
    let base = format!("http://127.0.0.1:{port}");

    // Open liveness
    let live = client.get(format!("{base}/v1/live")).send().await.unwrap();
    assert_eq!(live.status(), 200);

    // Rejects missing auth
    let unauth = client
        .get(format!("{base}/memory/status"))
        .send()
        .await
        .unwrap();
    assert_eq!(unauth.status(), 401);

    // Memory extract + retrieve + agent invoke + SSE stream
    let ext: serde_json::Value = client
        .post(format!("{base}/memory/extract"))
        .bearer_auth(token)
        .json(&serde_json::json!({"user_message": "记住我喜欢用 Rust 写高性能桌面应用"}))
        .send()
        .await
        .unwrap()
        .json()
        .await
        .unwrap();
    assert_eq!(ext["auto_saved_ids"].as_array().unwrap().len(), 1);

    let ret: serde_json::Value = client
        .get(format!("{base}/memory/retrieve?q=Rust&top_k=5"))
        .bearer_auth(token)
        .send()
        .await
        .unwrap()
        .json()
        .await
        .unwrap();
    assert!(!ret["memories"].as_array().unwrap().is_empty());

    let sse_text = client
        .post(format!("{base}/agent/stream"))
        .bearer_auth(token)
        .json(&serde_json::json!({"message": "daily brief", "thread_id": "sse-1"}))
        .send()
        .await
        .unwrap()
        .text()
        .await
        .unwrap();
    assert!(sse_text.contains("\"type\":\"token\""));
    assert!(sse_text.contains("\"type\":\"done\""));

    // Verify Schema v11 live status & /incognito thread isolation over HTTP
    let status: serde_json::Value = client
        .get(format!("{base}/memory/status"))
        .bearer_auth(token)
        .send()
        .await
        .unwrap()
        .json()
        .await
        .unwrap();
    assert_eq!(status["schema_version"], 11);

    let inc_reply: serde_json::Value = client
        .post(format!("{base}/agent/invoke"))
        .bearer_auth(token)
        .json(&serde_json::json!({"message": "/incognito on", "thread_id": "e2e-incognito"}))
        .send()
        .await
        .unwrap()
        .json()
        .await
        .unwrap();
    assert!(inc_reply["reply"].as_str().unwrap().contains("ON"));

    let _ = child.kill();
    let _ = child.wait();
}

#[test]
fn e2e_compiled_exe_live_gui_renders_all_6_tabs_and_pet_sprites() {
    let dir = tempdir().unwrap();
    let output = Command::new(bin_path())
        .arg("--gui-self-test")
        .env("AEMEATH_DATA_DIR", dir.path())
        .output()
        .expect("Failed to execute aemeath-rust --gui-self-test");

    let stdout = String::from_utf8_lossy(&output.stdout);
    let stderr = String::from_utf8_lossy(&output.stderr);
    assert!(
        output.status.success(),
        "Live GUI self-test failed (exit {:?})\nstdout:\n{stdout}\nstderr:\n{stderr}",
        output.status.code()
    );
    let json_line = stdout
        .lines()
        .find(|l| l.starts_with("GUI_SELF_TEST_JSON:"))
        .expect("Expected GUI_SELF_TEST_JSON telemetry line");
    let report: serde_json::Value =
        serde_json::from_str(json_line.trim_start_matches("GUI_SELF_TEST_JSON:")).unwrap();
    assert_eq!(report["gui_self_test"], "PASS");
    assert_eq!(report["tabs_rendered"], 6);
    assert_eq!(
        report["themes_tested"],
        serde_json::json!(["dark", "light"])
    );
    assert_eq!(report["wcag_aa_verified"], true);
    assert!(report["frames_rendered"].as_u64().unwrap() >= 12);
}

#[test]
fn e2e_compiled_exe_benchmark_reports_v9_mmr_latency_and_idle_memory() {
    let output = Command::new(bin_path())
        .arg("--benchmark")
        .output()
        .expect("Failed to execute aemeath-rust --benchmark");

    let stdout = String::from_utf8_lossy(&output.stdout);
    let stderr = String::from_utf8_lossy(&output.stderr);
    assert!(
        output.status.success(),
        "--benchmark failed (exit {:?})\nstdout:\n{stdout}\nstderr:\n{stderr}",
        output.status.code()
    );
    let json_start = stdout
        .find('{')
        .expect("Expected JSON payload from --benchmark");
    let report: serde_json::Value =
        serde_json::from_str(&stdout[json_start..]).expect("Valid benchmark JSON");
    let mmr_p95_us = report["v9_mmr_incremental_p95_us"].as_f64().unwrap();
    let idle_mb = report["idle_working_set_mb"].as_f64().unwrap();
    let greeting_us = report["v9_greeting_bypass_avg_us"].as_f64().unwrap();
    assert!(
        mmr_p95_us <= 2_000.0_f64,
        "V9 incremental MMR p95 must be <=2ms (2000us), got {mmr_p95_us}us"
    );
    assert!(
        idle_mb < 100.0_f64,
        "Idle working set must be <100MB, got {idle_mb}MB"
    );
    assert!(
        greeting_us < 1_000.0_f64,
        "Standalone greeting bypass must be sub-millisecond, got {greeting_us}us"
    );
}
