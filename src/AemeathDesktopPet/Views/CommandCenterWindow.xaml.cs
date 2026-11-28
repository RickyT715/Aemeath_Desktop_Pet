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
        _vm.Conversation.CollectionChanged += (_, _) =>
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (IsLoaded && ConversationListBox.Items.Count > 0)
                    ConversationListBox.ScrollIntoView(ConversationListBox.Items[^1]);
            }));
        };

        Loaded += (_, _) => UpdateVisualIndicators();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(UpdateVisualIndicators));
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

    private async void SendChat_Click(object sender, RoutedEventArgs e) => await _vm.SendChatAsync();

    private async void ChatInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            await _vm.SendChatAsync();
        }
    }

    private void CaptureWindow_Click(object sender, RoutedEventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        _vm.CaptureActiveWindow(hwnd);
    }

    private void CaptureScreenshot_Click(object sender, RoutedEventArgs e) => _vm.CaptureScreenshot();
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
        await _vm.ProposeScratchNoteAsync();

    private async void ApproveTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            await _vm.ApproveTaskAsync(id);
    }

    private void RejectTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            _vm.RejectTask(id);
    }

    private async void UndoReceipt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            await _vm.UndoReceiptAsync(id);
    }

    private void AddMemory_Click(object sender, RoutedEventArgs e) => _vm.AddCanonicalMemory();

    private void NewMemoryBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _vm.AddCanonicalMemory();
        }
    }

    private async void ForgetMemory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            await _vm.ForgetCanonicalMemoryAsync(id, preventRelearn: true);
    }

    private void SelectLocalProfile_Click(object sender, RoutedEventArgs e) => _vm.SelectedProfileTag = "local";
    private void SelectHybridProfile_Click(object sender, RoutedEventArgs e) => _vm.SelectedProfileTag = "hybrid";
    private void SelectCloudProfile_Click(object sender, RoutedEventArgs e) => _vm.SelectedProfileTag = "cloud";

    private async void ToggleVoice_Click(object sender, RoutedEventArgs e) => await _vm.ToggleVoiceListeningAsync();
    private void StopVoice_Click(object sender, RoutedEventArgs e) => _vm.StopVoice();

    private void AddKnowledgeFolder_Click(object sender, RoutedEventArgs e) => _vm.AddKnowledgeFolder();
    private void ReindexKnowledge_Click(object sender, RoutedEventArgs e) => _vm.ReindexKnowledge();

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

    private void AddCalendarConnector_Click(object sender, RoutedEventArgs e) => _vm.AddCalendarConnector();
    private void AddMailConnector_Click(object sender, RoutedEventArgs e) => _vm.AddMailConnector();
    private void SyncConnectors_Click(object sender, RoutedEventArgs e) => _vm.SyncConnectors();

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
            await _vm.ProposeReplyDraftFromMailAsync(id);
    }

    private async void StartSidecar_Click(object sender, RoutedEventArgs e) => await _vm.StartSidecarAsync();
    private async void ProbeSidecar_Click(object sender, RoutedEventArgs e) => await _vm.ProbeSidecarAsync();
    private async void StopSidecar_Click(object sender, RoutedEventArgs e) => await _vm.StopSidecarAsync();
}
