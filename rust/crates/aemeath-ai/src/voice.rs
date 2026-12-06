use aemeath_core::{secret_keys, AppConfig, ExecutionProfile, SecretStore};
use aemeath_memory::is_strict_loopback_http_url;
use anyhow::{anyhow, bail, Result};
use base64::engine::general_purpose::STANDARD as B64;
use base64::Engine;
use serde::{Deserialize, Serialize};
use serde_json::json;
use std::io::Cursor;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SttResult {
    pub text: String,
    pub language: String,
    pub confidence: f32,
}

/// Multi-provider TTS & audio playback service (GPT-SoVITS V4/V2Pro Aemeath presets, Local TTS,
/// Edge TTS, Fish Audio, ElevenLabs, OpenAI TTS) with instant barge-in cancellation.
pub struct VoiceService {
    secrets: Arc<dyn SecretStore>,
    http: reqwest::Client,
    stop_flag: Arc<AtomicBool>,
}

impl VoiceService {
    pub fn new(secrets: Arc<dyn SecretStore>) -> Self {
        let http = reqwest::Client::builder()
            .timeout(std::time::Duration::from_secs(30))
            .redirect(reqwest::redirect::Policy::none())
            .build()
            .unwrap_or_default();
        Self {
            secrets,
            http,
            stop_flag: Arc::new(AtomicBool::new(false)),
        }
    }

    pub fn stop_playback(&self) {
        self.stop_flag.store(true, Ordering::SeqCst);
    }

    /// Synthesizes speech bytes (WAV/MP3) from the configured TTS provider.
    pub async fn synthesize_tts(&self, config: &AppConfig, text: &str) -> Result<Vec<u8>> {
        let trimmed = text.trim();
        if trimmed.is_empty() {
            bail!("Cannot synthesize empty text");
        }
        let provider = config.tts.provider.trim().to_lowercase();
        if config.execution_profile == ExecutionProfile::LocalOnly
            && !matches!(provider.as_str(), "gptsovits" | "local_tts")
        {
            bail!("Cloud TTS provider '{provider}' blocked under LocalOnly profile");
        }
        match provider.as_str() {
            "gptsovits" => self.tts_gptsovits(config, trimmed).await,
            "local_tts" => self.tts_local(config, trimmed).await,
            "openaitts" => self.tts_openai(trimmed).await,
            "elevenlabs" => self.tts_elevenlabs(trimmed).await,
            "fishaudio" => self.tts_fishaudio(trimmed).await,
            _ => bail!(
                "Provider '{}' requires live speech endpoint or external Edge websocket",
                config.tts.provider
            ),
        }
    }

    /// Plays WAV audio bytes asynchronously with barge-in support using `rodio`.
    pub fn play_wav_bytes(&self, wav_bytes: Vec<u8>) -> Result<()> {
        if wav_bytes.len() < 4 || &wav_bytes[..4] != b"RIFF" {
            bail!("Invalid WAV payload (missing RIFF header)");
        }
        self.stop_flag.store(false, Ordering::SeqCst);
        let stop = self.stop_flag.clone();
        std::thread::spawn(move || {
            if let Ok((_stream, handle)) = rodio::OutputStream::try_default() {
                if let Ok(sink) = rodio::Sink::try_new(&handle) {
                    if let Ok(source) = rodio::Decoder::new(Cursor::new(wav_bytes)) {
                        sink.append(source);
                        while !sink.empty() {
                            if stop.load(Ordering::SeqCst) {
                                sink.stop();
                                break;
                            }
                            std::thread::sleep(std::time::Duration::from_millis(25));
                        }
                    }
                }
            }
        });
        Ok(())
    }

    async fn tts_gptsovits(&self, config: &AppConfig, text: &str) -> Result<Vec<u8>> {
        if !is_strict_loopback_http_url(&config.tts.gptsovits_url) {
            bail!(
                "GPT-SoVITS TTS requires a strict loopback URL (rejected '{}')",
                config.tts.gptsovits_url
            );
        }
        let url = format!("{}/tts", config.tts.gptsovits_url.trim_end_matches('/'));
        let resp = self
            .http
            .post(&url)
            .json(&json!({
                "text": text,
                "text_lang": "zh",
                "ref_audio_path": config.tts.ref_audio_path,
                "prompt_text": config.tts.ref_prompt_text,
                "prompt_lang": config.tts.ref_prompt_lang,
                "media_type": "wav",
                "speed_factor": config.tts.speech_rate
            }))
            .send()
            .await?;
        if resp.status().is_redirection() {
            bail!(
                "Blocked HTTP redirect ({}) from GPT-SoVITS TTS endpoint",
                resp.status()
            );
        }
        let resp = resp.error_for_status()?;
        Ok(resp.bytes().await?.to_vec())
    }

    async fn tts_local(&self, config: &AppConfig, text: &str) -> Result<Vec<u8>> {
        if !is_strict_loopback_http_url(&config.tts.local_tts_url) {
            bail!(
                "Local TTS requires a strict loopback URL (rejected '{}')",
                config.tts.local_tts_url
            );
        }
        let url = format!(
            "{}/v1/audio/speech",
            config.tts.local_tts_url.trim_end_matches('/')
        );
        let resp = self
            .http
            .post(&url)
            .json(&json!({
                "model": config.tts.local_tts_backend,
                "input": text,
                "voice": "aemeath",
                "response_format": "wav"
            }))
            .send()
            .await?;
        if resp.status().is_redirection() {
            bail!(
                "Blocked HTTP redirect ({}) from Local TTS endpoint",
                resp.status()
            );
        }
        let resp = resp.error_for_status()?;
        Ok(resp.bytes().await?.to_vec())
    }

    async fn tts_openai(&self, text: &str) -> Result<Vec<u8>> {
        let key = self
            .secrets
            .get_secret(secret_keys::TTS_OPENAI_API_KEY)
            .ok_or_else(|| anyhow!("OpenAI TTS API key not configured"))?;
        let resp = self
            .http
            .post("https://api.openai.com/v1/audio/speech")
            .bearer_auth(key)
            .json(&json!({"model": "tts-1", "voice": "nova", "input": text, "response_format": "wav"}))
            .send()
            .await?
            .error_for_status()?;
        Ok(resp.bytes().await?.to_vec())
    }

    async fn tts_elevenlabs(&self, text: &str) -> Result<Vec<u8>> {
        let key = self
            .secrets
            .get_secret(secret_keys::TTS_ELEVENLABS_API_KEY)
            .ok_or_else(|| anyhow!("ElevenLabs API key not configured"))?;
        let resp = self
            .http
            .post("https://api.elevenlabs.io/v1/text-to-speech/21m00Tcm4TlvDq8ikWAM")
            .header("xi-api-key", key)
            .json(&json!({"text": text, "model_id": "eleven_multilingual_v2"}))
            .send()
            .await?
            .error_for_status()?;
        Ok(resp.bytes().await?.to_vec())
    }

    async fn tts_fishaudio(&self, text: &str) -> Result<Vec<u8>> {
        let key = self
            .secrets
            .get_secret(secret_keys::TTS_FISHAUDIO_API_KEY)
            .ok_or_else(|| anyhow!("Fish Audio API key not configured"))?;
        let resp = self
            .http
            .post("https://api.fish.audio/v1/tts")
            .bearer_auth(key)
            .json(&json!({"text": text, "format": "wav"}))
            .send()
            .await?
            .error_for_status()?;
        Ok(resp.bytes().await?.to_vec())
    }

    /// Transcribes WAV audio using `local_whisper`, OpenAI `whisper`, or `gemini` STT.
    pub async fn transcribe_stt(
        &self,
        config: &AppConfig,
        audio_wav: Vec<u8>,
        provider_override: Option<&str>,
        language: &str,
    ) -> Result<SttResult> {
        let provider = provider_override
            .unwrap_or(&config.stt.provider)
            .trim()
            .to_lowercase();
        if config.execution_profile == ExecutionProfile::LocalOnly && provider != "local_whisper" {
            bail!("Cloud STT provider '{provider}' blocked under LocalOnly profile");
        }
        match provider.as_str() {
            "local_whisper" => {
                if !is_strict_loopback_http_url(&config.stt.local_whisper_url) {
                    bail!(
                        "LocalWhisper STT requires a strict loopback URL (rejected '{}')",
                        config.stt.local_whisper_url
                    );
                }
                let url = format!(
                    "{}/inference",
                    config.stt.local_whisper_url.trim_end_matches('/')
                );
                let part = reqwest::multipart::Part::bytes(audio_wav)
                    .file_name("audio.wav")
                    .mime_str("audio/wav")?;
                let form = reqwest::multipart::Form::new()
                    .part("file", part)
                    .text("language", language.to_string());
                let resp = self.http.post(&url).multipart(form).send().await?;
                if resp.status().is_redirection() {
                    bail!(
                        "Blocked HTTP redirect ({}) from LocalWhisper STT endpoint",
                        resp.status()
                    );
                }
                let val: serde_json::Value = resp.error_for_status()?.json().await?;
                Ok(SttResult {
                    text: val
                        .get("text")
                        .and_then(|v| v.as_str())
                        .unwrap_or("")
                        .trim()
                        .to_string(),
                    language: language.to_string(),
                    confidence: 1.0,
                })
            }
            "whisper" | "openai" => {
                let key = self
                    .secrets
                    .get_secret(secret_keys::VOICE_STT_API_KEY)
                    .ok_or_else(|| anyhow!("Whisper STT API key not configured"))?;
                let part = reqwest::multipart::Part::bytes(audio_wav)
                    .file_name("audio.wav")
                    .mime_str("audio/wav")?;
                let form = reqwest::multipart::Form::new()
                    .part("file", part)
                    .text("model", "whisper-1")
                    .text("language", language.to_string());
                let val: serde_json::Value = self
                    .http
                    .post("https://api.openai.com/v1/audio/transcriptions")
                    .bearer_auth(key)
                    .multipart(form)
                    .send()
                    .await?
                    .error_for_status()?
                    .json()
                    .await?;
                Ok(SttResult {
                    text: val
                        .get("text")
                        .and_then(|v| v.as_str())
                        .unwrap_or("")
                        .trim()
                        .to_string(),
                    language: language.to_string(),
                    confidence: 1.0,
                })
            }
            "gemini" => {
                let key = self
                    .secrets
                    .get_secret(secret_keys::GEMINI_API_KEY)
                    .ok_or_else(|| anyhow!("Gemini API key not configured"))?;
                let b64 = B64.encode(&audio_wav);
                let url = format!(
                    "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.0-flash:generateContent?key={key}"
                );
                let val: serde_json::Value = self
                    .http
                    .post(&url)
                    .json(&json!({
                        "contents": [{
                            "parts": [
                                {"text": format!("Transcribe this audio verbatim in language '{language}'.")},
                                {"inlineData": {"mimeType": "audio/wav", "data": b64}}
                            ]
                        }],
                        "generationConfig": {"temperature": 0.0, "maxOutputTokens": 2048}
                    }))
                    .send()
                    .await?
                    .error_for_status()?
                    .json()
                    .await?;
                let text = val
                    .pointer("/candidates/0/content/parts/0/text")
                    .and_then(|v| v.as_str())
                    .unwrap_or("")
                    .trim()
                    .to_string();
                Ok(SttResult {
                    text,
                    language: language.to_string(),
                    confidence: 1.0,
                })
            }
            other => bail!("Unsupported STT provider: {other}"),
        }
    }
}
