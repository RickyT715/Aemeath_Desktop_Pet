using AemeathDesktopPet.Host;
using AemeathDesktopPet.Models;
using AemeathDesktopPet.Services;
using AemeathDesktopPet.ViewModels;

namespace AemeathDesktopPet.Tests.Services;

public sealed class ThemeServiceAndCommandCenterUiTests : IDisposable
{
    private readonly string _tempDir;

    public ThemeServiceAndCommandCenterUiTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"aemeath_theme_vm_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, true);
            }
            catch
            {
                // Best-effort temp cleanup
            }
        }
    }

    [Theory]
    [InlineData(null, "dark")]
    [InlineData("", "dark")]
    [InlineData("default", "dark")]
    [InlineData("DARK", "dark")]
    [InlineData("light", "light")]
    [InlineData("Light", "light")]
    [InlineData("system", "system")]
    [InlineData("unexpected-value", "dark")]
    public void ThemeService_NormalizesLegacyDefaultAndUnknownSettings(string? raw, string expected)
    {
        Assert.Equal(expected, ThemeService.NormalizeThemeSetting(raw));
    }

    [Fact]
    public void ThemeService_ResolvesDarkLightAndSystemProviders()
    {
        Assert.Equal(ResolvedTheme.Dark, ThemeService.ResolveEffectiveTheme("dark"));
        Assert.Equal(ResolvedTheme.Dark, ThemeService.ResolveEffectiveTheme("default"));
        Assert.Equal(ResolvedTheme.Light, ThemeService.ResolveEffectiveTheme("light"));
        Assert.Equal(ResolvedTheme.Light, ThemeService.ResolveEffectiveTheme("system", () => true));
        Assert.Equal(ResolvedTheme.Dark, ThemeService.ResolveEffectiveTheme("system", () => false));
    }

    [Fact]
    public void ThemeService_ToggleDarkLightAndReduceMotion_WorkDeterministically()
    {
        Assert.Equal("light", ThemeService.ToggleDarkLightSetting(ResolvedTheme.Dark));
        Assert.Equal("dark", ThemeService.ToggleDarkLightSetting(ResolvedTheme.Light));

        var normal = TimeSpan.FromMilliseconds(180);
        Assert.Equal(TimeSpan.Zero, ThemeService.EffectiveMotionDuration(normal, reduceMotionOverride: true));
        Assert.Equal(normal, ThemeService.EffectiveMotionDuration(normal, reduceMotionOverride: false));
    }

    [Fact]
    public void CommandCenterViewModel_DismissNotice_AndAutoClearsInfoOnTabSwitch_PreservesWarning()
    {
        using var host = AssistantHost.BuildAndStart(_tempDir);
        using var vm = new CommandCenterViewModel(host);

        vm.SetStatusNotice("Transient search info", NoticeSeverity.Info);
        Assert.True(vm.HasStatusNotice);
        Assert.Equal("Info", vm.NoticeSeverityTag);

        vm.SelectedSection = CommandCenterSection.Knowledge;
        Assert.False(vm.HasStatusNotice);

        vm.SetStatusNotice("Action blocked by Local-Only", NoticeSeverity.Warning);
        Assert.Equal("Warning", vm.NoticeSeverityTag);
        vm.SelectedSection = CommandCenterSection.Privacy;
        Assert.True(vm.HasStatusNotice);

        vm.DismissNotice();
        Assert.False(vm.HasStatusNotice);
    }

    [Fact]
    public void CommandCenterViewModel_ToggleWorkMode_InvokesAtomicPresetAndRestoresHomeMode()
    {
        using var host = AssistantHost.BuildAndStart(_tempDir);
        var callbackCount = 0;
        using var vm = new CommandCenterViewModel(host, onWorkModeOrPetChanged: () => callbackCount++);

        Assert.False(vm.IsWorkMode);
        Assert.True(vm.IsPetVisible);
        Assert.Equal("Companion", vm.WorkModePillLabel);

        // Toggle into Work PC Mode: atomic privacy preset disables pet, cat, chatter, screen awareness & activity tracker
        vm.ToggleWorkMode();
        Assert.True(vm.IsWorkMode);
        Assert.False(host.Config.Config.EnableDesktopPet);
        Assert.False(host.Config.Config.EnableBlackCat);
        Assert.False(host.Config.Config.EnableProactiveChatter);
        Assert.False(host.Config.Config.ScreenAwareness.Enabled);
        Assert.False(host.Config.Config.ActivityMonitor.Enabled);
        Assert.Equal("work", host.DeviceProfile.Profile.Mode);
        Assert.Equal("Work Mode", vm.WorkModePillLabel);
        Assert.Equal("Amber", vm.WorkModePillTag);
        Assert.Equal(1, callbackCount);

        // Toggle back into Home Companion Mode
        vm.ToggleWorkMode();
        Assert.False(vm.IsWorkMode);
        Assert.True(host.Config.Config.EnableDesktopPet);
        Assert.True(host.Config.Config.EnableProactiveChatter);
        Assert.Equal("home", host.DeviceProfile.Profile.Mode);
        Assert.Equal(2, callbackCount);
    }

    [Fact]
    public void CommandCenterViewModel_TogglePetVisibility_TogglesIndependently()
    {
        using var host = AssistantHost.BuildAndStart(_tempDir);
        using var vm = new CommandCenterViewModel(host);

        Assert.True(vm.IsPetVisible);
        Assert.Equal("Pet On", vm.PetTogglePillLabel);

        vm.TogglePetVisibility();
        Assert.False(vm.IsPetVisible);
        Assert.Equal("Pet Off", vm.PetTogglePillLabel);
        Assert.False(host.Config.Config.EnableDesktopPet);

        vm.TogglePetVisibility();
        Assert.True(vm.IsPetVisible);
        Assert.Equal("Pet On", vm.PetTogglePillLabel);
    }

    [Fact]
    public void CommandCenterViewModel_ToggleActiveThreadIncognito_PersistsFlagAndUsesV811Copy()
    {
        using var host = AssistantHost.BuildAndStart(_tempDir);
        using var vm = new CommandCenterViewModel(host);

        Assert.False(vm.IsActiveThreadIncognito);
        Assert.Equal("Incognito", vm.IncognitoPillLabel);

        var enabled = vm.ToggleActiveThreadIncognito();
        Assert.True(enabled);
        Assert.True(vm.IsActiveThreadIncognito);
        Assert.Equal("Incognito ON", vm.IncognitoPillLabel);
        Assert.Equal("Incognito", vm.IncognitoPillTag);
        Assert.Contains("Incognito active for new messages", vm.StatusNotice, StringComparison.Ordinal);
        Assert.True(host.Coordinator.IsThreadIncognito(vm.SelectedThread!.Id));
        Assert.True(host.Database.GetConversationThread(vm.SelectedThread.Id)!.IsIncognito);

        var disabled = vm.ToggleActiveThreadIncognito();
        Assert.False(disabled);
        Assert.False(vm.IsActiveThreadIncognito);
        Assert.False(host.Coordinator.IsThreadIncognito(vm.SelectedThread.Id));
    }

    [Fact]
    public void CommandCenterViewModel_LeavingMemoryTab_AutoLocksUnlockedVaultPreview()
    {
        using var host = AssistantHost.BuildAndStart(_tempDir);
        using var vm = new CommandCenterViewModel(host);

        vm.SelectedSection = CommandCenterSection.Memory;
        vm.NewVaultTitle = "Passport";
        vm.NewVaultSecret = "TEST-SECRET-9988";
        vm.AddVaultSecret();

        Assert.Single(vm.VaultEntries);
        vm.UnlockVaultSecret(vm.VaultEntries[0].Id);
        Assert.True(vm.HasUnlockedVaultPreview);

        // Switching away from Memory tab must immediately clear RAM preview
        vm.SelectedSection = CommandCenterSection.Today;
        Assert.False(vm.HasUnlockedVaultPreview);
        Assert.Equal("", vm.UnlockedVaultPreview);
    }

    [Fact]
    public void CommandCenterViewModel_ActiveProviderSummary_NeverClaimsCloudUnderLocalOnly()
    {
        using var host = AssistantHost.BuildAndStart(_tempDir);
        host.Config.Config.ExecutionProfile = "local";
        host.Config.Config.AiProvider = "claude";
        host.Config.Save();

        using var vm = new CommandCenterViewModel(host);
        Assert.Equal("Local-Only · Rule/FTS5", vm.ActiveProviderSummary);

        host.Config.Config.AiProvider = "ollama";
        host.Config.Config.OllamaChatBaseUrl = "http://127.0.0.1:11434";
        host.Config.Save();
        Assert.Equal("Local-Only · Ollama", vm.ActiveProviderSummary);
    }

    [Fact]
    public void CommandCenterViewModel_AuditFilterCategory_FiltersAndClassifiesOutcomes()
    {
        using var host = AssistantHost.BuildAndStart(_tempDir);
        host.Database.AppendAudit("privacy", "test_block", "blocked", "blocked detail");
        host.Database.AppendAudit("memory", "test_add", "completed", "saved detail");

        using var vm = new CommandCenterViewModel(host);
        vm.AuditFilterCategory = "Privacy";
        Assert.All(vm.AuditEntries, e =>
            Assert.True(
                e.Category.Contains("privacy", StringComparison.OrdinalIgnoreCase)
                || e.Category.Contains("vault", StringComparison.OrdinalIgnoreCase)
                || e.Category.Contains("security", StringComparison.OrdinalIgnoreCase)
                || e.Category.Contains("context", StringComparison.OrdinalIgnoreCase)));

        var blocked = vm.AuditEntries.First(e => e.Action == "test_block");
        Assert.Equal("Error", blocked.OutcomeSeverity);

        vm.AuditFilterCategory = "Memory";
        var saved = vm.AuditEntries.First(e => e.Action == "test_add");
        Assert.Equal("Success", saved.OutcomeSeverity);
    }
}
