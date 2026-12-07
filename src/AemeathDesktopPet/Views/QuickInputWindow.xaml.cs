using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using AemeathDesktopPet.Models;
using AemeathDesktopPet.Services;

namespace AemeathDesktopPet.Views;

public partial class QuickInputWindow : Window
{
    private readonly AssistantCoordinator _coordinator;
    private readonly Func<IChatService?> _getChatService;
    private readonly Action? _openCommandCenter;

    public QuickInputWindow(
        AssistantCoordinator coordinator,
        Func<IChatService?>? getChatService = null,
        Action? openCommandCenter = null)
    {
        InitializeComponent();
        _coordinator = coordinator;
        _getChatService = getChatService ?? (() => null);
        _openCommandCenter = openCommandCenter;

        Loaded += (_, _) =>
        {
            RefreshModeChips();
            QuickCommandBox.Focus();
            Keyboard.Focus(QuickCommandBox);
        };

        // Window-level Escape works regardless of which button or textbox has keyboard focus
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
    }

    private void RefreshModeChips()
    {
        var cfg = _coordinator.Config.Config;
        QuickProfileChipText.Text = cfg.ResolveExecutionProfile() switch
        {
            ExecutionProfile.LocalOnly => "Local-Only",
            ExecutionProfile.Hybrid => "Hybrid",
            ExecutionProfile.Cloud => "Cloud",
            _ => "Local-Only"
        };

        var isWorkMode = !cfg.EnableDesktopPet && !cfg.EnableProactiveChatter;
        QuickWorkModeChip.Visibility = isWorkMode ? Visibility.Visible : Visibility.Collapsed;

        var latestThreads = _coordinator.Database.ListConversationThreads(limit: 1);
        var activeIncognito = latestThreads.Count > 0 &&
            (latestThreads[0].IsIncognito || _coordinator.IsThreadIncognito(latestThreads[0].Id));
        QuickIncognitoChip.Visibility = activeIncognito ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void QuickCommandBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await ExecuteCommandAsync();
        }
    }

    private async void Run_Click(object sender, RoutedEventArgs e) => await ExecuteCommandAsync();

    private async Task ExecuteCommandAsync()
    {
        var input = QuickCommandBox.Text.Trim();
        if (string.IsNullOrEmpty(input))
            return;

        QuickRunButton.IsEnabled = false;
        try
        {
            // Persist Quick Input into the active canonical SQLite thread so Command Center stays unified
            var db = _coordinator.Database;
            var threads = db.ListConversationThreads(limit: 1);
            ConversationThreadRecord thread;
            if (threads.Count > 0)
            {
                thread = threads[0];
            }
            else
            {
                thread = new ConversationThreadRecord
                {
                    Title = ContextWindowManager.BuildSafeThreadTitle(input, isIncognito: false, maxChars: 36)
                };
                db.UpsertConversationThread(thread);
            }

            var isWorkMode = _coordinator.ContextWindow?.IsWorkModeActive() == true;
            var turnIsIncognito = thread.IsIncognito || _coordinator.IsThreadIncognito(thread.Id);
            var priorHistory = db.ListConversationMessages(thread.Id, limit: 20)
                .Select(m => new ChatMessage(
                    m.Role,
                    !string.IsNullOrWhiteSpace(m.LlmSafeContent) ? m.LlmSafeContent : m.Content))
                .ToList();

            db.AppendConversationMessage(new ConversationMessageRecord
            {
                ThreadId = thread.Id,
                Role = "user",
                Content = input,
                LlmSafeContent = ContextWindowManager.ScrubTextForCloudHistory(input, isWorkMode),
                ProviderLabel = "QuickInput",
                IsIncognito = turnIsIncognito,
                EvidenceTainted = ContextWindowManager.ContainsUntrustedSourceMarker(input)
            });

            QuickResultText.Text = "";
            ResultCard.Visibility = Visibility.Visible;
            var streamedAny = false;
            var sw = System.Diagnostics.Stopwatch.StartNew();

            var resp = await _coordinator.HandleUserInputStreamAsync(
                input,
                _getChatService(),
                priorHistory,
                onToken: chunk =>
                {
                    streamedAny = true;
                    Dispatcher.BeginInvoke(() => QuickResultText.Text += chunk);
                },
                threadId: thread.Id,
                forceIncognito: turnIsIncognito);
            sw.Stop();

            QuickResultText.Text = resp.ReplyText;
            if (!streamedAny)
                ResultCard.Visibility = Visibility.Visible;

            var replyIsIncognito = turnIsIncognito || _coordinator.IsThreadIncognito(thread.Id);
            db.AppendConversationMessage(new ConversationMessageRecord
            {
                ThreadId = thread.Id,
                Role = "assistant",
                Content = resp.ReplyText,
                LlmSafeContent = !string.IsNullOrWhiteSpace(resp.LlmSafeReplyText)
                    ? resp.LlmSafeReplyText
                    : ContextWindowManager.ScrubTextForCloudHistory(resp.ReplyText, isWorkMode),
                ProviderLabel = resp.HandledLocally ? "Local" : "AI",
                LatencyMs = Math.Max(1, (int)sw.ElapsedMilliseconds),
                CitationsJson = JsonSerializer.Serialize(resp.Citations),
                IsIncognito = replyIsIncognito,
                EvidenceTainted = resp.ContextWasTainted
            });

            QuickCommandBox.Clear();
            RefreshModeChips();
        }
        catch (Exception ex)
        {
            QuickResultText.Text = $"Unable to complete command: {ex.Message}";
            ResultCard.Visibility = Visibility.Visible;
        }
        finally
        {
            QuickRunButton.IsEnabled = true;
        }
    }

    private void OpenCommandCenter_Click(object sender, RoutedEventArgs e)
    {
        _openCommandCenter?.Invoke();
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
