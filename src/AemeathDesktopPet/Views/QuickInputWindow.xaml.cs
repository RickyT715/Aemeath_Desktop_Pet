using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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

    private void QuickCommandBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        QuickPlaceholder.Visibility = string.IsNullOrEmpty(QuickCommandBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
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
            var resp = await _coordinator.HandleUserInputAsync(input, _getChatService());
            QuickResultText.Text = resp.ReplyText;
            ResultCard.Visibility = Visibility.Visible;
            QuickCommandBox.Clear();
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
