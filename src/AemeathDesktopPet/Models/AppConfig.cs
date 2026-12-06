using System.Text.Json.Serialization;

namespace AemeathDesktopPet.Models;

public class AppConfig
{
    public string ApiKey { get; set; } = "";
    public int PetSize { get; set; } = 200;
    public double Opacity { get; set; } = 1.0;
    public bool StartWithWindows { get; set; }
    public bool EnableGlitchEffect { get; set; } = true;
    public bool EnableSinging { get; set; } = true;
    public bool EnableBlackCat { get; set; } = true;
    public string CatName { get; set; } = "Kuro";
    public bool EnableAmbientPaperPlanes { get; set; } = true;
    public int PaperPlaneFrequencyMinutes { get; set; } = 5;
    public string BehaviorFrequency { get; set; } = "normal";
    public bool CloseToTray { get; set; } = true;
    public string Theme { get; set; } = "default";

    // Work PC / Modular Surface & Proactive Controls (V6)
    public bool EnableDesktopPet { get; set; } = true;
    public bool EnableProactiveChatter { get; set; } = true;
    public bool DeferRemindersInFullscreen { get; set; }
    public bool SpeakCommandCenterReplies { get; set; }

    // V8.2 Animation, Fullscreen Non-Hiding & Companion Reaction Settings
    public bool KeepPetAboveFullscreen { get; set; } = true;
    public bool AutoClickThroughInFullscreen { get; set; }
    public bool EnableWindowPerching { get; set; } = true;
    public bool EnableCodingCompanionReactions { get; set; } = true;
    public bool EnableShutdownWave { get; set; } = true;
    public bool EnableWeatherReactions { get; set; }

    // Unified Persona (single source of truth across Pet Chat, Command Center, Antigravity & Python sidecar)
    public PersonaConfig Persona { get; set; } = new();

    // External Integration & Cross-Device Sync Settings (V6)
    public FeishuConfig Feishu { get; set; } = new();
    public SyncConfig Sync { get; set; } = new();

    // AI Provider: "claude", "gemini", "proxy", "ollama", "openai_compat", or "antigravity"
    public string AiProvider { get; set; } = "claude";
    public string GeminiApiKey { get; set; } = "";

    // Official Antigravity Integration (agy CLI headless stream-json + local ConversationService HTTP+JSON)
    public AntigravityConfig Antigravity { get; set; } = new();

    // Claude Code Proxy
    public string ProxyBaseUrl { get; set; } = "http://localhost:42069";
    public string ProxyModel { get; set; } = "claude-sonnet-4-5-20250929";

    // Local Loopback LLM (Ollama / LM Studio — allowed inside LocalOnly profile)
    public string OllamaChatBaseUrl { get; set; } = "http://127.0.0.1:11434";
    public string OllamaChatModel { get; set; } = "qwen2.5:7b";
    public string OllamaEmbeddingModel { get; set; } = "qwen3-embedding:0.6b";

    // Local Hybrid RAG v3 (Qwen3-Embedding-0.6B MRL-512 SQ8 + RRF + Qwen3-Reranker-0.6B + RAM Governance)
    public LocalRagConfig LocalRag { get; set; } = new();

    // OpenAI-Compatible Provider (OpenAI / DeepSeek / OpenRouter / vLLM)
    public string OpenAiCompatBaseUrl { get; set; } = "https://api.openai.com";
    public string OpenAiCompatModel { get; set; } = "gpt-4o-mini";
    public string OpenAiCompatApiKey { get; set; } = "";

    // Music
    public string MusicFolderPath { get; set; } = "";

    // Last known position
    public double LastX { get; set; } = -1;
    public double LastY { get; set; } = -1;

    public TtsConfig Tts { get; set; } = new();
    public ScreenAwarenessConfig ScreenAwareness { get; set; } = new();
    public VoiceInputConfig VoiceInput { get; set; } = new();
    public PomodoroIntegrationConfig PomodoroIntegration { get; set; } = new();
    public ActivityMonitorConfig ActivityMonitor { get; set; } = new();
    public SpeechFrequencyConfig SpeechFrequency { get; set; } = new();
    public CompanionAppsConfig CompanionApps { get; set; } = new();
    public BackendConfig Backend { get; set; } = new();
    public McpConfig Mcp { get; set; } = new();

    // Stable thread ID for Python backend agent (persisted across sessions)
    public string AgentThreadId { get; set; } = "";

    // V2 Personal AI Assistant settings
    public string ExecutionProfile { get; set; } = "local"; // "local", "hybrid", "cloud"
    public string QuickInputHotkey { get; set; } = "Alt+Space";
    public bool ReduceMotion { get; set; }
    public bool SecretsStoredInVault { get; set; }
    public List<string> VaultSecretKeys { get; set; } = new();

    public ExecutionProfile ResolveExecutionProfile() => ExecutionProfile.ToLowerInvariant() switch
    {
        "cloud" => Models.ExecutionProfile.Cloud,
        "hybrid" => Models.ExecutionProfile.Hybrid,
        _ => Models.ExecutionProfile.LocalOnly
    };
}

public class TtsConfig
{
    public bool Enabled { get; set; }
    public string Provider { get; set; } = "edgetts";
    public string GptsovitsUrl { get; set; } = "http://localhost:9880";
    public List<GptSovitsProfile> GptsovitsProfiles { get; set; } = new();
    public string GptsovitsActiveProfile { get; set; } = "";
    public string EdgeTtsVoice { get; set; } = "en-US-AvaMultilingualNeural";
    public string ElevenLabsApiKey { get; set; } = "";
    public string ElevenLabsVoiceId { get; set; } = "21m00Tcm4TlvDq8ikWAM";
    public string ElevenLabsModelId { get; set; } = "eleven_multilingual_v2";
    public string FishAudioApiKey { get; set; } = "";
    public string FishAudioModelId { get; set; } = "";
    public string FishAudioBaseUrl { get; set; } = "https://api.fish.audio";
    public string FishAudioEngineModel { get; set; } = "s1"; // "s1", "speech-1.6", "speech-1.5"
    public string OpenAiTtsApiKey { get; set; } = "";
    public string OpenAiTtsModel { get; set; } = "tts-1";
    public string OpenAiTtsVoice { get; set; } = "alloy";
    public double OpenAiTtsSpeed { get; set; } = 1.0;
    public string LocalTtsUrl { get; set; } = "http://127.0.0.1:8880";
    public string LocalTtsEngine { get; set; } = "openai_compat"; // "openai_compat", "cosyvoice2", "indextts2"
    public string LocalTtsModel { get; set; } = "kokoro";
    public string LocalTtsVoice { get; set; } = "af_bella";
    public string LocalTtsRefAudioPath { get; set; } = "";
    public string LocalTtsPromptText { get; set; } = "";
    public double LocalTtsEmotionScale { get; set; } = 0.6;
    public double Volume { get; set; } = 0.7;
    public bool SpeakChatResponses { get; set; } = true;
    public bool SpeakIdleChatter { get; set; }
    public bool AutoMuteFullscreen { get; set; }
}

public class GptSovitsProfile
{
    public string Name { get; set; } = "Default";
    public string GptWeightsPath { get; set; } = "";
    public string SovitsWeightsPath { get; set; } = "";
    public string RefAudioPath { get; set; } = "";
    public string PromptText { get; set; } = "";
    public string PromptLang { get; set; } = "auto";
    public string TextLang { get; set; } = "auto";
    public double SpeedFactor { get; set; } = 1.0;
    public int TopK { get; set; } = 15;
    public double TopP { get; set; } = 1.0;
    public double Temperature { get; set; } = 1.0;
    public string TextSplitMethod { get; set; } = "cut5";
    public double FragmentInterval { get; set; } = 0.3;
    public bool ParallelInfer { get; set; } = true;
    public double RepetitionPenalty { get; set; } = 1.35;
}

public class VoiceInputConfig
{
    public bool Enabled { get; set; }
    public string SttProvider { get; set; } = "whisper"; // "whisper", "gemini", or "local_whisper"
    public string SttApiKey { get; set; } = ""; // Whisper (OpenAI) API key; Gemini reuses GeminiApiKey
    public string LocalWhisperUrl { get; set; } = "http://127.0.0.1:8178"; // Local whisper.cpp / sherpa-onnx loopback endpoint
    public string Language { get; set; } = "en";
    public bool IncludeScreenshot { get; set; }
    public string Hotkey { get; set; } = "Ctrl+F2";
}

public class PomodoroIntegrationConfig
{
    public bool Enabled { get; set; } = true;
    public string PipeName { get; set; } = "AemeathDesktopPet";

    public string WorkStartedPrompt { get; set; } =
        "[Pomodoro Timer] I just started a {duration}-minute work session on \"{taskTitle}\". Say something short (1-2 sentences) to encourage me and remind me to focus.";
    public string WorkFinishedPrompt { get; set; } =
        "[Pomodoro Timer] I just finished my pomodoro work session on \"{taskTitle}\"! Say something short (1-2 sentences) to celebrate and congratulate me.";
    public string BreakStartedPrompt { get; set; } =
        "[Pomodoro Timer] I'm starting a {breakType} break ({duration} minutes). Say something short (1-2 sentences) to help me relax or chat with me.";
    public string BreakFinishedPrompt { get; set; } =
        "[Pomodoro Timer] My break is over, time to get back to work. Say something short (1-2 sentences) to motivate me.";
    public string TaskAddedPrompt { get; set; } =
        "[Pomodoro Timer] I just added a new task to my to-do list: \"{taskTitle}\". React briefly (1 sentence).";
}

public class ScreenAwarenessConfig
{
    public bool Enabled { get; set; }
    public int IntervalSeconds { get; set; } = 60;
    public int PrivacyTier { get; set; } = 1;
    public string VisionProvider { get; set; } = "gemini";
    public string VisionApiKey { get; set; } = "";
    public bool UseLocalPreFilter { get; set; }
    public string LocalModelName { get; set; } = "phi3-vision";
    public List<string> BlacklistedApps { get; set; } = new()
    {
        "keepass.exe", "1password.exe", "bitwarden.exe", "lastpass.exe",
        "signal.exe", "authy.exe",
        "chrome.exe:*bank*", "chrome.exe:*login*", "chrome.exe:*password*",
        "chrome.exe:*account*", "chrome.exe:*paypal*",
        "msedge.exe:*bank*", "msedge.exe:*login*", "msedge.exe:*password*",
        "firefox.exe:*bank*", "firefox.exe:*login*", "firefox.exe:*password*"
    };
    public bool BlurTaskbar { get; set; } = true;
    public bool BlurAddressBar { get; set; } = true;
    public double MonthlyBudgetCap { get; set; } = 5.00;
    public bool ShowScreenWatchIndicator { get; set; } = true;
    public string AnalysisPrompt { get; set; } =
        "[Screen Awareness] Look at this screenshot and make a brief, natural observation (1-2 sentences) about what the user seems to be doing. Be casual and in-character. NEVER read or repeat specific text, numbers, names, passwords, or identifiable information visible on screen. Just comment on the general activity.";

    // Privacy layers
    public bool EnableProtectedWindowCheck { get; set; } = true;
    public bool EnablePrivacyDownscale { get; set; } = true;
    public int PrivacyDownscaleMaxWidth { get; set; } = 480;
    public bool EnableResponsePiiScan { get; set; } = true;
    public bool SkipFullscreenApps { get; set; }

    // Ollama (local vision)
    public string OllamaBaseUrl { get; set; } = "http://localhost:11434";
    public string OllamaModelName { get; set; } = "qwen2.5vl:3b";

    // Local + Cloud Hybrid
    public string HybridCloudProvider { get; set; } = "gemini";
    public string HybridCloudApiKey { get; set; } = "";
}

public class ActivityMonitorConfig
{
    public bool Enabled { get; set; }
    public string DatabasePath { get; set; } = @"D:\Study\Project\Computer_and_Chrome_Monitor_with_AI_Analysis\data\monitor.db";
}

public enum ActivityContext
{
    Default,
    PomodoroWork,
    PomodoroBreak,
    Gaming,
    WatchingVideos,
    StudyingCoding
}

public enum SpeechFrequencyLevel
{
    Silent,
    Rare,
    Normal,
    Chatty
}

public class SpeechFrequencyConfig
{
    public string PomodoroWork { get; set; } = "Silent";
    public string PomodoroBreak { get; set; } = "Chatty";
    public string Gaming { get; set; } = "Rare";
    public string WatchingVideos { get; set; } = "Rare";
    public string StudyingCoding { get; set; } = "Normal";
    public string Default { get; set; } = "Normal";

    public SpeechFrequencyLevel GetLevel(ActivityContext context)
    {
        var raw = context switch
        {
            ActivityContext.PomodoroWork => PomodoroWork,
            ActivityContext.PomodoroBreak => PomodoroBreak,
            ActivityContext.Gaming => Gaming,
            ActivityContext.WatchingVideos => WatchingVideos,
            ActivityContext.StudyingCoding => StudyingCoding,
            _ => Default
        };

        if (Enum.TryParse<SpeechFrequencyLevel>(raw, ignoreCase: true, out var level))
            return level;
        return SpeechFrequencyLevel.Normal;
    }

    public static (double min, double max)? GetInterval(SpeechFrequencyLevel level) => level switch
    {
        SpeechFrequencyLevel.Silent => null,
        SpeechFrequencyLevel.Rare => (120, 240),
        SpeechFrequencyLevel.Normal => (45, 90),
        SpeechFrequencyLevel.Chatty => (15, 30),
        _ => (45, 90)
    };
}

public class CompanionAppsConfig
{
    public bool LaunchMonitor { get; set; }
    public string MonitorPath { get; set; } = @"D:\Study\Project\Computer_and_Chrome_Monitor_with_AI_Analysis\run.bat";
    public bool LaunchTodoList { get; set; }
    public string TodoListPath { get; set; } = @"D:\Study\Project\To_Do_List\run.bat";
}

public class BackendConfig
{
    public bool Enabled { get; set; } = true;
    public string Mode { get; set; } = "auto"; // "auto", "bundled", "dev"
    public int Port { get; set; } = 18900;
    public int InternalPort { get; set; } = 18901;
    public string PythonPath { get; set; } = "python";
    public string TavilyApiKey { get; set; } = "";
    public string OpenWeatherMapApiKey { get; set; } = "";
    public int MaxRetries { get; set; } = 3;
}

public class McpConfig
{
    public bool Enabled { get; set; }
    public bool ExposeAsServer { get; set; }
    public List<McpServerDefinition> Servers { get; set; } = new();
}

public class McpServerDefinition
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string TransportType { get; set; } = "stdio"; // "stdio", "sse", "streamable_http"
    public bool Enabled { get; set; } = true;
}

public class LocalRagConfig
{
    public bool EnableDenseEmbeddings { get; set; } = true;
    public string EmbeddingBaseUrl { get; set; } = "http://127.0.0.1:11434";
    public string EmbeddingModel { get; set; } = "qwen3-embedding:0.6b";
    public int EmbeddingDimensions { get; set; } = 512; // MRL truncation: 256, 512, or 1024
    public bool UseSq8Quantization { get; set; } = true;
    public bool EnableReranker { get; set; }
    public string RerankerBaseUrl { get; set; } = "http://127.0.0.1:8081";
    public string RerankerModel { get; set; } = "qwen3-reranker:0.6b";
    public int RerankerTimeoutMs { get; set; } = 600;
    public int RerankerTopN { get; set; } = 15;
    public int IdleEvictionMinutes { get; set; } = 4;
    public bool PauseIndexingOnFullscreen { get; set; }
}

public class AntigravityConfig
{
    public string CliPath { get; set; } = "agy";
    public string Model { get; set; } = "flash"; // "auto", "flash_lite", "flash", "pro", or explicit Gemini model ID
    public int TimeoutSeconds { get; set; } = 120;
    public bool AllowConversationService { get; set; } = true;
    public List<string> DefaultTags { get; set; } = new() { "aemeath" };
}

public class PersonaConfig
{
    public string PresetId { get; set; } = "aemeath_companion"; // "aemeath_companion", "aemeath_work", "custom"
    public string DisplayName { get; set; } = "Aemeath (\u7231\u5f25\u65af)";
    public string CustomSystemPrompt { get; set; } = "";
    public bool UseRoleplayEmotes { get; set; } = true;
    public bool IncludePetStateInPrompt { get; set; } = true;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public class FeishuConfig
{
    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "https://open.feishu.cn";
    public string AppId { get; set; } = "";
    public string AppSecret { get; set; } = ""; // Persisted exclusively in DPAPI SecretVault
    public string CalendarId { get; set; } = "primary";
    public string WebhookUrl { get; set; } = ""; // Persisted exclusively in DPAPI SecretVault
    public string WebhookSignSecret { get; set; } = ""; // Persisted exclusively in DPAPI SecretVault
    public bool SyncCalendarReadOnly { get; set; } = true;
    public int SyncLookaheadDays { get; set; } = 7;
}

public class SyncConfig
{
    public bool Enabled { get; set; }
    public string SyncFolderPath { get; set; } = "";
    public string DeviceName { get; set; } = Environment.MachineName;
    public bool EncryptPayload { get; set; }
    public string Passphrase { get; set; } = ""; // Persisted exclusively in DPAPI SecretVault
    public int IntervalMinutes { get; set; } = 5;
    public bool SyncMemories { get; set; } = true;
    public bool SyncReminders { get; set; } = true;
    public bool SyncThreads { get; set; } = true;
    public bool SyncNotes { get; set; } = true;
    public bool SyncPersona { get; set; } = true;
}
