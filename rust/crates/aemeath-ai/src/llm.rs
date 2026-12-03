use aemeath_core::{
    secret_keys, AppConfig, ExecutionProfile, MemoryEgressDestination, SecretStore,
};
use aemeath_memory::is_strict_loopback_http_url;
use anyhow::{anyhow, bail, Result};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::sync::Arc;

/// Returns `true` ONLY when the configured AI provider genuinely stays on this machine:
/// `"local"` / `"offline"`, OR `"ollama"` pointing to a strict loopback URL (`127.0.0.1`, `::1`, exact `localhost`).
/// A LAN/remote `ollama_base_url` returns `false` (downgraded to `CloudLlm` and blocked under `LocalOnly`).
pub fn is_true_local_ollama_destination(config: &AppConfig) -> bool {
    match config.ai_provider.trim().to_lowercase().as_str() {
        "local" | "offline" => true,
        "ollama" => is_strict_loopback_http_url(&config.ollama_base_url),
        _ => false,
    }
}

/// Resolves the true memory egress destination from actual network boundaries rather than provider name alone.
pub fn resolve_egress_destination(config: &AppConfig) -> MemoryEgressDestination {
    if is_true_local_ollama_destination(config) {
        MemoryEgressDestination::LocalOllama
    } else {
        MemoryEgressDestination::CloudLlm
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ChatTurn {
    pub role: String, // "system" | "user" | "assistant" | "tool"
    pub content: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ToolCallSpec {
    pub name: String,
    pub args: Value,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct LlmResponse {
    pub reply: String,
    pub provider: String,
    pub model: String,
    pub tool_calls: Vec<ToolCallSpec>,
    pub prompt_tokens: i64,
    pub completion_tokens: i64,
    pub latency_ms: i64,
}

/// Unified multi-provider LLM client (Ollama, Claude, Gemini, OpenAI-Compat, Proxy, and zero-key Local Offline fallback).
pub struct UnifiedLlmClient {
    secrets: Arc<dyn SecretStore>,
    http: reqwest::Client,
}

impl UnifiedLlmClient {
    pub fn new(secrets: Arc<dyn SecretStore>) -> Self {
        let http = reqwest::Client::builder()
            .timeout(std::time::Duration::from_secs(60))
            .redirect(reqwest::redirect::Policy::none())
            .build()
            .unwrap_or_default();
        Self { secrets, http }
    }

    pub async fn complete(
        &self,
        config: &AppConfig,
        system_prompt: &str,
        messages: &[ChatTurn],
    ) -> Result<LlmResponse> {
        let start = std::time::Instant::now();
        let provider = config.ai_provider.trim().to_lowercase();

        // Enforce LocalOnly egress guard against REAL network boundary (not provider label alone!)
        if config.execution_profile == ExecutionProfile::LocalOnly
            && !is_true_local_ollama_destination(config)
        {
            return Ok(Self::offline_reply(
                messages,
                start,
                "LocalOnly policy active: non-loopback endpoint blocked",
            ));
        }

        let res = match provider.as_str() {
            "ollama" => self.call_ollama(config, system_prompt, messages).await,
            "claude" | "anthropic" => {
                self.call_claude(config, system_prompt, messages, false)
                    .await
            }
            "proxy" => {
                self.call_claude(config, system_prompt, messages, true)
                    .await
            }
            "gemini" => self.call_gemini(config, system_prompt, messages).await,
            "openai" | "openai_compat" => {
                self.call_openai_compat(config, system_prompt, messages)
                    .await
            }
            _ => Ok(Self::offline_reply(
                messages,
                start,
                "Offline companion mode",
            )),
        };

        match res {
            Ok(mut resp) => {
                resp.latency_ms = start.elapsed().as_millis() as i64;
                Ok(resp)
            }
            Err(err) => {
                tracing::warn!(
                    "LLM provider '{}' unavailable ({}), falling back to local offline response",
                    provider,
                    err
                );
                Ok(Self::offline_reply(messages, start, &err.to_string()))
            }
        }
    }

    async fn call_ollama(
        &self,
        config: &AppConfig,
        system_prompt: &str,
        messages: &[ChatTurn],
    ) -> Result<LlmResponse> {
        if config.execution_profile == ExecutionProfile::LocalOnly
            && !is_strict_loopback_http_url(&config.ollama_base_url)
        {
            bail!("LocalOnly blocks non-loopback ollama_base_url");
        }
        let mut api_msgs = vec![serde_json::json!({"role": "system", "content": system_prompt})];
        for m in messages {
            api_msgs.push(serde_json::json!({"role": m.role, "content": m.content}));
        }
        let url = format!("{}/api/chat", config.ollama_base_url.trim_end_matches('/'));
        let val: Value = self
            .http
            .post(&url)
            .json(&serde_json::json!({
                "model": config.ollama_chat_model,
                "messages": api_msgs,
                "stream": false
            }))
            .send()
            .await?
            .error_for_status()?
            .json()
            .await?;

        let reply = val
            .pointer("/message/content")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        let tool_calls = parse_inline_tool_calls(&reply);
        Ok(LlmResponse {
            reply,
            provider: "ollama".into(),
            model: config.ollama_chat_model.clone(),
            tool_calls,
            prompt_tokens: val
                .get("prompt_eval_count")
                .and_then(|v| v.as_i64())
                .unwrap_or(0),
            completion_tokens: val.get("eval_count").and_then(|v| v.as_i64()).unwrap_or(0),
            latency_ms: 0,
        })
    }

    async fn call_claude(
        &self,
        config: &AppConfig,
        system_prompt: &str,
        messages: &[ChatTurn],
        use_proxy: bool,
    ) -> Result<LlmResponse> {
        let api_key = self
            .secrets
            .get_secret(secret_keys::ANTHROPIC_API_KEY)
            .unwrap_or_default();
        if api_key.trim().is_empty() && !use_proxy {
            bail!("Anthropic API key not configured");
        }
        let url = if use_proxy {
            format!(
                "{}/v1/messages",
                config.proxy_base_url.trim_end_matches('/')
            )
        } else {
            "https://api.anthropic.com/v1/messages".to_string()
        };
        let model = if use_proxy {
            "claude-sonnet-4-5-20250929".to_string()
        } else {
            config.claude_model.clone()
        };
        let api_msgs: Vec<Value> = messages
            .iter()
            .filter(|m| m.role != "system")
            .map(|m| {
                let role = if m.role == "assistant" {
                    "assistant"
                } else {
                    "user"
                };
                serde_json::json!({"role": role, "content": m.content})
            })
            .collect();

        let val: Value = self
            .http
            .post(&url)
            .header("x-api-key", api_key)
            .header("anthropic-version", "2023-06-01")
            .json(&serde_json::json!({
                "model": model,
                "max_tokens": 2048,
                "system": system_prompt,
                "messages": api_msgs
            }))
            .send()
            .await?
            .error_for_status()?
            .json()
            .await?;

        let reply = val
            .pointer("/content/0/text")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        let tool_calls = parse_inline_tool_calls(&reply);
        Ok(LlmResponse {
            reply,
            provider: if use_proxy { "proxy" } else { "claude" }.into(),
            model,
            tool_calls,
            prompt_tokens: val
                .pointer("/usage/input_tokens")
                .and_then(|v| v.as_i64())
                .unwrap_or(0),
            completion_tokens: val
                .pointer("/usage/output_tokens")
                .and_then(|v| v.as_i64())
                .unwrap_or(0),
            latency_ms: 0,
        })
    }

    async fn call_gemini(
        &self,
        config: &AppConfig,
        system_prompt: &str,
        messages: &[ChatTurn],
    ) -> Result<LlmResponse> {
        let api_key = self
            .secrets
            .get_secret(secret_keys::GEMINI_API_KEY)
            .ok_or_else(|| anyhow!("Gemini API key not configured"))?;
        let url = format!(
            "https://generativelanguage.googleapis.com/v1beta/models/{}:generateContent?key={}",
            config.gemini_model, api_key
        );
        let contents: Vec<Value> = messages
            .iter()
            .filter(|m| m.role != "system")
            .map(|m| {
                let role = if m.role == "assistant" {
                    "model"
                } else {
                    "user"
                };
                serde_json::json!({"role": role, "parts": [{"text": m.content}]})
            })
            .collect();

        let val: Value = self
            .http
            .post(&url)
            .json(&serde_json::json!({
                "systemInstruction": {"parts": [{"text": system_prompt}]},
                "contents": contents
            }))
            .send()
            .await?
            .error_for_status()?
            .json()
            .await?;

        let reply = val
            .pointer("/candidates/0/content/parts/0/text")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        let tool_calls = parse_inline_tool_calls(&reply);
        Ok(LlmResponse {
            reply,
            provider: "gemini".into(),
            model: config.gemini_model.clone(),
            tool_calls,
            prompt_tokens: val
                .pointer("/usageMetadata/promptTokenCount")
                .and_then(|v| v.as_i64())
                .unwrap_or(0),
            completion_tokens: val
                .pointer("/usageMetadata/candidatesTokenCount")
                .and_then(|v| v.as_i64())
                .unwrap_or(0),
            latency_ms: 0,
        })
    }

    async fn call_openai_compat(
        &self,
        config: &AppConfig,
        system_prompt: &str,
        messages: &[ChatTurn],
    ) -> Result<LlmResponse> {
        let api_key = self
            .secrets
            .get_secret(secret_keys::OPENAI_COMPAT_API_KEY)
            .unwrap_or_default();
        let url = format!(
            "{}/chat/completions",
            config.openai_compat_base_url.trim_end_matches('/')
        );
        let mut api_msgs = vec![serde_json::json!({"role": "system", "content": system_prompt})];
        for m in messages {
            api_msgs.push(serde_json::json!({"role": m.role, "content": m.content}));
        }

        let mut req = self.http.post(&url).json(&serde_json::json!({
            "model": config.openai_compat_model,
            "messages": api_msgs
        }));
        if !api_key.trim().is_empty() {
            req = req.bearer_auth(api_key);
        }
        let val: Value = req.send().await?.error_for_status()?.json().await?;
        let reply = val
            .pointer("/choices/0/message/content")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        let tool_calls = parse_inline_tool_calls(&reply);
        Ok(LlmResponse {
            reply,
            provider: "openai_compat".into(),
            model: config.openai_compat_model.clone(),
            tool_calls,
            prompt_tokens: val
                .pointer("/usage/prompt_tokens")
                .and_then(|v| v.as_i64())
                .unwrap_or(0),
            completion_tokens: val
                .pointer("/usage/completion_tokens")
                .and_then(|v| v.as_i64())
                .unwrap_or(0),
            latency_ms: 0,
        })
    }

    fn offline_reply(messages: &[ChatTurn], start: std::time::Instant, note: &str) -> LlmResponse {
        let last_user = messages
            .iter()
            .rev()
            .find(|m| m.role == "user")
            .map(|m| m.content.as_str())
            .unwrap_or("");
        let reply = if last_user.contains("你好") || last_user.to_lowercase().contains("hello") {
            "你好呀！我是纯 Rust 驱动的爱弥斯（Aemeath）。离线模式下依然可以使用今日简报、提醒、日程规划、本地知识库（/kb）、V7 隐私记忆与审批任务哦！".to_string()
        } else {
            format!(
                "[离线本地模式 | {note}] 已收到你的消息：\"{}\"\n提示：可随时使用 `daily brief`、`规划今天的日程`、`remind me in 20m ...`、`记住 ...`、`/kb <关键词>`、`/compact` 或在设置中连接本地 Ollama / 云端模型。",
                last_user.chars().take(80).collect::<String>()
            )
        };
        LlmResponse {
            reply,
            provider: "local_offline".into(),
            model: "offline-rules-v1".into(),
            tool_calls: Vec::new(),
            prompt_tokens: 0,
            completion_tokens: 0,
            latency_ms: start.elapsed().as_millis() as i64,
        }
    }
}

/// Parses lightweight `<tool_call>{"name": "...", "args": {...}}</tool_call>` blocks emitted in ReAct mode.
pub fn parse_inline_tool_calls(text: &str) -> Vec<ToolCallSpec> {
    let mut calls = Vec::new();
    let mut rest = text;
    while let Some(start) = rest.find("<tool_call>") {
        let after = &rest[start + "<tool_call>".len()..];
        if let Some(end) = after.find("</tool_call>") {
            let body = after[..end].trim();
            if let Ok(spec) = serde_json::from_str::<ToolCallSpec>(body) {
                calls.push(spec);
            }
            rest = &after[end + "</tool_call>".len()..];
        } else {
            break;
        }
    }
    calls
}
