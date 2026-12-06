using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media.Imaging;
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
    private AssistantStatusSnapshot _assistantStatus = AssistantPresentationReducer.Reduce(
        ExecutionProfile.LocalOnly, false, false, false, 0, 0);
    private Action? _onHostStateChanged;

    // Memory services
    private readonly CoreMemoryService _coreMemory;
    private readonly ProceduralMemoryService _proceduralMemory;
    private readonly ObservationBufferService _observationBuffer;
    private MemoryBridgeService? _memoryBridge;

    // Bindable properties
    private BitmapSource? _currentFrame;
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
    public EnvironmentDetector Environment => _environment;
    public AemeathStats CurrentStats => _stats.Stats;
    public BackendProcessManager? BackendManager => _assistantHost?.Sidecar.Manager;
    public CoreMemoryService CoreMemory => _coreMemory;
    public ProceduralMemoryService ProceduralMemory => _proceduralMemory;
    public ObservationBufferService ObservationBuffer => _observationBuffer;
    public MemoryBridgeService? MemoryBridge => _memoryBridge;

    public PetViewModel()
    {
        if (App.AssistantHost != null)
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
        _persistence = new JsonPersistenceService();
        _stats = new StatsService(_persistence);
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
        // Pre-load all GIF frames
        _animation.PreloadAll();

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

        // Feed stats context to behavior engine
        _behavior.SetStatsContext(_stats.Stats.Mood, _stats.Stats.Energy);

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
            _assistantHost.Broker.StateChanged += _onHostStateChanged;
            _assistantHost.Reminders.RemindersChanged += _onHostStateChanged;
            _assistantHost.ContextCapture.AttachmentsChanged += _onHostStateChanged;
            _assistantHost.Sidecar.HealthChanged += OnSidecarHealthChanged;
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
        if (_assistantHost != null && _onHostStateChanged != null)
        {
            _assistantHost.Broker.StateChanged -= _onHostStateChanged;
            _assistantHost.Reminders.RemindersChanged -= _onHostStateChanged;
            _assistantHost.ContextCapture.AttachmentsChanged -= _onHostStateChanged;
            _assistantHost.Sidecar.HealthChanged -= OnSidecarHealthChanged;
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
        _glitch.IsEnabled = _config.Config.EnableGlitchEffect;
        _paperPlanes.EnableAmbient = _config.Config.EnableAmbientPaperPlanes;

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

    // --- User Interactions ---

    public void OnLeftClick()
    {
        if (_isDragging)
            return;
        _behavior.ForceState(PetState.Wave, 1.5);
        _stats.OnPetted();
        _particles.Emit(ParticleType.Heart, PetX + SpriteSize / 2, PetY, 2);
    }

    public void OnPetHappy()
    {
        if (_isDragging)
            return;
        _behavior.ForceState(PetState.PetHappy, 1.5);
        _stats.OnPetted();
        _particles.Emit(ParticleType.Sparkle, PetX + SpriteSize / 2, PetY, 3);
    }

    public void OnDragStart()
    {
        _isDragging = true;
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
        _behavior.ForceState(PetState.Idle);
    }

    // --- Music ---

    public void OnSingRequested()
    {
        _behavior.ForceState(PetState.Sing, 15.0);
        _stats.OnSang();
        _particles.Emit(ParticleType.MusicNote, PetX + SpriteSize / 2, PetY, 3);
    }

    // --- New interactions ---

    public void OnChatRequested()
    {
        _behavior.ForceState(PetState.Chat, 60.0); // long duration, user-driven
    }

    public void OnChatClosed()
    {
        if (_behavior.CurrentState == PetState.Chat)
            _behavior.ForceState(PetState.Idle);
    }

    public void OnPaperPlaneRequested()
    {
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
                or PetState.PaperPlane or PetState.PetCat)
            {
                _behavior.ForceState(PetState.Idle);
            }
        };

        _behavior.StateChanged += (state, anim) =>
        {
            _animation.Play(anim);
            HandleStatePhysics(state);
            HandleStateMusic(state);
            HandleStateParticles(state);
        };

        _physics.PositionChanged += () =>
        {
            PetX = _physics.X;
            PetY = _physics.Y;
            _catBehavior.OnAemeathMoved(PetX, PetY);
            _windowEdge.Update(PetX, PetY, SpriteSize);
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
            if (_behavior.CurrentState == PetState.Sing)
                _behavior.ForceState(PetState.Idle);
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

        // Stats changes update behavior weights
        _stats.StatsChanged += () =>
        {
            _behavior.SetStatsContext(_stats.Stats.Mood, _stats.Stats.Energy);
        };

        // Window edge: perched window closed -> fall
        _windowEdge.PerchedWindowClosed += () =>
        {
            _behavior.ForceState(PetState.Fall);
            _physics.IsGravityActive = true;
            _physics.IsFlying = false;
        };
    }

    private void HandleStatePhysics(PetState state)
    {
        switch (state)
        {
            case PetState.FlyRight:
                _physics.StartFlying(1);
                break;
            case PetState.FlyLeft:
                _physics.StartFlying(-1);
                break;
            case PetState.Fall:
            case PetState.Thrown:
                _physics.IsGravityActive = true;
                _physics.IsFlying = false;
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
                _physics.StopFlying();
                break;
            // Window edge states: keep current physics (position-driven)
            case PetState.PeekEdge:
            case PetState.LieOnWindow:
            case PetState.HideTaskbar:
            case PetState.ClingEdge:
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
        else if (state != PetState.Sing && _music.IsPlaying)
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
                _particles.Emit(ParticleType.SleepZ, cx, cy, 1);
                break;
            case PetState.PetHappy:
            case PetState.Laugh:
                _particles.Emit(ParticleType.Sparkle, cx, cy, 2);
                break;
            case PetState.PetCat:
                _particles.Emit(ParticleType.PawPrint, cx, cy + SpriteSize, 2);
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
