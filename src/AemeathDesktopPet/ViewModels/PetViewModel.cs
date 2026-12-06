using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AemeathDesktopPet.Engine;
using AemeathDesktopPet.Models;
using AemeathDesktopPet.Services;

namespace AemeathDesktopPet.ViewModels;

/// <summary>
/// Main ViewModel — orchestrates all engines, services, and user interactions.
/// </summary>
public class PetViewModel : INotifyPropertyChanged
{
    // Existing engines
    private readonly AnimationEngine _animation;
    private readonly BehaviorEngine _behavior;
    private readonly PhysicsEngine _physics;
    private readonly EnvironmentDetector _environment;
    private readonly ConfigService _config;
    private readonly MusicService _music;

    // New engines
    private readonly GlitchEffect _glitch;
    private readonly ParticleSystem _particles;
    private readonly PaperPlaneSystem _paperPlanes;
    private readonly CatBehaviorEngine _catBehavior;
    private readonly WindowEdgeManager _windowEdge;

    // New services
    private readonly JsonPersistenceService _persistence;
    private readonly StatsService _stats;
    private readonly MemoryService _memory;
    private IChatService _chat;
    private ITtsService _tts;
    private readonly IScreenAwarenessService _screenAwareness;

    // Voice input services
    private readonly VoiceInputService _voiceInput;
    private ISpeechToTextService? _stt;
    private readonly GlobalHotkeyService _globalHotkey;

    // Pomodoro integration
    private readonly PomodoroIntegrationService? _pomodoroIntegration;

    // Activity monitor
    private readonly ActivityMonitorService _activityMonitor;

    // Backend integration (unified through AssistantHost.Sidecar — zero duplicate BackendProcessManager)
    private readonly Host.AssistantHost? _assistantHost;
    private readonly Dispatcher _dispatcher;
    private AssistantStatusSnapshot _assistantStatus = AssistantPresentationReducer.Reduce(
        ExecutionProfile.LocalOnly, false, false, false, 0, 0);
    private Action? _onHostStateChanged;
    private Action<ReminderItem>? _onReminderCompleted;
    private Action<AssistantTaskRecord>? _onTaskCompleted;
    private Action<string>? _onFeishuNotification;
    private Action<string>? _onAgentToolStarted;
    private Action<string, string>? _onMcpToolStarted;

    // Rapid-pet tracker for ShyBlush reaction (>= 3 pets within 10s at Affection >= 50)
    private readonly Queue<DateTime> _recentPetTimestamps = new();
    private DateTime _lastShyBlushBonusUtc = DateTime.MinValue;
    private static readonly Random _rng = new();

    // Memory services
    private readonly CoreMemoryService _coreMemory;
    private readonly ProceduralMemoryService _proceduralMemory;
    private readonly ObservationBufferService _observationBuffer;
    private MemoryBridgeService? _memoryBridge;

    // Bindable properties
    private BitmapSource? _currentFrame;
    private BitmapSource? _sealPropFrame;
    private bool _showSealProp;
    private double _petX;
    private double _petY;
    private int _spriteSize = 200;
    private double _opacity = 1.0;
    private bool _isDragging;
    private bool _petVisualEnginesRunning;

    public BitmapSource? CurrentFrame
    {
        get => _currentFrame;
        set { _currentFrame = value; OnPropertyChanged(); }
    }

    public BitmapSource? SealPropFrame
    {
        get => _sealPropFrame;
        private set { _sealPropFrame = value; OnPropertyChanged(); }
    }

    public bool ShowSealProp
    {
        get => _showSealProp;
        private set { _showSealProp = value; OnPropertyChanged(); }
    }

    public double PetX
    {
        get => _petX;
        set { _petX = value; OnPropertyChanged(); }
    }

    public double PetY
    {
        get => _petY;
        set { _petY = value; OnPropertyChanged(); }
    }

    public int SpriteSize
    {
        get => _spriteSize;
        set { _spriteSize = value; OnPropertyChanged(); }
    }

    public double PetOpacity
    {
        get => _opacity;
        set { _opacity = value; OnPropertyChanged(); }
    }

    public AssistantStatusSnapshot AssistantStatus
    {
        get => _assistantStatus;
        private set { _assistantStatus = value; OnPropertyChanged(); }
    }

    public Host.AssistantHost? AssistantHost => _assistantHost;

    // Public accessors for View layer
    public PetState CurrentState => _behavior.CurrentState;
    public ConfigService Config => _config;
    public MusicService Music => _music;
    public StatsService Stats => _stats;
    public MemoryService Memory => _memory;
    public IChatService Chat => _chat;
    public ITtsService Tts => _tts;
    public GlitchEffect Glitch => _glitch;
    public ParticleSystem Particles => _particles;
    public PaperPlaneSystem PaperPlanes => _paperPlanes;
    public CatBehaviorEngine CatBehavior => _catBehavior;
    public WindowEdgeManager WindowEdge => _windowEdge;
    public VoiceInputService VoiceInput => _voiceInput;
    public ISpeechToTextService? Stt => _stt;
    public GlobalHotkeyService GlobalHotkey => _globalHotkey;
    public PomodoroIntegrationService? PomodoroIntegration => _pomodoroIntegration;
    public ActivityMonitorService ActivityMonitor => _activityMonitor;
    public IScreenAwarenessService ScreenAwareness => _screenAwareness;
    public BehaviorEngine Behavior => _behavior;
    public AnimationEngine Animation => _animation;
    public EnvironmentDetector Environment => _environment;
    public bool PetVisualEnginesRunning => _petVisualEnginesRunning;
    public AemeathStats CurrentStats => _stats.Stats;
    public BackendProcessManager? BackendManager => _assistantHost?.Sidecar.Manager;
    public CoreMemoryService CoreMemory => _coreMemory;
    public ProceduralMemoryService ProceduralMemory => _proceduralMemory;
    public ObservationBufferService ObservationBuffer => _observationBuffer;
    public MemoryBridgeService? MemoryBridge => _memoryBridge;

    public PetViewModel() : this(null, null)
    {
    }

    internal PetViewModel(ConfigService? configOverride, JsonPersistenceService? persistenceOverride)
    {
        _dispatcher = Dispatcher.CurrentDispatcher;

        if (configOverride != null)
        {
            _config = configOverride;
        }
        else if (App.AssistantHost != null)
        {
            _assistantHost = App.AssistantHost;
            _config = _assistantHost.Config;
        }
        else
        {
            _config = new ConfigService();
            _config.Load();
        }

        _animation = new AnimationEngine();
        _behavior = new BehaviorEngine();
        _physics = new PhysicsEngine();
        _environment = new EnvironmentDetector();
        _music = new MusicService();

        // New engines
        _glitch = new GlitchEffect { IsEnabled = _config.Config.EnableGlitchEffect };
        _particles = new ParticleSystem();
        _paperPlanes = new PaperPlaneSystem { EnableAmbient = _config.Config.EnableAmbientPaperPlanes };
        _catBehavior = new CatBehaviorEngine();
        _windowEdge = new WindowEdgeManager(_environment);

        // New services
        _persistence = persistenceOverride ?? new JsonPersistenceService();
        _stats = new StatsService(_persistence)
        {
            CurrentStateProvider = () => _behavior.CurrentState
        };
        _memory = new MemoryService(_persistence);
        _chat = CreateChatService();
        _tts = new TtsVoiceService(() => _config.Config.Tts, _environment, () => _config.Config.ResolveExecutionProfile());
        _screenAwareness = new ScreenAwarenessService(
            () => _config.Config.ScreenAwareness,
            () => _stats.Stats,
            () => _config.Config.CatName,
            _environment,
            () => _config.Config.Persona);

        // Voice input
        _voiceInput = new VoiceInputService();
        _stt = CreateSttService();
        _globalHotkey = new GlobalHotkeyService();

        // Pomodoro integration
        if (_config.Config.PomodoroIntegration.Enabled)
            _pomodoroIntegration = new PomodoroIntegrationService(
                _config.Config.PomodoroIntegration.PipeName,
                System.Windows.Threading.Dispatcher.CurrentDispatcher);

        // Activity monitor
        _activityMonitor = new ActivityMonitorService(() => _config.Config.ActivityMonitor);

        // Memory services
        _coreMemory = new CoreMemoryService();
        _coreMemory.Load();
        _proceduralMemory = new ProceduralMemoryService();
        _proceduralMemory.Load();
        _observationBuffer = new ObservationBufferService();
        _observationBuffer.Load();

        SpriteSize = _config.Config.PetSize;
        PetOpacity = _config.Config.Opacity;
        _physics.SpriteSize = SpriteSize;

        // Initialize music folder from config
        if (!string.IsNullOrEmpty(_config.Config.MusicFolderPath))
            _music.SetMusicFolder(_config.Config.MusicFolderPath);

        // Attach live pet runtime, TTS voice, and MCP pet tools onto AssistantHost
        if (_assistantHost != null)
        {
            _assistantHost.InternalBridge.AttachPetRuntime(_stats, _music, _behavior, _pomodoroIntegration);
            _assistantHost.VoiceSession.AttachTtsProvider(() => _tts);
        }
        Services.McpServer.AemeathPetTools.Initialize(
            _stats,
            _behavior,
            msg => _chat.SendMessageAsync(msg, Array.Empty<ChatMessage>()));

        WireUpEvents();
    }

    public void Initialize()
    {
        // Pre-load all GIF frames (Aemeath, Seal, Effects)
        _animation.PreloadAll();
        var sealFrames = _animation.GetFrames("seal");
        if (sealFrames is { Length: > 0 })
            SealPropFrame = sealFrames[0];

        // Load stats
        _stats.Load();

        // Set up screen bounds
        var workArea = _environment.GetWorkArea();
        _physics.UpdateBounds(workArea);

        // Restore last position or center
        if (_config.Config.LastX >= 0 && _config.Config.LastY >= 0)
        {
            _physics.X = _config.Config.LastX;
            _physics.Y = _config.Config.LastY;
        }
        else
        {
            _physics.X = workArea.Width / 2 - SpriteSize / 2;
            _physics.Y = workArea.Height - SpriteSize - 50;
        }

        PetX = _physics.X;
        PetY = _physics.Y;

        // Initialize cat position near Aemeath
        _catBehavior.CatX = PetX + 60;
        _catBehavior.CatY = PetY + 30;

        // Feed stats & environment context to behavior engine
        _behavior.SetStatsContext(_stats.Stats.Mood, _stats.Stats.Energy, _stats.Stats.Affection);
        SyncBehaviorContextFromConfig();

        // Start pet visual engines only when Desktop Pet overlay is enabled
        if (_config.Config.EnableDesktopPet)
        {
            ResumePetVisualEngines();
        }
        else
        {
            _stats.Start();
        }

        _pomodoroIntegration?.Start();

        if (ShouldRunScreenAwareness())
            _screenAwareness.Start();

        // Memory bridge unified onto single-track V7/V8.1 CanonicalMemoryManager + real WorkMode & destination
        _memoryBridge = MemoryBridgeService.CreateDynamic(
            _coreMemory,
            _proceduralMemory,
            _observationBuffer,
            () => _assistantHost?.Sidecar.Manager,
            httpHandler: null,
            canonicalMemory: _assistantHost?.CanonicalMemory,
            preferenceExtractor: _assistantHost?.PreferenceExtractor,
            isWorkModeProvider: () => !_config.Config.EnableDesktopPet && !_config.Config.EnableProactiveChatter,
            destinationProvider: () =>
            {
                if (_chat is OllamaChatService { IsAvailable: true })
                    return MemoryEgressDestination.LocalOllama;
                if (_chat is OpenAiCompatibleChatService { IsAvailable: true }
                    && OllamaChatService.IsLoopbackEndpoint(_config.Config.OpenAiCompatBaseUrl))
                    return MemoryEgressDestination.LocalOllama;
                if (_chat is AntigravityChatService)
                    return MemoryEgressDestination.Antigravity;
                return MemoryEgressDestination.CloudLlm;
            });

        // Start unified host-governed sidecar ONLY when explicitly enabled AND profile permits it
        var allowBackend = _config.Config.Backend.Enabled &&
                           _config.Config.ResolveExecutionProfile() != ExecutionProfile.LocalOnly;
        if (allowBackend && _assistantHost != null)
        {
            _ = _assistantHost.Sidecar.StartOrReconnectAsync();
        }

        if (_assistantHost != null)
        {
            _onHostStateChanged = () => RefreshAssistantStatus();
            _onReminderCompleted = _ => InvokeOnUiThread(OnTaskOrReminderCompleted);
            _onTaskCompleted = _ => InvokeOnUiThread(OnTaskOrReminderCompleted);
            _onFeishuNotification = _ => InvokeOnUiThread(OnNotificationReceived);
            _onAgentToolStarted = _ => InvokeOnUiThread(OnToolExecutionStarted);
            _onMcpToolStarted = (_, _) => InvokeOnUiThread(OnToolExecutionStarted);

            _assistantHost.Broker.StateChanged += _onHostStateChanged;
            _assistantHost.Broker.TaskCompleted += _onTaskCompleted;
            _assistantHost.Reminders.RemindersChanged += _onHostStateChanged;
            _assistantHost.Reminders.ReminderCompleted += _onReminderCompleted;
            _assistantHost.ContextCapture.AttachmentsChanged += _onHostStateChanged;
            _assistantHost.Sidecar.HealthChanged += OnSidecarHealthChanged;
            _assistantHost.Feishu.NotificationReceived += _onFeishuNotification;
            _assistantHost.AgentOrchestrator.ToolExecutionStarted += _onAgentToolStarted;
            _assistantHost.McpClient.ToolCallStarted += _onMcpToolStarted;
        }
        RefreshAssistantStatus();
    }

    private void OnSidecarHealthChanged(SidecarHealthSnapshot snap)
    {
        ReplaceChatService(CreateChatService());
        ReplaceSttService(CreateSttService());
        RefreshAssistantStatus();
    }

    private void ReplaceChatService(IChatService next)
    {
        var previous = _chat;
        _chat = next;
        if (previous is IDisposable disposable &&
            !ReferenceEquals(previous, next) &&
            !ReferenceEquals(previous, _assistantHost?.Antigravity))
        {
            disposable.Dispose();
        }
    }

    private void ReplaceSttService(ISpeechToTextService? next)
    {
        var previous = _stt;
        _stt = next;
        if (previous is IDisposable disposable && !ReferenceEquals(previous, next))
        {
            disposable.Dispose();
        }
    }

    public void RefreshAssistantStatus(bool isThinking = false)
    {
        var profile = _config.Config.ResolveExecutionProfile();
        var pendingApprovals = _assistantHost?.Database.CountPendingTasks() ?? 0;
        var dueReminders = _assistantHost?.Reminders.GetDueReminders(DateTime.UtcNow).Count ?? 0;
        var capturing = _assistantHost?.ContextCapture.HasActiveContext ?? false;

        AssistantStatus = AssistantPresentationReducer.Reduce(
            profile: profile,
            isBackendReady: _assistantHost?.Sidecar.Manager is { IsReady: true },
            isThinking: isThinking,
            isCapturingContext: capturing,
            pendingApprovalsCount: pendingApprovals,
            dueRemindersCount: dueReminders);
    }

    public void Shutdown()
    {
        if (_assistantHost != null)
        {
            if (_onHostStateChanged != null)
            {
                _assistantHost.Broker.StateChanged -= _onHostStateChanged;
                _assistantHost.Reminders.RemindersChanged -= _onHostStateChanged;
                _assistantHost.ContextCapture.AttachmentsChanged -= _onHostStateChanged;
                _assistantHost.Sidecar.HealthChanged -= OnSidecarHealthChanged;
            }
            if (_onTaskCompleted != null)
                _assistantHost.Broker.TaskCompleted -= _onTaskCompleted;
            if (_onReminderCompleted != null)
                _assistantHost.Reminders.ReminderCompleted -= _onReminderCompleted;
            if (_onFeishuNotification != null)
                _assistantHost.Feishu.NotificationReceived -= _onFeishuNotification;
            if (_onAgentToolStarted != null)
                _assistantHost.AgentOrchestrator.ToolExecutionStarted -= _onAgentToolStarted;
            if (_onMcpToolStarted != null)
                _assistantHost.McpClient.ToolCallStarted -= _onMcpToolStarted;
        }

        _screenAwareness.Stop();
        _screenAwareness.Dispose();
        _memoryBridge?.Dispose();
        if (_chat is IDisposable disposableChat && !ReferenceEquals(_chat, _assistantHost?.Antigravity))
            disposableChat.Dispose();
        if (_stt is IDisposable disposableStt)
            disposableStt.Dispose();
        _tts.Stop();
        if (_tts is IDisposable disposableTts)
            disposableTts.Dispose();
        _music.Stop();
        _physics.Stop();
        _behavior.Stop();
        _animation.Stop();
        _glitch.Stop();
        _particles.Stop();
        _paperPlanes.Stop();
        _catBehavior.Stop();
        _windowEdge.Stop();
        _stats.Stop();
        _memory.Save();
        _config.SavePosition(_physics.X, _physics.Y);
        _globalHotkey.Dispose();
        _voiceInput.Dispose();
        _pomodoroIntegration?.Dispose();
    }

    /// <summary>
    /// Reloads settings from config after Settings window saves.
    /// </summary>
    public void ApplySettings()
    {
        SpriteSize = _config.Config.PetSize;
        PetOpacity = _config.Config.Opacity;
        _physics.SpriteSize = SpriteSize;
        _glitch.IsEnabled = _config.Config.EnableGlitchEffect && !_config.Config.ReduceMotion;
        _paperPlanes.EnableAmbient = _config.Config.EnableAmbientPaperPlanes && !_config.Config.ReduceMotion;
        SyncBehaviorContextFromConfig();

        // Recreate chat service if provider changed
        ReplaceChatService(CreateChatService());

        // Recreate TTS provider if provider changed
        if (_tts is TtsVoiceService ttsVoice)
            ttsVoice.RecreateProvider();
        _tts.SetVolume(_config.Config.Tts.Volume);

        // Recreate STT service
        ReplaceSttService(CreateSttService());

        // Restart screen awareness only if enabled AND execution profile permits the configured vision provider
        _screenAwareness.Stop();
        if (ShouldRunScreenAwareness())
            _screenAwareness.Start();

        // Sync pet visual engines with EnableDesktopPet toggle (Work PC Mode / Pet-Off support)
        if (_config.Config.EnableDesktopPet)
            ResumePetVisualEngines();
        else
            PausePetVisualEngines();

        // Reconfigure global hotkey
        if (_config.Config.VoiceInput.Enabled)
        {
            _globalHotkey.Configure(_config.Config.VoiceInput.Hotkey);
            _globalHotkey.Start();
        }
        else
        {
            _globalHotkey.Stop();
        }

        // Synchronize unified sidecar with current ExecutionProfile and settings
        if (_assistantHost != null)
        {
            var profile = _config.Config.ResolveExecutionProfile();
            if (profile == ExecutionProfile.LocalOnly || !_config.Config.Backend.Enabled)
            {
                _ = _assistantHost.Sidecar.EnforceExecutionProfileAsync(ExecutionProfile.LocalOnly);
            }
            else if (_assistantHost.Sidecar.Manager is { IsReady: true } liveMgr)
            {
                _ = liveMgr.SyncConfigAsync(_config.Config);
            }
        }
    }

    public bool ShouldRunScreenAwareness()
    {
        if (!_screenAwareness.IsEnabled)
            return false;

        var profile = _config.Config.ResolveExecutionProfile();
        if (profile != ExecutionProfile.LocalOnly)
            return true;

        var sa = _config.Config.ScreenAwareness;
        return string.Equals(sa.VisionProvider, "ollama", StringComparison.OrdinalIgnoreCase)
            && OllamaChatService.IsLoopbackEndpoint(sa.OllamaBaseUrl);
    }

    public void PausePetVisualEngines()
    {
        if (!_petVisualEnginesRunning)
            return;
        _petVisualEnginesRunning = false;
        _physics.Stop();
        _behavior.Stop();
        _animation.Stop();
        _glitch.Stop();
        _particles.Stop();
        _paperPlanes.Stop();
        _catBehavior.Stop();
        _windowEdge.Stop();
    }

    public void ResumePetVisualEngines()
    {
        if (_petVisualEnginesRunning)
            return;
        _petVisualEnginesRunning = true;
        _physics.Start();
        _behavior.Start();
        _glitch.Start();
        _particles.Start();
        _paperPlanes.Start();
        _stats.Start();
        if (_config.Config.EnableBlackCat)
            _catBehavior.Start();
        _windowEdge.Start();
    }

    /// <summary>
    /// Work PC Mode preset: disables desktop pet overlay, screenshots, activity tracking, and proactive chatter
    /// while keeping Command Center, Daily Planner, Schedule, Reminders, Knowledge, Memory, Feishu, and Sync active.
    /// </summary>
    public void ApplyWorkModePreset()
    {
        if (_assistantHost != null)
        {
            _assistantHost.Plugins.ApplyDeviceMode("work", _config.Config);
        }
        else
        {
            var c = _config.Config;
            c.EnableDesktopPet = false;
            c.EnableBlackCat = false;
            c.EnableProactiveChatter = false;
            c.ScreenAwareness.Enabled = false;
            c.ActivityMonitor.Enabled = false;
            c.CompanionApps.LaunchMonitor = false;
            c.Persona.PresetId = PersonaService.PresetWork;
            c.Persona.UseRoleplayEmotes = false;
            c.Persona.UpdatedAtUtc = DateTime.UtcNow;
        }
        _config.Save();
        ApplySettings();
    }

    /// <summary>
    /// Home Mode preset: restores the desktop pet companion, proactive chatter, and companion persona.
    /// </summary>
    public void ApplyHomeModePreset()
    {
        if (_assistantHost != null)
        {
            _assistantHost.Plugins.ApplyDeviceMode("home", _config.Config);
        }
        else
        {
            var c = _config.Config;
            c.EnableDesktopPet = true;
            c.EnableProactiveChatter = true;
            c.Persona.PresetId = PersonaService.PresetCompanion;
            c.Persona.UseRoleplayEmotes = true;
            c.Persona.UpdatedAtUtc = DateTime.UtcNow;
        }
        _config.Save();
        ApplySettings();
    }

    private IChatService CreateChatService()
    {
        var profile = _config.Config.ResolveExecutionProfile();

        // Enforce LocalOnly zero-cloud egress: permit ONLY loopback Ollama / loopback OpenAI-Compat or offline responses
        if (profile == ExecutionProfile.LocalOnly)
        {
            if (string.Equals(_config.Config.AiProvider, "ollama", StringComparison.OrdinalIgnoreCase))
            {
                var ollamaUrl = string.IsNullOrWhiteSpace(_config.Config.OllamaChatBaseUrl)
                    ? _config.Config.ScreenAwareness.OllamaBaseUrl
                    : _config.Config.OllamaChatBaseUrl;
                if (OllamaChatService.IsLoopbackEndpoint(ollamaUrl))
                {
                    return new OllamaChatService(
                        () => string.IsNullOrWhiteSpace(_config.Config.OllamaChatBaseUrl)
                            ? _config.Config.ScreenAwareness.OllamaBaseUrl
                            : _config.Config.OllamaChatBaseUrl,
                        () => string.IsNullOrWhiteSpace(_config.Config.OllamaChatModel)
                            ? _config.Config.ScreenAwareness.OllamaModelName
                            : _config.Config.OllamaChatModel);
                }
            }

            if (string.Equals(_config.Config.AiProvider, "openai_compat", StringComparison.OrdinalIgnoreCase) &&
                OllamaChatService.IsLoopbackEndpoint(_config.Config.OpenAiCompatBaseUrl))
            {
                return new OpenAiCompatibleChatService(
                    () => _config.Config.OpenAiCompatBaseUrl,
                    () => _config.Config.OpenAiCompatModel,
                    () => _config.Config.OpenAiCompatApiKey,
                    () => _config.Config.ResolveExecutionProfile());
            }

            return new LocalOnlyOfflineChatService(() => _stats.Stats);
        }

        // Hybrid / Cloud fallback: Unified Sidecar > Loopback Ollama > OpenAI-Compat > Cloud API
        var sidecarChat = _assistantHost?.Sidecar.CreateLiveChatService(() => _stats.Stats);
        if (sidecarChat != null)
            return sidecarChat;

        return _config.Config.AiProvider switch
        {
            "ollama" => new OllamaChatService(
                () => string.IsNullOrWhiteSpace(_config.Config.OllamaChatBaseUrl)
                    ? _config.Config.ScreenAwareness.OllamaBaseUrl
                    : _config.Config.OllamaChatBaseUrl,
                () => string.IsNullOrWhiteSpace(_config.Config.OllamaChatModel)
                    ? _config.Config.ScreenAwareness.OllamaModelName
                    : _config.Config.OllamaChatModel),
            "openai_compat" => new OpenAiCompatibleChatService(
                () => _config.Config.OpenAiCompatBaseUrl,
                () => _config.Config.OpenAiCompatModel,
                () => _config.Config.OpenAiCompatApiKey,
                () => _config.Config.ResolveExecutionProfile()),
            "gemini" => new GeminiApiService(() => _config.Config, () => _stats.Stats),
            "antigravity" when _assistantHost?.Antigravity != null => _assistantHost.Antigravity,
            "antigravity" => new AntigravityChatService(
                () => _config.Config.Antigravity,
                () => _config.Config.ResolveExecutionProfile()),
            "proxy" => new ProxyApiService(() => _config.Config, () => _stats.Stats),
            _ => new ClaudeApiService(() => _config.Config, () => _stats.Stats),
        };
    }

    private sealed class LocalOnlyOfflineChatService : IChatService
    {
        private readonly Func<AemeathStats> _getStats;
        public LocalOnlyOfflineChatService(Func<AemeathStats> getStats) => _getStats = getStats;
        public bool IsAvailable => false;
        public Task<string> SendMessageAsync(string userMessage, IReadOnlyList<ChatMessage> history) =>
            Task.FromResult(OfflineResponses.GetContextual(_getStats(), DateTime.Now));
        public async IAsyncEnumerable<string> StreamMessageAsync(string userMessage, IReadOnlyList<ChatMessage> history)
        {
            yield return OfflineResponses.GetContextual(_getStats(), DateTime.Now);
            await Task.CompletedTask;
        }
    }

    private ISpeechToTextService? CreateSttService()
    {
        var vi = _config.Config.VoiceInput;
        if (!vi.Enabled)
            return null;

        if (string.Equals(vi.SttProvider, "local_whisper", StringComparison.OrdinalIgnoreCase))
            return new LocalWhisperSttService(() => _config.Config.VoiceInput.LocalWhisperUrl);

        var liveStt = _assistantHost?.Sidecar.CreateLiveSttService();
        if (liveStt != null)
            return liveStt;

        if (_config.Config.ResolveExecutionProfile() == ExecutionProfile.LocalOnly)
            return null;

        return vi.SttProvider switch
        {
            "gemini" => new GeminiSttService(() => _config.Config.GeminiApiKey),
            _ => new WhisperSttService(() => vi.SttApiKey),
        };
    }

    // --- Behavior Context & Reaction Triggers ---

    public void SyncBehaviorContextFromConfig()
    {
        var c = _config.Config;
        var ctx = _behavior.Context;
        ctx.Affection = _stats.Stats.Affection;
        ctx.EnableWindowPerching = c.EnableWindowPerching;
        ctx.EnableCodingCompanionReactions = c.EnableCodingCompanionReactions;
        ctx.EnableWeatherReactions = c.EnableWeatherReactions;
        ctx.ReduceMotion = c.ReduceMotion;
        ctx.EnableBlackCat = c.EnableBlackCat;
        ctx.IsPomodoroWork = _pomodoroIntegration is { IsWorkMode: true };
        ctx.IsPomodoroBreak = _pomodoroIntegration is { IsBreakMode: true };
        ctx.IsNearWindowEdge = _windowEdge.IsNearWindowEdge;
        ctx.IsNearTaskbar = _windowEdge.IsNearTaskbar;
        if (c.EnableWeatherReactions && string.IsNullOrWhiteSpace(ctx.ActiveWeather))
        {
            ctx.ActiveWeather = ResolveLocalSeasonalWeather(DateTime.Now);
        }
        else if (!c.EnableWeatherReactions)
        {
            ctx.ActiveWeather = "";
        }
    }

    public void UpdateEnvironmentContext(ActivityContext activityContext, bool isCodingProcess, string? weatherOverride = null)
    {
        var ctx = _behavior.Context;
        ctx.ActivityContext = activityContext;
        ctx.IsCodingActive = isCodingProcess || activityContext == ActivityContext.StudyingCoding;
        ctx.IsPomodoroWork = _pomodoroIntegration is { IsWorkMode: true } || activityContext == ActivityContext.PomodoroWork;
        ctx.IsPomodoroBreak = _pomodoroIntegration is { IsBreakMode: true } || activityContext == ActivityContext.PomodoroBreak;
        ctx.IsNearWindowEdge = _windowEdge.IsNearWindowEdge;
        ctx.IsNearTaskbar = _windowEdge.IsNearTaskbar;
        ctx.EnableWindowPerching = _config.Config.EnableWindowPerching;
        ctx.EnableCodingCompanionReactions = _config.Config.EnableCodingCompanionReactions;
        ctx.EnableWeatherReactions = _config.Config.EnableWeatherReactions;
        ctx.ReduceMotion = _config.Config.ReduceMotion;
        ctx.EnableBlackCat = _config.Config.EnableBlackCat;
        ctx.Affection = _stats.Stats.Affection;

        if (!_config.Config.EnableWeatherReactions)
            ctx.ActiveWeather = "";
        else if (weatherOverride is not null)
            ctx.ActiveWeather = weatherOverride;
        else if (string.IsNullOrWhiteSpace(ctx.ActiveWeather))
            ctx.ActiveWeather = ResolveLocalSeasonalWeather(DateTime.Now);
    }

    private static string ResolveLocalSeasonalWeather(DateTime localNow)
    {
        // LocalOnly-safe zero-network seasonal cue (winter evenings -> Snow)
        return (localNow.Month is 12 or 1 or 2) && localNow.Hour >= 17 ? "Snow" : "";
    }

    private void InvokeOnUiThread(Action action)
    {
        if (_dispatcher.CheckAccess())
            action();
        else
            _dispatcher.BeginInvoke(action);
    }

    public void OnPomodoroWorkStarted()
    {
        if (!_config.Config.EnableDesktopPet)
            return;
        _behavior.Context.IsPomodoroWork = true;
        _behavior.Context.IsPomodoroBreak = false;
        _behavior.ForceState(PetState.PomodoroFocus, 25.0, forceOverride: _behavior.CurrentState != PetState.WaveGoodbye);
    }

    public void OnPomodoroWorkFinished()
    {
        if (!_config.Config.EnableDesktopPet)
            return;
        _behavior.Context.IsPomodoroWork = false;
        _behavior.ForceState(PetState.Celebrate, 2.2);
        _stats.OnCelebrated();
    }

    public void OnPomodoroBreakStarted()
    {
        if (!_config.Config.EnableDesktopPet)
            return;
        _behavior.Context.IsPomodoroWork = false;
        _behavior.Context.IsPomodoroBreak = true;
        _behavior.ForceState(PetState.PomodoroBreak, 15.0, forceOverride: _behavior.CurrentState != PetState.WaveGoodbye);
    }

    public void OnPomodoroBreakFinished()
    {
        if (!_config.Config.EnableDesktopPet)
            return;
        _behavior.Context.IsPomodoroBreak = false;
        _behavior.ForceState(PetState.Wave, 1.5);
    }

    public void OnTaskOrReminderCompleted()
    {
        if (!_config.Config.EnableDesktopPet)
            return;
        _behavior.ForceState(PetState.Celebrate, 2.2);
        _stats.OnCelebrated();
    }

    public void OnNotificationReceived()
    {
        if (!_config.Config.EnableDesktopPet)
            return;
        if (_config.Config.DeferRemindersInFullscreen && _environment.IsFullscreenAppActive())
            return;
        _behavior.ForceState(PetState.ReactNotification, 1.8);
    }

    public void OnToolExecutionStarted()
    {
        if (!_config.Config.EnableDesktopPet)
            return;
        if (BehaviorEngine.GetPriority(_behavior.CurrentState) == StatePriority.ContextualAmbient)
            _behavior.ForceState(PetState.HologramHack, 4.0);
    }

    public void OnFarewellRequested()
    {
        if (!_config.Config.EnableDesktopPet)
            return;
        _behavior.ForceState(PetState.WaveGoodbye, 1.2, forceOverride: true);
        _stats.OnWaveGoodbye();
    }

    public void OnIdolDanceRequested()
    {
        if (!_config.Config.EnableDesktopPet)
            return;
        _behavior.ForceState(PetState.IdolDance, 10.0, forceOverride: _behavior.CurrentState != PetState.WaveGoodbye);
    }

    public void OnSipDrinkRequested()
    {
        if (!_config.Config.EnableDesktopPet)
            return;
        _behavior.ForceState(PetState.SipDrink, 8.0, forceOverride: _behavior.CurrentState != PetState.WaveGoodbye);
    }

    public void OnReadBookRequested()
    {
        if (!_config.Config.EnableDesktopPet)
            return;
        _behavior.ForceState(PetState.ReadBook, 10.0, forceOverride: _behavior.CurrentState != PetState.WaveGoodbye);
    }

    // --- User Interactions ---

    public void OnLeftClick()
    {
        if (_isDragging || !_config.Config.EnableDesktopPet)
            return;
        RecordPetInteraction(defaultState: PetState.Wave);
    }

    public void OnPetHappy()
    {
        if (_isDragging || !_config.Config.EnableDesktopPet)
            return;
        RecordPetInteraction(defaultState: PetState.PetHappy);
    }

    /// <summary>
    /// Tracks rapid pet clicks/hovers within a 10-second rolling window.
    /// At &gt;= 3 pets within 10s and Affection &gt;= 50, triggers <see cref="PetState.ShyBlush"/>.
    /// </summary>
    internal PetState RecordPetInteraction(DateTime? nowUtc = null, PetState defaultState = PetState.Wave)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        while (_recentPetTimestamps.Count > 0 && (now - _recentPetTimestamps.Peek()).TotalSeconds > 10.0)
            _recentPetTimestamps.Dequeue();

        _recentPetTimestamps.Enqueue(now);

        if (_recentPetTimestamps.Count >= 3 && _stats.Stats.Affection >= 50)
        {
            _behavior.ForceState(PetState.ShyBlush, 2.0);
            if ((now - _lastShyBlushBonusUtc).TotalSeconds >= 15.0)
            {
                _lastShyBlushBonusUtc = now;
                _stats.OnShyBlush();
            }
            _particles.Emit(ParticleType.Heart, PetX + SpriteSize / 2, PetY, 3);
            return PetState.ShyBlush;
        }

        _behavior.ForceState(defaultState, 1.5);
        _stats.OnPetted();
        if (defaultState == PetState.PetHappy)
            _particles.Emit(ParticleType.Sparkle, PetX + SpriteSize / 2, PetY, 3);
        else
            _particles.Emit(ParticleType.Heart, PetX + SpriteSize / 2, PetY, 2);
        return defaultState;
    }

    public void OnDragStart()
    {
        _isDragging = true;
        _windowEdge.ClearPerchedWindow();
        _behavior.ForceState(PetState.Drag);
        _physics.IsDragging = true;
        _physics.IsGravityActive = false;
        _physics.IsFlying = false;
        _physics.VelocityX = 0;
        _physics.VelocityY = 0;
        _catBehavior.OnAemeathDragged();
    }

    public void OnDragMove(double newX, double newY)
    {
        if (!_isDragging)
            return;

        double minX = _physics.ScreenBounds.Left;
        double maxX = _physics.ScreenBounds.Right - SpriteSize;
        double minY = _physics.ScreenBounds.Top;
        double maxY = _physics.ScreenBounds.Bottom - SpriteSize;

        if (maxX >= minX)
            newX = Math.Clamp(newX, minX, maxX);
        if (maxY >= minY)
            newY = Math.Clamp(newY, minY, maxY);

        _physics.X = newX;
        _physics.Y = newY;
        PetX = newX;
        PetY = newY;
    }

    public void OnDragEnd()
    {
        if (!_isDragging)
            return;
        _isDragging = false;
        _physics.EndDrag();
        _behavior.ForceState(PetState.Idle, forceOverride: true);
    }

    // --- Music ---

    public void OnSingRequested()
    {
        if (!_config.Config.EnableDesktopPet)
            return;
        _behavior.ForceState(PetState.Sing, 15.0, forceOverride: _behavior.CurrentState != PetState.WaveGoodbye);
        _stats.OnSang();
        _particles.Emit(ParticleType.MusicNote, PetX + SpriteSize / 2, PetY, 3);
    }

    // --- New interactions ---

    public void OnChatRequested()
    {
        if (!_config.Config.EnableDesktopPet)
            return;
        _behavior.ForceState(PetState.Chat, 60.0); // long duration, user-driven
    }

    public void OnChatClosed()
    {
        if (_behavior.CurrentState == PetState.Chat)
            _behavior.ForceState(PetState.Idle, forceOverride: true);
    }

    public void OnPaperPlaneRequested()
    {
        if (!_config.Config.EnableDesktopPet)
            return;
        _behavior.ForceState(PetState.PaperPlane, 2.0);
        var bounds = _environment.GetWorkArea();
        _paperPlanes.ThrowPlane(PetX + SpriteSize / 2, PetY, bounds);
        _stats.OnPaperPlaneThrown();
    }

    public void OnCallCat()
    {
        if (!_config.Config.EnableBlackCat)
            return;
        _catBehavior.OnAemeathMoved(PetX, PetY);
    }

    public void OnStatsRequested()
    {
        // Handled by View layer — opens StatsPopup
    }

    /// <summary>
    /// Gets a speech bubble text for idle chatter or AI response.
    /// </summary>
    public string GetIdleBubbleText()
    {
        return OfflineResponses.GetContextual(_stats.Stats, DateTime.Now);
    }

    // --- Internal event wiring ---

    private void WireUpEvents()
    {
        _animation.FrameChanged += frame =>
        {
            CurrentFrame = frame;
        };

        _animation.AnimationCompleted += () =>
        {
            var state = _behavior.CurrentState;
            if (state is PetState.Wave or PetState.PetHappy or PetState.Landing
                or PetState.PaperPlane or PetState.PetCat
                or PetState.StretchYawn or PetState.Celebrate
                or PetState.ShyBlush or PetState.ReactNotification)
            {
                var returnState = _behavior.Context.IsPomodoroWork
                    ? PetState.PomodoroFocus
                    : PetState.Idle;
                _behavior.ForceState(returnState, forceOverride: true);
            }
        };

        _behavior.StateChanged += (state, anim) =>
        {
            if (!_config.Config.EnableDesktopPet)
                return;

            _animation.Play(anim);
            HandleStatePhysics(state);
            HandleStateMusic(state);
            HandleStateParticles(state);
            ShowSealProp = SealPropFrame != null
                && state is PetState.PomodoroBreak or PetState.Sleep;
        };

        _physics.PositionChanged += () =>
        {
            PetX = _physics.X;
            PetY = _physics.Y;
            _catBehavior.OnAemeathMoved(PetX, PetY);
            _windowEdge.Update(PetX, PetY, SpriteSize);
            _behavior.Context.IsNearWindowEdge = _windowEdge.IsNearWindowEdge;
            _behavior.Context.IsNearTaskbar = _windowEdge.IsNearTaskbar;
        };

        _physics.HitGround += () =>
        {
            _behavior.ForceState(PetState.Landing, 1.0);
            _catBehavior.OnAemeathLanded();
        };

        _physics.HitScreenEdge += () =>
        {
            if (_behavior.CurrentState == PetState.FlyRight)
                _behavior.ForceState(PetState.FlyLeft, 4.0);
            else if (_behavior.CurrentState == PetState.FlyLeft)
                _behavior.ForceState(PetState.FlyRight, 4.0);
        };

        _music.PlaybackEnded += () =>
        {
            if (_behavior.CurrentState is PetState.Sing or PetState.IdolDance)
                _behavior.ForceState(PetState.Idle, forceOverride: true);
        };

        // Glitch triggers cat startled
        _glitch.GlitchStarted += () =>
        {
            _catBehavior.OnAemeathGlitched();
        };

        // Paper plane landing triggers cat chase
        _paperPlanes.PlaneLanded += landingX =>
        {
            _catBehavior.OnPaperPlaneLanded(landingX);
        };

        // Stats changes update behavior weights (including Affection)
        _stats.StatsChanged += () =>
        {
            _behavior.SetStatsContext(_stats.Stats.Mood, _stats.Stats.Energy, _stats.Stats.Affection);
        };

        // Window edge: perched window closed -> fall
        _windowEdge.PerchedWindowClosed += () =>
        {
            if (_behavior.CurrentState is PetState.SitWindowBar or PetState.LieOnWindow)
            {
                _behavior.ForceState(PetState.Fall);
                _physics.IsGravityActive = true;
                _physics.IsFlying = false;
            }
        };

        // Window edge: perched window moved -> ride along synchronously
        _windowEdge.PerchedWindowMoved += (dx, dy) =>
        {
            if (_behavior.CurrentState is PetState.SitWindowBar or PetState.LieOnWindow)
            {
                _physics.X += dx;
                _physics.Y += dy;
                PetX = _physics.X;
                PetY = _physics.Y;
            }
        };

        // Optional flight perch onto a non-fullscreen window title bar (25% chance)
        _windowEdge.NearbyEdgeChanged += isNear =>
        {
            _behavior.Context.IsNearWindowEdge = isNear;
            if (isNear
                && _config.Config.EnableDesktopPet
                && _config.Config.EnableWindowPerching
                && !_config.Config.ReduceMotion
                && _behavior.CurrentState is PetState.FlyLeft or PetState.FlyRight
                && _windowEdge.NearbyWindowBounds.Top > 2
                && _rng.NextDouble() < 0.25)
            {
                var perchState = _rng.NextDouble() < 0.5 ? PetState.SitWindowBar : PetState.LieOnWindow;
                _behavior.ForceState(perchState, 16.0);
            }
        };
    }

    private void HandleStatePhysics(PetState state)
    {
        switch (state)
        {
            case PetState.FlyRight:
                _windowEdge.ClearPerchedWindow();
                _physics.StartFlying(1);
                break;
            case PetState.FlyLeft:
                _windowEdge.ClearPerchedWindow();
                _physics.StartFlying(-1);
                break;
            case PetState.Fall:
            case PetState.Thrown:
                _windowEdge.ClearPerchedWindow();
                _physics.IsGravityActive = true;
                _physics.IsFlying = false;
                break;
            case PetState.SitWindowBar:
            case PetState.LieOnWindow:
                _physics.StopFlying();
                if (_windowEdge.IsNearWindowEdge && _windowEdge.NearbyWindowBounds.Top > 2)
                {
                    _windowEdge.SetPerchedWindow(_windowEdge.NearbyWindowHwnd, _windowEdge.NearbyWindowBounds);
                    double anchorY = Math.Max(_physics.ScreenBounds.Top, _windowEdge.NearbyWindowBounds.Top - SpriteSize + 18);
                    _physics.Y = anchorY;
                    PetY = anchorY;
                }
                break;
            case PetState.HideTaskbar:
                _windowEdge.ClearPerchedWindow();
                _physics.StopFlying();
                var workArea = _environment.GetWorkArea();
                double taskbarY = Math.Max(workArea.Top, workArea.Bottom - SpriteSize * 0.55);
                _physics.Y = taskbarY;
                PetY = taskbarY;
                break;
            case PetState.Idle:
            case PetState.Wave:
            case PetState.Laugh:
            case PetState.Sigh:
            case PetState.Sing:
            case PetState.Landing:
            case PetState.PetHappy:
            case PetState.PlayGame:
            case PetState.PaperPlane:
            case PetState.Sleep:
            case PetState.LookAtUser:
            case PetState.Chat:
            case PetState.CatLap:
            case PetState.PetCat:
            case PetState.Speaking:
            case PetState.ScreenComment:
            case PetState.Glitch:
            case PetState.PeekEdge:
            case PetState.ClingEdge:
            case PetState.StretchYawn:
            case PetState.ReadBook:
            case PetState.TypeOnLaptop:
            case PetState.SipDrink:
            case PetState.IdolDance:
            case PetState.HologramHack:
            case PetState.WaveGoodbye:
            case PetState.Celebrate:
            case PetState.PomodoroFocus:
            case PetState.PomodoroBreak:
            case PetState.WeatherReact:
            case PetState.ShyBlush:
            case PetState.SleepyNod:
            case PetState.ReactNotification:
                _windowEdge.ClearPerchedWindow();
                _physics.StopFlying();
                break;
        }
    }

    private void HandleStateMusic(PetState state)
    {
        if (state == PetState.Sing && _music.HasSongs)
        {
            _music.PlayRandom();
        }
        else if (state is not PetState.Sing and not PetState.IdolDance && _music.IsPlaying)
        {
            _music.Stop();
        }
    }

    private void HandleStateParticles(PetState state)
    {
        double cx = PetX + SpriteSize / 2;
        double cy = PetY;

        switch (state)
        {
            case PetState.Sing:
                _particles.Emit(ParticleType.MusicNote, cx, cy, 2);
                break;
            case PetState.Sleep:
            case PetState.SleepyNod:
                _particles.Emit(ParticleType.SleepZ, cx, cy, 1);
                break;
            case PetState.PetHappy:
            case PetState.Laugh:
                _particles.Emit(ParticleType.Sparkle, cx, cy, 2);
                break;
            case PetState.PetCat:
                _particles.Emit(ParticleType.PawPrint, cx, cy + SpriteSize, 2);
                break;
            case PetState.StretchYawn:
                _stats.OnStretchYawn();
                _particles.Emit(ParticleType.Sparkle, cx, cy, 1);
                break;
            case PetState.ReadBook:
                _particles.Emit(ParticleType.Sparkle, cx, cy, 1);
                if (_config.Config.EnableBlackCat)
                    _catBehavior.OnAemeathReading();
                break;
            case PetState.TypeOnLaptop:
                _particles.Emit(ParticleType.Sparkle, cx, cy + SpriteSize * 0.4, 1);
                break;
            case PetState.SipDrink:
                _stats.OnSippedDrink();
                _particles.Emit(ParticleType.Steam, cx, cy + SpriteSize * 0.35, 2);
                break;
            case PetState.IdolDance:
                _stats.OnIdolDanced();
                _particles.Emit(ParticleType.MusicNote, cx, cy, 2);
                _particles.Emit(ParticleType.Sparkle, cx, cy, 2);
                break;
            case PetState.HologramHack:
                _particles.Emit(ParticleType.Sparkle, cx, cy, 2);
                if (_config.Config.EnableGlitchEffect && !_config.Config.ReduceMotion)
                    _glitch.TriggerPulse(250);
                break;
            case PetState.WaveGoodbye:
                _particles.Emit(ParticleType.Heart, cx, cy, 2);
                _particles.Emit(ParticleType.Sparkle, cx, cy, 2);
                break;
            case PetState.Celebrate:
                _particles.Emit(ParticleType.Confetti, cx, cy, 5);
                if (_config.Config.EnableBlackCat)
                    _catBehavior.OnAemeathCelebrated();
                break;
            case PetState.PomodoroBreak:
                _stats.OnPomodoroBreak();
                _particles.Emit(ParticleType.Heart, cx, cy, 2);
                break;
            case PetState.WeatherReact:
                var weatherParticle = string.Equals(_behavior.Context.ActiveWeather, "Snow", StringComparison.OrdinalIgnoreCase)
                    ? ParticleType.Snowflake
                    : ParticleType.Raindrop;
                _particles.Emit(weatherParticle, cx, cy, 3);
                break;
            case PetState.ReactNotification:
                _particles.Emit(ParticleType.AlertPing, cx, cy, 2);
                break;
        }
    }

    // --- INotifyPropertyChanged ---

    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
