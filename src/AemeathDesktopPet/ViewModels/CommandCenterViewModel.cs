using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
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
    Approvals,
    Memory,
    Privacy
}

public sealed class ConversationMessageVm
{
    public string Role { get; init; } = "assistant";
    public string Content { get; init; } = "";
    public string TimestampLabel { get; init; } = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);
    public string CitationsText { get; init; } = "";
    public bool IsUser => Role == "user";
    public bool IsAssistant => Role != "user";
    public bool HasCitations => !string.IsNullOrWhiteSpace(CitationsText);
}

/// <summary>
/// ViewModel for Aemeath's calm, modern Command Center window covering all 5 sections:
/// Today (Daily Brief + Reminders), Conversation (+ Explicit Context Tray),
/// Tasks & Approvals (durable approvals + receipts + Undo), Memory Center, and Privacy/Diagnostics.
/// </summary>
public sealed class CommandCenterViewModel : INotifyPropertyChanged
{
    private readonly AssistantHost _host;
    private readonly Func<IChatService?> _getChatService;
    private readonly Func<BackendProcessManager?> _getBackend;
    private readonly MemoryService? _legacyChatMemory;

    private CommandCenterSection _selectedSection = CommandCenterSection.Today;
    private AssistantStatusSnapshot _statusSnapshot;
    private string _briefGreeting = "";
    private string _briefSummary = "";
    private string _quickReminderInput = "";
    private string _chatInput = "";
    private string _memorySearchQuery = "";
    private string _newMemoryInput = "";
    private string _newMemoryCategory = "fact";
    private string _scratchNoteTitle = "";
    private string _scratchNoteContent = "";
    private string _statusNotice = "";
    private bool _isBusy;
    private string _selectedProfileTag = "local";
    private string _vaultSummary = "";
    private string _sidecarSummary = "";

    public ObservableCollection<ReminderItem> Reminders { get; } = new();
    public ObservableCollection<ConversationMessageVm> Conversation { get; } = new();
    public ObservableCollection<ContextAttachment> ActiveAttachments { get; } = new();
    public ObservableCollection<AssistantTaskRecord> PendingApprovals { get; } = new();
    public ObservableCollection<ExecutionReceiptRecord> Receipts { get; } = new();
    public ObservableCollection<CanonicalMemoryItem> Memories { get; } = new();
    public ObservableCollection<AuditLogEntry> AuditEntries { get; } = new();

    public CommandCenterSection SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (_selectedSection == value)
                return;
            _selectedSection = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SectionTitle));
            OnPropertyChanged(nameof(SectionSubtitle));
            OnPropertyChanged(nameof(IsTodaySelected));
            OnPropertyChanged(nameof(IsConversationSelected));
            OnPropertyChanged(nameof(IsApprovalsSelected));
            OnPropertyChanged(nameof(IsMemorySelected));
            OnPropertyChanged(nameof(IsPrivacySelected));
        }
    }

    public bool IsTodaySelected => _selectedSection == CommandCenterSection.Today;
    public bool IsConversationSelected => _selectedSection == CommandCenterSection.Conversation;
    public bool IsApprovalsSelected => _selectedSection == CommandCenterSection.Approvals;
    public bool IsMemorySelected => _selectedSection == CommandCenterSection.Memory;
    public bool IsPrivacySelected => _selectedSection == CommandCenterSection.Privacy;

    public string SectionTitle => _selectedSection switch
    {
        CommandCenterSection.Today => "Today",
        CommandCenterSection.Conversation => "Conversation",
        CommandCenterSection.Approvals => "Tasks & Approvals",
        CommandCenterSection.Memory => "Memory Center",
        CommandCenterSection.Privacy => "Privacy & Diagnostics",
        _ => "Aemeath"
    };

    public string SectionSubtitle => _selectedSection switch
    {
        CommandCenterSection.Today => "Offline daily brief and local reminders",
        CommandCenterSection.Conversation => "Grounded assistant with opt-in context",
        CommandCenterSection.Approvals => "Preview, approve, and undo actions",
        CommandCenterSection.Memory => "Inspect, edit, or forget stored memories",
        CommandCenterSection.Privacy => "Egress profile, DPAPI vault, and audit log",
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
    public string PendingApprovalsBadge => PendingApprovals.Count > 0 ? PendingApprovals.Count.ToString() : "";
    public string DueRemindersBadge => StatusSnapshot.DueRemindersCount > 0 ? StatusSnapshot.DueRemindersCount.ToString() : "";
    public long MemoryRevision => _host.CanonicalMemory.CurrentRevision;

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
        private set { _statusNotice = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasStatusNotice)); }
    }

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
            OnPropertyChanged();
            OnPropertyChanged(nameof(ExecutionProfileDisplay));
            RefreshStatus();
            RefreshAudit();
        }
    }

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

    public AssistantHost Host => _host;

    public CommandCenterViewModel(
        AssistantHost host,
        Func<IChatService?>? getChatService = null,
        Func<BackendProcessManager?>? getBackend = null,
        MemoryService? legacyChatMemory = null)
    {
        _host = host;
        _getChatService = getChatService ?? (() => null);
        _getBackend = getBackend ?? (() => null);
        _legacyChatMemory = legacyChatMemory;

        _selectedProfileTag = _host.Config.Config.ExecutionProfile;
        _statusSnapshot = AssistantPresentationReducer.Reduce(
            _host.Config.Config.ResolveExecutionProfile(), false, false, false, 0, 0);

        _host.Reminders.RemindersChanged += RefreshAll;
        _host.Broker.StateChanged += RefreshAll;
        _host.CanonicalMemory.MemoriesChanged += RefreshAll;
        _host.ContextCapture.AttachmentsChanged += RefreshContextAndStatus;

        LoadInitialConversation();
        RefreshAll();
    }

    public void RefreshAll()
    {
        RefreshToday();
        RefreshContext();
        RefreshApprovalsAndReceipts();
        RefreshMemories();
        RefreshDiagnostics();
        RefreshAudit();
        RefreshStatus();
    }

    private void LoadInitialConversation()
    {
        Conversation.Clear();
        if (_legacyChatMemory != null)
        {
            _legacyChatMemory.Load();
            foreach (var msg in _legacyChatMemory.Messages.TakeLast(40))
            {
                Conversation.Add(new ConversationMessageVm
                {
                    Role = msg.Role,
                    Content = msg.Content,
                    TimestampLabel = msg.Timestamp.ToLocalTime().ToString("HH:mm")
                });
            }
        }

        if (Conversation.Count == 0)
        {
            Conversation.Add(new ConversationMessageVm
            {
                Role = "assistant",
                Content = "Welcome to Aemeath Command Center~ Ask for your daily brief, schedule a reminder (e.g. 'remind me in 20m to stretch'), attach explicit desktop context, or draft a reversible scratch note."
            });
        }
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

        Conversation.Add(new ConversationMessageVm { Role = "user", Content = text });
        _legacyChatMemory?.AddMessage(new ChatMessage("user", text));

        IsBusy = true;
        RefreshStatus(isThinking: true);
        try
        {
            var resp = await _host.Coordinator.HandleUserInputAsync(
                text,
                _getChatService(),
                _legacyChatMemory?.GetContextWindow());

            var citationsText = resp.Citations.Count > 0 ? string.Join("  ", resp.Citations) : "";
            Conversation.Add(new ConversationMessageVm
            {
                Role = "assistant",
                Content = resp.ReplyText,
                CitationsText = citationsText
            });

            _legacyChatMemory?.AddMessage(new ChatMessage("assistant", resp.ReplyText));
            _legacyChatMemory?.Save();

            if (resp.CreatedApprovalTask != null)
            {
                StatusNotice = $"Action \"{resp.CreatedApprovalTask.Title}\" queued for approval.";
            }
            else if (resp.CreatedReminder != null)
            {
                StatusNotice = $"Reminder \"{resp.CreatedReminder.Title}\" scheduled.";
            }
        }
        finally
        {
            IsBusy = false;
            RefreshAll();
        }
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
            StatusNotice = "Enter both a note title and content before proposing.";
            return;
        }

        var payload = JsonSerializer.Serialize(new ScratchNotePayload(title, body));
        var res = await _host.Broker.SubmitAsync(
            ScratchNoteCapabilityHandler.Id,
            $"Save scratch note: {title}",
            payload);

        ScratchNoteTitle = "";
        ScratchNoteContent = "";
        StatusNotice = $"Queued reversible note action ({res.Task.Id}) for your approval.";
        RefreshAll();
    }

    public async Task ApproveTaskAsync(string taskId, string? editedPayload = null)
    {
        var receipt = await _host.Broker.ApproveAndExecuteAsync(taskId, editedPayload);
        StatusNotice = receipt != null
            ? $"Executed: {receipt.Summary}"
            : "Unable to execute task (check Tasks & Approvals).";
        RefreshAll();
    }

    public void RejectTask(string taskId)
    {
        if (_host.Broker.Reject(taskId))
            StatusNotice = "Action rejected and cancelled.";
        RefreshAll();
    }

    public async Task UndoReceiptAsync(string receiptId)
    {
        var ok = await _host.Broker.UndoReceiptAsync(receiptId);
        StatusNotice = ok ? "Action undone and previous state restored." : "Undo unavailable for this receipt.";
        RefreshAll();
    }

    public void AddCanonicalMemory()
    {
        var text = NewMemoryInput.Trim();
        if (string.IsNullOrEmpty(text))
            return;

        var saved = _host.CanonicalMemory.AddMemory(text, NewMemoryCategory, provenance: "user");
        NewMemoryInput = "";
        StatusNotice = saved != null
            ? $"Saved canonical memory (rev {saved.Revision})."
            : "Blocked by an existing 'Prevent re-learning' tombstone.";
        RefreshAll();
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

    private void RefreshToday()
    {
        var brief = _host.Reminders.BuildDailyBrief();
        BriefGreeting = $"{brief.Greeting} ({brief.GeneratedAtLocal:HH:mm})";
        var lines = brief.ToMarkdownSummary().Split('\n');
        BriefSummary = lines.Length > 1
            ? string.Join('\n', lines.Skip(1)).Trim()
            : brief.ToMarkdownSummary();

        Reminders.Clear();
        foreach (var item in _host.Reminders.ListActiveReminders())
            Reminders.Add(item);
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
    }

    private void RefreshMemories()
    {
        Memories.Clear();
        foreach (var item in _host.CanonicalMemory.Search(_memorySearchQuery, "active"))
            Memories.Add(item);
        OnPropertyChanged(nameof(MemoryRevision));
    }

    private void RefreshDiagnostics()
    {
        var health = _host.Config.SecretStore.GetHealth();
        VaultSummary = health.IsHealthy
            ? $"Windows DPAPI Vault Healthy — {health.StoredKeyCount} encrypted key(s) stored (zero plaintext in config.json)"
            : $"Vault warning: {health.LastError}";

        var backend = _getBackend();
        if (_host.Config.Config.ResolveExecutionProfile() == ExecutionProfile.LocalOnly)
            SidecarSummary = "Python Sidecar: Not started (Local-Only profile guarantees zero external egress)";
        else if (backend == null)
            SidecarSummary = "Python Sidecar: Inactive";
        else if (backend.IsReady && !backend.IsDegraded)
            SidecarSummary = $"Python Sidecar: Ready on 127.0.0.1:{backend.Port} (Bearer auth active)";
        else if (backend.IsReady && backend.IsDegraded)
            SidecarSummary = $"Python Sidecar: Degraded on 127.0.0.1:{backend.Port} ({backend.LastError})";
        else
            SidecarSummary = $"Python Sidecar: Unavailable ({backend.LastError ?? "starting"})";
    }

    private void RefreshAudit()
    {
        AuditEntries.Clear();
        foreach (var entry in _host.Database.ListAuditLog(40))
            AuditEntries.Add(entry);
    }

    private void RefreshStatus(bool isThinking = false)
    {
        var backend = _getBackend();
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
