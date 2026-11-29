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
    private static readonly List<ReminderToastWindow> ActiveToasts = new();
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

        Loaded += (_, _) =>
        {
            if (!ActiveToasts.Contains(this))
                ActiveToasts.Add(this);
            RepositionAllToasts();
        };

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

        Closed += (_, _) =>
        {
            _autoCloseTimer.Stop();
            ActiveToasts.Remove(this);
            RepositionAllToasts();
        };
    }

    private static void RepositionAllToasts()
    {
        var workArea = SystemParameters.WorkArea;
        var currentBottom = workArea.Bottom - 16;
        const double gap = 10;

        for (var i = 0; i < ActiveToasts.Count; i++)
        {
            var toast = ActiveToasts[i];
            var w = toast.ActualWidth > 0 ? toast.ActualWidth : 320;
            var h = toast.ActualHeight > 0 ? toast.ActualHeight : 112;
            toast.Left = Math.Max(workArea.Left + 12, workArea.Right - w - 16);
            toast.Top = Math.Max(workArea.Top + 12, currentBottom - h);
            currentBottom = toast.Top - gap;
        }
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
