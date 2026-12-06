using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AemeathDesktopPet.Host;
using AemeathDesktopPet.Models;
using AemeathDesktopPet.Services;
using AemeathDesktopPet.ViewModels;
using AemeathDesktopPet.Views;

namespace Aemeath.UiTests;

/// <summary>
/// Real-XAML in-process WPF functional, aesthetic, WCAG 2.2 AA text + non-text contrast,
/// layout overlap, text truncation, UIA accessibility, Light &amp; Dark theme parity,
/// multi-DPI visual render, SSIM determinism, and GDI/USER handle soak verification suite.
/// </summary>
[CollectionDefinition("WpfStaSequential", DisableParallelization = true)]
public sealed class WpfStaSequentialCollection
{
}

[Collection("WpfStaSequential")]
public sealed class AestheticAndAccessibilityAuditTests
{
    private const string CanarySecret = "AEMEATH_CANARY_UI_SECRET_774411";

    [Theory]
    [InlineData("dark")]
    [InlineData("light")]
    public void AllWindows_PassWcagTextAndNonTextContrast_Overlap_Truncation_A11y_VisualAndSsimGates(string themeName)
    {
        RunInSta(async () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"aemeath_uiaudit_{themeName}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            var screenshotDir = Environment.GetEnvironmentVariable("AEMEATH_UI_SCREENSHOT_DIR");
            var shouldExportShots = !string.IsNullOrWhiteSpace(screenshotDir);
            if (shouldExportShots)
                Directory.CreateDirectory(screenshotDir!);

            CommandCenterWindow? center = null;
            QuickInputWindow? quick = null;
            SettingsWindow? settings = null;
            ChatWindow? chatWindow = null;
            StatsPopup? statsPopup = null;
            ReminderToastWindow? toast = null;

            try
            {
                var app = EnsureTestApplication();
                ThemeService.ApplyTheme(themeName, reduceMotion: true, application: app);

                // Seed realistic assistant state including a DPAPI secret canary (must never appear in UI!)
                using var host = AssistantHost.BuildAndStart(tempDir);
                host.Config.Config.ApiKey = CanarySecret;
                host.Config.Config.Theme = themeName;
                host.Config.Config.ReduceMotion = true;
                host.Config.Save();

                var reminder1 = host.Reminders.CreateReminder("Review Q4 architecture RFC", DateTime.UtcNow.AddMinutes(45), source: "manual");
                host.Reminders.CreateReminder("Daily evening retrospective", DateTime.UtcNow.AddHours(3), recurrence: "daily", source: "manual");
                host.Reminders.CreateReminder("Check over-due standup item", DateTime.UtcNow.AddMinutes(-15), source: "manual");

                host.CanonicalMemory.AddMemory("User prefers concise bullet points and local-first privacy.", "preference", provenance: "user");
                host.CanonicalMemory.AddMemory("Primary workstation is Windows 11 with .NET 8 and Python 3.12.", "fact", provenance: "user");

                // Seed one executed receipt (reversible) + one pending approval (diff preview)
                var executedSubmit = await host.Broker.SubmitAsync(
                    ScratchNoteCapabilityHandler.Id,
                    "Save scratch note: Sprint Summary",
                    JsonSerializer.Serialize(new ScratchNotePayload("Sprint Summary", "- Trust spine complete\n- GUI verification live")));
                await host.Broker.ApproveAndExecuteAsync(executedSubmit.Task.Id);

                await host.Broker.SubmitAsync(
                    ScratchNoteCapabilityHandler.Id,
                    "Save scratch note: Tomorrow Priorities",
                    JsonSerializer.Serialize(new ScratchNotePayload("Tomorrow Priorities", "1. Inspect contact sheet\n2. Ship Starlight Holo UI")));

                // Seed explicit opt-in context with sensitive token (verifies redaction chip + kill switch)
                host.ContextCapture.AttachClipboardText($"Compile error CS1061 in AppHost.cs; token={CanarySecret}");

                // Seed Local Knowledge Base (FTS5 RAG) + Read-Only Calendar/Mail Connectors
                var kbDir = Path.Combine(tempDir, "kb_docs");
                Directory.CreateDirectory(kbDir);
                File.WriteAllText(
                    Path.Combine(kbDir, "architecture.md"),
                    $"# Aemeath Assistant v2\nLocal FTS5 knowledge indexing with DPAPI secret protection.\napi_key={CanarySecret}");
                host.Knowledge.AddAndIndexFolder(kbDir, "Workspace Docs");

                var feedDir = Path.Combine(tempDir, "feeds");
                Directory.CreateDirectory(feedDir);
                var calFile = Path.Combine(feedDir, "team.ics");
                File.WriteAllText(calFile, $"""
                    BEGIN:VCALENDAR
                    BEGIN:VEVENT
                    UID:ui-cal-001
                    SUMMARY:Weekly Architecture Sync
                    LOCATION:Starlight Room
                    DTSTART:{DateTime.UtcNow.AddHours(2):yyyyMMdd'T'HHmmss'Z'}
                    END:VEVENT
                    END:VCALENDAR
                    """);
                File.WriteAllText(Path.Combine(feedDir, "release.eml"), $"""
                    Message-ID: <ui-mail-001@example.com>
                    From: Release Bot <release@example.com>
                    Subject: v2 Release Readiness Checklist
                    Date: Sat, 28 Nov 2026 11:00:00 +0000

                    All CI checks passed. token={CanarySecret} must stay redacted.
                    """);
                host.Connectors.AddCalendarSource(calFile, "Team Calendar");
                host.Connectors.AddMailSource(feedDir, "Local Inbox");

                var vm = new CommandCenterViewModel(host);
                await vm.SendChatAsync("What error is in AppHost.cs?");
                vm.SearchKnowledge("DPAPI");

                center = new CommandCenterWindow(vm);
                center.Show();
                await DrainAsync(DispatcherPriority.Loaded);

                var renderedFrames = new List<(string Label, BitmapSource Bitmap)>();
                var sections = new[]
                {
                    (CommandCenterSection.Today, "01_today", "Today & Daily Brief"),
                    (CommandCenterSection.Conversation, "02_conversation", "Conversation, Context & Incognito"),
                    (CommandCenterSection.Knowledge, "03_knowledge", "Knowledge Base (RAG) & Feeds"),
                    (CommandCenterSection.Approvals, "04_approvals", "Tasks, Approvals & Receipts"),
                    (CommandCenterSection.Memory, "05_memory", "Memory Center & L3 Vault"),
                    (CommandCenterSection.Privacy, "06_privacy", "Privacy, Vault & Audit Log"),
                };

                foreach (var (section, fileKey, caption) in sections)
                {
                    vm.SelectedSection = section;
                    await DrainAsync(DispatcherPriority.Render);
                    center.UpdateLayout();

                    var ctx = $"{themeName}/{section}";
                    AssertWcagContrast(center, ctx);
                    AssertNonTextControlContrast(center, ctx);
                    AssertNoInteractiveOverlapOrClipping(center, ctx);
                    AssertNoButtonTextTruncation(center, ctx);
                    AssertAccessibilityAndZeroSecretExposure(center, ctx);

                    // Frozen visual capture (96 DPI) + SSIM determinism check (zero idle animations!)
                    var frameA = RenderVisualToBitmap(center, 96);
                    var frameB = RenderVisualToBitmap(center, 96);
                    var ssim = ComputeSsim(frameA, frameB);
                    Assert.True(ssim >= 0.999, $"Non-deterministic render on {ctx}: SSIM={ssim:F4}");

                    renderedFrames.Add((caption, frameA));
                    if (shouldExportShots)
                    {
                        SavePng(frameA, Path.Combine(screenshotDir!, $"{fileKey}_{themeName}_100dpi.png"));
                    }
                }

                // Multi-DPI (150% = 144 DPI) + Minimum-size responsive check (840x560)
                center.Width = 840;
                center.Height = 560;
                foreach (var compactSection in new[]
                {
                    CommandCenterSection.Today,
                    CommandCenterSection.Conversation,
                    CommandCenterSection.Knowledge,
                    CommandCenterSection.Memory,
                    CommandCenterSection.Privacy
                })
                {
                    vm.SelectedSection = compactSection;
                    await DrainAsync(DispatcherPriority.Render);
                    center.UpdateLayout();

                    var compactCtx = $"{themeName}/{compactSection}@840x560";
                    AssertWcagContrast(center, compactCtx);
                    AssertNonTextControlContrast(center, compactCtx);
                    AssertNoInteractiveOverlapOrClipping(center, compactCtx);
                    AssertNoButtonTextTruncation(center, compactCtx);

                    if (compactSection == CommandCenterSection.Today)
                    {
                        var highDpiFrame = RenderVisualToBitmap(center, 144);
                        Assert.True(highDpiFrame.PixelWidth > 1150, "150% DPI render should scale pixel width cleanly.");
                        if (shouldExportShots)
                        {
                            SavePng(highDpiFrame, Path.Combine(screenshotDir!, $"01_today_840x560_150dpi_{themeName}.png"));
                        }
                    }
                }

                // 7. Quick Input Window audit & capture
                quick = new QuickInputWindow(host.Coordinator);
                quick.Show();
                await DrainAsync(DispatcherPriority.Loaded);
                var quickBox = Assert.IsType<TextBox>(quick.FindName("QuickCommandBox"));
                var runBtn = Assert.IsType<Button>(quick.FindName("QuickRunButton"));
                quickBox.Text = "daily brief";
                runBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(
                    () => ((Border)quick.FindName("ResultCard")).Visibility == Visibility.Visible,
                    TimeSpan.FromSeconds(5));
                await DrainAsync(DispatcherPriority.Render);
                quick.UpdateLayout();

                AssertWcagContrast(quick, $"{themeName}/QuickInput");
                AssertNonTextControlContrast(quick, $"{themeName}/QuickInput");
                AssertNoInteractiveOverlapOrClipping(quick, $"{themeName}/QuickInput");
                AssertNoButtonTextTruncation(quick, $"{themeName}/QuickInput");
                AssertAccessibilityAndZeroSecretExposure(quick, $"{themeName}/QuickInput");

                var quickFrame = RenderVisualToBitmap(quick, 96);
                Assert.True(quickFrame.PixelWidth >= 638,
                    $"[{themeName}/QuickInput] Floating overlay capture clipped: PixelWidth={quickFrame.PixelWidth} < 638");
                renderedFrames.Add(("Quick Input Palette", quickFrame));
                if (shouldExportShots)
                {
                    SavePng(quickFrame, Path.Combine(screenshotDir!, $"07_quick_input_{themeName}_100dpi.png"));
                }

                // 8. Settings Window (Left-Rail 9 Tabs) audit & capture
                var music = new MusicService();
                settings = new SettingsWindow(host.Config, music);
                settings.Show();
                await DrainAsync(DispatcherPriority.Loaded);
                var settingsTabs = Assert.IsType<TabControl>(settings.FindName("SettingsTabs"));
                foreach (var tabIdx in new[] { 0, 1, 3, 5, 8 })
                {
                    settingsTabs.SelectedIndex = tabIdx;
                    await DrainAsync(DispatcherPriority.Render);
                    settings.UpdateLayout();
                    var sCtx = $"{themeName}/SettingsTab{tabIdx}";
                    AssertWcagContrast(settings, sCtx);
                    AssertNonTextControlContrast(settings, sCtx);
                    AssertNoInteractiveOverlapOrClipping(settings, sCtx);
                    AssertNoButtonTextTruncation(settings, sCtx);
                    AssertAccessibilityAndZeroSecretExposure(settings, sCtx);
                }
                settingsTabs.SelectedIndex = 1; // Appearance tab for contact sheet capture
                await DrainAsync(DispatcherPriority.Render);
                settings.UpdateLayout();
                var settingsFrame = RenderVisualToBitmap(settings, 96);
                renderedFrames.Add(("Settings (Left-Rail)", settingsFrame));
                if (shouldExportShots)
                {
                    SavePng(settingsFrame, Path.Combine(screenshotDir!, $"08_settings_{themeName}_100dpi.png"));
                }

                // 9. Legacy ChatWindow audit & capture
                var legacyPersistence = new JsonPersistenceService(Path.Combine(tempDir, "legacy_chat"));
                var legacyMemory = new MemoryService(legacyPersistence);
                legacyMemory.Load();
                legacyMemory.AddMessage(new ChatMessage("user", "Hi Aemeath, how does Starlight Holo look?"));
                legacyMemory.AddMessage(new ChatMessage("assistant", "Crystal clear in both Dark and Light themes~"));
                legacyMemory.Save();
                var legacyStats = new StatsService(legacyPersistence);
                legacyStats.Load();
                var chatVm = new ChatViewModel(new StaticTestChatService(), legacyMemory, legacyStats);
                chatWindow = new ChatWindow(chatVm, openCommandCenterAction: () => { });
                chatWindow.Show();
                await DrainAsync(DispatcherPriority.Loaded);
                chatWindow.UpdateLayout();

                AssertWcagContrast(chatWindow, $"{themeName}/ChatWindow");
                AssertNonTextControlContrast(chatWindow, $"{themeName}/ChatWindow");
                AssertNoInteractiveOverlapOrClipping(chatWindow, $"{themeName}/ChatWindow");
                AssertNoButtonTextTruncation(chatWindow, $"{themeName}/ChatWindow");
                AssertAccessibilityAndZeroSecretExposure(chatWindow, $"{themeName}/ChatWindow");

                var chatFrame = RenderVisualToBitmap(chatWindow, 96);
                renderedFrames.Add(("Pet Chat Window", chatFrame));

                // 10. StatsPopup & ReminderToastWindow audit & capture
                statsPopup = new StatsPopup(legacyStats.Stats);
                statsPopup.Show();
                await DrainAsync(DispatcherPriority.Loaded);
                statsPopup.UpdateLayout();
                AssertWcagContrast(statsPopup, $"{themeName}/StatsPopup");
                AssertNoInteractiveOverlapOrClipping(statsPopup, $"{themeName}/StatsPopup");
                AssertNoButtonTextTruncation(statsPopup, $"{themeName}/StatsPopup");
                AssertAccessibilityAndZeroSecretExposure(statsPopup, $"{themeName}/StatsPopup");
                var statsClose = Assert.IsType<Button>(statsPopup.FindName("StatsCloseButton"));
                var statsCloseBounds = GetBoundsRelativeToWindow(statsClose, statsPopup);
                Assert.True(statsCloseBounds.Bottom <= statsPopup.ActualHeight + 2,
                    $"[{themeName}/StatsPopup] Close button clipped vertically: bottom={statsCloseBounds.Bottom:F1} > height={statsPopup.ActualHeight:F1}");
                var statsFrame = RenderVisualToBitmap(statsPopup, 96);
                renderedFrames.Add(("Stats Popup", statsFrame));

                toast = new ReminderToastWindow(reminder1);
                toast.Show();
                await DrainAsync(DispatcherPriority.Loaded);
                toast.UpdateLayout();
                AssertWcagContrast(toast, $"{themeName}/ReminderToast");
                AssertNoInteractiveOverlapOrClipping(toast, $"{themeName}/ReminderToast");
                AssertNoButtonTextTruncation(toast, $"{themeName}/ReminderToast");
                AssertAccessibilityAndZeroSecretExposure(toast, $"{themeName}/ReminderToast");
                var toastFrame = RenderVisualToBitmap(toast, 96);
                Assert.True(toastFrame.PixelWidth >= 382,
                    $"[{themeName}/ReminderToast] Floating toast capture clipped: PixelWidth={toastFrame.PixelWidth} < 382");

                if (shouldExportShots)
                {
                    var isLight = string.Equals(themeName, "light", StringComparison.OrdinalIgnoreCase);
                    var contactSheet = BuildContactSheet(renderedFrames, isLight);
                    SavePng(contactSheet, Path.Combine(screenshotDir!, $"gui_contact_sheet_{themeName}.png"));
                }
            }
            finally
            {
                toast?.Close();
                statsPopup?.Close();
                chatWindow?.Close();
                settings?.Close();
                quick?.Close();
                center?.Close();
                if (Directory.Exists(tempDir))
                {
                    try
                    {
                        Directory.Delete(tempDir, true);
                    }
                    catch
                    {
                        // Ignore locked handle cleanup
                    }
                }
            }
        });
    }

    [Fact]
    public void CommandCenter_OpenCloseSoak_HasBoundedMemoryAndGuiHandles()
    {
        RunInSta(async () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"aemeath_soak_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                var app = EnsureTestApplication();
                ThemeService.ApplyTheme("dark", reduceMotion: true, application: app);
                using var host = AssistantHost.BuildAndStart(tempDir);

                // Warm up once
                var warm = new CommandCenterWindow(new CommandCenterViewModel(host));
                warm.Show();
                await DrainAsync(DispatcherPriority.Loaded);
                warm.Close();
                await DrainAsync(DispatcherPriority.Background);
                GC.Collect();
                GC.WaitForPendingFinalizers();

                var handle = System.Diagnostics.Process.GetCurrentProcess().Handle;
                var gdiBefore = GetGuiResources(handle, 0);
                var userBefore = GetGuiResources(handle, 1);
                var memBefore = GC.GetTotalMemory(forceFullCollection: true);
                var switchLatencies = new List<double>();
                var allSections = new[]
                {
                    CommandCenterSection.Today,
                    CommandCenterSection.Conversation,
                    CommandCenterSection.Knowledge,
                    CommandCenterSection.Approvals,
                    CommandCenterSection.Memory,
                    CommandCenterSection.Privacy
                };

                for (var i = 0; i < 20; i++)
                {
                    var vm = new CommandCenterViewModel(host);
                    var w = new CommandCenterWindow(vm);
                    w.Show();
                    await DrainAsync(DispatcherPriority.Loaded);

                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    vm.SelectedSection = allSections[i % allSections.Length];
                    await DrainAsync(DispatcherPriority.Render);
                    w.UpdateLayout();
                    sw.Stop();
                    switchLatencies.Add(sw.Elapsed.TotalMilliseconds);

                    w.Close();
                    await DrainAsync(DispatcherPriority.Background);
                }

                GC.Collect();
                GC.WaitForPendingFinalizers();
                await DrainAsync(DispatcherPriority.Background);

                var gdiAfter = GetGuiResources(handle, 0);
                var userAfter = GetGuiResources(handle, 1);
                var memAfter = GC.GetTotalMemory(forceFullCollection: true);

                var gdiDelta = (int)gdiAfter - (int)gdiBefore;
                var userDelta = (int)userAfter - (int)userBefore;
                var memDeltaMb = (memAfter - memBefore) / (1024.0 * 1024.0);
                switchLatencies.Sort();
                var p95SwitchMs = switchLatencies[(int)Math.Ceiling(0.95 * switchLatencies.Count) - 1];

                Assert.True(gdiDelta < 40, $"Excessive GDI handle growth after 20 UI cycles: +{gdiDelta}");
                Assert.True(userDelta < 40, $"Excessive USER handle growth after 20 UI cycles: +{userDelta}");
                Assert.True(memDeltaMb < 60.0, $"Excessive managed heap growth after 20 UI cycles: +{memDeltaMb:F1} MB");
                Assert.True(p95SwitchMs < 600.0, $"UI section-switch render p95 latency too slow: {p95SwitchMs:F1} ms");
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    try
                    {
                        Directory.Delete(tempDir, true);
                    }
                    catch
                    {
                        // Best effort cleanup
                    }
                }
            }
        });
    }

    // --- Automated Aesthetic & Accessibility Auditors ---

    private static void AssertWcagContrast(Window window, string contextName)
    {
        var failures = new List<string>();
        foreach (var tb in FindVisualChildren<TextBlock>(window))
        {
            if (!tb.IsVisible || tb.ActualWidth <= 0 || tb.ActualHeight <= 0)
                continue;
            if (string.IsNullOrWhiteSpace(tb.Text))
                continue;
            if (tb.Foreground is not SolidColorBrush fgBrush)
                continue;

            var bgColor = ResolveEffectiveBackground(tb, window);
            var fgColor = CompositeOver(fgBrush.Color, bgColor);
            var ratio = ComputeContrastRatio(fgColor, bgColor);

            // WCAG 2.2 AA requires >= 4.5:1 for normal text (>= 3.0:1 for large >= 18pt / 14pt bold)
            var isLarge = tb.FontSize >= 18.0 || (tb.FontSize >= 14.0 && tb.FontWeight >= FontWeights.SemiBold);
            var minRatio = isLarge ? 3.0 : 4.5;
            if (ratio < minRatio)
            {
                failures.Add(
                    $"[{contextName}] TextBlock '{Truncate(tb.Text, 32)}' contrast={ratio:F2}:1 < {minRatio:F1}:1 (fg={fgColor}, bg={bgColor})");
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static void AssertNonTextControlContrast(Window window, string contextName)
    {
        var failures = new List<string>();
        foreach (var ctrl in FindVisualChildren<Control>(window))
        {
            if (!ctrl.IsVisible || ctrl.ActualWidth <= 0 || ctrl.ActualHeight <= 0)
                continue;
            if (ctrl is not (TextBox or PasswordBox or ComboBox))
                continue;
            if (ctrl.BorderThickness.Left <= 0 && ctrl.BorderThickness.Top <= 0)
                continue;
            if (ctrl.BorderBrush is not SolidColorBrush borderBrush || borderBrush.Color.A == 0)
                continue;

            var parent = VisualTreeHelper.GetParent(ctrl);
            var bgColor = parent != null
                ? ResolveEffectiveBackground(parent, window)
                : ResolveEffectiveBackground(ctrl, window);
            var borderColor = CompositeOver(borderBrush.Color, bgColor);
            var ratio = ComputeContrastRatio(borderColor, bgColor);
            if (ratio < 3.0)
            {
                failures.Add(
                    $"[{contextName}] Non-text border contrast on {DescribeElement(ctrl)} = {ratio:F2}:1 < 3.0:1 (border={borderColor}, bg={bgColor})");
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static void AssertNoInteractiveOverlapOrClipping(Window window, string contextName)
    {
        var windowBounds = new Rect(0, 0, window.ActualWidth, window.ActualHeight);
        var failures = new List<string>();

        // 1. Check sibling interactive controls inside each Panel do not overlap
        foreach (var panel in FindVisualChildren<Panel>(window))
        {
            if (!panel.IsVisible)
                continue;

            var interactiveChildren = new List<(FrameworkElement El, Rect Bounds)>();
            foreach (UIElement child in panel.Children)
            {
                if (child is not FrameworkElement fe || !fe.IsVisible || fe.ActualWidth <= 0 || fe.ActualHeight <= 0)
                    continue;
                if (fe is Button or TextBox or PasswordBox or ComboBox or CheckBox)
                {
                    var rect = GetBoundsRelativeToWindow(fe, window);
                    interactiveChildren.Add((fe, rect));
                }
            }

            for (var i = 0; i < interactiveChildren.Count; i++)
            {
                for (var j = i + 1; j < interactiveChildren.Count; j++)
                {
                    var a = interactiveChildren[i];
                    var b = interactiveChildren[j];
                    var inter = Rect.Intersect(a.Bounds, b.Bounds);
                    if (!inter.IsEmpty && inter.Width > 1.5 && inter.Height > 1.5)
                    {
                        failures.Add(
                            $"[{contextName}] Overlap between {DescribeElement(a.El)} and {DescribeElement(b.El)}: {inter}");
                    }
                }
            }
        }

        // 2. Check visible buttons are not horizontally clipped outside the window viewport
        foreach (var btn in FindVisualChildren<Button>(window))
        {
            if (!btn.IsVisible || btn.ActualWidth <= 0 || btn.ActualHeight <= 0)
                continue;
            var rect = GetBoundsRelativeToWindow(btn, window);
            if (rect.Left < -2 || rect.Right > windowBounds.Right + 2)
            {
                failures.Add(
                    $"[{contextName}] Clipped button {DescribeElement(btn)} rect={rect} outside window width={windowBounds.Right}");
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static void AssertNoButtonTextTruncation(Window window, string contextName)
    {
        var failures = new List<string>();
        var dpi = VisualTreeHelper.GetDpi(window).PixelsPerDip;

        foreach (var btn in FindVisualChildren<Button>(window))
        {
            if (!btn.IsVisible || btn.ActualWidth <= 0)
                continue;
            foreach (var tb in FindVisualChildren<TextBlock>(btn))
            {
                if (!tb.IsVisible || string.IsNullOrWhiteSpace(tb.Text) || tb.TextWrapping != TextWrapping.NoWrap)
                    continue;

                var ft = new FormattedText(
                    tb.Text,
                    CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    new Typeface(tb.FontFamily, tb.FontStyle, tb.FontWeight, tb.FontStretch),
                    tb.FontSize,
                    Brushes.White,
                    dpi);

                if (ft.Width > tb.ActualWidth + 4.0)
                {
                    failures.Add(
                        $"[{contextName}] Button label '{tb.Text}' truncated: needed={ft.Width:F1}px > rendered={tb.ActualWidth:F1}px");
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static void AssertAccessibilityAndZeroSecretExposure(Window window, string contextName)
    {
        var failures = new List<string>();
        var seenAutomationIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var ctrl in FindVisualChildren<Control>(window))
        {
            if (!ctrl.IsVisible)
                continue;

            var autoId = AutomationProperties.GetAutomationId(ctrl);
            var autoName = AutomationProperties.GetName(ctrl);

            if (ctrl is Button btn)
            {
                var contentText = btn.Content as string;
                var childText = FindVisualChildren<TextBlock>(btn)
                    .Select(t => t.Text)
                    .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
                if (string.IsNullOrWhiteSpace(autoName) && string.IsNullOrWhiteSpace(contentText) && string.IsNullOrWhiteSpace(childText))
                {
                    failures.Add($"[{contextName}] Button {DescribeElement(btn)} has no accessible Name or visible text.");
                }
                if (!btn.Focusable)
                {
                    failures.Add($"[{contextName}] Button {DescribeElement(btn)} is not keyboard focusable.");
                }
            }

            if (ctrl is TextBox tb)
            {
                if (string.IsNullOrWhiteSpace(autoName))
                {
                    failures.Add($"[{contextName}] TextBox {DescribeElement(tb)} is missing AutomationProperties.Name.");
                }
                if (tb.Text.Contains(CanarySecret, StringComparison.Ordinal))
                {
                    failures.Add($"[{contextName}] SECURITY LEAK: Canary secret exposed in TextBox {DescribeElement(tb)}!");
                }
            }

            if (ctrl is PasswordBox pb && string.IsNullOrWhiteSpace(autoName))
            {
                failures.Add($"[{contextName}] PasswordBox {DescribeElement(pb)} is missing AutomationProperties.Name.");
            }

            if (!string.IsNullOrWhiteSpace(autoName) && autoName.Contains(CanarySecret, StringComparison.Ordinal))
            {
                failures.Add($"[{contextName}] SECURITY LEAK: Canary secret exposed in AutomationProperties.Name!");
            }

            // Ensure top-level static controls (non-DataTemplate) do not collide on AutomationId
            if (!string.IsNullOrWhiteSpace(autoId) && !IsInsideItemsControl(ctrl))
            {
                if (!seenAutomationIds.Add(autoId))
                {
                    failures.Add($"[{contextName}] Duplicate static AutomationId '{autoId}'.");
                }
            }
        }

        foreach (var tb in FindVisualChildren<TextBlock>(window))
        {
            if (tb.IsVisible && tb.Text.Contains(CanarySecret, StringComparison.Ordinal))
            {
                failures.Add($"[{contextName}] SECURITY LEAK: Canary secret exposed in TextBlock!");
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    // --- Visual Capture, Contact Sheet, and SSIM ---

    private static RenderTargetBitmap RenderVisualToBitmap(Window window, double dpi)
    {
        var content = window.Content as FrameworkElement;
        var hostVisual = content != null && content.Margin != default
            ? VisualTreeHelper.GetParent(content) as FrameworkElement ?? content
            : content;
        var logicalW = hostVisual is { ActualWidth: > 0 } ? hostVisual.ActualWidth : window.ActualWidth;
        var logicalH = hostVisual is { ActualHeight: > 0 } ? hostVisual.ActualHeight : window.ActualHeight;
        var scale = dpi / 96.0;
        var width = Math.Max(1, (int)Math.Round(logicalW * scale));
        var height = Math.Max(1, (int)Math.Round(logicalH * scale));
        var rtb = new RenderTargetBitmap(width, height, dpi, dpi, PixelFormats.Pbgra32);

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var brush = new VisualBrush(hostVisual ?? (Visual)window)
            {
                Stretch = Stretch.None,
                AlignmentX = AlignmentX.Left,
                AlignmentY = AlignmentY.Top,
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(0, 0, logicalW, logicalH)
            };
            dc.DrawRectangle(
                window.Background ?? Brushes.Transparent,
                null,
                new Rect(0, 0, logicalW, logicalH));
            dc.DrawRectangle(brush, null, new Rect(0, 0, logicalW, logicalH));
        }

        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private static BitmapSource BuildContactSheet(IReadOnlyList<(string Label, BitmapSource Bitmap)> frames, bool isLightTheme)
    {
        const int cols = 2;
        var rows = (int)Math.Ceiling(frames.Count / (double)cols);
        const int tileW = 540;
        const int tileH = 380;
        const int pad = 16;
        const int labelH = 26;

        var totalW = cols * tileW + (cols + 1) * pad;
        var totalH = rows * (tileH + labelH) + (rows + 1) * pad;

        var sheetBg = isLightTheme ? Color.FromRgb(0xE8, 0xF1, 0xFB) : Color.FromRgb(0x0B, 0x10, 0x1A);
        var tileBg = isLightTheme ? Color.FromRgb(0xFF, 0xFF, 0xFF) : Color.FromRgb(0x12, 0x19, 0x29);
        var tileBorder = isLightTheme ? Color.FromRgb(0x67, 0x7D, 0x96) : Color.FromRgb(0x2A, 0x38, 0x56);
        var labelFg = isLightTheme ? Color.FromRgb(0x0A, 0x5C, 0x99) : Color.FromRgb(0x72, 0xCE, 0xFF);

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(sheetBg), null, new Rect(0, 0, totalW, totalH));
            var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

            for (var idx = 0; idx < frames.Count; idx++)
            {
                var r = idx / cols;
                var c = idx % cols;
                var x = pad + c * (tileW + pad);
                var y = pad + r * (tileH + labelH + pad);

                var ft = new FormattedText(
                    frames[idx].Label,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    14,
                    new SolidColorBrush(labelFg),
                    1.0);
                dc.DrawText(ft, new Point(x + 2, y + 2));

                var bmp = frames[idx].Bitmap;
                var scale = Math.Min((double)tileW / bmp.PixelWidth, (double)tileH / bmp.PixelHeight);
                var drawW = bmp.PixelWidth * scale;
                var drawH = bmp.PixelHeight * scale;
                var drawX = x + (tileW - drawW) / 2;
                var drawY = y + labelH + (tileH - drawH) / 2;

                dc.DrawRectangle(
                    new SolidColorBrush(tileBg),
                    new Pen(new SolidColorBrush(tileBorder), 1),
                    new Rect(x, y + labelH, tileW, tileH));
                dc.DrawImage(bmp, new Rect(drawX, drawY, drawW, drawH));
            }
        }

        var rtb = new RenderTargetBitmap(totalW, totalH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private static void SavePng(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    private static double ComputeSsim(BitmapSource a, BitmapSource b)
    {
        if (a.PixelWidth != b.PixelWidth || a.PixelHeight != b.PixelHeight)
            return 0.0;

        var stride = a.PixelWidth * 4;
        var bufA = new byte[stride * a.PixelHeight];
        var bufB = new byte[stride * b.PixelHeight];
        a.CopyPixels(bufA, stride, 0);
        b.CopyPixels(bufB, stride, 0);

        double sumX = 0, sumY = 0, sumX2 = 0, sumY2 = 0, sumXY = 0;
        var n = (long)a.PixelWidth * a.PixelHeight;
        for (var i = 0; i < bufA.Length; i += 4)
        {
            var lx = 0.299 * bufA[i + 2] + 0.587 * bufA[i + 1] + 0.114 * bufA[i];
            var ly = 0.299 * bufB[i + 2] + 0.587 * bufB[i + 1] + 0.114 * bufB[i];
            sumX += lx;
            sumY += ly;
            sumX2 += lx * lx;
            sumY2 += ly * ly;
            sumXY += lx * ly;
        }

        var muX = sumX / n;
        var muY = sumY / n;
        var varX = Math.Max(0, sumX2 / n - muX * muX);
        var varY = Math.Max(0, sumY2 / n - muY * muY);
        var covXY = sumXY / n - muX * muY;
        const double c1 = 6.5025;
        const double c2 = 58.5225;
        return ((2 * muX * muY + c1) * (2 * covXY + c2)) /
               ((muX * muX + muY * muY + c1) * (varX + varY + c2));
    }

    // --- Color & Visual Tree Helpers ---

    private static Color ResolveEffectiveBackground(DependencyObject element, Window window)
    {
        var current = element;
        while (current != null)
        {
            SolidColorBrush? brush = current switch
            {
                Border b => b.Background as SolidColorBrush,
                Panel p => p.Background as SolidColorBrush,
                Control c => c.Background as SolidColorBrush,
                _ => null
            };
            if (brush != null && brush.Color.A >= 200)
                return brush.Color;
            current = VisualTreeHelper.GetParent(current);
        }

        if (window.Background is SolidColorBrush windowBg && windowBg.Color.A >= 200)
            return windowBg.Color;

        return ThemeService.CurrentTheme == ResolvedTheme.Light
            ? Color.FromRgb(0xF3, 0xF8, 0xFE)
            : Color.FromRgb(0x0E, 0x13, 0x1F);
    }

    private static Color CompositeOver(Color fg, Color bg)
    {
        if (fg.A == 255)
            return fg;
        var alpha = fg.A / 255.0;
        return Color.FromRgb(
            (byte)Math.Round(fg.R * alpha + bg.R * (1 - alpha)),
            (byte)Math.Round(fg.G * alpha + bg.G * (1 - alpha)),
            (byte)Math.Round(fg.B * alpha + bg.B * (1 - alpha)));
    }

    private static double ComputeContrastRatio(Color a, Color b)
    {
        var l1 = RelativeLuminance(a);
        var l2 = RelativeLuminance(b);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(Color c)
    {
        static double Linear(byte channel)
        {
            var s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
    }

    private static Rect GetBoundsRelativeToWindow(FrameworkElement element, Visual window)
    {
        var transform = element.TransformToAncestor(window);
        var topLeft = transform.Transform(new Point(0, 0));
        return new Rect(topLeft, new Size(element.ActualWidth, element.ActualHeight));
    }

    private static bool IsInsideItemsControl(DependencyObject element)
    {
        var cur = VisualTreeHelper.GetParent(element);
        while (cur != null)
        {
            if (cur is ItemsControl)
                return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed)
                yield return typed;
            foreach (var grand in FindVisualChildren<T>(child))
                yield return grand;
        }
    }

    private static string DescribeElement(FrameworkElement fe)
    {
        var id = AutomationProperties.GetAutomationId(fe);
        return !string.IsNullOrWhiteSpace(id) ? $"{fe.GetType().Name}#{id}" : $"{fe.GetType().Name}({fe.Name})";
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    private static Application EnsureTestApplication()
    {
        if (Application.Current != null)
            return Application.Current;

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/AemeathDesktopPet;component/Themes/AemeathControls.xaml", UriKind.Absolute)
        });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/AemeathDesktopPet;component/Themes/Tokens.Dark.xaml", UriKind.Absolute)
        });
        return app;
    }

    private static async Task DrainAsync(DispatcherPriority priority)
    {
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, priority);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Timed out waiting for WPF visual state.");
            await Task.Delay(20);
        }
    }

    private static void RunInSta(Func<Task> body)
    {
        Exception? failure = null;
        Dispatcher? dispatcher = null;
        var thread = new Thread(() =>
        {
            try
            {
                dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                dispatcher.BeginInvoke(new Action(async () =>
                {
                    try
                    {
                        await body();
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                    finally
                    {
                        dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
                    }
                }));
                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        if (!thread.Join(TimeSpan.FromSeconds(60)))
        {
            dispatcher?.BeginInvokeShutdown(DispatcherPriority.Send);
            throw new TimeoutException("STA UI test thread timed out.");
        }

        if (failure != null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

    private sealed class StaticTestChatService : IChatService
    {
        public bool IsAvailable => true;

        public Task<string> SendMessageAsync(string userMessage, IReadOnlyList<ChatMessage> history)
            => Task.FromResult("Starlight Holo response");

        public async IAsyncEnumerable<string> StreamMessageAsync(string userMessage, IReadOnlyList<ChatMessage> history)
        {
            yield return "Starlight Holo response";
            await Task.CompletedTask;
        }
    }
}
