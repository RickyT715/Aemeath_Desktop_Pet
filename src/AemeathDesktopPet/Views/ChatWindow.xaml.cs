using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using AemeathDesktopPet.ViewModels;

namespace AemeathDesktopPet.Views;

public partial class ChatWindow : Window
{
    private readonly ChatViewModel _vm;
    private readonly Action? _openCommandCenterAction;

    public ChatWindow(ChatViewModel viewModel, Action? openCommandCenterAction = null)
    {
        InitializeComponent();
        _vm = viewModel;
        _openCommandCenterAction = openCommandCenterAction;
        DataContext = _vm;

        if (_openCommandCenterAction == null)
            OpenCommandCenterLinkButton.Visibility = Visibility.Collapsed;

        _vm.Messages.CollectionChanged += (_, _) =>
        {
            // Let collection notifications finish before scrolling can trigger WPF layout.
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (!IsLoaded)
                    return;

                UpdateEmptyState();
                if (MessageList.Items.Count > 0)
                    MessageList.ScrollIntoView(MessageList.Items[^1]);
            }));
        };

        _vm.PropertyChanged += OnVmPropertyChanged;

        Loaded += (_, _) =>
        {
            UpdateEmptyState();
            UpdatePlaceholderVisibility();
        };
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChatViewModel.InputText))
        {
            Dispatcher.Invoke(UpdatePlaceholderVisibility);
        }
        else if (e.PropertyName == nameof(ChatViewModel.StatusText))
        {
            Dispatcher.Invoke(() =>
            {
                var text = _vm.StatusText;
                if (string.IsNullOrEmpty(text))
                {
                    StatusBar.Visibility = Visibility.Collapsed;
                }
                else
                {
                    StatusLabel.Text = text;
                    StatusBar.Visibility = Visibility.Visible;
                }
            });
        }
        else if (e.PropertyName == nameof(ChatViewModel.IsRecording))
        {
            Dispatcher.Invoke(() =>
            {
                if (_vm.IsRecording)
                {
                    StatusBar.Visibility = Visibility.Visible;
                    StatusLabel.Text = "Recording...";
                }
            });
        }
    }

    private void UpdateEmptyState()
    {
        EmptyState.Visibility = _vm.Messages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdatePlaceholderVisibility()
    {
        if (PlaceholderOverlay != null)
        {
            PlaceholderOverlay.Visibility = string.IsNullOrEmpty(_vm.InputText)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private async void SendButton_Click(object sender, RoutedEventArgs e)
    {
        await _vm.SendMessageAsync();
    }

    private async void InputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !e.KeyboardDevice.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            await _vm.SendMessageAsync();
        }
    }

    private void MicButton_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _vm.StartRecording();
    }

    private async void MicButton_MouseUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        await _vm.StopRecordingAndSendAsync();
    }

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    private void OpenCommandCenter_Click(object sender, RoutedEventArgs e)
    {
        _openCommandCenterAction?.Invoke();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
