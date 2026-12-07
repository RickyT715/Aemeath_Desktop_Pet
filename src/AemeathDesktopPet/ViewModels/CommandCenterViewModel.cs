using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AemeathDesktopPet.Host;
using AemeathDesktopPet.Models;
using AemeathDesktopPet.Services;

namespace AemeathDesktopPet.ViewModels;

public enum CommandCenterSection
{
    Today,
    Conversation,
    Knowledge,
    Approvals,
    Memory,
    Privacy
}

public enum NoticeSeverity
{
    Info,
    Success,
    Warning,
    Error
}

public sealed class ConversationMessageVm : INotifyPropertyChanged
{
    private string _content = "";
    private string _providerLabel = "";
    private int _latencyMs;
    private string _citationsText = "";

    public string Role { get; init; } = "assistant";
    public string TimestampLabel { get; init; } = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);

    public string Content
    {
        get => _content;
        set
        {
            if (_content == value)
                return;
            _content = value;
            OnPropertyChanged();
        }
    }

    public string ProviderLabel
    {
        get => _providerLabel;
        set
        {
            if (_providerLabel == value)
                return;
            _providerLabel = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MetadataLine));
        }
    }

    public int LatencyMs
    {
        get => _latencyMs;
        set
        {
            if (_latencyMs == value)
                return;
            _latencyMs = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MetadataLine));
        }
    }

    public string CitationsText
    {
        get => _citationsText;
        set
        {
            if (_citationsText == value)
                return;
            _citationsText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasCitations));
        }
    }

    public bool IsUser => Role == "user";
    public bool IsAssistant => Role != "user";
    public bool HasCitations => !string.IsNullOrWhiteSpace(_citationsText);
    public string MetadataLine => string.IsNullOrWhiteSpace(_providerLabel)
        ? TimestampLabel
        : _latencyMs > 0
            ? $"{_providerLabel} · {_latencyMs} ms · {TimestampLabel}"
            : $"{_providerLabel} · {TimestampLabel}";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// ViewModel for Aemeath's calm, modern Command Center window covering all 5 sections:
/// Today (Daily Brief + Reminders), Conversation (+ Explicit Context Tray),
/// Tasks & Approvals (durable approvals + receipts + Undo), Memory Center, and Privacy/Diagnostics.
/// </summary>
public sealed class CommandCenterViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly AssistantHost _host;
    private readonly Func<IChatService?> _getChatService;
    private readonly Func<BackendProcessManager?> _getBackend;
    private readonly MemoryService? _legacyChatMemory;
    private readonly Action? _onWorkModeOrPetChanged;
    private readonly System.Windows.Threading.Dispatcher? _uiDispatcher;
    private readonly ReminderAndBriefService _reminders;
    private readonly CapabilityBroker _broker;
    private readonly CanonicalMemoryManager _canonicalMemory;
    private readonly LocalKnowledgeService _knowledge;
    private readonly LocalConnectorService _connectors;
    private readonly ContextCaptureService _contextCapture;
    private readonly VoiceAssistantSessionService _voiceSession;
    private readonly SidecarIntegrationService _sidecar;
    private readonly object _refreshSync = new();
    private readonly List<System.Windows.Threading.DispatcherOperation> _pendingOps = new();
    private readonly List<AuditLogEntry> _allAuditEntries = new();
    private int _refreshAllQueued;

    private volatile bool _disposed;
    private bool _suppressHostRefresh;
    private CancellationTokenSource? _activeChatCts;
    private string? _editingMemoryId;
    private string _editingMemoryText = "";
    private string? _editingTaskId;
    private string _editingTaskPayload = "";

    private CommandCenterSection _selectedSection = CommandCenterSection.Today;
    private AssistantStatusSnapshot _statusSnapshot;
    private string _briefGreeting = "";
    private string _briefSummary = "";
    private int _overdueCount;
    private int _dueTodayCount;
    private int _meetingsCount;
    private bool _isPlanningBusy;
    private string _quickReminderInput = "";
    private string _chatInput = "";
    private string _memorySearchQuery = "";
    private string _newMemoryInput = "";
    private string _newMemoryCategory = "fact";
    private string _newMemoryTier = "Auto";
    private string _newVaultTitle = "";
    private string _newVaultSecret = "";
    private string _unlockedVaultPreview = "";
    private string _memoryVectorSummary = "Vectors: 0 indexed";
    private string _scratchNoteTitle = "";
    private string _scratchNoteContent = "";
    private string _statusNotice = "";
    private NoticeSeverity _noticeSeverity = NoticeSeverity.Success;
    private bool _isBusy;
    private string _selectedProfileTag = "local";
    private string _vaultSummary = "";
    private string _sidecarSummary = "";
    private string _knowledgeFolderInput = "";
    private string _knowledgeQuery = "";
    private string _lastKnowledgeQuery = "";
    private string _connectorPathInput = "";
    private string _contextBudgetLabel = "Context: 0/12k (0%)";
    private string _usageLedgerSummary = "30d LLM: 0 calls";
    private string _pluginsSummary = "";
    private string _syncSummary = "";
    private string _newAutomationName = "";
    private string _newAutomationSchedule = "60m";
    private string _auditFilterCategory = "All";
    private VoiceSessionState _voiceState = VoiceSessionState.Idle;

    public ObservableCollection<ReminderItem> Reminders { get; } = new();
    public ObservableCollection<ConversationMessageVm> Conversation { get; } = new();
    public ObservableCollection<ContextAttachment> ActiveAttachments { get; } = new();
    public ObservableCollection<AssistantTaskRecord> PendingApprovals { get; } = new();
    public ObservableCollection<ExecutionReceiptRecord> Receipts { get; } = new();
    public ObservableCollection<CanonicalMemoryItem> Memories { get; } = new();
    public ObservableCollection<PendingMemoryProposal> PendingMemoryProposals { get; } = new();
    public ObservableCollection<KnowledgeVaultEntry> VaultEntries { get; } = new();
    public ObservableCollection<AuditLogEntry> AuditEntries { get; } = new();
    public ObservableCollection<KnowledgeRootRecord> KnowledgeRoots { get; } = new();
    public ObservableCollection<KnowledgeSearchHit> KnowledgeSearchResults { get; } = new();
    public ObservableCollection<ConnectorSourceRecord> ConnectorSources { get; } = new();
    public ObservableCollection<ConnectorItemRecord> CalendarEvents { get; } = new();
    public ObservableCollection<ConnectorItemRecord> MailMessages { get; } = new();
    public ObservableCollection<ConversationThreadRecord> ConversationThreads { get; } = new();
    public ObservableCollection<AutomationRuleRecord> AutomationRules { get; } = new();

    private ConversationThreadRecord? _selectedThread;
    public ConversationThreadRecord? SelectedThread
    {
        get => _selectedThread;
        set
        {
            if (ReferenceEquals(_selectedThread, value) || (value != null && _selectedThread?.Id == value.Id))
                return;
            _selectedThread = value;
            OnPropertyChanged();
            NotifyIncognitoChanged();
            if (value != null)
            {
                LoadThreadMessages(value.Id);
                RefreshContextBudget();
            }
        }
    }

    public CommandCenterSection SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (_selectedSection == value)
                return;
            var previous = _selectedSection;
            _selectedSection = value;

            // Auto-lock decrypted L3 vault preview when leaving Memory tab
            if (previous == CommandCenterSection.Memory && HasUnlockedVaultPreview)
                LockVaultSecrets(silent: true);

            // Auto-clear transient informational notices when navigating to another tab
            if (_noticeSeverity == NoticeSeverity.Info && !string.IsNullOrEmpty(_statusNotice))
                DismissNotice();

            OnPropertyChanged();
            OnPropertyChanged(nameof(SectionTitle));
            OnPropertyChanged(nameof(SectionSubtitle));
            OnPropertyChanged(nameof(IsTodaySelected));
            OnPropertyChanged(nameof(IsConversationSelected));
            OnPropertyChanged(nameof(IsKnowledgeSelected));
            OnPropertyChanged(nameof(IsApprovalsSelected));
            OnPropertyChanged(nameof(IsMemorySelected));
            OnPropertyChanged(nameof(IsPrivacySelected));
            OnPropertyChanged(nameof(TodayNavTag));
            OnPropertyChanged(nameof(ConversationNavTag));
            OnPropertyChanged(nameof(KnowledgeNavTag));
            OnPropertyChanged(nameof(ApprovalsNavTag));
            OnPropertyChanged(nameof(MemoryNavTag));
            OnPropertyChanged(nameof(PrivacyNavTag));
        }
    }

    public bool IsTodaySelected => _selectedSection == CommandCenterSection.Today;
    public bool IsConversationSelected => _selectedSection == CommandCenterSection.Conversation;
    public bool IsKnowledgeSelected => _selectedSection == CommandCenterSection.Knowledge;
    public bool IsApprovalsSelected => _selectedSection == CommandCenterSection.Approvals;
    public bool IsMemorySelected => _selectedSection == CommandCenterSection.Memory;
    public bool IsPrivacySelected => _selectedSection == CommandCenterSection.Privacy;

    public string TodayNavTag => IsTodaySelected ? "Selected" : "";
    public string ConversationNavTag => IsConversationSelected ? "Selected" : "";
    public string KnowledgeNavTag => IsKnowledgeSelected ? "Selected" : "";
    public string ApprovalsNavTag => IsApprovalsSelected ? "Selected" : "";
    public string MemoryNavTag => IsMemorySelected ? "Selected" : "";
    public string PrivacyNavTag => IsPrivacySelected ? "Selected" : "";

    public string ProfileLocalTag => string.Equals(_selectedProfileTag, "local", StringComparison.OrdinalIgnoreCase) ? "Selected" : "";
    public string ProfileHybridTag => string.Equals(_selectedProfileTag, "hybrid", StringComparison.OrdinalIgnoreCase) ? "Selected" : "";
    public string ProfileCloudTag => string.Equals(_selectedProfileTag, "cloud", StringComparison.OrdinalIgnoreCase) ? "Selected" : "";

    public string SectionTitle => _selectedSection switch
    {
        CommandCenterSection.Today => "Today",
        CommandCenterSection.Conversation => "Conversation",
        CommandCenterSection.Knowledge => "Knowledge & Feeds",
        CommandCenterSection.Approvals => "Tasks & Approvals",
        CommandCenterSection.Memory => "Memory Center",
        CommandCenterSection.Privacy => "Privacy & Diagnostics",
        _ => "Aemeath"
    };

    public string SectionSubtitle => _selectedSection switch
    {
        CommandCenterSection.Today => "Offline daily brief and local reminders",
        CommandCenterSection.Conversation => "Grounded assistant with opt-in context and voice",
        CommandCenterSection.Knowledge => "Local FTS5 document RAG and read-only calendar/mail feeds",
        CommandCenterSection.Approvals => "Preview, approve, and undo actions",
        CommandCenterSection.Memory => "Inspect, edit, or forget stored memories",
        CommandCenterSection.Privacy => "Egress profile, DPAPI vault, sidecar, and audit log",
        _ => ""
    };

    public AssistantStatusSnapshot StatusSnapshot
    {
        get => _statusSnapshot;
        private set
        {
            _statusSnapshot = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasActiveContext));
            OnPropertyChanged(nameof(HasDueReminders));
            OnPropertyChanged(nameof(PendingApprovalsBadge));
            OnPropertyChanged(nameof(DueRemindersBadge));
        }
    }

    public bool HasActiveContext => ActiveAttachments.Count > 0;
    public bool HasDueReminders => StatusSnapshot.DueRemindersCount > 0;
    public bool HasPendingApprovals => PendingApprovals.Count > 0;
    public string PendingApprovalsBadge => PendingApprovals.Count > 0 ? PendingApprovals.Count.ToString() : "";
    public string DueRemindersBadge => StatusSnapshot.DueRemindersCount > 0 ? StatusSnapshot.DueRemindersCount.ToString() : "";
    public long MemoryRevision => _host.CanonicalMemory.CurrentRevision;

    // Empty-state computed indicators across all 6 tabs
    public bool HasNoReminders => Reminders.Count == 0;
    public bool HasNoConversation => Conversation.Count == 0;
    public bool HasNoKnowledgeRoots => KnowledgeRoots.Count == 0;
    public bool HasNoKnowledgeHits => KnowledgeSearchResults.Count == 0 && !string.IsNullOrWhiteSpace(_lastKnowledgeQuery);
    public string KnowledgeZeroHitText => $"No passages matched \"{_lastKnowledgeQuery}\" in indexed folders.";
    public bool HasNoConnectors => ConnectorSources.Count == 0 && CalendarEvents.Count == 0 && MailMessages.Count == 0;
    public bool HasNoApprovals => PendingApprovals.Count == 0;
    public bool HasNoReceipts => Receipts.Count == 0;
    public bool HasNoAutomations => AutomationRules.Count == 0;
    public bool HasNoMemories => Memories.Count == 0;
    public bool HasNoVaultEntries => VaultEntries.Count == 0;

    // Today structured brief stat pills
    public int OverdueCount => _overdueCount;
    public int DueTodayCount => _dueTodayCount;
    public int MeetingsCount => _meetingsCount;
    public string OverdueStatLabel => $"Overdue: {_overdueCount}";
    public string DueTodayStatLabel => $"Today: {_dueTodayCount}";
    public string MeetingsStatLabel => $"Meetings: {_meetingsCount}";
    public string ApprovalsStatLabel => $"Approvals: {PendingApprovals.Count}";

    public bool IsPlanningBusy
    {
        get => _isPlanningBusy;
        private set { _isPlanningBusy = value; OnPropertyChanged(); }
    }

    // Persistent Bottom Status Bar & Theme state
    public bool IsWorkMode => !_host.Config.Config.EnableDesktopPet && !_host.Config.Config.EnableProactiveChatter;
    public bool IsPetVisible => _host.Config.Config.EnableDesktopPet;
    public string WorkModePillLabel => IsWorkMode ? "Work Mode" : "Companion";
    public string WorkModePillTag => IsWorkMode ? "Amber" : "Cyan";
    public string PetTogglePillLabel => IsPetVisible ? "Pet On" : "Pet Off";
    public string PetTogglePillTag => IsPetVisible ? "Cyan" : "Neutral";

    public bool IsActiveThreadIncognito => _selectedThread != null
        && (_selectedThread.IsIncognito || _host.Coordinator.IsThreadIncognito(_selectedThread.Id));
    public string IncognitoPillLabel => IsActiveThreadIncognito ? "Incognito ON" : "Incognito";
    public string IncognitoPillTag => IsActiveThreadIncognito ? "Incognito" : "Neutral";
    public string IncognitoButtonTag => IsActiveThreadIncognito ? "IncognitoActive" : "";

    public string ActiveProviderSummary
    {
        get
        {
            var cfg = _host.Config.Config;
            var profile = cfg.ResolveExecutionProfile();
            var profilePrefix = profile switch
            {
                ExecutionProfile.LocalOnly => "Local-Only",
                ExecutionProfile.Hybrid => "Hybrid",
                ExecutionProfile.Cloud => "Cloud",
                _ => "Local-Only"
            };

            if (profile == ExecutionProfile.LocalOnly)
            {
                if (string.Equals(cfg.AiProvider, "ollama", StringComparison.OrdinalIgnoreCase) &&
                    OllamaChatService.IsLoopbackEndpoint(cfg.OllamaChatBaseUrl))
                {
                    return $"{profilePrefix} · Ollama";
                }
                if (string.Equals(cfg.AiProvider, "openai_compat", StringComparison.OrdinalIgnoreCase) &&
                    OllamaChatService.IsLoopbackEndpoint(cfg.OpenAiCompatBaseUrl))
                {
                    return $"{profilePrefix} · Local LLM";
                }
                return $"{profilePrefix} · Rule/FTS5";
            }

            var backend = _host.Sidecar.Manager ?? _getBackend();
            if (backend is { IsReady: true, IsDegraded: false })
                return $"{profilePrefix} · Sidecar";

            var providerName = cfg.AiProvider.ToLowerInvariant() switch
            {
                "antigravity" => "Antigravity",
                "ollama" => "Ollama",
                "openai_compat" => "OpenAI-Compat",
                "gemini" => "Gemini",
                "proxy" => "Proxy",
                _ => "Claude"
            };
            return $"{profilePrefix} · {providerName}";
        }
    }

    public string ActiveProviderTooltip => $"{ExecutionProfileDisplay} — active provider: {_host.Config.Config.AiProvider}. Click to inspect Privacy & Egress controls.";

    public string SyncStateSummary
    {
        get
        {
            if (!_host.CrossDeviceSync.IsConfigured)
                return "Sync: Off";
            var summary = _host.CrossDeviceSync.LastSyncSummary ?? "";
            if (summary.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                summary.Contains("fail", StringComparison.OrdinalIgnoreCase))
            {
                return "Sync: Error";
            }
            return _host.Config.Config.Sync.EncryptPayload ? "Sync: E2EE" : "Sync: L0-Plain";
        }
    }

    public string SyncStateTag
    {
        get
        {
            if (!_host.CrossDeviceSync.IsConfigured)
                return "Neutral";
            var summary = _host.CrossDeviceSync.LastSyncSummary ?? "";
            if (summary.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                summary.Contains("fail", StringComparison.OrdinalIgnoreCase))
            {
                return "Danger";
            }
            return _host.Config.Config.Sync.EncryptPayload ? "Success" : "Amber";
        }
    }

    public ResolvedTheme ActiveTheme => ThemeService.CurrentTheme;
    public string ThemeToggleGlyph => ActiveTheme == ResolvedTheme.Dark ? "\uE706" : "\uE708";
    public string ThemeToggleLabel => ActiveTheme == ResolvedTheme.Dark ? "Light" : "Dark";
    public string ThemeToggleTooltip => ActiveTheme == ResolvedTheme.Dark
        ? "Switch to Holo Daylight (Light theme)"
        : "Switch to Starlight Night (Dark theme)";

    public string AuditFilterCategory
    {
        get => _auditFilterCategory;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "All" : value.Trim();
            if (string.Equals(_auditFilterCategory, normalized, StringComparison.OrdinalIgnoreCase))
                return;
            _auditFilterCategory = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AuditFilterAllTag));
            OnPropertyChanged(nameof(AuditFilterPrivacyTag));
            OnPropertyChanged(nameof(AuditFilterMemoryTag));
            OnPropertyChanged(nameof(AuditFilterBrokerTag));
            OnPropertyChanged(nameof(AuditFilterSyncTag));
            ApplyAuditFilter();
        }
    }

    public string AuditFilterAllTag => string.Equals(_auditFilterCategory, "All", StringComparison.OrdinalIgnoreCase) ? "Selected" : "";
    public string AuditFilterPrivacyTag => string.Equals(_auditFilterCategory, "Privacy", StringComparison.OrdinalIgnoreCase) ? "Selected" : "";
    public string AuditFilterMemoryTag => string.Equals(_auditFilterCategory, "Memory", StringComparison.OrdinalIgnoreCase) ? "Selected" : "";
    public string AuditFilterBrokerTag => string.Equals(_auditFilterCategory, "Broker", StringComparison.OrdinalIgnoreCase) ? "Selected" : "";
    public string AuditFilterSyncTag => string.Equals(_auditFilterCategory, "Sync", StringComparison.OrdinalIgnoreCase) ? "Selected" : "";

    public string BriefGreeting
    {
        get => _briefGreeting;
        private set { _briefGreeting = value; OnPropertyChanged(); }
    }

    public string BriefSummary
    {
        get => _briefSummary;
        private set { _briefSummary = value; OnPropertyChanged(); }
    }

    public string QuickReminderInput
    {
        get => _quickReminderInput;
        set { _quickReminderInput = value; OnPropertyChanged(); }
    }

    public string ChatInput
    {
        get => _chatInput;
        set { _chatInput = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanSendChat)); }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set { _isBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanSendChat)); }
    }

    public bool CanSendChat => !IsBusy && !string.IsNullOrWhiteSpace(ChatInput);

    public string MemorySearchQuery
    {
        get => _memorySearchQuery;
        set
        {
            _memorySearchQuery = value;
            OnPropertyChanged();
            RefreshMemories();
        }
    }

    public string NewMemoryInput
    {
        get => _newMemoryInput;
        set { _newMemoryInput = value; OnPropertyChanged(); }
    }

    public string NewMemoryCategory
    {
        get => _newMemoryCategory;
        set { _newMemoryCategory = value; OnPropertyChanged(); }
    }

    public string ScratchNoteTitle
    {
        get => _scratchNoteTitle;
        set { _scratchNoteTitle = value; OnPropertyChanged(); }
    }

    public string ScratchNoteContent
    {
        get => _scratchNoteContent;
        set { _scratchNoteContent = value; OnPropertyChanged(); }
    }

    public string StatusNotice
    {
        get => _statusNotice;
        private set
        {
            _statusNotice = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasStatusNotice));
        }
    }

    public NoticeSeverity NoticeSeverity
    {
        get => _noticeSeverity;
        private set
        {
            if (_noticeSeverity == value)
                return;
            _noticeSeverity = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(NoticeSeverityTag));
        }
    }

    public string NoticeSeverityTag => _noticeSeverity.ToString();

    public bool HasStatusNotice => !string.IsNullOrWhiteSpace(_statusNotice);

    public string SelectedProfileTag
    {
        get => _selectedProfileTag;
        set
        {
            if (_selectedProfileTag == value || string.IsNullOrWhiteSpace(value))
                return;
            _selectedProfileTag = value;
            _host.Config.Config.ExecutionProfile = value;
            _host.Config.Save();
            _host.Database.AppendAudit("privacy", "execution_profile", "updated", $"Profile set to {value}");
            _ = _host.Sidecar.EnforceExecutionProfileAsync(_host.Config.Config.ResolveExecutionProfile());
            OnPropertyChanged();
            OnPropertyChanged(nameof(ExecutionProfileDisplay));
            OnPropertyChanged(nameof(ProfileLocalTag));
            OnPropertyChanged(nameof(ProfileHybridTag));
            OnPropertyChanged(nameof(ProfileCloudTag));
            OnPropertyChanged(nameof(ActiveProviderSummary));
            OnPropertyChanged(nameof(ActiveProviderTooltip));
            RefreshDiagnostics();
            RefreshStatus();
            RefreshAudit();
        }
    }

    public string KnowledgeFolderInput
    {
        get => _knowledgeFolderInput;
        set { _knowledgeFolderInput = value; OnPropertyChanged(); }
    }

    public string KnowledgeQuery
    {
        get => _knowledgeQuery;
        set { _knowledgeQuery = value; OnPropertyChanged(); }
    }

    public string ConnectorPathInput
    {
        get => _connectorPathInput;
        set { _connectorPathInput = value; OnPropertyChanged(); }
    }

    public int TotalKnowledgeDocs => _host.Knowledge.GetTotalDocumentCount();

    public VoiceSessionState VoiceState
    {
        get => _voiceState;
        private set
        {
            if (_voiceState == value)
                return;
            _voiceState = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(VoiceButtonLabel));
            OnPropertyChanged(nameof(VoiceStatusLabel));
            OnPropertyChanged(nameof(IsVoiceActive));
        }
    }

    public bool IsVoiceActive => _voiceState is VoiceSessionState.Listening or VoiceSessionState.Transcribing or VoiceSessionState.Thinking or VoiceSessionState.Speaking;

    public string VoiceButtonLabel => _voiceState == VoiceSessionState.Listening ? "Stop & Send" : "Voice";

    public string VoiceStatusLabel => _voiceState switch
    {
        VoiceSessionState.Listening => "Voice: Listening...",
        VoiceSessionState.Transcribing => "Voice: Transcribing...",
        VoiceSessionState.Thinking => "Voice: Thinking...",
        VoiceSessionState.Speaking => "Voice: Speaking...",
        VoiceSessionState.Error => "Voice: Attention",
        _ => "Voice Ready"
    };

    public string ExecutionProfileDisplay => _host.Config.Config.ResolveExecutionProfile() switch
    {
        ExecutionProfile.LocalOnly => "Local-Only (Zero Cloud)",
        ExecutionProfile.Hybrid => "Hybrid (Local + Cloud)",
        ExecutionProfile.Cloud => "Cloud Enabled",
        _ => "Local-Only"
    };

    public string VaultSummary
    {
        get => _vaultSummary;
        private set { _vaultSummary = value; OnPropertyChanged(); }
    }

    public string SidecarSummary
    {
        get => _sidecarSummary;
        private set { _sidecarSummary = value; OnPropertyChanged(); }
    }

    public string ContextBudgetLabel
    {
        get => _contextBudgetLabel;
        private set { _contextBudgetLabel = value; OnPropertyChanged(); }
    }

    public string UsageLedgerSummary
    {
        get => _usageLedgerSummary;
        private set { _usageLedgerSummary = value; OnPropertyChanged(); }
    }

    public string PluginsSummary
    {
        get => _pluginsSummary;
        private set { _pluginsSummary = value; OnPropertyChanged(); }
    }

    public string SyncSummary
    {
        get => _syncSummary;
        private set { _syncSummary = value; OnPropertyChanged(); }
    }

    public string NewAutomationName
    {
        get => _newAutomationName;
        set { _newAutomationName = value; OnPropertyChanged(); }
    }

    public string NewAutomationSchedule
    {
        get => _newAutomationSchedule;
        set { _newAutomationSchedule = value; OnPropertyChanged(); }
    }

    public IReadOnlyList<string> MemoryCategories { get; } = new[] { "fact", "preference", "profile", "event" };
    public IReadOnlyList<string> MemorySensitivityTiers { get; } = new[] { "Auto", "L0", "L1", "L2" };

    public string NewMemoryTier
    {
        get => _newMemoryTier;
        set
        {
            _newMemoryTier = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MemoryTierButtonLabel));
        }
    }

    public string MemoryTierButtonLabel => $"Tier: {_newMemoryTier}";

    public void CycleMemoryTier()
    {
        var idx = -1;
        for (var i = 0; i < MemorySensitivityTiers.Count; i++)
        {
            if (string.Equals(MemorySensitivityTiers[i], _newMemoryTier, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                break;
            }
        }
        NewMemoryTier = MemorySensitivityTiers[(idx + 1) % MemorySensitivityTiers.Count];
    }

    public bool HasPendingMemoryProposals => PendingMemoryProposals.Count > 0;

    public string MemoryVectorSummary
    {
        get => _memoryVectorSummary;
        private set { _memoryVectorSummary = value; OnPropertyChanged(); }
    }

    public string NewVaultTitle
    {
        get => _newVaultTitle;
        set { _newVaultTitle = value; OnPropertyChanged(); }
    }

    public string NewVaultSecret
    {
        get => _newVaultSecret;
        set { _newVaultSecret = value; OnPropertyChanged(); }
    }

    public string UnlockedVaultPreview
    {
        get => _unlockedVaultPreview;
        private set
        {
            _unlockedVaultPreview = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasUnlockedVaultPreview));
        }
    }

    public bool HasUnlockedVaultPreview => !string.IsNullOrEmpty(_unlockedVaultPreview);

    public bool IsEditingMemory => !string.IsNullOrEmpty(_editingMemoryId);

    public string EditingMemoryText
    {
        get => _editingMemoryText;
        set { _editingMemoryText = value; OnPropertyChanged(); }
    }

    public bool IsEditingApproval => !string.IsNullOrEmpty(_editingTaskId);

    public string EditingTaskPayload
    {
        get => _editingTaskPayload;
        set { _editingTaskPayload = value; OnPropertyChanged(); }
    }

    public AssistantHost Host => _host;

    public CommandCenterViewModel(
        AssistantHost host,
        Func<IChatService?>? getChatService = null,
        Func<BackendProcessManager?>? getBackend = null,
        MemoryService? legacyChatMemory = null,
        VoiceAssistantSessionService? voiceSessionOverride = null,
        Action? onWorkModeOrPetChanged = null)
    {
        _host = host;
        _getChatService = getChatService ?? (() => null);
        _getBackend = getBackend ?? (() => null);
        _legacyChatMemory = legacyChatMemory;
        _onWorkModeOrPetChanged = onWorkModeOrPetChanged;
        // Bind ONLY to a genuine STA WPF UI thread dispatcher (never a stray MTA ThreadPool dispatcher).
        _uiDispatcher = Thread.CurrentThread.GetApartmentState() == ApartmentState.STA
            ? System.Windows.Threading.Dispatcher.FromThread(Thread.CurrentThread)
            : null;

        _reminders = _host.Reminders;
        _broker = _host.Broker;
        _canonicalMemory = _host.CanonicalMemory;
        _knowledge = _host.Knowledge;
        _connectors = _host.Connectors;
        _contextCapture = _host.ContextCapture;
        _voiceSession = voiceSessionOverride ?? _host.VoiceSession;
        _sidecar = _host.Sidecar;

        _selectedProfileTag = _host.Config.Config.ExecutionProfile;
        _statusSnapshot = AssistantPresentationReducer.Reduce(
            _host.Config.Config.ResolveExecutionProfile(), false, false, false, 0, 0);

        LoadInitialConversation();
        RefreshAll();

        _reminders.RemindersChanged += OnHostRefreshAll;
        _broker.StateChanged += OnHostRefreshAll;
        _canonicalMemory.MemoriesChanged += OnHostRefreshAll;
        _knowledge.KnowledgeChanged += OnHostRefreshKnowledge;
        _connectors.ConnectorsChanged += OnHostRefreshConnectors;
        _contextCapture.AttachmentsChanged += OnHostRefreshContext;
        _voiceSession.StateChanged += OnVoiceStateChanged;
        _sidecar.HealthChanged += OnSidecarHealthChanged;
        ThemeService.ThemeChanged += OnThemeChanged;
    }

    private void DispatchUi(Action action)
    {
        if (_disposed || _host.IsDisposed)
            return;

        void ExecuteSafely()
        {
            if (_disposed || _host.IsDisposed)
                return;
            try
            {
                if (_uiDispatcher == null)
                {
                    lock (_refreshSync)
                    {
                        if (_disposed || _host.IsDisposed)
                            return;
                        action();
                    }
                }
                else
                {
                    action();
                }
            }
            catch (ObjectDisposedException)
            {
                // Host shut down concurrently while a UI refresh was queued.
            }
        }

        if (_uiDispatcher == null || _uiDispatcher.CheckAccess())
        {
            ExecuteSafely();
            return;
        }

        if (_uiDispatcher.HasShutdownStarted || _uiDispatcher.HasShutdownFinished)
            return;

        System.Windows.Threading.DispatcherOperation? op = null;
        op = _uiDispatcher.BeginInvoke(() =>
        {
            if (op != null)
            {
                lock (_pendingOps)
                {
                    _pendingOps.Remove(op);
                }
            }
            ExecuteSafely();
        });

        lock (_pendingOps)
        {
            if (_disposed)
            {
                op.Abort();
            }
            else if (op.Status == System.Windows.Threading.DispatcherOperationStatus.Pending)
            {
                _pendingOps.Add(op);
            }
        }
    }

    private void OnHostRefreshAll()
    {
        if (_suppressHostRefresh || _disposed || _host.IsDisposed)
            return;
        if (Interlocked.Exchange(ref _refreshAllQueued, 1) != 0)
            return;
        DispatchUi(() =>
        {
            Interlocked.Exchange(ref _refreshAllQueued, 0);
            RefreshAll();
        });
    }

    private void OnHostRefreshKnowledge()
    {
        if (_suppressHostRefresh || _disposed || _host.IsDisposed)
            return;
        DispatchUi(RefreshKnowledgeAndToday);
    }

    private void OnHostRefreshConnectors()
    {
        if (_suppressHostRefresh || _disposed || _host.IsDisposed)
            return;
        DispatchUi(RefreshConnectorsAndToday);
    }

    private void OnHostRefreshContext()
    {
        if (_suppressHostRefresh || _disposed || _host.IsDisposed)
            return;
        DispatchUi(RefreshContextAndStatus);
    }

    private void OnVoiceStateChanged(VoiceSessionState st) => DispatchUi(() => VoiceState = st);

    private void OnSidecarHealthChanged(SidecarHealthSnapshot _) => DispatchUi(() =>
    {
        RefreshDiagnostics();
        RefreshStatus();
    });

    private void OnThemeChanged(ResolvedTheme _) => DispatchUi(() =>
    {
        OnPropertyChanged(nameof(ActiveTheme));
        OnPropertyChanged(nameof(ThemeToggleGlyph));
        OnPropertyChanged(nameof(ThemeToggleLabel));
        OnPropertyChanged(nameof(ThemeToggleTooltip));
    });

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _activeChatCts?.Cancel();
        _activeChatCts?.Dispose();
        _activeChatCts = null;
        _reminders.RemindersChanged -= OnHostRefreshAll;
        _broker.StateChanged -= OnHostRefreshAll;
        _canonicalMemory.MemoriesChanged -= OnHostRefreshAll;
        _knowledge.KnowledgeChanged -= OnHostRefreshKnowledge;
        _connectors.ConnectorsChanged -= OnHostRefreshConnectors;
        _contextCapture.AttachmentsChanged -= OnHostRefreshContext;
        _voiceSession.StateChanged -= OnVoiceStateChanged;
        _sidecar.HealthChanged -= OnSidecarHealthChanged;
        ThemeService.ThemeChanged -= OnThemeChanged;

        lock (_pendingOps)
        {
            foreach (var op in _pendingOps)
            {
                op.Abort();
            }
            _pendingOps.Clear();
        }
    }

    public void RefreshAll()
    {
        if (_disposed || _host.IsDisposed)
            return;

        if (_uiDispatcher == null)
        {
            lock (_refreshSync)
            {
                if (_disposed || _host.IsDisposed)
                    return;
                RefreshAllCore();
            }
            return;
        }

        RefreshAllCore();
    }

    private void RefreshAllCore()
    {
        RefreshToday();
        RefreshContext();
        RefreshKnowledge();
        RefreshConnectors();
        RefreshApprovalsAndReceipts();
        RefreshAutomations();
        RefreshMemories();
        RefreshDiagnostics();
        RefreshContextBudget();
        RefreshAudit();
        RefreshStatus();
    }

    public void RefreshAutomations()
    {
        if (_disposed || _host.IsDisposed)
            return;
        AutomationRules.Clear();
        foreach (var rule in _host.Database.ListAutomationRules())
            AutomationRules.Add(rule);
        OnPropertyChanged(nameof(HasNoAutomations));
    }

    public void RefreshContextBudget(ContextBudgetSnapshot? overrideSnapshot = null)
    {
        if (_disposed || _host.IsDisposed)
            return;
        if (overrideSnapshot != null)
        {
            ContextBudgetLabel = overrideSnapshot.DisplayLabel;
            return;
        }
        var profile = ContextWindowManager.ResolveProfile(
            _host.Config.Config.AiProvider,
            _host.Config.Config.AiProvider switch
            {
                "ollama" => _host.Config.Config.OllamaChatModel,
                "antigravity" => _host.Config.Config.Antigravity.Model,
                _ => _host.Config.Config.OpenAiCompatModel
            });
        var snap = _host.ContextWindow.InspectThreadBudget(_selectedThread?.Id, profile);
        ContextBudgetLabel = snap.DisplayLabel;
    }

    public void CompactCurrentConversation()
    {
        if (_selectedThread == null)
            return;
        var rec = _host.ContextWindow.CompactThread(_selectedThread.Id, keepRecentCount: 4);
        RefreshContextBudget();
        StatusNotice = rec != null
            ? $"Compacted context (×{rec.CompactionCount}): {rec.OriginalTokenEstimate} -> {rec.CompactedTokenEstimate} est. tokens."
            : "Conversation is already concise — no compaction needed.";
        RefreshAudit();
    }

    public void AddAutomationRule(string? name = null, string? schedule = null, string actionPayload = "morning-standup")
    {
        var resolvedName = (name ?? NewAutomationName).Trim();
        var resolvedSchedule = (schedule ?? NewAutomationSchedule).Trim();
        if (string.IsNullOrWhiteSpace(resolvedName))
            resolvedName = "Scheduled Assistant Brief";
        if (string.IsNullOrWhiteSpace(resolvedSchedule))
            resolvedSchedule = "60m";

        var triggerKind = resolvedSchedule.Contains(':') ? "daily_time" : "interval";
        _host.Database.UpsertAutomationRule(new AutomationRuleRecord
        {
            Name = resolvedName,
            TriggerKind = triggerKind,
            ScheduleExpr = resolvedSchedule,
            ActionKind = "recipe",
            ActionPayload = actionPayload,
            Enabled = true
        });
        NewAutomationName = "";
        StatusNotice = $"Saved automation rule \"{resolvedName}\" ({triggerKind}: {resolvedSchedule}).";
        RefreshAutomations();
        RefreshAudit();
    }

    public void ToggleAutomationRule(string ruleId)
    {
        var rule = _host.Database.ListAutomationRules().FirstOrDefault(r => r.Id == ruleId);
        if (rule == null)
            return;
        rule.Enabled = !rule.Enabled;
        _host.Database.UpsertAutomationRule(rule);
        StatusNotice = rule.Enabled ? $"Enabled rule \"{rule.Name}\"." : $"Paused rule \"{rule.Name}\".";
        RefreshAutomations();
    }

    public void DeleteAutomationRule(string ruleId)
    {
        if (_host.Database.DeleteAutomationRule(ruleId))
        {
            StatusNotice = "Deleted automation rule.";
            RefreshAutomations();
        }
    }

    public void RunMemoryConsolidationNow()
    {
        var report = _host.MemoryConsolidation.ConsolidateNow();
        StatusNotice = $"Sleep-time consolidation done: {report.MergedDuplicates} merged, {report.LinksCreated} links, {report.DecayedEpisodicArchived} decayed.";
        RefreshMemories();
        RefreshAudit();
    }

    private void LoadInitialConversation()
    {
        RefreshConversationThreads();
        if (ConversationThreads.Count > 0)
        {
            _selectedThread = ConversationThreads[0];
            OnPropertyChanged(nameof(SelectedThread));
            LoadThreadMessages(_selectedThread.Id);
            return;
        }

        // Bootstrap first durable thread in SQLite assistant.db (migrating legacy chat memory if present)
        var initialThread = new ConversationThreadRecord { Title = "General Assistant" };
        _host.Database.UpsertConversationThread(initialThread);
        if (_legacyChatMemory != null)
        {
            _legacyChatMemory.Load();
            foreach (var msg in _legacyChatMemory.Messages.TakeLast(40))
            {
                _host.Database.AppendConversationMessage(new ConversationMessageRecord
                {
                    ThreadId = initialThread.Id,
                    Role = msg.Role,
                    Content = msg.Content,
                    ProviderLabel = msg.Role == "user" ? "" : "History",
                    CreatedAtUtc = msg.Timestamp.ToUniversalTime()
                });
            }
        }

        RefreshConversationThreads();
        _selectedThread = ConversationThreads.FirstOrDefault(t => t.Id == initialThread.Id) ?? initialThread;
        OnPropertyChanged(nameof(SelectedThread));
        LoadThreadMessages(_selectedThread.Id);
    }

    public void RefreshConversationThreads(string? searchQuery = null)
    {
        if (_disposed || _host.IsDisposed)
            return;
        var currentId = _selectedThread?.Id;
        var threads = _host.Database.ListConversationThreads(searchQuery);
        ConversationThreads.Clear();
        foreach (var t in threads)
            ConversationThreads.Add(t);
        if (currentId != null)
        {
            _selectedThread = ConversationThreads.FirstOrDefault(t => t.Id == currentId) ?? ConversationThreads.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedThread));
            NotifyIncognitoChanged();
        }
    }

    public ConversationThreadRecord StartNewConversation(string? title = null, bool isIncognito = false)
    {
        var thread = new ConversationThreadRecord
        {
            Title = string.IsNullOrWhiteSpace(title)
                ? (isIncognito ? $"Incognito {DateTime.Now:MM-dd HH:mm}" : $"Session {DateTime.Now:MM-dd HH:mm}")
                : title.Trim(),
            IsIncognito = isIncognito
        };
        _host.Database.UpsertConversationThread(thread);
        if (isIncognito)
            _host.Coordinator.SetThreadIncognitoState(thread.Id, true);
        RefreshConversationThreads();
        _selectedThread = ConversationThreads.FirstOrDefault(t => t.Id == thread.Id) ?? thread;
        OnPropertyChanged(nameof(SelectedThread));
        NotifyIncognitoChanged();
        LoadThreadMessages(_selectedThread.Id);
        RefreshContextBudget();
        SetStatusNotice(
            isIncognito
                ? $"Started incognito conversation \"{thread.Title}\" — new messages won't save memories or sync."
                : $"Started new conversation \"{thread.Title}\".",
            NoticeSeverity.Info);
        return thread;
    }

    public ConversationThreadRecord StartNewIncognitoConversation()
    {
        var thread = StartNewConversation(isIncognito: true);
        SelectedSection = CommandCenterSection.Conversation;
        return thread;
    }

    public bool ToggleActiveThreadIncognito()
    {
        if (_selectedThread == null)
            StartNewConversation("General Assistant");

        var active = _selectedThread!;
        var next = !IsActiveThreadIncognito;
        _host.Coordinator.SetThreadIncognitoState(active.Id, next);
        active.IsIncognito = next;
        RefreshConversationThreads();
        NotifyIncognitoChanged();
        SetStatusNotice(
            next
                ? "Incognito active for new messages — memory extraction, \"remember\", Sidecar writes, and sync are blocked."
                : "Incognito disabled for new messages — normal memory learning resumed.",
            NoticeSeverity.Info);
        RefreshAudit();
        return next;
    }

    public void ToggleWorkMode()
    {
        var targetMode = IsWorkMode ? "home" : "work";
        _host.Plugins.ApplyDeviceMode(targetMode, _host.Config.Config);
        _host.Config.Save();
        _onWorkModeOrPetChanged?.Invoke();

        SetStatusNotice(
            targetMode == "work"
                ? "Work PC Mode enabled — desktop pet, cat, screen awareness, and chatter disabled."
                : "Home Companion Mode restored — desktop pet and companion persona enabled.",
            NoticeSeverity.Info);
        NotifyModeAndStatusProperties();
        RefreshDiagnostics();
        RefreshAudit();
        RefreshStatus();
    }

    public void TogglePetVisibility()
    {
        _host.Config.Config.EnableDesktopPet = !_host.Config.Config.EnableDesktopPet;
        _host.Config.Save();
        _onWorkModeOrPetChanged?.Invoke();

        SetStatusNotice(
            _host.Config.Config.EnableDesktopPet
                ? "Desktop pet overlay shown."
                : "Desktop pet overlay hidden.",
            NoticeSeverity.Info);
        NotifyModeAndStatusProperties();
        RefreshDiagnostics();
        RefreshStatus();
    }

    public void ToggleTheme()
    {
        var next = ThemeService.ToggleDarkLightSetting(ThemeService.CurrentTheme);
        _host.Config.Config.Theme = next;
        _host.Config.Save();
        ThemeService.ApplyTheme(next, _host.Config.Config.ReduceMotion);
        OnPropertyChanged(nameof(ActiveTheme));
        OnPropertyChanged(nameof(ThemeToggleGlyph));
        OnPropertyChanged(nameof(ThemeToggleLabel));
        OnPropertyChanged(nameof(ThemeToggleTooltip));
    }

    public void DismissNotice()
    {
        StatusNotice = "";
    }

    private void NotifyIncognitoChanged()
    {
        OnPropertyChanged(nameof(IsActiveThreadIncognito));
        OnPropertyChanged(nameof(IncognitoPillLabel));
        OnPropertyChanged(nameof(IncognitoPillTag));
        OnPropertyChanged(nameof(IncognitoButtonTag));
    }

    private void NotifyModeAndStatusProperties()
    {
        OnPropertyChanged(nameof(IsWorkMode));
        OnPropertyChanged(nameof(IsPetVisible));
        OnPropertyChanged(nameof(WorkModePillLabel));
        OnPropertyChanged(nameof(WorkModePillTag));
        OnPropertyChanged(nameof(PetTogglePillLabel));
        OnPropertyChanged(nameof(PetTogglePillTag));
        OnPropertyChanged(nameof(ActiveProviderSummary));
        OnPropertyChanged(nameof(ActiveProviderTooltip));
        OnPropertyChanged(nameof(SyncStateSummary));
        OnPropertyChanged(nameof(SyncStateTag));
    }

    public bool DeleteCurrentConversation()
    {
        if (_selectedThread == null)
            return false;
        var removedId = _selectedThread.Id;
        var removedTitle = _selectedThread.Title;
        var ok = _host.Database.DeleteConversationThread(removedId);
        if (!ok)
            return false;

        _selectedThread = null;
        RefreshConversationThreads();
        if (ConversationThreads.Count == 0)
            StartNewConversation("General Assistant");
        else
            SelectedThread = ConversationThreads[0];
        StatusNotice = $"Deleted conversation \"{removedTitle}\".";
        return true;
    }

    private void LoadThreadMessages(string threadId)
    {
        Conversation.Clear();
        var records = _host.Database.ListConversationMessages(threadId);
        foreach (var m in records)
        {
            var citations = "";
            try
            {
                var list = JsonSerializer.Deserialize<List<string>>(m.CitationsJson);
                if (list is { Count: > 0 })
                    citations = string.Join("  ", list);
            }
            catch { }

            Conversation.Add(new ConversationMessageVm
            {
                Role = m.Role,
                Content = m.Content,
                ProviderLabel = m.ProviderLabel,
                LatencyMs = m.LatencyMs,
                CitationsText = citations,
                TimestampLabel = m.CreatedAtUtc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)
            });
        }

        OnPropertyChanged(nameof(HasNoConversation));
    }

    public void AddQuickReminder()
    {
        var input = QuickReminderInput.Trim();
        if (string.IsNullOrEmpty(input))
            return;

        var parsed = ReminderAndBriefService.TryParseNaturalReminder(input, DateTime.Now);
        ReminderItem created;
        if (parsed != null)
        {
            created = _host.Reminders.CreateReminder(parsed.Title, parsed.DueAtUtc, parsed.Recurrence, source: "today_quick_add");
        }
        else
        {
            created = _host.Reminders.CreateReminder(input, DateTime.UtcNow.AddHours(1), source: "today_quick_add");
        }

        QuickReminderInput = "";
        StatusNotice = $"Scheduled reminder \"{created.Title}\" for {created.DueDisplayLocal}.";
        RefreshAll();
    }

    public void CompleteReminder(string id)
    {
        if (_host.Reminders.CompleteReminder(id))
            StatusNotice = "Reminder marked complete.";
    }

    public void SnoozeReminder(string id, int minutes = 15)
    {
        if (_host.Reminders.SnoozeReminder(id, TimeSpan.FromMinutes(minutes)))
            StatusNotice = $"Reminder snoozed for {minutes} minutes.";
    }

    public void DeleteReminder(string id)
    {
        if (_host.Reminders.DeleteReminder(id))
            StatusNotice = "Reminder deleted.";
    }

    public void ImportIcs(string filePath)
    {
        var count = _host.Reminders.ImportIcsFile(filePath);
        StatusNotice = count > 0
            ? $"Imported {count} event(s) from calendar file."
            : "No valid VEVENT entries found in selected file.";
        RefreshAll();
    }

    public async Task SendChatAsync(string? overrideMessage = null)
    {
        var text = (overrideMessage ?? ChatInput).Trim();
        if (string.IsNullOrEmpty(text) || IsBusy)
            return;

        if (overrideMessage == null)
            ChatInput = "";

        // Capture prior history BEFORE adding current turn so cloud APIs never receive duplicate user turns
        if (_selectedThread == null)
            StartNewConversation("General Assistant");
        var activeThread = _selectedThread!;
        var priorHistory = _host.Database.ListConversationMessages(activeThread.Id, limit: 20)
            .Select(m => new ChatMessage(m.Role, !string.IsNullOrWhiteSpace(m.LlmSafeContent) ? m.LlmSafeContent : m.Content))
            .ToList();

        var isWorkMode = _host.ContextWindow.IsWorkModeActive();
        var turnIsIncognito = activeThread.IsIncognito || _host.Coordinator.IsThreadIncognito(activeThread.Id);
        var llmSafeUserText = ContextWindowManager.ScrubTextForCloudHistory(text, isWorkMode: isWorkMode);

        // V8.1.1 P0-02: Auto-title fresh threads strictly from scrubbed safe text (never raw first input!)
        if (priorHistory.Count == 0 && (activeThread.Title.StartsWith("Session ", StringComparison.Ordinal) || activeThread.Title == "General Assistant"))
        {
            activeThread.Title = ContextWindowManager.BuildSafeThreadTitle(
                text,
                isIncognito: turnIsIncognito,
                maxChars: 36);
            _host.Database.UpsertConversationThread(activeThread);
        }

        Conversation.Add(new ConversationMessageVm { Role = "user", Content = text });
        OnPropertyChanged(nameof(HasNoConversation));
        _host.Database.AppendConversationMessage(new ConversationMessageRecord
        {
            ThreadId = activeThread.Id,
            Role = "user",
            Content = text,
            LlmSafeContent = llmSafeUserText,
            ProviderLabel = "",
            IsIncognito = turnIsIncognito,
            EvidenceTainted = ContextWindowManager.ContainsUntrustedSourceMarker(text)
        });
        // V8.1.1 B2: NEVER write incognito turns into shared legacy pet chat history!
        if (!turnIsIncognito)
            _legacyChatMemory?.AddMessage(new ChatMessage("user", llmSafeUserText));

        IsBusy = true;
        _activeChatCts?.Cancel();
        _activeChatCts?.Dispose();
        _activeChatCts = new CancellationTokenSource();
        var turnCt = _activeChatCts.Token;
        RefreshStatus(isThinking: true);
        _suppressHostRefresh = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var assistantVm = new ConversationMessageVm
        {
            Role = "assistant",
            Content = "",
            ProviderLabel = "Streaming..."
        };
        var placeholderAdded = false;
        try
        {
            var effectiveChat = _host.Sidecar.CreateLiveChatService(threadId: activeThread.Id) ?? _getChatService();
            var resp = await _host.Coordinator.HandleUserInputStreamAsync(
                text,
                effectiveChat,
                priorHistory,
                onToken: chunk =>
                {
                    DispatchUi(() =>
                    {
                        if (!placeholderAdded)
                        {
                            Conversation.Add(assistantVm);
                            placeholderAdded = true;
                            OnPropertyChanged(nameof(HasNoConversation));
                        }
                        assistantVm.Content += chunk;
                    });
                },
                threadId: activeThread.Id,
                ct: turnCt,
                forceIncognito: turnIsIncognito);
            sw.Stop();

            var providerLabel = ResolveProviderLabel(resp, effectiveChat);
            var citationsText = resp.Citations.Count > 0 ? string.Join("  ", resp.Citations) : "";
            var latencyMs = Math.Max(1, (int)sw.ElapsedMilliseconds);

            var isStillSelected = _selectedThread?.Id == activeThread.Id;
            if (isStillSelected && !placeholderAdded)
            {
                Conversation.Add(assistantVm);
                OnPropertyChanged(nameof(HasNoConversation));
            }

            assistantVm.Content = resp.ReplyText;
            assistantVm.ProviderLabel = providerLabel;
            assistantVm.LatencyMs = latencyMs;
            assistantVm.CitationsText = citationsText;

            // V8.1 P0-02: Persist BOTH local restored display content AND pre-restore llm_safe_content!
            var llmSafeAssistantText = !string.IsNullOrWhiteSpace(resp.LlmSafeReplyText)
                ? resp.LlmSafeReplyText
                : ContextWindowManager.ScrubTextForCloudHistory(resp.ReplyText, isWorkMode: false);

            var replyIsIncognito = turnIsIncognito || _host.Coordinator.IsThreadIncognito(activeThread.Id);
            _host.Database.AppendConversationMessage(new ConversationMessageRecord
            {
                ThreadId = activeThread.Id,
                Role = "assistant",
                Content = resp.ReplyText,
                LlmSafeContent = llmSafeAssistantText,
                ProviderLabel = providerLabel,
                LatencyMs = latencyMs,
                CitationsJson = JsonSerializer.Serialize(resp.Citations),
                IsIncognito = replyIsIncognito,
                EvidenceTainted = resp.ContextWasTainted
            });

            // V8.1.1 B2: NEVER persist incognito turns into shared legacy pet chat history!
            if (!replyIsIncognito)
            {
                _legacyChatMemory?.AddMessage(new ChatMessage("assistant", llmSafeAssistantText));
                _legacyChatMemory?.Save();
            }
            RefreshConversationThreads();
            RefreshContextBudget(resp.ContextBudget);

            if (resp.CreatedApprovalTask != null)
            {
                SetStatusNotice($"Action \"{resp.CreatedApprovalTask.Title}\" queued for approval.", NoticeSeverity.Warning);
            }
            else if (resp.CreatedReminder != null)
            {
                SetStatusNotice($"Reminder \"{resp.CreatedReminder.Title}\" scheduled.", NoticeSeverity.Success);
            }

            if (_host.Config.Config.SpeakCommandCenterReplies &&
                _host.Config.Config.Tts.Enabled &&
                !string.IsNullOrWhiteSpace(resp.ReplyText))
            {
                _ = _host.VoiceSession.SpeakTextIfEnabledAsync(resp.ReplyText);
            }
        }
        catch (OperationCanceledException)
        {
            if (placeholderAdded && string.IsNullOrWhiteSpace(assistantVm.Content))
                Conversation.Remove(assistantVm);
            SetStatusNotice("Assistant response cancelled.", NoticeSeverity.Info);
        }
        finally
        {
            _activeChatCts?.Dispose();
            _activeChatCts = null;
            _suppressHostRefresh = false;
            IsBusy = false;
            OnPropertyChanged(nameof(HasNoConversation));
            NotifyIncognitoChanged();
            RefreshAll();
        }
    }

    public void CancelActiveChat()
    {
        if (_activeChatCts != null && !_activeChatCts.IsCancellationRequested)
            _activeChatCts.Cancel();
    }

    public async Task SendToAntigravityAsync(string? overrideMessage = null)
    {
        var raw = (overrideMessage ?? ChatInput).Trim();
        if (string.IsNullOrEmpty(raw))
        {
            raw = "Summarize my current Aemeath context, memories, and open tasks, and propose next steps.";
        }
        await SendChatAsync($"/antigravity {raw}");
        if (overrideMessage == null)
            ChatInput = "";
    }

    private string ResolveProviderLabel(AssistantTurnResponse resp, IChatService? effectiveChat)
    {
        if (resp.Citations.Any(c => c.Contains("Antigravity", StringComparison.OrdinalIgnoreCase)))
            return "Antigravity";

        if (resp.HandledLocally)
        {
            if (resp.Citations.Any(c => c.Contains("Ollama", StringComparison.OrdinalIgnoreCase)))
                return "Local Ollama";
            if (resp.Citations.Any(c => c.Contains("Loopback", StringComparison.OrdinalIgnoreCase)))
                return "Local Loopback LLM";
            return "Local";
        }

        if (effectiveChat is BackendAgentService)
            return "Python Sidecar";
        if (effectiveChat is AntigravityChatService)
            return "Antigravity";
        if (effectiveChat is OllamaChatService)
            return "Local Ollama";
        if (effectiveChat is OpenAiCompatibleChatService)
            return "OpenAI-Compat";
        if (effectiveChat is GeminiApiService)
            return "Gemini";
        if (effectiveChat is ClaudeApiService)
            return "Claude";
        if (effectiveChat is ProxyApiService)
            return "Proxy";

        return _host.Config.Config.AiProvider switch
        {
            "antigravity" => "Antigravity",
            "gemini" => "Gemini",
            "claude" => "Claude",
            "openai_compat" => "OpenAI-Compat",
            "ollama" => "Local Ollama",
            "proxy" => "Proxy",
            _ => "Cloud"
        };
    }

    public void SetStatusNotice(string message, NoticeSeverity severity = NoticeSeverity.Success)
    {
        NoticeSeverity = severity;
        StatusNotice = message;
    }

    public void CaptureActiveWindow(IntPtr excludeHwnd)
    {
        var res = _host.ContextCapture.CaptureActiveWindowUiaText(excludeHwnd);
        StatusNotice = res.Message;
        RefreshContextAndStatus();
    }

    public void CaptureScreenshot()
    {
        var res = _host.ContextCapture.CaptureExplicitScreenshot();
        StatusNotice = res.Message;
        RefreshContextAndStatus();
    }

    public async Task CaptureScreenshotAsync()
    {
        var res = await Task.Run(() => _host.ContextCapture.CaptureExplicitScreenshotAsync(runOfflineOcr: true));
        StatusNotice = res.Message;
        RefreshContextAndStatus();
    }

    public void AttachClipboard(string? explicitOverride = null)
    {
        var res = _host.ContextCapture.AttachClipboardText(explicitOverride);
        StatusNotice = res.Message;
        RefreshContextAndStatus();
    }

    public void AttachFile(string filePath)
    {
        var res = _host.ContextCapture.AttachLocalFile(filePath);
        StatusNotice = res.Message;
        RefreshContextAndStatus();
    }

    public void RemoveAttachment(string id)
    {
        _host.ContextCapture.RemoveAttachment(id);
        StatusNotice = "Context attachment removed.";
    }

    public void ClearAllContext()
    {
        _host.ContextCapture.ClearAll();
        StatusNotice = "Context capture stopped and all snapshots cleared.";
    }

    public async Task ProposeScratchNoteAsync()
    {
        var title = ScratchNoteTitle.Trim();
        var body = ScratchNoteContent.Trim();
        if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(body))
        {
            SetStatusNotice("Enter both a note title and content before proposing.", NoticeSeverity.Warning);
            return;
        }

        var payload = JsonSerializer.Serialize(new ScratchNotePayload(title, body));
        var res = await _host.Broker.SubmitAsync(
            ScratchNoteCapabilityHandler.Id,
            $"Save scratch note: {title}",
            payload);

        ScratchNoteTitle = "";
        ScratchNoteContent = "";
        SetStatusNotice($"Queued reversible note action ({res.Task.Id}) for your approval.", NoticeSeverity.Success);
        RefreshAll();
    }

    public async Task ApproveTaskAsync(string taskId, string? editedPayload = null)
    {
        var receipt = await _host.Broker.ApproveAndExecuteAsync(taskId, editedPayload);
        if (receipt != null)
            SetStatusNotice($"Executed: {receipt.Summary}", NoticeSeverity.Success);
        else
            SetStatusNotice("Unable to execute task (check Tasks & Approvals).", NoticeSeverity.Warning);
        RefreshAll();
    }

    public void RejectTask(string taskId)
    {
        if (_host.Broker.Reject(taskId))
            SetStatusNotice("Action rejected and cancelled.", NoticeSeverity.Info);
        RefreshAll();
    }

    public async Task UndoReceiptAsync(string receiptId)
    {
        var ok = await _host.Broker.UndoReceiptAsync(receiptId);
        SetStatusNotice(
            ok ? "Action undone and previous state restored." : "Undo unavailable for this receipt.",
            ok ? NoticeSeverity.Success : NoticeSeverity.Warning);
        RefreshAll();
    }

    public void AddCanonicalMemory()
    {
        var text = NewMemoryInput.Trim();
        if (string.IsNullOrEmpty(text))
            return;

        var explicitTier = string.Equals(NewMemoryTier, "Auto", StringComparison.OrdinalIgnoreCase)
            ? null
            : NewMemoryTier;
        var saved = _host.CanonicalMemory.AddMemory(
            text,
            NewMemoryCategory,
            provenance: "user",
            sensitivityTier: explicitTier);
        NewMemoryInput = "";
        StatusNotice = saved != null
            ? $"Saved canonical memory ({saved.TierBadge}, rev {saved.Revision})."
            : "Item was either isolated into L3 Knowledge Vault or blocked by a 'Prevent re-learning' tombstone.";
        RefreshAll();
    }

    public async Task ApproveMemoryProposalAsync(string proposalId)
    {
        var saved = await _host.CanonicalMemory.ApprovePendingProposalAsync(proposalId);
        StatusNotice = saved != null
            ? $"Confirmed & encrypted L2 private memory (rev {saved.Revision})."
            : "Could not approve memory proposal.";
        RefreshAll();
    }

    public void RejectMemoryProposal(string proposalId, bool preventRelearn = true)
    {
        if (_host.CanonicalMemory.RejectPendingProposal(proposalId, preventRelearn))
        {
            StatusNotice = preventRelearn
                ? "Private memory proposal rejected and blocked from re-learning."
                : "Private memory proposal dismissed.";
        }
        RefreshAll();
    }

    public async Task ReindexMemoryVectorsAsync()
    {
        var count = await _host.CanonicalMemory.ReindexVectorsAsync();
        StatusNotice = $"Indexed {count} active memory vector(s) ({_host.MemoryVectorIndex.ActiveModelId}).";
        RefreshMemories();
        RefreshAudit();
    }

    public void ExportMemoryMarkdown(string filePath)
    {
        var md = _host.CanonicalMemory.ExportReadableMarkdown(includeDecryptedL2: false);
        File.WriteAllText(filePath, md, System.Text.Encoding.UTF8);
        StatusNotice = $"Exported readable MEMORY.md to {filePath} (L2 masked, L3 vault excluded).";
        RefreshAudit();
    }

    public void AddVaultSecret()
    {
        var title = NewVaultTitle.Trim();
        var secret = NewVaultSecret.Trim();
        if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(secret))
        {
            SetStatusNotice("Enter both a title and secret content for the L3 Knowledge Vault.", NoticeSeverity.Warning);
            return;
        }

        var entry = _host.CanonicalMemory.AddVaultEntry(title, "private_note", secret);
        NewVaultTitle = "";
        NewVaultSecret = "";
        SetStatusNotice(
            entry != null
                ? $"Encrypted & stored \"{entry.Title}\" in L3 Knowledge Vault (zero vector, zero auto-recall)."
                : "Unable to store L3 Vault entry.",
            entry != null ? NoticeSeverity.Success : NoticeSeverity.Error);
        RefreshMemories();
        RefreshAudit();
    }

    public void UnlockVaultSecret(string id)
    {
        var entry = VaultEntries.FirstOrDefault(v => v.Id == id);
        var plain = _host.CanonicalMemory.UnlockVaultEntry(id);
        UnlockedVaultPreview = plain != null
            ? $"[{entry?.Title ?? id}] {plain}"
            : "";
        SetStatusNotice(
            plain != null
                ? $"Unlocked L3 Vault entry \"{entry?.Title ?? id}\" locally in RAM."
                : "Failed to decrypt L3 Vault entry.",
            plain != null ? NoticeSeverity.Info : NoticeSeverity.Error);
        RefreshAudit();
    }

    public void LockVaultSecrets(bool silent = false)
    {
        UnlockedVaultPreview = "";
        if (!silent)
            SetStatusNotice("Locked L3 Knowledge Vault preview.", NoticeSeverity.Info);
    }

    public void DeleteVaultSecret(string id)
    {
        if (_host.CanonicalMemory.DeleteVaultEntry(id))
        {
            UnlockedVaultPreview = "";
            StatusNotice = "Deleted L3 Knowledge Vault entry.";
        }
        RefreshMemories();
        RefreshAudit();
    }

    public void UpdateCanonicalMemory(string id, string newContent)
    {
        if (_host.CanonicalMemory.UpdateMemory(id, newContent))
            StatusNotice = "Memory updated.";
        RefreshAll();
    }

    public async Task ForgetCanonicalMemoryAsync(string id, bool preventRelearn = true)
    {
        if (await _host.CanonicalMemory.ForgetMemoryAsync(id, preventRelearn))
        {
            StatusNotice = preventRelearn
                ? "Memory forgotten and blocked from re-learning."
                : "Memory deleted.";
        }
        RefreshAll();
    }

    public void BeginEditMemory(string id)
    {
        var item = Memories.FirstOrDefault(m => m.Id == id);
        if (item == null)
            return;
        _editingMemoryId = item.Id;
        _editingMemoryText = item.Content;
        OnPropertyChanged(nameof(IsEditingMemory));
        OnPropertyChanged(nameof(EditingMemoryText));
    }

    public void SaveEditMemory()
    {
        if (string.IsNullOrEmpty(_editingMemoryId) || string.IsNullOrWhiteSpace(_editingMemoryText))
            return;

        var ok = _host.CanonicalMemory.UpdateMemory(_editingMemoryId, _editingMemoryText);
        StatusNotice = ok
            ? "Canonical memory updated."
            : "Update blocked by L3 vault secret protection or a 'Prevent re-learning' tombstone.";
        CancelEditMemory();
        RefreshAll();
    }

    /// <summary>
    /// Bi-temporal evolution: archives the older memory with valid_until_utc and records the new active fact.
    /// </summary>
    public void EvolveEditMemory()
    {
        if (string.IsNullOrEmpty(_editingMemoryId) || string.IsNullOrWhiteSpace(_editingMemoryText))
            return;

        var evolved = _host.CanonicalMemory.SupersedeMemory(_editingMemoryId, _editingMemoryText);
        StatusNotice = evolved != null
            ? $"Memory evolved (bi-temporal history preserved, rev #{evolved.Revision})."
            : "Memory evolution blocked by a 'Prevent re-learning' tombstone.";
        CancelEditMemory();
        RefreshAll();
    }

    public void CancelEditMemory()
    {
        _editingMemoryId = null;
        _editingMemoryText = "";
        OnPropertyChanged(nameof(IsEditingMemory));
        OnPropertyChanged(nameof(EditingMemoryText));
    }

    public void BeginEditApproval(string taskId)
    {
        var task = PendingApprovals.FirstOrDefault(t => t.Id == taskId);
        if (task == null)
            return;
        _editingTaskId = task.Id;
        _editingTaskPayload = task.PayloadJson;
        OnPropertyChanged(nameof(IsEditingApproval));
        OnPropertyChanged(nameof(EditingTaskPayload));
    }

    public async Task ApproveEditedTaskAsync()
    {
        if (string.IsNullOrEmpty(_editingTaskId))
            return;
        var id = _editingTaskId;
        var edited = _editingTaskPayload;
        CancelEditApproval();
        await ApproveTaskAsync(id, edited);
    }

    public void CancelEditApproval()
    {
        _editingTaskId = null;
        _editingTaskPayload = "";
        OnPropertyChanged(nameof(IsEditingApproval));
        OnPropertyChanged(nameof(EditingTaskPayload));
    }

    // --- Workflow Recipes (Multi-Step Local Macros) ---

    public async Task RunRecipeAsync(string recipeId)
    {
        var res = await _host.Recipes.RunRecipeAsync(recipeId);
        StatusNotice = res.Summary;
        RefreshAll();
    }

    // --- Portable Backup Export & Restore (.zip) ---

    public void ExportBackupZip(string destinationZipPath)
    {
        var res = _host.Backup.ExportBackupZip(destinationZipPath);
        StatusNotice = res.Message;
        RefreshAudit();
    }

    public void RestoreBackupZip(string sourceZipPath)
    {
        var res = _host.Backup.VerifyAndRestoreBackupZip(sourceZipPath);
        StatusNotice = res.Message;
        RefreshAll();
    }

    // --- Async Off-UI-Thread Indexing & Connector Sync ---

    public async Task AddKnowledgeFolderAsync(string? explicitPath = null)
    {
        var path = (explicitPath ?? KnowledgeFolderInput).Trim();
        if (string.IsNullOrEmpty(path))
            return;

        _suppressHostRefresh = true;
        try
        {
            var report = await Task.Run(() => _host.Knowledge.AddAndIndexFolder(path));
            StatusNotice = report.Message;
            if (report.Succeeded && explicitPath == null)
                KnowledgeFolderInput = "";
        }
        finally
        {
            _suppressHostRefresh = false;
            RefreshKnowledgeAndToday();
        }
    }

    public async Task ReindexKnowledgeAsync()
    {
        _suppressHostRefresh = true;
        try
        {
            var report = await Task.Run(() => _host.Knowledge.ReindexAll());
            StatusNotice = report.Message;
        }
        finally
        {
            _suppressHostRefresh = false;
            RefreshKnowledgeAndToday();
        }
    }

    public async Task SyncConnectorsAsync()
    {
        _suppressHostRefresh = true;
        try
        {
            var report = await Task.Run(() => _host.Connectors.SyncAllSources());
            StatusNotice = report.Message;
        }
        finally
        {
            _suppressHostRefresh = false;
            RefreshConnectorsAndToday();
        }
    }

    // --- Local Knowledge Base (RAG) Commands ---

    public void AddKnowledgeFolder(string? explicitPath = null)
    {
        var path = (explicitPath ?? KnowledgeFolderInput).Trim();
        if (string.IsNullOrEmpty(path))
            return;

        var report = _host.Knowledge.AddAndIndexFolder(path);
        StatusNotice = report.Message;
        if (report.Succeeded && explicitPath == null)
            KnowledgeFolderInput = "";
        RefreshKnowledgeAndToday();
    }

    public void ReindexKnowledge()
    {
        var report = _host.Knowledge.ReindexAll();
        StatusNotice = report.Message;
        RefreshKnowledgeAndToday();
    }

    public void RemoveKnowledgeRoot(string rootId)
    {
        if (_host.Knowledge.RemoveFolder(rootId))
            StatusNotice = "Knowledge folder removed from index.";
        RefreshKnowledgeAndToday();
    }

    public void SearchKnowledge(string? explicitQuery = null)
    {
        var q = (explicitQuery ?? KnowledgeQuery).Trim();
        _lastKnowledgeQuery = q;
        KnowledgeSearchResults.Clear();
        if (string.IsNullOrEmpty(q))
        {
            OnPropertyChanged(nameof(HasNoKnowledgeHits));
            OnPropertyChanged(nameof(KnowledgeZeroHitText));
            return;
        }

        foreach (var hit in _host.Knowledge.Search(q, limit: 8))
            KnowledgeSearchResults.Add(hit);

        OnPropertyChanged(nameof(HasNoKnowledgeHits));
        OnPropertyChanged(nameof(KnowledgeZeroHitText));
        SetStatusNotice(
            KnowledgeSearchResults.Count > 0
                ? $"Found {KnowledgeSearchResults.Count} local document match(es) for \"{q}\"."
                : $"No indexed documents matched \"{q}\".",
            NoticeSeverity.Info);
        RefreshAudit();
    }

    public async Task SearchKnowledgeAsync(string? explicitQuery = null)
    {
        var q = (explicitQuery ?? KnowledgeQuery).Trim();
        _lastKnowledgeQuery = q;
        KnowledgeSearchResults.Clear();
        if (string.IsNullOrEmpty(q))
        {
            OnPropertyChanged(nameof(HasNoKnowledgeHits));
            OnPropertyChanged(nameof(KnowledgeZeroHitText));
            return;
        }

        var hits = await _host.Knowledge.SearchAsync(q, limit: 8);
        foreach (var hit in hits)
            KnowledgeSearchResults.Add(hit);

        OnPropertyChanged(nameof(HasNoKnowledgeHits));
        OnPropertyChanged(nameof(KnowledgeZeroHitText));
        var telemetry = _host.Knowledge.LastTelemetry;
        var suffix = telemetry != null ? $" ({telemetry.SummaryLabel})" : "";
        SetStatusNotice(
            KnowledgeSearchResults.Count > 0
                ? $"Found {KnowledgeSearchResults.Count} local document match(es) for \"{q}\"{suffix}."
                : $"No indexed documents matched \"{q}\".",
            NoticeSeverity.Info);
        RefreshAudit();
    }

    // --- Read-Only Calendar & Mail Connector Commands ---

    public void AddCalendarConnector(string? explicitPath = null)
    {
        var path = (explicitPath ?? ConnectorPathInput).Trim();
        if (string.IsNullOrEmpty(path))
            return;

        var report = _host.Connectors.AddCalendarSource(path);
        StatusNotice = report.Message;
        if (report.Succeeded && explicitPath == null)
            ConnectorPathInput = "";
        RefreshConnectorsAndToday();
    }

    public void AddMailConnector(string? explicitPath = null)
    {
        var path = (explicitPath ?? ConnectorPathInput).Trim();
        if (string.IsNullOrEmpty(path))
            return;

        var report = _host.Connectors.AddMailSource(path);
        StatusNotice = report.Message;
        if (report.Succeeded && explicitPath == null)
            ConnectorPathInput = "";
        RefreshConnectorsAndToday();
    }

    public void SyncConnectors()
    {
        var report = _host.Connectors.SyncAllSources();
        StatusNotice = report.Message;
        RefreshConnectorsAndToday();
    }

    public void RemoveConnectorSource(string sourceId)
    {
        if (_host.Connectors.RemoveSource(sourceId))
            StatusNotice = "Read-only connector source removed.";
        RefreshConnectorsAndToday();
    }

    public void CreateFollowUpFromMail(string mailItemId)
    {
        var created = _host.Connectors.CreateFollowUpReminderFromMail(mailItemId);
        StatusNotice = created != null
            ? $"Created local follow-up reminder: \"{created.Title}\"."
            : "Unable to create reminder for selected mail.";
        RefreshAll();
    }

    public async Task ProposeReplyDraftFromMailAsync(string mailItemId)
    {
        var sub = await _host.Connectors.ProposeReplyDraftFromMailAsync(mailItemId);
        StatusNotice = sub != null
            ? $"Queued reversible reply draft ({sub.Task.Id}) in Tasks & Approvals (read-only connector never auto-sends)."
            : "Unable to draft reply for selected mail.";
        RefreshAll();
    }

    // --- Real-Time Voice Commands ---

    private ConversationThreadRecord? _voiceRecordingThread;
    private bool _voiceRecordingWasIncognito;
    private long _voiceSessionSeq;
    private long _activeVoiceSessionId;

    public async Task ToggleVoiceListeningAsync()
    {
        if (_voiceSession.State == VoiceSessionState.Listening)
        {
            // V8.1.1 P0-04, B2 & Round 4: Use the thread and incognito flag captured at StartListening() time,
            // guarded by a monotonic session ID so an overlapping new recording's binding is NEVER cleared
            // by an older Stop turn's finally block!
            ConversationThreadRecord activeThread;
            bool wasIncognito;
            var capturedSessionId = _activeVoiceSessionId;
            try
            {
                if (_voiceRecordingThread != null)
                {
                    activeThread = _voiceRecordingThread;
                    wasIncognito = _voiceRecordingWasIncognito
                        || activeThread.IsIncognito
                        || _host.Coordinator.IsThreadIncognito(activeThread.Id);
                }
                else
                {
                    if (_selectedThread == null)
                        StartNewConversation("General Assistant");
                    activeThread = _selectedThread!;
                    wasIncognito = activeThread.IsIncognito || _host.Coordinator.IsThreadIncognito(activeThread.Id);
                }

                var threadHistory = _host.Database.ListConversationMessages(activeThread.Id, limit: 20)
                    .Select(m => new ChatMessage(m.Role, !string.IsNullOrWhiteSpace(m.LlmSafeContent) ? m.LlmSafeContent : m.Content))
                    .ToList();
                var result = await _voiceSession.StopListeningAndProcessAsync(
                    _host.Sidecar.CreateLiveChatService(threadId: activeThread.Id) ?? _getChatService(),
                    threadHistory,
                    threadId: activeThread.Id,
                    forceIncognito: wasIncognito);
                ApplyVoiceResultToConversation(result, activeThread, wasIncognito);
            }
            finally
            {
                if (capturedSessionId != 0 && _activeVoiceSessionId == capturedSessionId)
                {
                    _voiceRecordingThread = null;
                    _voiceRecordingWasIncognito = false;
                    _activeVoiceSessionId = 0;
                }
            }
            return;
        }

        if (_selectedThread == null)
            StartNewConversation("General Assistant");
        var capturedThread = _selectedThread!;
        var capturedIncognito = capturedThread.IsIncognito || _host.Coordinator.IsThreadIncognito(capturedThread.Id);

        if (_voiceSession.StartListening())
        {
            _activeVoiceSessionId = Interlocked.Increment(ref _voiceSessionSeq);
            _voiceRecordingThread = capturedThread;
            _voiceRecordingWasIncognito = capturedIncognito;
            StatusNotice = "Listening via microphone... Click 'Stop & Send' when finished.";
        }
        else
        {
            _activeVoiceSessionId = 0;
            _voiceRecordingThread = null;
            _voiceRecordingWasIncognito = false;
            StatusNotice = _voiceSession.LastError;
        }
        RefreshAudit();
    }

    public void StopVoice()
    {
        _activeVoiceSessionId = 0;
        _voiceRecordingThread = null;
        _voiceRecordingWasIncognito = false;
        _voiceSession.Interrupt();
        StatusNotice = "Voice interaction interrupted.";
        RefreshAudit();
    }

    internal void ApplyVoiceResultToConversation(
        VoiceTurnResult result,
        ConversationThreadRecord targetThread,
        bool wasIncognito)
    {
        var isWorkMode = _host.ContextWindow.IsWorkModeActive();
        var effectiveIncognito = wasIncognito
            || targetThread.IsIncognito
            || _host.Coordinator.IsThreadIncognito(targetThread.Id);
        var isTargetVisible = _selectedThread?.Id == targetThread.Id;

        // V8.1.1 Round 5 P0-04: Never persist a transcript from a failed/cancelled voice turn into SQLite or UI!
        if (result.Succeeded && !string.IsNullOrWhiteSpace(result.Transcript))
        {
            var userContent = $"[Voice] {result.Transcript}";
            if (isTargetVisible)
            {
                Conversation.Add(new ConversationMessageVm
                {
                    Role = "user",
                    Content = userContent
                });
            }
            _host.Database.AppendConversationMessage(new ConversationMessageRecord
            {
                ThreadId = targetThread.Id,
                Role = "user",
                Content = userContent,
                LlmSafeContent = ContextWindowManager.ScrubTextForCloudHistory(userContent, isWorkMode),
                ProviderLabel = "Voice",
                IsIncognito = effectiveIncognito,
                EvidenceTainted = ContextWindowManager.ContainsUntrustedSourceMarker(userContent)
            });
        }

        if (result.Succeeded && !string.IsNullOrWhiteSpace(result.ReplyText))
        {
            if (isTargetVisible)
            {
                Conversation.Add(new ConversationMessageVm
                {
                    Role = "assistant",
                    Content = result.ReplyText,
                    ProviderLabel = result.SpokenOutLoud ? "Voice + TTS" : "Voice",
                    CitationsText = result.Citations.Count > 0 ? string.Join("  ", result.Citations) : ""
                });
            }
            _host.Database.AppendConversationMessage(new ConversationMessageRecord
            {
                ThreadId = targetThread.Id,
                Role = "assistant",
                Content = result.ReplyText,
                LlmSafeContent = !string.IsNullOrWhiteSpace(result.LlmSafeReplyText)
                    ? result.LlmSafeReplyText
                    : ContextWindowManager.ScrubTextForCloudHistory(result.ReplyText, isWorkMode),
                ProviderLabel = result.SpokenOutLoud ? "Voice + TTS" : "Voice",
                CitationsJson = JsonSerializer.Serialize(result.Citations),
                IsIncognito = effectiveIncognito,
                EvidenceTainted = result.ContextWasTainted
            });
            StatusNotice = result.SpokenOutLoud
                ? "Voice turn completed and spoken aloud."
                : "Voice turn completed.";
        }
        else if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            StatusNotice = result.ErrorMessage;
        }

        RefreshConversationThreads();
        RefreshAll();
    }

    // --- V6 Daily Schedule Planner, Feishu Assistant & Cross-Device Sync Controls ---

    public async Task GenerateDailySchedulePlanAsync()
    {
        IsPlanningBusy = true;
        try
        {
            var activeChat = _host.Sidecar.CreateLiveChatService() ?? _getChatService();
            var (plan, narrative) = await _host.DailyPlanner.BuildAiEnhancedPlanAsync(activeChat).ConfigureAwait(false);
            DispatchUi(() =>
            {
                BriefSummary = narrative;
                SetStatusNotice($"Daily schedule ready: {plan.Blocks.Count} block(s), {plan.FreeSlots.Count} focus slot(s).", NoticeSeverity.Success);
            });
        }
        finally
        {
            DispatchUi(() => IsPlanningBusy = false);
        }
    }

    public void RolloverOverdueReminders()
    {
        var rolled = _host.DailyPlanner.RolloverOverdueReminders();
        SetStatusNotice(
            rolled.Count > 0
                ? $"Rolled over {rolled.Count} overdue reminder(s) onto today."
                : "No overdue reminders from prior days to roll over.",
            NoticeSeverity.Info);
        RefreshAll();
    }

    public async Task SaveDailyPlanNoteAsync()
    {
        var plan = _host.DailyPlanner.BuildDailyPlan();
        var submitted = await _host.DailyPlanner.ProposePlanScratchNoteAsync(plan).ConfigureAwait(false);
        DispatchUi(() =>
        {
            SetStatusNotice(
                submitted.Task != null
                    ? $"Queued reversible R1 Daily Plan note \"{submitted.Task.Title}\" in Tasks & Approvals."
                    : "Daily Plan note was already queued.",
                NoticeSeverity.Success);
            RefreshApprovalsAndReceipts();
            RefreshStatus();
            SelectedSection = CommandCenterSection.Approvals;
        });
    }

    public async Task SyncFeishuCalendarAsync()
    {
        IsPlanningBusy = true;
        try
        {
            var result = await _host.Feishu.SyncCalendarReadOnlyAsync().ConfigureAwait(false);
            DispatchUi(() =>
            {
                SetStatusNotice(result.Message, result.Succeeded ? NoticeSeverity.Success : NoticeSeverity.Warning);
                RefreshConnectorsAndToday();
                RefreshDiagnostics();
            });
        }
        finally
        {
            DispatchUi(() => IsPlanningBusy = false);
        }
    }

    public async Task SendDailyPlanToFeishuAsync()
    {
        var plan = _host.DailyPlanner.BuildDailyPlan();
        var submitted = await _host.DailyPlanner.ProposeFeishuDailyBriefAsync(plan).ConfigureAwait(false);
        DispatchUi(() =>
        {
            if (submitted.Task.State == AssistantTaskState.Cancelled)
            {
                SetStatusNotice($"Blocked by Execution Profile: {submitted.Policy.Reason}", NoticeSeverity.Warning);
                RefreshAudit();
                return;
            }
            SetStatusNotice($"Queued R3 Feishu Daily Plan card \"{submitted.Task.Title}\" in Tasks & Approvals.", NoticeSeverity.Warning);
            RefreshApprovalsAndReceipts();
            RefreshStatus();
            SelectedSection = CommandCenterSection.Approvals;
        });
    }

    public void SyncDevicesNow()
    {
        var report = _host.CrossDeviceSync.SyncNow();
        SetStatusNotice(report.Message, report.Succeeded ? NoticeSeverity.Success : NoticeSeverity.Warning);
        RefreshAll();
    }

    // --- Live Python Sidecar Controls ---

    public async Task StartSidecarAsync()
    {
        var snap = await _host.Sidecar.StartOrReconnectAsync();
        StatusNotice = snap.StatusSummary;
        RefreshDiagnostics();
        RefreshStatus();
        RefreshAudit();
    }

    public async Task StopSidecarAsync()
    {
        var snap = await _host.Sidecar.StopAsync();
        StatusNotice = snap.StatusSummary;
        RefreshDiagnostics();
        RefreshStatus();
        RefreshAudit();
    }

    public async Task ProbeSidecarAsync()
    {
        var snap = await _host.Sidecar.ProbeAsync();
        StatusNotice = snap.StatusSummary;
        RefreshDiagnostics();
        RefreshStatus();
    }

    private void RefreshKnowledge()
    {
        KnowledgeRoots.Clear();
        foreach (var r in _host.Knowledge.ListRoots())
            KnowledgeRoots.Add(r);
        OnPropertyChanged(nameof(TotalKnowledgeDocs));
        OnPropertyChanged(nameof(HasNoKnowledgeRoots));
    }

    private void RefreshKnowledgeAndToday()
    {
        RefreshKnowledge();
        RefreshToday();
        RefreshAudit();
    }

    private void RefreshConnectors()
    {
        ConnectorSources.Clear();
        foreach (var s in _host.Connectors.ListSources())
            ConnectorSources.Add(s);

        CalendarEvents.Clear();
        foreach (var ev in _host.Connectors.ListCalendarEvents(15))
            CalendarEvents.Add(ev);

        MailMessages.Clear();
        foreach (var m in _host.Connectors.ListMailMessages(limit: 15))
            MailMessages.Add(m);

        OnPropertyChanged(nameof(HasNoConnectors));
    }

    private void RefreshConnectorsAndToday()
    {
        RefreshConnectors();
        RefreshToday();
        RefreshAudit();
    }

    private void RefreshToday()
    {
        var brief = _host.Reminders.BuildDailyBrief();
        BriefGreeting = $"{brief.Greeting} ({brief.GeneratedAtLocal:HH:mm})";
        var lines = brief.ToMarkdownSummary().Split('\n');
        BriefSummary = lines.Length > 1
            ? string.Join('\n', lines.Skip(1)).Trim()
            : brief.ToMarkdownSummary();

        _overdueCount = brief.OverdueReminders.Count;
        _dueTodayCount = brief.TodayReminders.Count;
        _meetingsCount = brief.UpcomingCalendarEvents?.Count ?? 0;
        OnPropertyChanged(nameof(OverdueCount));
        OnPropertyChanged(nameof(DueTodayCount));
        OnPropertyChanged(nameof(MeetingsCount));
        OnPropertyChanged(nameof(OverdueStatLabel));
        OnPropertyChanged(nameof(DueTodayStatLabel));
        OnPropertyChanged(nameof(MeetingsStatLabel));
        OnPropertyChanged(nameof(ApprovalsStatLabel));

        Reminders.Clear();
        foreach (var item in _host.Reminders.ListActiveReminders())
            Reminders.Add(item);
        OnPropertyChanged(nameof(HasNoReminders));
    }

    private void RefreshContext()
    {
        ActiveAttachments.Clear();
        foreach (var att in _host.ContextCapture.GetActiveAttachments())
            ActiveAttachments.Add(att);
        OnPropertyChanged(nameof(HasActiveContext));
    }

    private void RefreshContextAndStatus()
    {
        RefreshContext();
        RefreshStatus();
        RefreshAudit();
    }

    private void RefreshApprovalsAndReceipts()
    {
        PendingApprovals.Clear();
        foreach (var task in _host.Database.ListTasks(AssistantTaskState.WaitingApproval))
            PendingApprovals.Add(task);

        Receipts.Clear();
        foreach (var receipt in _host.Database.ListReceipts(30))
            Receipts.Add(receipt);

        OnPropertyChanged(nameof(PendingApprovalsBadge));
        OnPropertyChanged(nameof(HasPendingApprovals));
        OnPropertyChanged(nameof(ApprovalsStatLabel));
        OnPropertyChanged(nameof(HasNoApprovals));
        OnPropertyChanged(nameof(HasNoReceipts));
    }

    private void RefreshMemories()
    {
        Memories.Clear();
        foreach (var item in _host.CanonicalMemory.Search(_memorySearchQuery, "active"))
            Memories.Add(item);

        PendingMemoryProposals.Clear();
        foreach (var prop in _host.CanonicalMemory.ListPendingProposals("pending"))
            PendingMemoryProposals.Add(prop);

        VaultEntries.Clear();
        foreach (var entry in _host.CanonicalMemory.ListVaultEntries())
            VaultEntries.Add(entry);

        var vecCount = _host.Database.CountMemoryVectors();
        var model = _host.MemoryVectorIndex.ActiveModelId;
        MemoryVectorSummary = $"Vectors: {vecCount} ({model})";

        OnPropertyChanged(nameof(MemoryRevision));
        OnPropertyChanged(nameof(HasPendingMemoryProposals));
        OnPropertyChanged(nameof(HasNoMemories));
        OnPropertyChanged(nameof(HasNoVaultEntries));
    }

    private void RefreshDiagnostics()
    {
        var health = _host.Config.SecretStore.GetHealth();
        VaultSummary = health.IsHealthy
            ? $"Windows DPAPI Vault Healthy — {health.StoredKeyCount} encrypted key(s) stored (zero plaintext in config.json)"
            : $"Vault warning: {health.LastError}";

        var usage = _host.Database.GetLlmUsageSummary(lastDays: 30);
        var totalTok = usage.TotalPromptTokens + usage.TotalCompletionTokens;
        var tokLabel = totalTok >= 1000 ? $"{totalTok / 1000.0:F1}k" : $"{totalTok}";
        var cacheLabel = usage.TotalCachedTokens >= 1000 ? $"{usage.TotalCachedTokens / 1000.0:F1}k" : $"{usage.TotalCachedTokens}";
        UsageLedgerSummary = $"30d LLM Usage: {usage.TotalCalls} call(s) · {tokLabel} tok ({cacheLabel} cached) · avg {usage.AverageLatencyMs:F0} ms · ~${usage.TotalEstimatedCostUsd:F3}";

        var allPlugins = _host.Plugins.ListPlugins();
        var enabledPlugins = allPlugins.Where(p => p.IsEnabled).Select(p => p.Manifest.Id).ToList();
        var deviceMode = _host.DeviceProfile.Profile.Mode;
        var petState = _host.Config.Config.EnableDesktopPet ? "Pet On" : "Pet Off (Work Mode)";
        PluginsSummary = $"Device: {_host.DeviceProfile.Profile.DeviceName} ({deviceMode} · {petState}) · Active plugins ({enabledPlugins.Count}/{allPlugins.Count}): {(enabledPlugins.Count > 0 ? string.Join(", ", enabledPlugins) : "none")}";
        SyncSummary = $"Cross-Device Sync: {(_host.CrossDeviceSync.IsConfigured ? _host.CrossDeviceSync.LastSyncSummary : "Disabled (configure shared folder in Settings -> Plugins & Sync)")}";

        var backend = _host.Sidecar.Manager ?? _getBackend();
        if (_host.Config.Config.ResolveExecutionProfile() == ExecutionProfile.LocalOnly)
            SidecarSummary = "Python Sidecar: Not started (Local-Only profile guarantees zero external egress)";
        else if (_host.Sidecar.Manager != null)
            SidecarSummary = $"Python Sidecar: {_host.Sidecar.Health.StatusSummary}";
        else if (backend == null)
            SidecarSummary = "Python Sidecar: Inactive — click Start Sidecar to connect";
        else if (backend.IsReady && !backend.IsDegraded)
            SidecarSummary = $"Python Sidecar: Ready on 127.0.0.1:{backend.Port} (Bearer auth active)";
        else if (backend.IsReady && backend.IsDegraded)
            SidecarSummary = $"Python Sidecar: Degraded on 127.0.0.1:{backend.Port} ({backend.LastError})";
        else
            SidecarSummary = $"Python Sidecar: Unavailable ({backend.LastError ?? "starting"})";

        NotifyModeAndStatusProperties();
    }

    private void RefreshAudit()
    {
        _allAuditEntries.Clear();
        foreach (var entry in _host.Database.ListAuditLog(80))
            _allAuditEntries.Add(entry);
        ApplyAuditFilter();
    }

    private void ApplyAuditFilter()
    {
        AuditEntries.Clear();
        var filter = _auditFilterCategory;
        foreach (var entry in _allAuditEntries)
        {
            if (string.Equals(filter, "All", StringComparison.OrdinalIgnoreCase) ||
                MatchesAuditCategory(entry.Category, filter))
            {
                AuditEntries.Add(entry);
            }
        }
    }

    private static bool MatchesAuditCategory(string? entryCategory, string filter)
    {
        var cat = (entryCategory ?? "").Trim();
        if (string.Equals(cat, filter, StringComparison.OrdinalIgnoreCase))
            return true;

        return filter.ToLowerInvariant() switch
        {
            "privacy" => cat.Contains("privacy", StringComparison.OrdinalIgnoreCase)
                || cat.Contains("vault", StringComparison.OrdinalIgnoreCase)
                || cat.Contains("security", StringComparison.OrdinalIgnoreCase)
                || cat.Contains("context", StringComparison.OrdinalIgnoreCase),
            "memory" => cat.Contains("memory", StringComparison.OrdinalIgnoreCase),
            "broker" => cat.Contains("broker", StringComparison.OrdinalIgnoreCase)
                || cat.Contains("task", StringComparison.OrdinalIgnoreCase)
                || cat.Contains("approval", StringComparison.OrdinalIgnoreCase)
                || cat.Contains("capability", StringComparison.OrdinalIgnoreCase),
            "sync" => cat.Contains("sync", StringComparison.OrdinalIgnoreCase)
                || cat.Contains("backup", StringComparison.OrdinalIgnoreCase)
                || cat.Contains("plugin", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private void RefreshStatus(bool isThinking = false)
    {
        var backend = _host.Sidecar.Manager ?? _getBackend();
        StatusSnapshot = AssistantPresentationReducer.Reduce(
            profile: _host.Config.Config.ResolveExecutionProfile(),
            isBackendReady: backend is { IsReady: true },
            isThinking: isThinking,
            isCapturingContext: _host.ContextCapture.HasActiveContext,
            pendingApprovalsCount: PendingApprovals.Count,
            dueRemindersCount: _host.Reminders.GetDueReminders(DateTime.UtcNow).Count);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
