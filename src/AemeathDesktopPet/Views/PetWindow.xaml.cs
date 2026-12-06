using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AemeathDesktopPet.Engine;
using AemeathDesktopPet.Interop;
using AemeathDesktopPet.Models;
using AemeathDesktopPet.Services;
using AemeathDesktopPet.ViewModels;

namespace AemeathDesktopPet.Views;

public partial class PetWindow : Window
{
    private readonly PetViewModel _vm;
    private readonly DispatcherTimer _hoverTimer;
    private readonly DispatcherTimer _idleBubbleTimer;
    private readonly DispatcherTimer _distillationTimer;
    private readonly DispatcherTimer _environmentContextTimer;
    private Hardcodet.Wpf.TaskbarNotification.TaskbarIcon? _trayIcon;

    // Child windows
    private CatWindow? _catWindow;
    private ChatWindow? _chatWindow;
    private CommandCenterWindow? _commandCenterWindow;
    private QuickInputWindow? _quickInputWindow;

    // Particle TextBlocks pool
    private readonly Dictionary<Particle, TextBlock> _particleElements = new();

    // Click-through, Fullscreen & Pet visibility tray items
    private bool _isClickThrough;
    private bool _isAutoFullscreenClickThrough;
    private bool _isFarewellInProgress;
    private MenuItem? _clickThroughTrayItem;
    private MenuItem? _petVisibleTrayItem;

    // Drag state
    private Point _dragClickOffset;
    private Point _mouseDownPoint;
    private bool _isPointerDown;
    private bool _hasDragged;

    // Activity monitor time tracking
    private DateTime _lastSpeechTime = DateTime.Now;
    private DateTime _workStartedTime = DateTime.Now;

    public PetWindow()
    {
        InitializeComponent();

        _vm = new PetViewModel();
        DataContext = _vm;

        // Hover timer for PET_HAPPY (2 second hover)
        _hoverTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _hoverTimer.Tick += (_, _) =>
        {
            _hoverTimer.Stop();
            _vm.OnPetHappy();
        };

        // Idle speech bubble timer (random chatter every 30-90 seconds)
        _idleBubbleTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(45)
        };
        _idleBubbleTimer.Tick += OnIdleBubbleTick;

        // Observation distillation timer (every 30 minutes)
        _distillationTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMinutes(30)
        };
        _distillationTimer.Tick += OnDistillationTick;

        // Lightweight environment context & non-hiding fullscreen topmost safeguard (every 2s)
        _environmentContextTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _environmentContextTimer.Tick += OnEnvironmentContextTick;

        // Bind position to window location
        _vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(PetViewModel.PetX) or nameof(PetViewModel.PetY))
            {
                Left = _vm.PetX;
                Top = _vm.PetY;
                if (SpeechBubblePopup.IsOpen)
                {
                    SpeechBubblePopup.HorizontalOffset += 0.01;
                    SpeechBubblePopup.HorizontalOffset -= 0.01;
                }
            }
            if (args.PropertyName == nameof(PetViewModel.SpriteSize))
            {
                Width = _vm.SpriteSize;
                Height = _vm.SpriteSize;
            }
            if (args.PropertyName == nameof(PetViewModel.AssistantStatus))
            {
                Dispatcher.BeginInvoke(UpdateAssistantStatusVisuals);
            }
            if (args.PropertyName == nameof(PetViewModel.ShowSealProp))
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (SealPropImage != null)
                        SealPropImage.Visibility = _vm.ShowSealProp ? Visibility.Visible : Visibility.Collapsed;
                });
            }
        };

        SpeechBubbleControl.VisibilityStateChanged += isVisible =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                SpeechBubblePopup.IsOpen = isVisible && IsVisible;
            });
        };

        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Make tool window (hidden from Alt+Tab)
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32Api.SetToolWindow(hwnd);

        // Set window size to match sprite
        Width = _vm.SpriteSize;
        Height = _vm.SpriteSize;

        // Initialize and start engines
        _vm.Initialize();
        Left = _vm.PetX;
        Top = _vm.PetY;

        // Set up system tray
        SetupTrayIcon();

        // Subscribe to particle updates
        _vm.Particles.ParticlesChanged += OnParticlesChanged;

        // Subscribe to glitch effect
        _vm.Glitch.GlitchFrameChanged += OnGlitchFrame;
        _vm.Glitch.GlitchEnded += OnGlitchEnded;

        // Apply Desktop Pet visibility (supports Work PC / Pet-Off mode while keeping Tray + Command Center + Reminders active)
        ApplyDesktopPetVisibility(initialStartup: true);

        // Set up global hotkey for push-to-talk
        SetupGlobalHotkey();

        // Set up pomodoro integration
        SetupPomodoroIntegration();

        // Suppress auto-singing when no music folder configured
        UpdateSuppressSinging();

        // Start observation distillation timer
        _distillationTimer.Start();

        // Screen awareness & Assistant status indicator
        UpdateScreenWatchBadge();
        UpdateAssistantStatusVisuals();

        // Surface local due reminders as optional Aemeath speech bubble + stacked interactive desktop toast
        if (_vm.AssistantHost != null)
        {
            _vm.AssistantHost.Scheduler.ReminderDue += reminder =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    var isFullscreenDnd = _vm.Config.Config.DeferRemindersInFullscreen
                        && _vm.Environment.IsFullscreenAppActive();
                    if (!isFullscreenDnd)
                    {
                        if (_vm.Config.Config.EnableDesktopPet && IsVisible)
                        {
                            _vm.OnNotificationReceived();
                            SpeechBubbleControl.ShowMessage($"Reminder: {reminder.Title}", 8.0);
                        }
                        try
                        {
                            var toast = new ReminderToastWindow(
                                reminder,
                                onComplete: id =>
                                {
                                    _vm.AssistantHost?.Reminders.CompleteReminder(id);
                                    _vm.RefreshAssistantStatus();
                                },
                                onSnooze: (id, mins) =>
                                {
                                    _vm.AssistantHost?.Reminders.SnoozeReminder(id, TimeSpan.FromMinutes(mins));
                                    _vm.RefreshAssistantStatus();
                                });
                            toast.Show();
                        }
                        catch
                        {
                            // Best-effort desktop toast
                        }
                    }
                    else
                    {
                        _vm.AssistantHost?.Database.AppendAudit(
                            "reminder",
                            "toast_deferred_dnd",
                            "deferred",
                            $"Fullscreen app active; kept due reminder '{reminder.Title}' in status badge.");
                    }
                    _vm.RefreshAssistantStatus();
                });
            };
        }

        // Optional startup flag to immediately open Command Center (used by shortcuts & E2E tests)
        if (string.Equals(Environment.GetEnvironmentVariable("AEMEATH_OPEN_CENTER"), "1", StringComparison.Ordinal))
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                OpenCommandCenter(CommandCenterSection.Today)));
        }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _idleBubbleTimer.Stop();
        _distillationTimer.Stop();
        _environmentContextTimer.Stop();
        _catWindow?.Close();
        _chatWindow?.Close();
        _quickInputWindow?.Close();
        _commandCenterWindow?.Close();
        _quickInputHotkey?.Dispose();
        _quickInputHotkey = null;
        _vm.Shutdown();
        _trayIcon?.Dispose();
    }

    // --- Mouse Interactions ---

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);

        if (e.ClickCount == 2)
        {
            _isPointerDown = false;
            _hasDragged = false;
            OpenChat();
            e.Handled = true;
            return;
        }

        _dragClickOffset = e.GetPosition(this);
        _mouseDownPoint = _dragClickOffset;
        _isPointerDown = true;
        _hasDragged = false;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (_isPointerDown && IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed)
        {
            var currentPos = e.GetPosition(this);
            if (!_hasDragged)
            {
                var dx = Math.Abs(currentPos.X - _mouseDownPoint.X);
                var dy = Math.Abs(currentPos.Y - _mouseDownPoint.Y);
                var thresholdX = Math.Max(SystemParameters.MinimumHorizontalDragDistance, 5.0);
                var thresholdY = Math.Max(SystemParameters.MinimumVerticalDragDistance, 5.0);
                if (dx < thresholdX && dy < thresholdY)
                    return;

                _hasDragged = true;
                _vm.OnDragStart();
            }

            double newLeft = Left + (currentPos.X - _dragClickOffset.X);
            double newTop = Top + (currentPos.Y - _dragClickOffset.Y);
            _vm.OnDragMove(newLeft, newTop);
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        var wasPointerDown = _isPointerDown;
        var wasDragged = _hasDragged;
        _isPointerDown = false;
        _hasDragged = false;

        if (IsMouseCaptured)
            ReleaseMouseCapture();

        if (wasDragged)
        {
            _vm.OnDragEnd();
        }
        else if (wasPointerDown)
        {
            _vm.OnLeftClick();
        }
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        _hoverTimer.Start();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverTimer.Stop();
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        ShowContextMenu();
    }

    // --- Context Menu (expanded per design Section 4.4) ---

    private void ShowContextMenu()
    {
        var menu = new ContextMenu();

        // Command Center (primary V2 personal assistant workspace)
        var centerItem = new MenuItem { Header = "Open Command Center", FontWeight = FontWeights.SemiBold };
        centerItem.Click += (_, _) => OpenCommandCenter(CommandCenterSection.Today);

        var quickInputItem = new MenuItem { Header = "Quick Input" };
        quickInputItem.Click += (_, _) => OpenQuickInput();

        // Chat (legacy compact chat window retained for compatibility)
        var chatItem = new MenuItem { Header = "Chat with Aemeath" };
        chatItem.Click += (_, _) => OpenChat();

        // Sing
        var singItem = new MenuItem { Header = "Sing a Song" };
        if (_vm.Music.HasSongs)
            singItem.Click += (_, _) => _vm.OnSingRequested();
        else
        {
            singItem.Header = "Sing a Song (no music folder set)";
            singItem.IsEnabled = false;
        }

        // Paper Plane
        var planeItem = new MenuItem { Header = "Throw Paper Plane" };
        planeItem.Click += (_, _) => _vm.OnPaperPlaneRequested();

        // Companion Animations (V8.2)
        var danceItem = new MenuItem { Header = "Idol Dance" };
        danceItem.Click += (_, _) => _vm.OnIdolDanceRequested();

        var sipItem = new MenuItem { Header = "Sip Tea" };
        sipItem.Click += (_, _) => _vm.OnSipDrinkRequested();

        var readItem = new MenuItem { Header = "Read Book" };
        readItem.Click += (_, _) => _vm.OnReadBookRequested();

        menu.Items.Add(centerItem);
        menu.Items.Add(quickInputItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(chatItem);
        menu.Items.Add(singItem);
        menu.Items.Add(planeItem);
        menu.Items.Add(danceItem);
        menu.Items.Add(sipItem);
        menu.Items.Add(readItem);
        menu.Items.Add(new Separator());

        // Call Cat
        if (_vm.Config.Config.EnableBlackCat)
        {
            var callCatItem = new MenuItem { Header = $"Call {_vm.Config.Config.CatName}" };
            callCatItem.Click += (_, _) => _vm.OnCallCat();
            menu.Items.Add(callCatItem);
        }

        menu.Items.Add(new Separator());

        // How's Aemeath?
        var statsItem = new MenuItem { Header = "How's Aemeath?" };
        statsItem.Click += (_, _) =>
        {
            var popup = new StatsPopup(_vm.CurrentStats);
            popup.Show();
        };
        menu.Items.Add(statsItem);

        menu.Items.Add(new Separator());

        // Click-Through toggle
        var clickThroughItem = new MenuItem
        {
            Header = "Click-Through Mode",
            IsCheckable = true,
            IsChecked = _isClickThrough,
        };
        clickThroughItem.Click += (_, _) => ToggleClickThrough();
        menu.Items.Add(clickThroughItem);

        menu.Items.Add(new Separator());

        // Settings
        var settingsItem = new MenuItem { Header = "Settings" };
        settingsItem.Click += (_, _) => OpenSettings();
        menu.Items.Add(settingsItem);

        // Hide (graceful WaveGoodbye farewell when enabled)
        var hideItem = new MenuItem { Header = "See you later!" };
        hideItem.Click += async (_, _) =>
        {
            await PerformGracefulFarewellAsync(() =>
            {
                Hide();
                _catWindow?.Hide();
                _trayIcon?.ShowBalloonTip("Aemeath", "I'm still here~ Find me in the system tray!",
                    Hardcodet.Wpf.TaskbarNotification.BalloonIcon.Info);
            });
        };
        menu.Items.Add(hideItem);

        menu.Items.Add(new Separator());

        // Quit (graceful WaveGoodbye farewell when enabled)
        var quitItem = new MenuItem { Header = "Quit" };
        quitItem.Click += async (_, _) =>
        {
            await PerformGracefulFarewellAsync(() => Application.Current.Shutdown());
        };
        menu.Items.Add(quitItem);

        menu.IsOpen = true;
    }

    private async Task PerformGracefulFarewellAsync(Action finalAction)
    {
        if (!IsVisible
            || !_vm.Config.Config.EnableDesktopPet
            || !_vm.Config.Config.EnableShutdownWave)
        {
            finalAction();
            return;
        }

        // Clicking hide/quit again while already waving skips immediately to finalAction
        if (_isFarewellInProgress)
        {
            finalAction();
            return;
        }

        _isFarewellInProgress = true;
        try
        {
            _vm.OnFarewellRequested();
            SpeechBubbleControl.ShowMessage("See you soon~ \u2726", 1.2);
            using var failsafe = new CancellationTokenSource(1300);
            try
            {
                await Task.Delay(1150, failsafe.Token);
            }
            catch (OperationCanceledException)
            {
                // Hard 1.3s failsafe guarantees OS/app shutdown is never blocked
            }
        }
        finally
        {
            _isFarewellInProgress = false;
        }

        finalAction();
    }

    private void OpenSettings()
    {
        var settings = new SettingsWindow(_vm.Config, _vm.Music, _vm.BackendManager);
        if (IsVisible)
            settings.Owner = this;
        else
            settings.WindowStartupLocation = WindowStartupLocation.CenterScreen;

        if (settings.ShowDialog() == true)
        {
            _vm.ApplySettings();
            UpdateScreenWatchBadge();
            ApplyDesktopPetVisibility(initialStartup: false);
        }
    }

    /// <summary>
    /// Fullscreen non-hiding policy: desktop pet visibility is strictly governed by
    /// <see cref="AppConfig.EnableDesktopPet"/> and NEVER auto-hidden on fullscreen games or videos.
    /// </summary>
    internal static bool ShouldShowDesktopPet(AppConfig config, bool isFullscreenAppActive)
    {
        _ = isFullscreenAppActive;
        return config.EnableDesktopPet;
    }

    private void ApplyDesktopPetVisibility(bool initialStartup)
    {
        var petEnabled = ShouldShowDesktopPet(_vm.Config.Config, _vm.Environment.IsFullscreenAppActive());
        if (_petVisibleTrayItem != null)
            _petVisibleTrayItem.IsChecked = petEnabled;

        if (!petEnabled)
        {
            _idleBubbleTimer.Stop();
            _environmentContextTimer.Stop();
            SpeechBubbleControl.Hide();
            SpeechBubblePopup.IsOpen = false;
            _vm.PausePetVisualEngines();
            if (_catWindow != null)
            {
                _catWindow.Close();
                _catWindow = null;
            }
            Hide();
            return;
        }

        Show();
        _vm.ResumePetVisualEngines();
        if (!_environmentContextTimer.IsEnabled)
            _environmentContextTimer.Start();

        if (_vm.Config.Config.EnableBlackCat && _catWindow == null)
            CreateCatWindow();
        else if (!_vm.Config.Config.EnableBlackCat && _catWindow != null)
        {
            _catWindow.Close();
            _catWindow = null;
        }
        else if (_catWindow != null && !_catWindow.IsVisible)
        {
            _catWindow.Show();
        }

        if (_vm.Config.Config.EnableProactiveChatter)
        {
            if (!_idleBubbleTimer.IsEnabled)
                _idleBubbleTimer.Start();
        }
        else
        {
            _idleBubbleTimer.Stop();
        }

        if (initialStartup && _vm.Config.Config.EnableProactiveChatter)
        {
            var greeting = OfflineResponses.GetGreeting(_vm.CurrentStats, DateTime.Now);
            SpeechBubbleControl.ShowMessage(greeting, 5.0);
        }
    }

    private void OpenCommandCenter(CommandCenterSection initialSection = CommandCenterSection.Today)
    {
        if (_vm.AssistantHost == null)
        {
            OpenChat();
            return;
        }

        if (_commandCenterWindow != null && _commandCenterWindow.IsVisible)
        {
            _commandCenterWindow.ViewModel.SelectedSection = initialSection;
            _commandCenterWindow.Activate();
            return;
        }

        var vm = new CommandCenterViewModel(
            _vm.AssistantHost,
            () => _vm.Chat,
            () => _vm.BackendManager,
            _vm.Memory,
            onWorkModeOrPetChanged: () => Dispatcher.BeginInvoke(() =>
            {
                _vm.ApplySettings();
                UpdateScreenWatchBadge();
                ApplyDesktopPetVisibility(initialStartup: false);
            }))
        {
            SelectedSection = initialSection
        };
        _commandCenterWindow = new CommandCenterWindow(
            vm,
            openSettingsAction: OpenSettings,
            openQuickInputAction: OpenQuickInput);
        _commandCenterWindow.Closed += (_, _) => _commandCenterWindow = null;
        _commandCenterWindow.Show();
    }

    private void OpenQuickInput()
    {
        if (_vm.AssistantHost == null)
            return;

        if (_quickInputWindow != null && _quickInputWindow.IsVisible)
        {
            _quickInputWindow.Activate();
            return;
        }

        _quickInputWindow = new QuickInputWindow(
            _vm.AssistantHost.Coordinator,
            () => _vm.AssistantHost.Sidecar.CreateLiveChatService() ?? _vm.Chat,
            () => OpenCommandCenter(CommandCenterSection.Conversation));
        _quickInputWindow.Closed += (_, _) => _quickInputWindow = null;
        _quickInputWindow.Show();
    }

    private void StatusPill_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var target = _vm.AssistantStatus.State switch
        {
            AssistantVisualState.NeedsApproval => CommandCenterSection.Approvals,
            AssistantVisualState.CapturingContext => CommandCenterSection.Conversation,
            _ => CommandCenterSection.Today
        };
        OpenCommandCenter(target);
    }

    private void ScreenWatchBadge_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _vm.AssistantHost?.ContextCapture.ClearAll("Stopped from PetWindow indicator");
        UpdateScreenWatchBadge();
        UpdateAssistantStatusVisuals();
    }

    private void UpdateAssistantStatusVisuals()
    {
        if (StatusDot == null || ScreenWatchBadge == null)
            return;

        var status = _vm.AssistantStatus;
        var brushKey = status.State switch
        {
            AssistantVisualState.Error => "AccentDangerBrush",
            AssistantVisualState.CapturingContext => "AccentDangerBrush",
            AssistantVisualState.NeedsApproval => "AccentAmberBrush",
            AssistantVisualState.Ready => "AccentSuccessBrush",
            AssistantVisualState.Thinking => "AccentPinkBrush",
            _ => "AccentCyanBrush"
        };

        if (TryFindResource(brushKey) is Brush dotBrush)
            StatusDot.Fill = dotBrush;

        var saConfig = _vm.Config.Config.ScreenAwareness;
        ScreenWatchBadge.Visibility = (status.IsCapturingContext || (saConfig.Enabled && saConfig.ShowScreenWatchIndicator))
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OpenChat()
    {
        if (_chatWindow != null && _chatWindow.IsVisible)
        {
            _chatWindow.Activate();
            return;
        }

        _vm.OnChatRequested();

        var chatVm = new ChatViewModel(
            _vm.Chat, _vm.Memory, _vm.Stats,
            _vm.Tts, _vm.VoiceInput, _vm.Stt,
            () => _vm.Config.Config,
            _vm.MemoryBridge);
        _chatWindow = new ChatWindow(
            chatVm,
            openCommandCenterAction: () => OpenCommandCenter(CommandCenterSection.Conversation));
        _chatWindow.Closed += (_, _) =>
        {
            _vm.OnChatClosed();
            _chatWindow = null;
        };
        _chatWindow.Show();
    }

    // --- Global Hotkey (Push-to-Talk) ---

    private ChatViewModel? _hotkeyVm;
    private GlobalHotkeyService? _quickInputHotkey;

    private void SetupGlobalHotkey()
    {
        var vi = _vm.Config.Config.VoiceInput;

        _vm.GlobalHotkey.Configure(vi.Hotkey);
        _vm.GlobalHotkey.HotkeyPressed += () =>
        {
            Dispatcher.Invoke(() =>
            {
                // Open chat if not open, and start recording
                OpenChat();
                if (_chatWindow?.DataContext is ChatViewModel vm)
                {
                    _hotkeyVm = vm;
                    vm.StartRecording();
                }
            });
        };
        _vm.GlobalHotkey.HotkeyReleased += () =>
        {
            Dispatcher.Invoke(async () =>
            {
                if (_hotkeyVm != null)
                {
                    await _hotkeyVm.StopRecordingAndSendAsync();
                    _hotkeyVm = null;
                }
            });
        };

        if (vi.Enabled)
            _vm.GlobalHotkey.Start();

        // Register global Quick Input hotkey (default Alt+Space) for instant desktop-wide palette access
        var quickCombo = _vm.Config.Config.QuickInputHotkey;
        if (!string.IsNullOrWhiteSpace(quickCombo))
        {
            try
            {
                _quickInputHotkey = new GlobalHotkeyService();
                _quickInputHotkey.Configure(quickCombo);
                _quickInputHotkey.HotkeyPressed += () => Dispatcher.BeginInvoke(OpenQuickInput);
                _quickInputHotkey.Start();
            }
            catch
            {
                // Ignore if hotkey is already claimed by another launcher
            }
        }
    }

    // --- Pomodoro Integration ---

    private async Task<string> GetPomodoroAiResponseAsync(string prompt, string[] fallbackPool, string? taskTitle = null)
    {
        if (_vm.Chat.IsAvailable)
        {
            try
            {
                var response = await _vm.Chat.SendMessageAsync(prompt, Array.Empty<ChatMessage>());
                if (!string.IsNullOrWhiteSpace(response))
                    return response;
            }
            catch { /* fall through to offline */ }
        }
        return OfflineResponses.GetPomodoroLine(fallbackPool, taskTitle);
    }

    private string BuildPomodoroPrompt(string template, string? taskTitle = null, int? duration = null, string? breakType = null)
    {
        return template
            .Replace("{taskTitle}", taskTitle ?? "my task")
            .Replace("{duration}", (duration ?? 25).ToString())
            .Replace("{breakType}", breakType ?? "short");
    }

    private string AppendActivitySummary(string prompt, DateTime from)
    {
        if (!_vm.ActivityMonitor.IsAvailable)
            return prompt;
        var summary = _vm.ActivityMonitor.GetActivitySummary(from, DateTime.Now);
        if (!string.IsNullOrEmpty(summary))
            prompt += "\n\n" + summary;
        var cameraSummary = _vm.ActivityMonitor.GetCameraSummary(from, DateTime.Now);
        if (!string.IsNullOrEmpty(cameraSummary))
            prompt += "\n\n" + cameraSummary;
        return prompt;
    }

    private void SetupPomodoroIntegration()
    {
        var pomo = _vm.PomodoroIntegration;
        if (pomo == null)
            return;

        pomo.WorkStarted += async (taskTitle, duration) =>
        {
            _workStartedTime = DateTime.Now;
            UpdateSuppressSinging();
            _vm.OnPomodoroWorkStarted();
            _vm.ObservationBuffer.AddObservation("pomodoro",
                $"Work session started: \"{taskTitle}\" ({duration} min)", "PomodoroWork");
            var prompt = BuildPomodoroPrompt(
                _vm.Config.Config.PomodoroIntegration.WorkStartedPrompt,
                taskTitle, duration);
            prompt = AppendActivitySummary(prompt, DateTime.Now.AddMinutes(-5));
            var text = await GetPomodoroAiResponseAsync(prompt, OfflineResponses.PomodoroWorkStarted, taskTitle);
            if (_vm.Config.Config.EnableDesktopPet && IsVisible)
                SpeechBubbleControl.ShowMessage(text, 6.0);
            _lastSpeechTime = DateTime.Now;
        };

        pomo.WorkFinished += async (taskTitle) =>
        {
            UpdateSuppressSinging();
            _vm.OnPomodoroWorkFinished();
            _vm.ObservationBuffer.AddObservation("pomodoro",
                $"Work session finished: \"{taskTitle}\"", "PomodoroWork");
            var prompt = BuildPomodoroPrompt(
                _vm.Config.Config.PomodoroIntegration.WorkFinishedPrompt,
                taskTitle);
            prompt = AppendActivitySummary(prompt, _workStartedTime);
            var text = await GetPomodoroAiResponseAsync(prompt, OfflineResponses.PomodoroWorkFinished, taskTitle);
            if (_vm.Config.Config.EnableDesktopPet && IsVisible)
                SpeechBubbleControl.ShowMessage(text, 6.0);
            _lastSpeechTime = DateTime.Now;
            if (_vm.Tts.IsAvailable)
                _ = _vm.Tts.SpeakAsync(text);
        };

        pomo.BreakStarted += async (breakType, duration) =>
        {
            UpdateSuppressSinging();
            _vm.OnPomodoroBreakStarted();
            _vm.ObservationBuffer.AddObservation("pomodoro",
                $"Break started: {breakType} ({duration} min)", "PomodoroBreak");
            var prompt = BuildPomodoroPrompt(
                _vm.Config.Config.PomodoroIntegration.BreakStartedPrompt,
                breakType: breakType == "long" ? "long" : "short",
                duration: duration ?? 5);
            prompt = AppendActivitySummary(prompt, DateTime.Now.AddMinutes(-5));
            var text = await GetPomodoroAiResponseAsync(prompt, OfflineResponses.PomodoroBreakStarted);
            if (_vm.Config.Config.EnableDesktopPet && IsVisible)
                SpeechBubbleControl.ShowMessage(text, 5.0);
            _lastSpeechTime = DateTime.Now;
            if (_vm.Tts.IsAvailable)
                _ = _vm.Tts.SpeakAsync(text);
        };

        pomo.BreakFinished += async () =>
        {
            UpdateSuppressSinging();
            _vm.OnPomodoroBreakFinished();
            _vm.ObservationBuffer.AddObservation("pomodoro",
                "Break finished", "PomodoroBreak");
            var prompt = BuildPomodoroPrompt(
                _vm.Config.Config.PomodoroIntegration.BreakFinishedPrompt);
            prompt = AppendActivitySummary(prompt, DateTime.Now.AddMinutes(-5));
            var text = await GetPomodoroAiResponseAsync(prompt, OfflineResponses.PomodoroBreakFinished);
            if (_vm.Config.Config.EnableDesktopPet && IsVisible)
                SpeechBubbleControl.ShowMessage(text, 4.0);
            _lastSpeechTime = DateTime.Now;
        };

        pomo.TaskAdded += async (taskTitle) =>
        {
            _vm.ObservationBuffer.AddObservation("pomodoro",
                $"Task added: \"{taskTitle}\"", "Default");
            var prompt = BuildPomodoroPrompt(
                _vm.Config.Config.PomodoroIntegration.TaskAddedPrompt,
                taskTitle);
            prompt = AppendActivitySummary(prompt, DateTime.Now.AddMinutes(-5));
            var text = await GetPomodoroAiResponseAsync(prompt, OfflineResponses.TaskAddedReactions, taskTitle);
            SpeechBubbleControl.ShowMessage(text, 4.0);
            _lastSpeechTime = DateTime.Now;
        };
    }

    private void OnEnvironmentContextTick(object? sender, EventArgs e)
    {
        if (!_vm.Config.Config.EnableDesktopPet || !IsVisible)
            return;

        var context = ResolveActivityContext();
        var (procName, _) = _vm.Environment.GetForegroundAppInfo();
        var isCoding = EnvironmentDetector.IsCodingProcess(procName);
        _vm.UpdateEnvironmentContext(context, isCoding);

        // Fullscreen non-hiding safeguard: NEVER hide PetWindow on fullscreen games or videos.
        // Instead, non-activatingly re-assert HWND_TOPMOST over borderless fullscreen windows.
        bool isFullscreen = _vm.Environment.IsFullscreenAppActive();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (isFullscreen && _vm.Config.Config.KeepPetAboveFullscreen && hwnd != IntPtr.Zero)
        {
            _vm.Environment.ReassertTopmostOverFullscreen(hwnd);
        }

        // Optional click-through pass-through during fullscreen games (never hides pet!)
        bool shouldAutoPassThrough = isFullscreen
            && _vm.Config.Config.AutoClickThroughInFullscreen
            && context == ActivityContext.Gaming;
        if (shouldAutoPassThrough != _isAutoFullscreenClickThrough)
        {
            _isAutoFullscreenClickThrough = shouldAutoPassThrough;
            if (hwnd != IntPtr.Zero)
            {
                bool effectiveClickThrough = _isClickThrough || _isAutoFullscreenClickThrough;
                Win32Api.SetClickThrough(hwnd, effectiveClickThrough);
                ClickThroughIndicator.Visibility = effectiveClickThrough ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    private void UpdateSuppressSinging()
    {
        var pomo = _vm.PomodoroIntegration;
        bool isWorkMode = pomo is { IsWorkMode: true };
        _vm.Behavior.SuppressSinging = isWorkMode || !_vm.Music.HasSongs;
    }

    // --- Screen Awareness Badge ---

    private void UpdateScreenWatchBadge()
    {
        var saConfig = _vm.Config.Config.ScreenAwareness;
        ScreenWatchBadge.Visibility = (saConfig.Enabled && saConfig.ShowScreenWatchIndicator)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    // --- Observation Distillation ---

    private async void OnDistillationTick(object? sender, EventArgs e)
    {
        if (_vm.MemoryBridge == null)
            return;

        // Purge expired observations first
        _vm.ObservationBuffer.PurgeExpired();

        // Submit pending observations for distillation
        await _vm.MemoryBridge.SubmitObservationsAsync();
    }

    // --- Cat Window ---

    private void CreateCatWindow()
    {
        _catWindow = new CatWindow(_vm.CatBehavior);
        _catWindow.Show();
    }

    // --- Particles ---

    private void OnParticlesChanged()
    {
        // Remove expired particle elements
        var expiredKeys = _particleElements.Keys
            .Where(p => !_vm.Particles.Particles.Contains(p)).ToList();
        foreach (var key in expiredKeys)
        {
            ParticleCanvas.Children.Remove(_particleElements[key]);
            _particleElements.Remove(key);
        }

        // Add/update particle elements
        foreach (var p in _vm.Particles.Particles)
        {
            if (!_particleElements.TryGetValue(p, out var tb))
            {
                tb = new TextBlock
                {
                    Text = p.Glyph,
                    FontSize = 16,
                    IsHitTestVisible = false,
                    Foreground = GetParticleBrush(p.Type),
                };
                ParticleCanvas.Children.Add(tb);
                _particleElements[p] = tb;
            }

            // Position relative to canvas — particles have world-space coords,
            // offset by pet position to get canvas-local coords
            Canvas.SetLeft(tb, p.X - _vm.PetX + 40);
            Canvas.SetTop(tb, p.Y - _vm.PetY + 80);
            tb.Opacity = p.Opacity;
        }
    }

    private static SolidColorBrush GetParticleBrush(ParticleType type) => type switch
    {
        ParticleType.MusicNote => new SolidColorBrush(Color.FromRgb(0x5C, 0xB8, 0xE6)),
        ParticleType.Heart => new SolidColorBrush(Color.FromRgb(0xF2, 0xA0, 0xB5)),
        ParticleType.Sparkle => new SolidColorBrush(Color.FromRgb(0xF5, 0xE0, 0x6D)),
        ParticleType.SleepZ => new SolidColorBrush(Color.FromRgb(0xA8, 0xE0, 0xF0)),
        ParticleType.PawPrint => new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x3D)),
        ParticleType.FurPuff => new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xF0)),
        ParticleType.Steam => new SolidColorBrush(Color.FromRgb(0xFF, 0xF4, 0xE9)),
        ParticleType.Confetti => new SolidColorBrush(Color.FromRgb(0xF5, 0xE0, 0x6D)),
        ParticleType.Snowflake => new SolidColorBrush(Color.FromRgb(0xA8, 0xE0, 0xF0)),
        ParticleType.Raindrop => new SolidColorBrush(Color.FromRgb(0x5C, 0xB8, 0xE6)),
        ParticleType.AlertPing => new SolidColorBrush(Color.FromRgb(0x7A, 0xEA, 0xF7)),
        _ => Brushes.White,
    };

    // --- Glitch Effect ---

    private void OnGlitchFrame(double opacity, double hOffset, bool rgbSplit)
    {
        PetSprite.Opacity = opacity * _vm.PetOpacity;

        // Horizontal displacement via RenderTransform
        PetSprite.RenderTransform = new TranslateTransform(hOffset, 0);

        if (rgbSplit)
        {
            // Show overlay with slight offset and tint for RGB split effect
            GlitchOverlay.Visibility = Visibility.Visible;
            GlitchOverlay.Source = _vm.CurrentFrame;
            GlitchOverlay.RenderTransform = new TranslateTransform(-hOffset * 0.5, 0);
            GlitchOverlay.Opacity = 0.3;
        }
        else
        {
            GlitchOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void OnGlitchEnded()
    {
        PetSprite.Opacity = _vm.PetOpacity;
        PetSprite.RenderTransform = Transform.Identity;
        GlitchOverlay.Visibility = Visibility.Collapsed;
    }

    // --- Idle Speech Bubbles ---

    private ActivityContext ResolveActivityContext()
    {
        var pomo = _vm.PomodoroIntegration;
        if (pomo is { IsWorkMode: true })
            return ActivityContext.PomodoroWork;
        if (pomo is { IsBreakMode: true })
            return ActivityContext.PomodoroBreak;

        if (_vm.ActivityMonitor.IsAvailable)
        {
            var detected = _vm.ActivityMonitor.DetectActivityContext();
            if (detected != ActivityContext.Default)
                return detected;
        }

        return ActivityContext.Default;
    }

    private async void OnIdleBubbleTick(object? sender, EventArgs e)
    {
        if (!_vm.Config.Config.EnableDesktopPet || !_vm.Config.Config.EnableProactiveChatter)
            return;

        var rng = new Random();

        // Resolve context and look up configured frequency
        var context = ResolveActivityContext();
        var level = _vm.Config.Config.SpeechFrequency.GetLevel(context);
        var interval = SpeechFrequencyConfig.GetInterval(level);

        if (interval == null)
        {
            // Silent: re-check context in 30s but don't speak
            _idleBubbleTimer.Interval = TimeSpan.FromSeconds(30);
            return;
        }

        var (min, max) = interval.Value;
        _idleBubbleTimer.Interval = TimeSpan.FromSeconds(min + rng.NextDouble() * (max - min));

        // Don't show bubble during certain states
        var state = _vm.CurrentState;
        if (state is PetState.Drag or PetState.Thrown or PetState.Fall
            or PetState.Chat or PetState.Sleep or PetState.Speaking
            or PetState.WaveGoodbye or PetState.PomodoroFocus)
            return;

        // Try screen awareness commentary first
        var screenComment = _vm.ScreenAwareness.ConsumeLatestCommentary();
        if (!string.IsNullOrEmpty(screenComment))
        {
            // Log screen observation to buffer for memory distillation
            _vm.ObservationBuffer.AddObservation("screen", screenComment, context.ToString());

            SpeechBubbleControl.ShowMessage(screenComment, 5.0);
            _lastSpeechTime = DateTime.Now;
            if (_vm.Config.Config.Tts.SpeakIdleChatter && _vm.Tts.IsAvailable)
                _ = _vm.Tts.SpeakAsync(screenComment);
            return;
        }

        // Try activity-aware AI chatter when available
        if (_vm.ActivityMonitor.IsAvailable && _vm.Chat.IsAvailable)
        {
            var activitySummary = _vm.ActivityMonitor.GetActivitySummary(_lastSpeechTime, DateTime.Now);
            var cameraSummary = _vm.ActivityMonitor.GetCameraSummary(_lastSpeechTime, DateTime.Now);
            if (!string.IsNullOrEmpty(activitySummary) || !string.IsNullOrEmpty(cameraSummary))
            {
                // Log activity and camera observations to buffer
                if (!string.IsNullOrEmpty(activitySummary))
                    _vm.ObservationBuffer.AddObservation("activity", activitySummary, context.ToString());
                if (!string.IsNullOrEmpty(cameraSummary))
                    _vm.ObservationBuffer.AddObservation("camera", cameraSummary, context.ToString());

                var activityContext = string.Join(" ", new[] { activitySummary, cameraSummary }.Where(s => !string.IsNullOrEmpty(s)));
                var prompt = $"[Idle Chatter] You're Aemeath, commenting on what the user has been doing recently and how they seem. {activityContext} Say something short (1-2 sentences) — react to their activity or emotional state, make a casual observation, or ask a related question. Stay in character.";
                var text = await GetPomodoroAiResponseAsync(prompt, OfflineResponses.IdleChatter);
                SpeechBubbleControl.ShowMessage(text, 5.0);
                _lastSpeechTime = DateTime.Now;
                return;
            }
        }

        // Try built-in Activity Tracker plugin chatter when external ActivityMonitor is not used
        if (_vm.AssistantHost?.ActivityTracker is { IsEnabled: true } builtInTracker && _vm.Chat.IsAvailable)
        {
            var builtInSummary = builtInTracker.GetRecentActivitySummary(TimeSpan.FromMinutes(30));
            if (!string.IsNullOrEmpty(builtInSummary))
            {
                _vm.ObservationBuffer.AddObservation("activity", builtInSummary, context.ToString());
                var prompt = $"[Idle Chatter] {builtInSummary}. Say something short (1-2 sentences) — casually check in or chat about what the user has been doing recently.";
                var text = await GetPomodoroAiResponseAsync(prompt, OfflineResponses.IdleChatter);
                SpeechBubbleControl.ShowMessage(text, 5.0);
                _lastSpeechTime = DateTime.Now;
                if (_vm.Config.Config.Tts.SpeakIdleChatter && _vm.Tts.IsAvailable)
                    _ = _vm.Tts.SpeakAsync(text);
                return;
            }
        }

        // Fallback: offline idle chatter
        var fallbackText = _vm.GetIdleBubbleText();
        SpeechBubbleControl.ShowMessage(fallbackText, 5.0);
        _lastSpeechTime = DateTime.Now;
    }

    // --- Click-Through Mode ---

    private void ToggleClickThrough()
    {
        SetClickThrough(!_isClickThrough);
    }

    private void SetClickThrough(bool enabled)
    {
        _isClickThrough = enabled;
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32Api.SetClickThrough(hwnd, enabled);

        // Also apply to cat window if it exists
        if (_catWindow != null)
        {
            var catHwnd = new WindowInteropHelper(_catWindow).Handle;
            if (catHwnd != IntPtr.Zero)
                Win32Api.SetClickThrough(catHwnd, enabled);
        }

        // Update tray menu item checkmark
        if (_clickThroughTrayItem != null)
            _clickThroughTrayItem.IsChecked = enabled;

        // Visual feedback: ghost-like reduced opacity when click-through is on
        ClickThroughIndicator.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;

        if (enabled)
        {
            _trayIcon?.ShowBalloonTip("Aemeath", "Click-through mode ON — use the tray icon to toggle back!",
                Hardcodet.Wpf.TaskbarNotification.BalloonIcon.Info);
        }
    }

    // --- System Tray (expanded) ---

    private void SetupTrayIcon()
    {
        var icoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "Icons", "tray_icon.ico");
        System.Drawing.Icon? trayIco = null;
        if (File.Exists(icoPath))
            trayIco = new System.Drawing.Icon(icoPath);

        _trayIcon = new Hardcodet.Wpf.TaskbarNotification.TaskbarIcon
        {
            Icon = trayIco,
            ToolTipText = "Aemeath Desktop Pet",
        };

        // Tray context menu
        var trayMenu = new ContextMenu();

        var centerTrayItem = new MenuItem { Header = "Open Command Center (Schedule & Assistant)", FontWeight = FontWeights.SemiBold };
        centerTrayItem.Click += (_, _) => OpenCommandCenter(CommandCenterSection.Today);

        var quickTrayItem = new MenuItem { Header = "Quick Input (Alt+Space)" };
        quickTrayItem.Click += (_, _) => OpenQuickInput();

        _petVisibleTrayItem = new MenuItem
        {
            Header = "Show Desktop Pet",
            IsCheckable = true,
            IsChecked = _vm.Config.Config.EnableDesktopPet
        };
        _petVisibleTrayItem.Click += (_, _) =>
        {
            _vm.Config.Config.EnableDesktopPet = !_vm.Config.Config.EnableDesktopPet;
            _vm.Config.Save();
            ApplyDesktopPetVisibility(initialStartup: false);
            if (_vm.Config.Config.EnableDesktopPet)
                Activate();
        };

        var workModeItem = new MenuItem { Header = "Work PC Mode (Pet Off / Assistant Only)" };
        workModeItem.Click += (_, _) =>
        {
            _vm.ApplyWorkModePreset();
            UpdateScreenWatchBadge();
            ApplyDesktopPetVisibility(initialStartup: false);
            OpenCommandCenter(CommandCenterSection.Today);
        };

        var homeModeItem = new MenuItem { Header = "Home Companion Mode (Pet On)" };
        homeModeItem.Click += (_, _) =>
        {
            _vm.ApplyHomeModePreset();
            UpdateScreenWatchBadge();
            ApplyDesktopPetVisibility(initialStartup: false);
            Activate();
        };

        var chatTrayItem = new MenuItem { Header = "Chat" };
        chatTrayItem.Click += (_, _) => OpenChat();

        var planeTrayItem = new MenuItem { Header = "Paper Plane" };
        planeTrayItem.Click += (_, _) =>
        {
            if (_vm.Config.Config.EnableDesktopPet)
            {
                Show();
                _vm.OnPaperPlaneRequested();
            }
        };

        _clickThroughTrayItem = new MenuItem
        {
            Header = "Click-Through Mode",
            IsCheckable = true,
            IsChecked = _isClickThrough,
        };
        _clickThroughTrayItem.Click += (_, _) => ToggleClickThrough();

        var settingsTrayItem = new MenuItem { Header = "Settings" };
        settingsTrayItem.Click += (_, _) => OpenSettings();

        var quitItem = new MenuItem { Header = "Quit" };
        quitItem.Click += async (_, _) =>
        {
            await PerformGracefulFarewellAsync(() => Application.Current.Shutdown());
        };

        trayMenu.Items.Add(centerTrayItem);
        trayMenu.Items.Add(quickTrayItem);
        trayMenu.Items.Add(new Separator());
        trayMenu.Items.Add(_petVisibleTrayItem);
        trayMenu.Items.Add(workModeItem);
        trayMenu.Items.Add(homeModeItem);
        trayMenu.Items.Add(new Separator());
        trayMenu.Items.Add(chatTrayItem);
        trayMenu.Items.Add(planeTrayItem);
        trayMenu.Items.Add(new Separator());
        trayMenu.Items.Add(_clickThroughTrayItem);
        trayMenu.Items.Add(settingsTrayItem);
        trayMenu.Items.Add(new Separator());
        trayMenu.Items.Add(quitItem);

        _trayIcon.ContextMenu = trayMenu;
        _trayIcon.TrayMouseDoubleClick += (_, _) =>
        {
            if (_vm.Config.Config.EnableDesktopPet)
            {
                Show();
                _catWindow?.Show();
                Activate();
            }
            else
            {
                OpenCommandCenter(CommandCenterSection.Today);
            }
        };
    }
}
