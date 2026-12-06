mod bench;
mod gui;
mod runtime_host;
mod theme;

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
        host.device_profile.lock().unwrap().apply_work_preset();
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
            .with_inner_size([1020.0, 680.0])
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

/// Generates a crisp procedural 16x16 RGBA Starlight Holo Aemeath halo & 4-point star tray icon.
pub(crate) fn build_tray_icon_rgba() -> Vec<u8> {
    const SIZE: usize = 16;
    let mut rgba = vec![0u8; SIZE * SIZE * 4];
    let center = 7.5f32;

    for y in 0..SIZE {
        for x in 0..SIZE {
            let dx = x as f32 - center;
            let dy = y as f32 - center;
            let dist = (dx * dx + dy * dy).sqrt();
            let adx = dx.abs();
            let ady = dy.abs();

            // 4-point holographic star core: hyperbola-like diamond profile
            let star_metric = (adx.powf(0.72) + ady.powf(0.72)).powf(1.0 / 0.72);
            let px: [u8; 4] = if star_metric <= 1.85 {
                // Luminous pure-white star core
                [242, 248, 255, 255]
            } else if star_metric <= 3.35 {
                // Bright sky-cyan star rays (#96DCFF)
                [150, 220, 255, 255]
            } else if (dist - 5.9).abs() <= 0.95 {
                // Outer holographic cyan halo ring (#72CEFF), with subtle sakura highlight at top-right
                if dx > 2.2 && dy < -2.2 {
                    [247, 168, 192, 255]
                } else {
                    [114, 206, 255, 255]
                }
            } else if dist <= 6.8 {
                // Deep astral-navy circular medallion fill (#0E131F -> #132F47 inner glow)
                let t = (1.0 - (dist / 6.8)).clamp(0.0, 1.0);
                let r = (14.0 + t * 14.0) as u8;
                let g = (20.0 + t * 34.0) as u8;
                let b = (34.0 + t * 46.0) as u8;
                [r, g, b, 255]
            } else if dist <= 7.45 {
                // Smooth outer edge anti-alias
                let alpha = ((7.45 - dist) / 0.65 * 220.0).clamp(0.0, 220.0) as u8;
                [114, 206, 255, alpha]
            } else {
                [0, 0, 0, 0]
            };

            let idx = (y * SIZE + x) * 4;
            rgba[idx..idx + 4].copy_from_slice(&px);
        }
    }
    rgba
}

fn try_init_system_tray() -> Option<tray_icon::TrayIcon> {
    let rgba = build_tray_icon_rgba();
    let icon = tray_icon::Icon::from_rgba(rgba, 16, 16).ok()?;
    tray_icon::TrayIconBuilder::new()
        .with_tooltip("Aemeath Desktop Pet & Personal AI Assistant (Rust)")
        .with_icon(icon)
        .build()
        .ok()
}

#[cfg(test)]
mod tray_tests {
    use super::*;

    #[test]
    fn tray_icon_is_valid_crisp_starlight_rgba() {
        let rgba = build_tray_icon_rgba();
        assert_eq!(rgba.len(), 16 * 16 * 4);
        // Corners must be transparent (circular medallion, not a solid square)
        assert_eq!(rgba[3], 0, "Top-left corner should be transparent");
        assert_eq!(
            rgba[(15 * 16 + 15) * 4 + 3],
            0,
            "Bottom-right corner should be transparent"
        );
        // Center pixels must be luminous starlight (opaque bright white/cyan)
        let center_idx = (8 * 16 + 8) * 4;
        assert_eq!(rgba[center_idx + 3], 255);
        assert!(rgba[center_idx + 2] >= 240);
        // Must construct a valid tray_icon::Icon
        assert!(tray_icon::Icon::from_rgba(rgba, 16, 16).is_ok());
    }
}
