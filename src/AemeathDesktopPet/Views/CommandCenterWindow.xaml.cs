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
    private readonly DispatcherTimer _deleteConfirmTimer;
    private bool _deleteThreadArmed;
    private bool _vaultSecretRevealed;
    private bool _syncingVaultPassword;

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

        _deleteConfirmTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(3)
        };
        _deleteConfirmTimer.Tick += (_, _) => DisarmDeleteThread();

        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.Conversation.CollectionChanged += OnConversationCollectionChanged;

        Loaded += (_, _) => ApplyResponsiveLayout();
        SizeChanged += (_, _) => ApplyResponsiveLayout();
        StateChanged += OnWindowStateChanged;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        Closed += OnWindowClosed;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            if (_vm.HasUnlockedVaultPreview)
                _vm.LockVaultSecrets(silent: true);
            ResetVaultSecretReveal();
        }
    }

    private void ApplyResponsiveLayout()
    {
        var width = ActualWidth > 0 ? ActualWidth : Width;
        var collapseRail = width < 920;

        NavRailColumn.Width = new GridLength(collapseRail ? 60 : 208);
        NavRailBorder.Padding = collapseRail ? new Thickness(8, 14, 8, 14) : new Thickness(10, 14, 10, 14);

        var labelVis = collapseRail ? Visibility.Collapsed : Visibility.Visible;
        RailBrandTextPanel.Visibility = labelVis;
        NavTodayLabel.Visibility = labelVis;
        NavConversationLabel.Visibility = labelVis;
        NavKnowledgeLabel.Visibility = labelVis;
        NavApprovalsLabel.Visibility = labelVis;
        NavMemoryLabel.Visibility = labelVis;
        NavPrivacyLabel.Visibility = labelVis;

        // Collapse badges on narrow icon-only rail so icon alignment stays clean
        if (collapseRail)
        {
            TodayBadgeBorder.Visibility = Visibility.Collapsed;
            ApprovalsBadgeBorder.Visibility = Visibility.Collapsed;
        }
        else
        {
            TodayBadgeBorder.Visibility = _vm.HasDueReminders ? Visibility.Visible : Visibility.Collapsed;
            ApprovalsBadgeBorder.Visibility = _vm.HasPendingApprovals ? Visibility.Visible : Visibility.Collapsed;
        }

        // Stack Privacy Diagnostics cards to 1 column below 900px
        var stackPrivacy = width < 900;
        PrivacyDiagnosticsGrid.Columns = stackPrivacy ? 1 : 2;
        PrivacyVaultCard.Margin = stackPrivacy ? new Thickness(0, 0, 0, 12) : new Thickness(0, 0, 6, 0);
        PrivacySidecarCard.Margin = stackPrivacy ? new Thickness(0) : new Thickness(6, 0, 0, 0);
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
        _deleteConfirmTimer.Stop();
        _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm.Conversation.CollectionChanged -= OnConversationCollectionChanged;
        _vm.Dispose();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.Control)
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
        else if (mods == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            switch (e.Key)
            {
                case Key.I:
                    _vm.ToggleActiveThreadIncognito();
                    e.Handled = true;
                    break;
                case Key.W:
                    _vm.ToggleWorkMode();
                    e.Handled = true;
                    break;
            }
        }
    }

    private void NavRailStack_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down))
            return;

        var buttons = new[]
        {
            NavTodayButton,
            NavConversationButton,
            NavKnowledgeButton,
            NavApprovalsButton,
            NavMemoryButton,
            NavPrivacyButton
        };

        var currentIndex = Array.FindIndex(buttons, b => b.IsKeyboardFocusWithin);
        if (currentIndex < 0)
            return;

        var nextIndex = e.Key == Key.Down
            ? (currentIndex + 1) % buttons.Length
            : (currentIndex - 1 + buttons.Length) % buttons.Length;
        buttons[nextIndex].Focus();
        e.Handled = true;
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
        if (e.PropertyName is nameof(CommandCenterViewModel.HasDueReminders)
            or nameof(CommandCenterViewModel.HasPendingApprovals))
        {
            Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(ApplyResponsiveLayout));
        }
        else if (e.PropertyName == nameof(CommandCenterViewModel.NewVaultSecret))
        {
            Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
            {
                if (!_syncingVaultPassword && VaultSecretInputBox.Password != _vm.NewVaultSecret)
                {
                    _syncingVaultPassword = true;
                    VaultSecretInputBox.Password = _vm.NewVaultSecret;
                    _syncingVaultPassword = false;
                    UpdateVaultSecretPlaceholder();
                }
            }));
        }
        else if (e.PropertyName == nameof(CommandCenterViewModel.SelectedSection) && !_vm.IsMemorySelected)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(ResetVaultSecretReveal));
        }
    }

    private void NavToday_Click(object sender, RoutedEventArgs e) => _vm.SelectedSection = CommandCenterSection.Today;
    private void NavConversation_Click(object sender, RoutedEventArgs e) => _vm.SelectedSection = CommandCenterSection.Conversation;
    private void NavKnowledge_Click(object sender, RoutedEventArgs e) => _vm.SelectedSection = CommandCenterSection.Knowledge;
    private void NavApprovals_Click(object sender, RoutedEventArgs e) => _vm.SelectedSection = CommandCenterSection.Approvals;
    private void NavMemory_Click(object sender, RoutedEventArgs e) => _vm.SelectedSection = CommandCenterSection.Memory;
    private void NavPrivacy_Click(object sender, RoutedEventArgs e) => _vm.SelectedSection = CommandCenterSection.Privacy;

    private void OpenQuickInput_Click(object sender, RoutedEventArgs e) => _openQuickInputAction?.Invoke();
    private void OpenSettings_Click(object sender, RoutedEventArgs e) => _openSettingsAction?.Invoke();
    private void ToggleTheme_Click(object sender, RoutedEventArgs e) => _vm.ToggleTheme();
    private void DismissStatusNotice_Click(object sender, RoutedEventArgs e) => _vm.DismissNotice();

    // Persistent Bottom Status Bar handlers
    private void StatusWorkMode_Click(object sender, RoutedEventArgs e) => _vm.ToggleWorkMode();
    private void StatusPetToggle_Click(object sender, RoutedEventArgs e) => _vm.TogglePetVisibility();
    private void ToggleIncognito_Click(object sender, RoutedEventArgs e) => _vm.ToggleActiveThreadIncognito();

    private void StatusProvider_Click(object sender, RoutedEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && _openSettingsAction != null)
        {
            _openSettingsAction.Invoke();
            return;
        }
        _vm.SelectedSection = CommandCenterSection.Privacy;
    }

    private void StatusSync_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Host.CrossDeviceSync.IsConfigured)
            _vm.SyncDevicesNow();
        else
            _vm.SelectedSection = CommandCenterSection.Privacy;
    }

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
    private void CancelChat_Click(object sender, RoutedEventArgs e) => _vm.CancelActiveChat();

    private async void ChatInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            await RunSafeAsync(() => _vm.SendChatAsync());
        }
    }

    private void ConversationListBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.C &&
            ConversationListBox.SelectedItem is ConversationMessageVm msg &&
            !string.IsNullOrEmpty(msg.Content))
        {
            try
            {
                Clipboard.SetText(msg.Content);
                _vm.SetStatusNotice("Copied selected message to clipboard.", NoticeSeverity.Info);
                e.Handled = true;
            }
            catch
            {
                // Clipboard temporarily locked
            }
        }
    }

    private async void StarterDailyBrief_Click(object sender, RoutedEventArgs e)
        => await RunSafeAsync(() => _vm.SendChatAsync("daily brief"));

    private async void StarterPlanMyDay_Click(object sender, RoutedEventArgs e)
        => await RunSafeAsync(() => _vm.SendChatAsync("plan my day"));

    private void StarterSearchKnowledge_Click(object sender, RoutedEventArgs e)
        => _vm.SelectedSection = CommandCenterSection.Knowledge;

    private void StarterIncognito_Click(object sender, RoutedEventArgs e)
        => _vm.StartNewIncognitoConversation();

    private void NewConversation_Click(object sender, RoutedEventArgs e)
    {
        DisarmDeleteThread();
        _vm.StartNewConversation();
    }

    private void DeleteConversation_Click(object sender, RoutedEventArgs e)
    {
        if (!_deleteThreadArmed)
        {
            _deleteThreadArmed = true;
            DeleteThreadButton.Tag = "Confirm";
            DeleteThreadButtonText.Text = "Confirm?";
            _deleteConfirmTimer.Stop();
            _deleteConfirmTimer.Start();
            return;
        }

        DisarmDeleteThread();
        _vm.DeleteCurrentConversation();
    }

    private void DisarmDeleteThread()
    {
        _deleteConfirmTimer.Stop();
        _deleteThreadArmed = false;
        DeleteThreadButton.Tag = null;
        DeleteThreadButtonText.Text = "Delete";
    }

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
                _vm.SetStatusNotice("Copied assistant message to clipboard.", NoticeSeverity.Info);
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

    // L3 Vault masked secret input & reveal toggle
    private void VaultSecretPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingVaultPassword)
            return;
        _syncingVaultPassword = true;
        _vm.NewVaultSecret = VaultSecretInputBox.Password;
        _syncingVaultPassword = false;
        UpdateVaultSecretPlaceholder();
    }

    private void ToggleVaultSecretReveal_Click(object sender, RoutedEventArgs e)
    {
        _vaultSecretRevealed = !_vaultSecretRevealed;
        ApplyVaultSecretRevealVisuals();
    }

    private void ResetVaultSecretReveal()
    {
        if (!_vaultSecretRevealed)
            return;
        _vaultSecretRevealed = false;
        ApplyVaultSecretRevealVisuals();
    }

    private void ApplyVaultSecretRevealVisuals()
    {
        if (_vaultSecretRevealed)
        {
            VaultSecretPlainBox.Text = _vm.NewVaultSecret;
            VaultSecretInputBox.Visibility = Visibility.Collapsed;
            VaultSecretPlaceholder.Visibility = Visibility.Collapsed;
            VaultSecretPlainBox.Visibility = Visibility.Visible;
            ToggleVaultSecretRevealIcon.Text = "\uED1A";
        }
        else
        {
            _syncingVaultPassword = true;
            VaultSecretInputBox.Password = _vm.NewVaultSecret;
            _syncingVaultPassword = false;
            VaultSecretPlainBox.Visibility = Visibility.Collapsed;
            VaultSecretInputBox.Visibility = Visibility.Visible;
            ToggleVaultSecretRevealIcon.Text = "\uE7B3";
            UpdateVaultSecretPlaceholder();
        }
    }

    private void UpdateVaultSecretPlaceholder()
    {
        VaultSecretPlaceholder.Visibility = !_vaultSecretRevealed && string.IsNullOrEmpty(VaultSecretInputBox.Password)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void AddVaultSecret_Click(object sender, RoutedEventArgs e)
    {
        _vm.AddVaultSecret();
        ResetVaultSecretReveal();
        UpdateVaultSecretPlaceholder();
    }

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

    private void FilterAudit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Content: string cat })
            _vm.AuditFilterCategory = cat;
    }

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
