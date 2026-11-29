using System.Windows;
using System.Windows.Threading;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Views;

/// <summary>
/// Interactive desktop toast notification for due local reminders (non-stealing focus,
/// supports direct Complete and Snooze 15m actions even when PetWindow is hidden).
/// </summary>
public partial class ReminderToastWindow : Window
{
    private readonly ReminderItem _reminder;
    private readonly Action<string>? _onComplete;
    private readonly Action<string, int>? _onSnooze;
    private readonly DispatcherTimer _autoCloseTimer;

    public ReminderToastWindow(
        ReminderItem reminder,
        Action<string>? onComplete = null,
        Action<string, int>? onSnooze = null,
        int autoDismissSeconds = 20)
    {
        InitializeComponent();
        _reminder = reminder;
        _onComplete = onComplete;
        _onSnooze = onSnooze;

        ReminderTitleText.Text = reminder.Title;
        ReminderDueText.Text = $"Due: {reminder.DueDisplayLocal}";

        Loaded += (_, _) => PositionBottomRight();

        _autoCloseTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(Math.Clamp(autoDismissSeconds, 5, 120))
        };
        _autoCloseTimer.Tick += (_, _) =>
        {
            _autoCloseTimer.Stop();
            Close();
        };
        _autoCloseTimer.Start();

        Closed += (_, _) => _autoCloseTimer.Stop();
    }

    private void PositionBottomRight()
    {
        var workArea = SystemParameters.WorkArea;
        Left = Math.Max(workArea.Left + 12, workArea.Right - ActualWidth - 16);
        Top = Math.Max(workArea.Top + 12, workArea.Bottom - ActualHeight - 16);
    }

    private void Complete_Click(object sender, RoutedEventArgs e)
    {
        _onComplete?.Invoke(_reminder.Id);
        Close();
    }

    private void Snooze_Click(object sender, RoutedEventArgs e)
    {
        _onSnooze?.Invoke(_reminder.Id, 15);
        Close();
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e) => Close();
}
