using System.IO;
using System.Text.Json;
using System.Windows;
using AemeathDesktopPet.Engine;
using AemeathDesktopPet.Models;
using AemeathDesktopPet.Services;
using AemeathDesktopPet.Services.McpServer;
using AemeathDesktopPet.ViewModels;
using AemeathDesktopPet.Views;

namespace AemeathDesktopPet.Tests.Engine;

public class BehaviorExpansionTests
{
    private static (PetViewModel vm, string tempDir) CreateIsolatedViewModel(bool enableDesktopPet = true)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aemeath_exp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var configService = new ConfigService(tempDir);
        configService.Config.EnableDesktopPet = enableDesktopPet;
        configService.Config.PomodoroIntegration.Enabled = false;
        configService.Config.Backend.Enabled = false;
        configService.Config.ScreenAwareness.Enabled = false;

        var persistence = new JsonPersistenceService(tempDir);
        var vm = new PetViewModel(configService, persistence);
        return (vm, tempDir);
    }

    private static void SafeDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup races
        }
    }

    [Fact]
    public void PriorityPreemption_EnforcesAllFiveTiers_P4OverP3OverP2OverP1OverP0()
    {
        var engine = new BehaviorEngine();
        engine.Start();

        // P0 -> P1 allowed
        Assert.True(engine.ForceState(PetState.Wave, 1.5));
        Assert.Equal(PetState.Wave, engine.CurrentState);

        // P0 cannot preempt P1
        Assert.False(engine.ForceState(PetState.Laugh, 2.0));
        Assert.Equal(PetState.Wave, engine.CurrentState);

        // P2 preempts P1
        Assert.True(engine.ForceState(PetState.Chat, 60.0));
        Assert.Equal(PetState.Chat, engine.CurrentState);

        // P1 cannot preempt P2
        Assert.False(engine.ForceState(PetState.Celebrate, 2.2));
        Assert.Equal(PetState.Chat, engine.CurrentState);

        // P3 preempts P2
        Assert.True(engine.ForceState(PetState.Drag));
        Assert.Equal(PetState.Drag, engine.CurrentState);

        // P2 cannot preempt P3
        Assert.False(engine.ForceState(PetState.Speaking, 5.0));
        Assert.Equal(PetState.Drag, engine.CurrentState);

        // P4 (WaveGoodbye) preempts P3 (Drag)
        Assert.True(engine.ForceState(PetState.WaveGoodbye, 1.2));
        Assert.Equal(PetState.WaveGoodbye, engine.CurrentState);

        // P3 cannot preempt P4
        Assert.False(engine.ForceState(PetState.Drag));
        Assert.Equal(PetState.WaveGoodbye, engine.CurrentState);

        // Ambient tick cannot override P4
        engine._stateEnteredAt = DateTime.UtcNow.AddSeconds(-100);
        engine._stateDuration = 0;
        engine.SimulateBehaviorTick();
        Assert.Equal(PetState.WaveGoodbye, engine.CurrentState);
    }

    [Fact]
    public void HighMoodFlying_UsesLaughFlyingAlternateSprite()
    {
        var engine = new BehaviorEngine();
        engine.Start();

        AnimationInfo? lastAnim = null;
        engine.StateChanged += (_, anim) => lastAnim = anim;

        engine.SetStatsContext(mood: 85, energy: 80);
        engine.ForceState(PetState.FlyRight, 4.0);
        Assert.NotNull(lastAnim);
        Assert.Equal("laugh_flying", lastAnim!.GifFileName);
        Assert.False(lastAnim.Mirror);

        engine.ForceState(PetState.FlyLeft, 4.0);
        Assert.Equal("laugh_flying", lastAnim!.GifFileName);
        Assert.True(lastAnim.Mirror);

        engine.SetStatsContext(mood: 60, energy: 80);
        engine.ForceState(PetState.FlyRight, 4.0);
        Assert.Equal("normal_flying", lastAnim!.GifFileName);
    }

    [Fact]
    public void CodingContext_TriggersTypeOnLaptop_AndDetectsIdeProcesses()
    {
        Assert.True(EnvironmentDetector.IsCodingProcess("code"));
        Assert.True(EnvironmentDetector.IsCodingProcess("Code.exe"));
        Assert.True(EnvironmentDetector.IsCodingProcess("devenv"));
        Assert.True(EnvironmentDetector.IsCodingProcess("WindowsTerminal"));
        Assert.True(EnvironmentDetector.IsCodingProcess("rustrover64"));
        Assert.False(EnvironmentDetector.IsCodingProcess("notepad"));

        var engine = new BehaviorEngine();
        engine.Start();
        engine.SetStatsContext(70, 75);
        engine.SetEnvironmentContext(new BehaviorContext
        {
            IsCodingActive = true,
            ActivityContext = ActivityContext.StudyingCoding,
            EnableCodingCompanionReactions = true,
            TimePeriodOverride = TimeAwareness.TimePeriod.Day,
        });

        var seen = new HashSet<PetState>();
        engine.StateChanged += (s, _) => seen.Add(s);

        for (int i = 0; i < 300; i++)
        {
            engine._currentState = PetState.Idle;
            engine._stateEnteredAt = DateTime.UtcNow.AddSeconds(-100);
            engine._stateDuration = 0;
            engine.SimulateBehaviorTick();
        }

        Assert.Contains(PetState.TypeOnLaptop, seen);
    }

    [Fact]
    public void PomodoroWork_SuppressesNoisyStates_AndSelectsPomodoroFocus()
    {
        var engine = new BehaviorEngine();
        engine.Start();
        engine.SetStatsContext(90, 90);
        engine.SetEnvironmentContext(new BehaviorContext
        {
            IsPomodoroWork = true,
            ActivityContext = ActivityContext.PomodoroWork,
            EnableBlackCat = false,
            TimePeriodOverride = TimeAwareness.TimePeriod.Day,
        });

        var seen = new HashSet<PetState>();
        engine.StateChanged += (s, _) => seen.Add(s);

        for (int i = 0; i < 500; i++)
        {
            engine._currentState = PetState.Idle;
            engine._stateEnteredAt = DateTime.UtcNow.AddSeconds(-100);
            engine._stateDuration = 0;
            engine.SimulateBehaviorTick();
        }

        Assert.Contains(PetState.PomodoroFocus, seen);
        Assert.DoesNotContain(PetState.IdolDance, seen);
        Assert.DoesNotContain(PetState.Sing, seen);
        Assert.DoesNotContain(PetState.PlayGame, seen);
        Assert.DoesNotContain(PetState.PaperPlane, seen);
        Assert.DoesNotContain(PetState.PetCat, seen);
    }

    [Fact]
    public void ReduceMotion_SuppressesHighMotionAndEdgeStates()
    {
        var engine = new BehaviorEngine();
        engine.Start();
        engine.SetStatsContext(95, 95);
        engine.SetEnvironmentContext(new BehaviorContext
        {
            ReduceMotion = true,
            IsNearWindowEdge = true,
            IsNearTaskbar = true,
            EnableWindowPerching = true,
            TimePeriodOverride = TimeAwareness.TimePeriod.Day,
        });

        var seen = new HashSet<PetState>();
        engine.StateChanged += (s, _) => seen.Add(s);

        for (int i = 0; i < 400; i++)
        {
            engine._currentState = PetState.Idle;
            engine._stateEnteredAt = DateTime.UtcNow.AddSeconds(-100);
            engine._stateDuration = 0;
            engine.SimulateBehaviorTick();
        }

        Assert.DoesNotContain(PetState.IdolDance, seen);
        Assert.DoesNotContain(PetState.Sing, seen);
        Assert.DoesNotContain(PetState.PlayGame, seen);
        Assert.DoesNotContain(PetState.PaperPlane, seen);
        Assert.DoesNotContain(PetState.SitWindowBar, seen);
        Assert.DoesNotContain(PetState.LieOnWindow, seen);
        Assert.DoesNotContain(PetState.HideTaskbar, seen);
    }

    [Fact]
    public void NightLowEnergy_SelectsSleepyNod_AndChainsToSleepOrStretchYawn()
    {
        var engine = new BehaviorEngine();
        engine.Start();
        engine.SetStatsContext(50, 25);
        engine.SetEnvironmentContext(new BehaviorContext
        {
            TimePeriodOverride = TimeAwareness.TimePeriod.LateNight,
        });

        var seen = new HashSet<PetState>();
        engine.StateChanged += (s, _) => seen.Add(s);

        for (int i = 0; i < 300; i++)
        {
            engine._currentState = PetState.Idle;
            engine._stateEnteredAt = DateTime.UtcNow.AddSeconds(-100);
            engine._stateDuration = 0;
            engine.SimulateBehaviorTick();
        }

        Assert.Contains(PetState.SleepyNod, seen);

        // Verify SleepyNod chains into Sleep or StretchYawn upon natural expiry
        var chainedTargets = new HashSet<PetState>();
        for (int i = 0; i < 60; i++)
        {
            engine._currentState = PetState.SleepyNod;
            engine._stateEnteredAt = DateTime.UtcNow.AddSeconds(-100);
            engine._stateDuration = 1.0;
            engine.SimulateBehaviorTick();
            chainedTargets.Add(engine.CurrentState);
        }

        Assert.All(chainedTargets, s => Assert.True(s is PetState.Sleep or PetState.StretchYawn));
        Assert.Contains(PetState.Sleep, chainedTargets);
        Assert.Contains(PetState.StretchYawn, chainedTargets);

        // Verify Sleep wakes into StretchYawn in the morning even when energy < 80
        engine._currentState = PetState.Sleep;
        engine.SetStatsContext(60, 50);
        engine.Context.TimePeriodOverride = TimeAwareness.TimePeriod.Morning;
        engine._stateEnteredAt = DateTime.UtcNow.AddSeconds(-200);
        engine._stateDuration = 30.0;
        engine.SimulateBehaviorTick();
        Assert.Equal(PetState.StretchYawn, engine.CurrentState);
    }

    [Fact]
    public void StatsService_SleepRegeneratesEnergy_InsteadOfDraining()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"aemeath_stats_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var stats = new StatsService(new JsonPersistenceService(tempDir));
            stats.Load();
            stats.Stats.Energy = 50;

            stats.CurrentStateProvider = () => PetState.Sleep;
            stats.SimulateDecayTick();
            Assert.Equal(52, stats.Stats.Energy);

            stats.CurrentStateProvider = () => PetState.Idle;
            stats.SimulateDecayTick();
            Assert.Equal(51, stats.Stats.Energy);
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public void RapidPetting_ThreePetsIn10SecondsAtHighAffection_TriggersShyBlush()
    {
        var (vm, tempDir) = CreateIsolatedViewModel(enableDesktopPet: true);
        try
        {
            vm.Stats.Stats.Affection = 75;
            var t0 = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

            Assert.Equal(PetState.Wave, vm.RecordPetInteraction(t0, PetState.Wave));
            Assert.Equal(PetState.Wave, vm.RecordPetInteraction(t0.AddSeconds(2), PetState.Wave));
            Assert.Equal(PetState.ShyBlush, vm.RecordPetInteraction(t0.AddSeconds(5), PetState.Wave));
            Assert.Equal(PetState.ShyBlush, vm.CurrentState);
        }
        finally
        {
            vm.Shutdown();
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public void RapidPetting_LowAffection_StaysWave()
    {
        var (vm, tempDir) = CreateIsolatedViewModel(enableDesktopPet: true);
        try
        {
            vm.Stats.Stats.Affection = 20;
            var t0 = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

            Assert.Equal(PetState.Wave, vm.RecordPetInteraction(t0, PetState.Wave));
            Assert.Equal(PetState.Wave, vm.RecordPetInteraction(t0.AddSeconds(1), PetState.Wave));
            Assert.Equal(PetState.Wave, vm.RecordPetInteraction(t0.AddSeconds(2), PetState.Wave));
        }
        finally
        {
            vm.Shutdown();
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public void WindowEdgeManager_SkipsFullscreenWindows_AndTracksPerchedMovementAndClosure()
    {
        var env = new EnvironmentDetector();
        var mgr = new WindowEdgeManager(env);

        var fullscreenHwnd = new IntPtr(1001);
        var normalHwnd = new IntPtr(2002);
        var windows = new List<(IntPtr hwnd, Rect bounds, string title)>
        {
            (fullscreenHwnd, new Rect(0, 0, 1920, 1080), "Fullscreen Game"),
            (normalHwnd, new Rect(300, 260, 800, 600), "Visual Studio Code"),
        };

        // Near Top=0 fullscreen window should NOT match
        var nearFs = mgr.FindNearbyWindow(petX: 400, petY: -195, size: 200, windowsOverride: windows);
        Assert.Null(nearFs);

        // Near Top=260 normal window SHOULD match
        var nearNormal = mgr.FindNearbyWindow(petX: 400, petY: 65, size: 200, windowsOverride: windows);
        Assert.NotNull(nearNormal);
        Assert.Equal(normalHwnd, nearNormal!.Value.hwnd);

        // Lock perch and track movement
        double movedDx = 0, movedDy = 0;
        bool closedFired = false;
        mgr.PerchedWindowMoved += (dx, dy) => { movedDx = dx; movedDy = dy; };
        mgr.PerchedWindowClosed += () => closedFired = true;

        mgr.SetPerchedWindow(normalHwnd, new Rect(300, 260, 800, 600));
        mgr.CheckPerchedWindow(new List<(IntPtr, Rect, string)>
        {
            (normalHwnd, new Rect(345, 290, 800, 600), "Visual Studio Code"),
        });

        Assert.Equal(45, movedDx);
        Assert.Equal(30, movedDy);
        Assert.False(closedFired);

        // Window closes -> PerchedWindowClosed fires
        mgr.CheckPerchedWindow(new List<(IntPtr, Rect, string)>());
        Assert.True(closedFired);
        Assert.Equal(IntPtr.Zero, mgr.PerchedHwnd);
    }

    [Fact]
    public void WorkModeSafety_WhenDesktopPetDisabled_ExternalEventsDoNotStartPlayback()
    {
        var (vm, tempDir) = CreateIsolatedViewModel(enableDesktopPet: false);
        try
        {
            vm.PausePetVisualEngines();
            Assert.False(vm.PetVisualEnginesRunning);
            Assert.False(vm.Animation.IsPlaying);

            var ex = Record.Exception(() =>
            {
                vm.OnTaskOrReminderCompleted();
                vm.OnNotificationReceived();
                vm.OnPomodoroWorkStarted();
                vm.OnPomodoroWorkFinished();
                vm.OnPomodoroBreakStarted();
                vm.OnPomodoroBreakFinished();
                vm.OnToolExecutionStarted();
                vm.OnLeftClick();
                vm.OnFarewellRequested();
            });

            Assert.Null(ex);
            Assert.False(vm.PetVisualEnginesRunning);
            Assert.False(vm.Animation.IsPlaying);
        }
        finally
        {
            vm.Shutdown();
            SafeDeleteDir(tempDir);
        }
    }

    [Fact]
    public void FullscreenNonHidingSafeguard_NeverHidesPetOnFullscreen_AndTopmostHelperIsSafe()
    {
        var config = new AppConfig();
        Assert.True(config.EnableDesktopPet);
        Assert.True(config.KeepPetAboveFullscreen);
        Assert.False(config.AutoClickThroughInFullscreen);

        // Fullscreen active MUST NOT hide desktop pet when EnableDesktopPet is true
        Assert.True(PetWindow.ShouldShowDesktopPet(config, isFullscreenAppActive: true));
        Assert.True(PetWindow.ShouldShowDesktopPet(config, isFullscreenAppActive: false));

        // Only disabling EnableDesktopPet (Work Mode) hides the desktop pet
        config.EnableDesktopPet = false;
        Assert.False(PetWindow.ShouldShowDesktopPet(config, isFullscreenAppActive: true));
        Assert.False(PetWindow.ShouldShowDesktopPet(config, isFullscreenAppActive: false));

        // ReassertTopmostOverFullscreen with zero HWND safely returns false without throwing
        var env = new EnvironmentDetector();
        Assert.False(env.ReassertTopmostOverFullscreen(IntPtr.Zero));
    }
}

[Collection("AemeathPetTools")]
public class AemeathPetToolsAnimationExpansionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly StatsService _stats;
    private readonly BehaviorEngine _behavior;

    public AemeathPetToolsAnimationExpansionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"aemeath_mcp_anim_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _stats = new StatsService(new JsonPersistenceService(_tempDir));
        _stats.Load();
        _behavior = new BehaviorEngine();
        _behavior.Start();
        AemeathPetTools.Initialize(_stats, _behavior, null);
    }

    public void Dispose()
    {
        _behavior.Stop();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup
        }
    }

    [Fact]
    public void PlayAnimation_AcceptsAll41PetStateNames()
    {
        foreach (var expected in Enum.GetValues<PetState>())
        {
            // Reset out of WaveGoodbye before testing next state
            _behavior.ForceState(PetState.Idle, forceOverride: true);

            var args = JsonDocument.Parse($$"""{"animation": "{{expected}}"}""").RootElement;
            var result = AemeathPetTools.ExecuteTool("play_animation", args);
            using var doc = JsonDocument.Parse(result);

            Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal(expected.ToString(), doc.RootElement.GetProperty("state").GetString());
            Assert.Equal(expected, _behavior.CurrentState);
        }
    }

    [Theory]
    [InlineData("fly", PetState.FlyRight)]
    [InlineData("happy", PetState.PetHappy)]
    [InlineData("dance", PetState.IdolDance)]
    [InlineData("code", PetState.TypeOnLaptop)]
    [InlineData("type", PetState.TypeOnLaptop)]
    [InlineData("drink", PetState.SipDrink)]
    [InlineData("tea", PetState.SipDrink)]
    [InlineData("coffee", PetState.SipDrink)]
    [InlineData("hack", PetState.HologramHack)]
    [InlineData("bye", PetState.WaveGoodbye)]
    [InlineData("blush", PetState.ShyBlush)]
    [InlineData("shy", PetState.ShyBlush)]
    [InlineData("read", PetState.ReadBook)]
    [InlineData("yawn", PetState.StretchYawn)]
    [InlineData("stretch", PetState.StretchYawn)]
    public void PlayAnimation_AcceptsAllFriendlyAliases(string alias, PetState expected)
    {
        _behavior.ForceState(PetState.Idle, forceOverride: true);

        var args = JsonDocument.Parse($$"""{"animation": "{{alias}}"}""").RootElement;
        var result = AemeathPetTools.ExecuteTool("play_animation", args);
        using var doc = JsonDocument.Parse(result);

        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal(expected.ToString(), doc.RootElement.GetProperty("state").GetString());
        Assert.Equal(expected, _behavior.CurrentState);
    }

    [Theory]
    [InlineData("unknown_anim")]
    [InlineData("999")]
    [InlineData("")]
    public void PlayAnimation_RejectsInvalidAndNumericInputs(string badInput)
    {
        var args = JsonDocument.Parse($$"""{"animation": "{{badInput}}"}""").RootElement;
        var result = AemeathPetTools.ExecuteTool("play_animation", args);
        Assert.Contains("error", result);
    }
}
