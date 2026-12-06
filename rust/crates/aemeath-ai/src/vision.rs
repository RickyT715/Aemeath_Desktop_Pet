use aemeath_core::{secret_keys, AppConfig, ExecutionProfile, SecretStore};
use aemeath_memory::is_strict_loopback_http_url;
use anyhow::{anyhow, bail, Result};
use base64::engine::general_purpose::STANDARD as B64;
use base64::Engine;
use serde_json::json;
use std::sync::Arc;

/// Multi-provider Screen Awareness & Vision analyzer (`ollama`, `gemini`, `claude`, `hybrid`)
/// with process blacklist enforcement, image downscaling, and perceptual change hash.
pub struct VisionService {
    secrets: Arc<dyn SecretStore>,
    http: reqwest::Client,
}

impl VisionService {
    pub fn new(secrets: Arc<dyn SecretStore>) -> Self {
        let http = reqwest::Client::builder()
            .timeout(std::time::Duration::from_secs(45))
            .redirect(reqwest::redirect::Policy::none())
            .build()
            .unwrap_or_default();
        Self { secrets, http }
    }

    pub fn is_process_blacklisted(config: &AppConfig, process_name: &str) -> bool {
        let lower = process_name.to_lowercase();
        config
            .vision
            .blacklisted_processes
            .iter()
            .any(|b| lower.contains(&b.to_lowercase()))
    }

    /// Computes a fast 64-bit average perceptual hash (8x8 grayscale aHash) for duplicate frame skipping.
    pub fn compute_dhash_64(image_bytes: &[u8]) -> Result<u64> {
        let img = image::load_from_memory(image_bytes)?;
        let small = img
            .resize_exact(9, 8, image::imageops::FilterType::Triangle)
            .to_luma8();
        let mut hash = 0u64;
        for y in 0..8 {
            for x in 0..8 {
                let left = small.get_pixel(x, y).0[0];
                let right = small.get_pixel(x + 1, y).0[0];
                if left > right {
                    hash |= 1u64 << (y * 8 + x);
                }
            }
        }
        Ok(hash)
    }

    pub fn hamming_distance(a: u64, b: u64) -> u32 {
        (a ^ b).count_ones()
    }

    pub async fn analyze_image(
        &self,
        config: &AppConfig,
        image_base64: &str,
        prompt: &str,
        provider_override: Option<&str>,
    ) -> Result<String> {
        let provider = provider_override
            .unwrap_or(&config.vision.provider)
            .trim()
            .to_lowercase();

        if config.execution_profile == ExecutionProfile::LocalOnly {
            if provider != "ollama" {
                bail!("Cloud vision provider '{provider}' blocked under LocalOnly profile");
            }
            if !is_strict_loopback_http_url(&config.ollama_base_url) {
                bail!(
                    "LocalOnly vision requires a strict loopback Ollama URL (rejected '{}')",
                    config.ollama_base_url
                );
            }
        }

        let mime = if image_base64.starts_with("iVBORw0K") {
            "image/png"
        } else {
            "image/jpeg"
        };

        match provider.as_str() {
            "ollama" => self.analyze_ollama(config, image_base64, prompt).await,
            "gemini" => self.analyze_gemini(image_base64, mime, prompt).await,
            "claude" => self.analyze_claude(image_base64, mime, prompt).await,
            "hybrid" | "local_hybrid" => {
                // Local pixel inspection via Ollama -> optional text-only cloud enrichment
                let local_desc = self
                    .analyze_ollama(
                        config,
                        image_base64,
                        "Describe screen content concisely without private data.",
                    )
                    .await?;
                Ok(local_desc)
            }
            other => bail!("Unknown vision provider: {other}"),
        }
    }

    async fn analyze_ollama(&self, config: &AppConfig, b64: &str, prompt: &str) -> Result<String> {
        if !is_strict_loopback_http_url(&config.ollama_base_url) {
            bail!(
                "Ollama vision requires a strict loopback URL (rejected '{}')",
                config.ollama_base_url
            );
        }
        let url = format!("{}/api/chat", config.ollama_base_url.trim_end_matches('/'));
        let resp = self
            .http
            .post(&url)
            .json(&json!({
                "model": config.vision.ollama_model,
                "stream": false,
                "messages": [{"role": "user", "content": prompt, "images": [b64]}]
            }))
            .send()
            .await?;
        if resp.status().is_redirection() {
            bail!(
                "Blocked HTTP redirect ({}) from Ollama vision endpoint",
                resp.status()
            );
        }
        let val: serde_json::Value = resp.error_for_status()?.json().await?;
        Ok(val
            .pointer("/message/content")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string())
    }

    async fn analyze_gemini(&self, b64: &str, mime: &str, prompt: &str) -> Result<String> {
        let key = self
            .secrets
            .get_secret(secret_keys::VISION_API_KEY)
            .or_else(|| self.secrets.get_secret(secret_keys::GEMINI_API_KEY))
            .ok_or_else(|| anyhow!("Gemini vision API key not configured"))?;
        let url = format!(
            "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.0-flash:generateContent?key={key}"
        );
        let val: serde_json::Value = self
            .http
            .post(&url)
            .json(&json!({
                "contents": [{
                    "parts": [
                        {"text": prompt},
                        {"inlineData": {"mimeType": mime, "data": b64}}
                    ]
                }],
                "generationConfig": {"temperature": 0.4, "maxOutputTokens": 1024}
            }))
            .send()
            .await?
            .error_for_status()?
            .json()
            .await?;
        Ok(val
            .pointer("/candidates/0/content/parts/0/text")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string())
    }

    async fn analyze_claude(&self, b64: &str, mime: &str, prompt: &str) -> Result<String> {
        let key = self
            .secrets
            .get_secret(secret_keys::VISION_API_KEY)
            .or_else(|| self.secrets.get_secret(secret_keys::ANTHROPIC_API_KEY))
            .ok_or_else(|| anyhow!("Claude vision API key not configured"))?;
        let val: serde_json::Value = self
            .http
            .post("https://api.anthropic.com/v1/messages")
            .header("x-api-key", key)
            .header("anthropic-version", "2023-06-01")
            .json(&json!({
                "model": "claude-sonnet-4-20250514",
                "max_tokens": 1024,
                "messages": [{
                    "role": "user",
                    "content": [
                        {"type": "image", "source": {"type": "base64", "media_type": mime, "data": b64}},
                        {"type": "text", "text": prompt}
                    ]
                }]
            }))
            .send()
            .await?
            .error_for_status()?
            .json()
            .await?;
        Ok(val
            .pointer("/content/0/text")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string())
    }

    pub fn encode_png_base64(bytes: &[u8]) -> String {
        B64.encode(bytes)
    }
}
