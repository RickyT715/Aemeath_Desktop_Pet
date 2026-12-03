mod bench;
mod gui;
mod runtime_host;

use crate::gui::AemeathGuiApp;
use crate::runtime_host::AppHost;
use anyhow::Result;
use std::io::Write;
use std::sync::Arc;
use std::time::Instant;

fn main() -> Result<()> {
    let boot_instant = Instant::now();
    tracing_subscriber::fmt()
        .with_env_filter(
            tracing_subscriber::EnvFilter::try_from_default_env()
                .unwrap_or_else(|_| tracing_subscriber::EnvFilter::new("warn")),
        )
        .init();

    let args: Vec<String> = std::env::args().collect();

    // 1. Headless JSON-RPC 2.0 MCP Server (`--mcp-server`)
    if args.iter().any(|a| a == "--mcp-server") {
        let host = AppHost::initialize(None, false)?;
        let mcp = host.build_mcp_server();
        return mcp.run_stdio();
    }

    // 2. Full Rust Performance Benchmark Mode (`--benchmark`)
    if args.iter().any(|a| a == "--benchmark") {
        let rt = tokio::runtime::Runtime::new()?;
        let suite = rt.block_on(bench::run_full_benchmark())?;
        println!("{}", serde_json::to_string_pretty(&suite)?);
        return Ok(());
    }

    // 3. Headless HTTP+SSE Agent & Internal Server Mode (`--server-only [--port 18900]`)
    if args.iter().any(|a| a == "--server-only") {
        let port = args
            .windows(2)
            .find(|w| w[0] == "--port")
            .and_then(|w| w[1].parse::<u16>().ok())
            .unwrap_or(18900);
        let rt = tokio::runtime::Runtime::new()?;
        rt.block_on(async move {
            let host = AppHost::initialize(None, false)?;
            let _sched = host.spawn_background_scheduler();
            let addr = host.spawn_http_server(port).await?;
            println!("READY:{}", addr.port());
            let _ = std::io::stdout().flush();
            tokio::signal::ctrl_c().await?;
            Ok::<(), anyhow::Error>(())
        })?;
        return Ok(());
    }

    // 4. Desktop GUI Mode (Pure-Rust eframe/egui Command Center + Transparent Pet Viewport + Loopback HTTP)
    let self_test_mode = args.iter().any(|a| a == "--gui-self-test");
    let force_work_mode = args.iter().any(|a| a == "--work-mode");

    let rt = Arc::new(tokio::runtime::Runtime::new()?);
    let host = AppHost::initialize(None, self_test_mode)?;
    if force_work_mode {
        host.config.lock().unwrap().apply_work_mode();
    }

    // Start background loopback Axum HTTP+SSE bridge & Cron/VectorQueue scheduler
    let bg_host = host.clone();
    rt.spawn(async move {
        let _sched = bg_host.spawn_background_scheduler();
        let _ = bg_host.spawn_http_server(0).await;
    });

    // Optional native Windows system tray (non-fatal in headless environments)
    let _tray_guard = if !self_test_mode {
        try_init_system_tray()
    } else {
        None
    };

    let options = eframe::NativeOptions {
        viewport: egui::ViewportBuilder::default()
            .with_title("Aemeath Desktop Pet & Personal AI Assistant (Rust)")
            .with_inner_size([980.0, 660.0])
            .with_min_inner_size([760.0, 520.0]),
        ..Default::default()
    };

    let app_host = host.clone();
    let app_rt = rt.clone();
    eframe::run_native(
        "Aemeath Desktop Pet (Rust)",
        options,
        Box::new(move |cc| {
            Ok(Box::new(AemeathGuiApp::new(
                cc,
                app_host,
                app_rt,
                self_test_mode,
                boot_instant,
            )))
        }),
    )
    .map_err(|e| anyhow::anyhow!("eframe error: {e}"))?;

    Ok(())
}

fn try_init_system_tray() -> Option<tray_icon::TrayIcon> {
    let rgba = vec![155u8; 16 * 16 * 4];
    let icon = tray_icon::Icon::from_rgba(rgba, 16, 16).ok()?;
    tray_icon::TrayIconBuilder::new()
        .with_tooltip("Aemeath Desktop Pet (Rust)")
        .with_icon(icon)
        .build()
        .ok()
}
