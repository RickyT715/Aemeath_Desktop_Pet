using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using AemeathDesktopPet.ViewModels;
using Microsoft.Win32;

namespace AemeathDesktopPet.Views;

public partial class CommandCenterWindow : Window
{
    private readonly CommandCenterViewModel _vm;
    private readonly Action? _openSettingsAction;
    private readonly Action? _openQuickInputAction;

    public CommandCenterViewModel ViewModel => _vm;

    public CommandCenterWindow(
        CommandCenterViewModel viewModel,
        Action? openSettingsAction = null,
        Action? openQuickInputAction = null)
    {
        InitializeComponent();
        _vm = viewModel;
        _openSettingsAction = openSettingsAction;
        _openQuickInputAction = openQuickInputAction;
        DataContext = _vm;

        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.Conversation.CollectionChanged += OnConversationCollectionChanged;

        Loaded += (_, _) => UpdateVisualIndicators();
        PreviewKeyDown += OnWindowPreviewKeyDown;
        Closed += OnWindowClosed;
    }

    private void OnConversationCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (IsLoaded && ConversationListBox.Items.Count > 0)
                ConversationListBox.ScrollIntoView(ConversationListBox.Items[^1]);
        }));
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm.Conversation.CollectionChanged -= OnConversationCollectionChanged;
        _vm.Dispose();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.D1:
                    _vm.SelectedSection = CommandCenterSection.Today;
                    e.Handled = true;
                    break;
                case Key.D2:
                    _vm.SelectedSection = CommandCenterSection.Conversation;
                    e.Handled = true;
                    break;
                case Key.D3:
                    _vm.SelectedSection = CommandCenterSection.Knowledge;
                    e.Handled = true;
                    break;
                case Key.D4:
                    _vm.SelectedSection = CommandCenterSection.Approvals;
                    e.Handled = true;
                    break;
                case Key.D5:
                    _vm.SelectedSection = CommandCenterSection.Memory;
                    e.Handled = true;
                    break;
                case Key.D6:
                    _vm.SelectedSection = CommandCenterSection.Privacy;
                    e.Handled = true;
                    break;
                case Key.K:
                    _openQuickInputAction?.Invoke();
                    e.Handled = true;
                    break;
                case Key.OemComma:
                    _openSettingsAction?.Invoke();
                    e.Handled = true;
                    break;
            }
        }
    }

    private async Task RunSafeAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            _vm.Host.Database.AppendAudit("ui", "command_error", "recovered", ex.Message);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CommandCenterViewModel.SelectedSection)
            or nameof(CommandCenterViewModel.SelectedProfileTag)
            or nameof(CommandCenterViewModel.PendingApprovalsBadge)
            or nameof(CommandCenterViewModel.ChatInput)
            or null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(UpdateVisualIndicators));
        }
    }

    private void UpdateVisualIndicators()
    {
        NavTodayButton.Tag = _vm.IsTodaySelected ? "Selected" : null;
        NavConversationButton.Tag = _vm.IsConversationSelected ? "Selected" : null;
        NavKnowledgeButton.Tag = _vm.IsKnowledgeSelected ? "Selected" : null;
        NavApprovalsButton.Tag = _vm.IsApprovalsSelected ? "Selected" : null;
        NavMemoryButton.Tag = _vm.IsMemorySelected ? "Selected" : null;
        NavPrivacyButton.Tag = _vm.IsPrivacySelected ? "Selected" : null;

        ProfileLocalButton.Tag = string.Equals(_vm.SelectedProfileTag, "local", StringComparison.OrdinalIgnoreCase) ? "Selected" : null;
        ProfileHybridButton.Tag = string.Equals(_vm.SelectedProfileTag, "hybrid", StringComparison.OrdinalIgnoreCase) ? "Selected" : null;
        ProfileCloudButton.Tag = string.Equals(_vm.SelectedProfileTag, "cloud", StringComparison.OrdinalIgnoreCase) ? "Selected" : null;

        ApprovalsBadgeBorder.Visibility = _vm.PendingApprovals.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        ChatPlaceholderText.Visibility = string.IsNullOrEmpty(_vm.ChatInput)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void NavToday_Click(object sender, RoutedEventArgs e) => _vm.SelectedSection = CommandCenterSection.Today;
    private void NavConversation_Click(object sender, RoutedEventArgs e) => _vm.SelectedSection = CommandCenterSection.Conversation;
    private void NavKnowledge_Click(object sender, RoutedEventArgs e) => _vm.SelectedSection = CommandCenterSection.Knowledge;
    private void NavApprovals_Click(object sender, RoutedEventArgs e) => _vm.SelectedSection = CommandCenterSection.Approvals;
    private void NavMemory_Click(object sender, RoutedEventArgs e) => _vm.SelectedSection = CommandCenterSection.Memory;
    private void NavPrivacy_Click(object sender, RoutedEventArgs e) => _vm.SelectedSection = CommandCenterSection.Privacy;

    private void OpenQuickInput_Click(object sender, RoutedEventArgs e) => _openQuickInputAction?.Invoke();
    private void OpenSettings_Click(object sender, RoutedEventArgs e) => _openSettingsAction?.Invoke();

    private void AddReminder_Click(object sender, RoutedEventArgs e) => _vm.AddQuickReminder();

    private void QuickReminderBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _vm.AddQuickReminder();
        }
    }

    private void CompleteReminder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            _vm.CompleteReminder(id);
    }

    private void SnoozeReminder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            _vm.SnoozeReminder(id);
    }

    private void DeleteReminder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            _vm.DeleteReminder(id);
    }

    private void ImportIcs_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Import Local Calendar (.ics)",
            Filter = "iCalendar files|*.ics|All files|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
            _vm.ImportIcs(dialog.FileName);
    }

    private async void SendChat_Click(object sender, RoutedEventArgs e) => await RunSafeAsync(() => _vm.SendChatAsync());

    private async void ChatInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            await RunSafeAsync(() => _vm.SendChatAsync());
        }
    }

    private void NewConversation_Click(object sender, RoutedEventArgs e) => _vm.StartNewConversation();
    private void DeleteConversation_Click(object sender, RoutedEventArgs e) => _vm.DeleteCurrentConversation();
    private void CompactConversation_Click(object sender, RoutedEventArgs e) => _vm.CompactCurrentConversation();
    private async void SendToAntigravity_Click(object sender, RoutedEventArgs e) => await RunSafeAsync(() => _vm.SendToAntigravityAsync());

    private void AddAutomationRule_Click(object sender, RoutedEventArgs e) => _vm.AddAutomationRule();

    private void ToggleAutomationRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            _vm.ToggleAutomationRule(id);
    }

    private void DeleteAutomationRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            _vm.DeleteAutomationRule(id);
    }

    private void ConsolidateMemories_Click(object sender, RoutedEventArgs e) => _vm.RunMemoryConsolidationNow();
    private void EvolveEditMemory_Click(object sender, RoutedEventArgs e) => _vm.EvolveEditMemory();

    private void CopyMessage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string text } && !string.IsNullOrEmpty(text))
        {
            try
            {
                Clipboard.SetText(text);
                _vm.SetStatusNotice("Copied assistant message to clipboard.");
            }
            catch
            {
                // Clipboard temporarily locked
            }
        }
    }

    private void CaptureWindow_Click(object sender, RoutedEventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        _vm.CaptureActiveWindow(hwnd);
    }

    private async void CaptureScreenshot_Click(object sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => _vm.CaptureScreenshotAsync());
    private void AttachClipboard_Click(object sender, RoutedEventArgs e) => _vm.AttachClipboard();

    private void AttachFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Attach Local Text File as Explicit Context",
            Filter = "Text/Code files|*.txt;*.md;*.json;*.cs;*.py;*.log;*.csv;*.yaml;*.yml|All files|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
            _vm.AttachFile(dialog.FileName);
    }

    private void RemoveAttachment_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            _vm.RemoveAttachment(id);
    }

    private void ClearContext_Click(object sender, RoutedEventArgs e) => _vm.ClearAllContext();

    private async void ProposeScratchNote_Click(object sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => _vm.ProposeScratchNoteAsync());

    private async void ApproveTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            await RunSafeAsync(() => _vm.ApproveTaskAsync(id));
    }

    private void EditApprovalTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            _vm.BeginEditApproval(id);
    }

    private async void ApproveEditedTask_Click(object sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => _vm.ApproveEditedTaskAsync());

    private void CancelEditApproval_Click(object sender, RoutedEventArgs e) => _vm.CancelEditApproval();

    private void RejectTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            _vm.RejectTask(id);
    }

    private async void UndoReceipt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            await RunSafeAsync(() => _vm.UndoReceiptAsync(id));
    }

    private void AddMemory_Click(object sender, RoutedEventArgs e) => _vm.AddCanonicalMemory();
    private void CycleMemoryTier_Click(object sender, RoutedEventArgs e) => _vm.CycleMemoryTier();

    private void NewMemoryBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _vm.AddCanonicalMemory();
        }
    }

    private void BeginEditMemory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            _vm.BeginEditMemory(id);
    }

    private void SaveEditMemory_Click(object sender, RoutedEventArgs e) => _vm.SaveEditMemory();
    private void CancelEditMemory_Click(object sender, RoutedEventArgs e) => _vm.CancelEditMemory();

    private async void ForgetMemory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            await RunSafeAsync(() => _vm.ForgetCanonicalMemoryAsync(id, preventRelearn: true));
    }

    private async void ApproveMemoryProposal_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            await RunSafeAsync(() => _vm.ApproveMemoryProposalAsync(id));
    }

    private void RejectMemoryProposal_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            _vm.RejectMemoryProposal(id, preventRelearn: true);
    }

    private async void ReindexMemoryVectors_Click(object sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => _vm.ReindexMemoryVectorsAsync());

    private void ExportMemoryMarkdown_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export Readable Personal Memory (MEMORY.md)",
            Filter = "Markdown files|*.md|All files|*.*",
            FileName = "MEMORY.md"
        };
        if (dialog.ShowDialog(this) == true)
            _vm.ExportMemoryMarkdown(dialog.FileName);
    }

    private void AddVaultSecret_Click(object sender, RoutedEventArgs e) => _vm.AddVaultSecret();

    private void UnlockVaultSecret_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            _vm.UnlockVaultSecret(id);
    }

    private void LockVaultSecrets_Click(object sender, RoutedEventArgs e) => _vm.LockVaultSecrets();

    private void DeleteVaultSecret_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            _vm.DeleteVaultSecret(id);
    }

    private void SelectLocalProfile_Click(object sender, RoutedEventArgs e) => _vm.SelectedProfileTag = "local";
    private void SelectHybridProfile_Click(object sender, RoutedEventArgs e) => _vm.SelectedProfileTag = "hybrid";
    private void SelectCloudProfile_Click(object sender, RoutedEventArgs e) => _vm.SelectedProfileTag = "cloud";

    private async void RunStandupRecipe_Click(object sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => _vm.RunRecipeAsync("morning-standup"));

    private async void RunTriageRecipe_Click(object sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => _vm.RunRecipeAsync("inbox-triage"));

    private async void RunRetroRecipe_Click(object sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => _vm.RunRecipeAsync("evening-retro"));

    private async void ToggleVoice_Click(object sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => _vm.ToggleVoiceListeningAsync());

    private void StopVoice_Click(object sender, RoutedEventArgs e) => _vm.StopVoice();

    private void BrowseKnowledgeFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Select Local Folder for Knowledge Base" };
        if (dialog.ShowDialog(this) == true)
            _vm.KnowledgeFolderInput = dialog.FolderName;
    }

    private async void AddKnowledgeFolder_Click(object sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => _vm.AddKnowledgeFolderAsync());

    private async void ReindexKnowledge_Click(object sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => _vm.ReindexKnowledgeAsync());

    private void RemoveKnowledgeRoot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            _vm.RemoveKnowledgeRoot(id);
    }

    private void SearchKnowledge_Click(object sender, RoutedEventArgs e) => _vm.SearchKnowledge();

    private void KnowledgeSearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _vm.SearchKnowledge();
        }
    }

    private void BrowseConnectorFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Local Calendar (.ics) or Mail Archive (.eml / .mbox)",
            Filter = "Calendar & Mail|*.ics;*.eml;*.mbox;*.mbx|All files|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
            _vm.ConnectorPathInput = dialog.FileName;
    }

    private void AddCalendarConnector_Click(object sender, RoutedEventArgs e) => _vm.AddCalendarConnector();
    private void AddMailConnector_Click(object sender, RoutedEventArgs e) => _vm.AddMailConnector();

    private async void SyncConnectors_Click(object sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => _vm.SyncConnectorsAsync());

    private void RemoveConnectorSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            _vm.RemoveConnectorSource(id);
    }

    private void MailFollowUp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            _vm.CreateFollowUpFromMail(id);
    }

    private async void MailDraftReply_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            await RunSafeAsync(() => _vm.ProposeReplyDraftFromMailAsync(id));
    }

    private async void StartSidecar_Click(object sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => _vm.StartSidecarAsync());

    private async void ProbeSidecar_Click(object sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => _vm.ProbeSidecarAsync());

    private async void StopSidecar_Click(object sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => _vm.StopSidecarAsync());

    private void ExportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export Portable Assistant Backup (.zip)",
            Filter = "ZIP Archive|*.zip",
            FileName = $"aemeath-backup-{DateTime.Now:yyyyMMdd-HHmm}.zip"
        };
        if (dialog.ShowDialog(this) == true)
            _vm.ExportBackupZip(dialog.FileName);
    }

    private void RestoreBackup_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Restore Portable Assistant Backup (.zip)",
            Filter = "ZIP Archive|*.zip",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
            _vm.RestoreBackupZip(dialog.FileName);
    }

    private async void GenerateDailyPlan_Click(object sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => _vm.GenerateDailySchedulePlanAsync());

    private async void SaveDailyPlanNote_Click(object sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => _vm.SaveDailyPlanNoteAsync());

    private async void SyncFeishuCalendar_Click(object sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => _vm.SyncFeishuCalendarAsync());

    private async void SendFeishuPlan_Click(object sender, RoutedEventArgs e) =>
        await RunSafeAsync(() => _vm.SendDailyPlanToFeishuAsync());

    private void SyncDevicesNow_Click(object sender, RoutedEventArgs e) =>
        _vm.SyncDevicesNow();
}
