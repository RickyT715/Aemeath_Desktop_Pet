using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Aemeath.UiTests;

/// <summary>
/// Out-of-process REAL GUI E2E test driving the compiled AemeathDesktopPet.exe via native
/// Windows UI Automation inside an isolated AEMEATH_DATA_DIR and Win32 Job Object.
/// Verifies all 3 daily loops, restart persistence, DPAPI zero-canary sweep, Undo, and zero orphans.
/// </summary>
[Collection("WpfStaSequential")]
public sealed class RealProcessGuiE2ETests
{
    private const string CanaryKey = "AEMEATH_CANARY_E2E_LIVE_9081726354";

    [Fact]
    public void CompiledExe_DrivesAllThreeLoops_SurvivesRestart_ZeroCanaryLeak_ZeroOrphans()
    {
        var exePath = LocateCompiledExecutable();
        Assert.True(File.Exists(exePath), $"Compiled executable not found at {exePath}");

        var isolatedDataDir = Path.Combine(Path.GetTempPath(), $"aemeath_e2e_exe_{Guid.NewGuid():N}");
        var isolatedInputDir = Path.Combine(Path.GetTempPath(), $"aemeath_e2e_inputs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(isolatedDataDir);
        Directory.CreateDirectory(isolatedInputDir);

        try
        {
            // Seed legacy plaintext secret in config.json + LocalOnly profile to prove live DPAPI migration
            var configPath = Path.Combine(isolatedDataDir, "config.json");
            File.WriteAllText(configPath, $$"""
                {
                  "apiKey": "{{CanaryKey}}",
                  "executionProfile": "local",
                  "enableBlackCat": false,
                  "backend": { "enabled": false },
                  "pomodoroIntegration": { "enabled": false }
                }
                """);

            // === PROCESS 1: Schedule reminder, add+forget memory, propose scratch note ===
            using (var session1 = LaunchIsolatedProcess(exePath, isolatedDataDir))
            {
                var window = WaitForWindow(session1.Process.Id, "CommandCenterWindow", TimeSpan.FromSeconds(20));
                Assert.NotNull(window);

                // Verify unauthenticated port 18901 is NOT listening
                Assert.False(IsTcpPortListening(18901), "Retired unauthenticated InternalApiServer port 18901 must not listen.");

                // Loop 1: Add natural-language reminder via real UIA controls
                SetText(FindById(window!, "QuickReminderInputBox"), "remind me in 30m to verify real GUI");
                Invoke(FindById(window!, "AddReminderButton"));
                WaitUntil(() => GetNameOrText(FindById(window!, "DailyBriefSummaryText"))
                    .Contains("verify real GUI", StringComparison.Ordinal), TimeSpan.FromSeconds(8));

                // Knowledge Base & Read-Only Mail Connector: index external folder, search docs, connect mail
                var kbDir = Path.Combine(isolatedInputDir, "e2e_kb");
                Directory.CreateDirectory(kbDir);
                File.WriteAllText(Path.Combine(kbDir, "guide.md"), $"Starlight GUI guide. api_key={CanaryKey} must redact.");

                var mailDir = Path.Combine(isolatedInputDir, "e2e_mail");
                Directory.CreateDirectory(mailDir);
                File.WriteAllText(Path.Combine(mailDir, "ping.eml"), """
                    Message-ID: <e2e-mail-1@example.com>
                    From: Alice <alice@example.com>
                    Subject: E2E Mail Triage
                    Date: Sat, 28 Nov 2026 15:00:00 +0000

                    Please reply with build status.
                    """);

                Invoke(FindById(window!, "NavKnowledgeButton"));
                WaitUntil(() => TryFindById(window!, "KnowledgeFolderInputBox") != null, TimeSpan.FromSeconds(10));
                SetText(FindById(window!, "KnowledgeFolderInputBox"), kbDir);
                Invoke(FindById(window!, "AddKnowledgeFolderButton"));
                WaitUntil(() => GetNameOrText(FindById(window!, "StatusNoticeText"))
                    .Contains("Indexed", StringComparison.OrdinalIgnoreCase), TimeSpan.FromSeconds(12));
                SetText(FindById(window!, "KnowledgeSearchBox"), "Starlight");
                Invoke(FindById(window!, "SearchKnowledgeButton"));
                WaitUntil(() => GetNameOrText(FindById(window!, "StatusNoticeText"))
                    .Contains("Found", StringComparison.Ordinal), TimeSpan.FromSeconds(10));

                SetText(FindById(window!, "ConnectorPathInputBox"), mailDir);
                Invoke(FindById(window!, "AddMailSourceButton"));
                WaitUntil(() => TryFindById(window!, "MailDraftReplyButton") != null, TimeSpan.FromSeconds(12));

                // Loop 3 (Memory): Switch to Memory Center, add memory, then forget it
                Invoke(FindById(window!, "NavMemoryButton"));
                WaitUntil(() => TryFindById(window!, "NewMemoryInputBox") != null, TimeSpan.FromSeconds(10));
                SetText(FindById(window!, "NewMemoryInputBox"), "User drinks starlight matcha");
                Invoke(FindById(window!, "AddMemoryButton"));
                WaitUntil(() => TryFindById(window!, "ForgetMemoryButton") != null, TimeSpan.FromSeconds(10));
                Invoke(FindById(window!, "ForgetMemoryButton"));
                WaitUntil(() => TryFindById(window!, "ForgetMemoryButton") == null, TimeSpan.FromSeconds(10));

                // Loop 3 (Reversible Action): Switch to Tasks & Approvals, queue scratch note (NOT executed yet)
                Invoke(FindById(window!, "NavApprovalsButton"));
                WaitUntil(() => TryFindById(window!, "ScratchNoteTitleBox") != null, TimeSpan.FromSeconds(10));
                SetText(FindById(window!, "ScratchNoteTitleBox"), "E2E GUI Note");
                SetText(FindById(window!, "ScratchNoteContentBox"), "Verified through real UIA process!");
                Invoke(FindById(window!, "ProposeScratchNoteButton"));
                WaitUntil(() => TryFindById(window!, "ApproveTaskButton") != null, TimeSpan.FromSeconds(10));

                var expectedNotePath = Path.Combine(isolatedDataDir, "notes", "e2e-gui-note.md");
                Assert.False(File.Exists(expectedNotePath), "Scratch note must NOT be written before explicit approval.");

                // Cleanly close Command Center + shutdown Process 1
                session1.ShutdownCleanly();
                Assert.Equal(0, session1.Process.ExitCode);
            }

            // Full Canary Secret Sweep across EVERY file on disk in isolatedDataDir
            AssertZeroCanaryOnDisk(isolatedDataDir, CanaryKey);

            // === PROCESS 2 (True Restart): Verify durability, approve scratch note, then Undo ===
            using (var session2 = LaunchIsolatedProcess(exePath, isolatedDataDir))
            {
                var window2 = WaitForWindow(session2.Process.Id, "CommandCenterWindow", TimeSpan.FromSeconds(20));
                Assert.NotNull(window2);

                // Loop 1 durability: reminder survived restart
                WaitUntil(() => GetNameOrText(FindById(window2!, "DailyBriefSummaryText"))
                    .Contains("verify real GUI", StringComparison.Ordinal), TimeSpan.FromSeconds(8));

                // Loop 3 memory durability: forgotten memory stayed forgotten after restart
                Invoke(FindById(window2!, "NavMemoryButton"));
                WaitUntil(() => TryFindById(window2!, "NewMemoryInputBox") != null, TimeSpan.FromSeconds(5));
                Assert.Null(TryFindById(window2!, "ForgetMemoryButton"));

                // Loop 3 approval durability: pending note survived restart -> Approve -> Undo
                Invoke(FindById(window2!, "NavApprovalsButton"));
                WaitUntil(() => TryFindById(window2!, "ApproveTaskButton") != null, TimeSpan.FromSeconds(8));
                Invoke(FindById(window2!, "ApproveTaskButton"));

                var expectedNotePath = Path.Combine(isolatedDataDir, "notes", "e2e-gui-note.md");
                WaitUntil(() => File.Exists(expectedNotePath), TimeSpan.FromSeconds(8));
                Assert.Contains("Verified through real UIA process!", File.ReadAllText(expectedNotePath));

                // Click Undo -> file is removed cleanly
                WaitUntil(() => TryFindById(window2!, "UndoReceiptButton") != null, TimeSpan.FromSeconds(5));
                Invoke(FindById(window2!, "UndoReceiptButton"));
                WaitUntil(() => !File.Exists(expectedNotePath), TimeSpan.FromSeconds(8));

                session2.ShutdownCleanly();
                Assert.Equal(0, session2.Process.ExitCode);
            }
        }
        finally
        {
            foreach (var dir in new[] { isolatedDataDir, isolatedInputDir })
            {
                if (Directory.Exists(dir))
                {
                    try
                    {
                        Directory.Delete(dir, true);
                    }
                    catch
                    {
                        // Best-effort temp cleanup
                    }
                }
            }
        }
    }

    private static void AssertZeroCanaryOnDisk(string dir, string canary)
    {
        foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
        {
            var bytes = File.ReadAllBytes(file);
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            Assert.False(
                text.Contains(canary, StringComparison.Ordinal),
                $"SECURITY LEAK: Canary secret found in '{Path.GetFileName(file)}'!");
        }
    }

    private static string LocateCompiledExecutable()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidate = Path.GetFullPath(Path.Combine(
            baseDir, "..", "..", "..", "..", "..",
            "src", "AemeathDesktopPet", "bin", "Release", "net8.0-windows", "AemeathDesktopPet.exe"));
        if (File.Exists(candidate))
            return candidate;

        var debugCandidate = Path.GetFullPath(Path.Combine(
            baseDir, "..", "..", "..", "..", "..",
            "src", "AemeathDesktopPet", "bin", "Debug", "net8.0-windows", "AemeathDesktopPet.exe"));
        return debugCandidate;
    }

    private static IsolatedProcessSession LaunchIsolatedProcess(string exePath, string dataDir)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
            UseShellExecute = false
        };
        psi.EnvironmentVariables["AEMEATH_DATA_DIR"] = dataDir;
        psi.EnvironmentVariables["AEMEATH_OPEN_CENTER"] = "1";

        var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch AemeathDesktopPet.exe");
        return new IsolatedProcessSession(process);
    }

    private static AutomationElement? WaitForWindow(int pid, string automationId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var cond = new AndCondition(
                new PropertyCondition(AutomationElement.ProcessIdProperty, pid),
                new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
            var win = AutomationElement.RootElement.FindFirst(TreeScope.Children, cond);
            if (win != null)
                return win;
            Thread.Sleep(150);
        }
        return null;
    }

    private static AutomationElement FindById(AutomationElement root, string automationId)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var found = TryFindById(root, automationId);
            if (found != null)
                return found;
            Thread.Sleep(80);
        }
        throw new InvalidOperationException($"UI Automation element '{automationId}' not found.");
    }

    private static AutomationElement? TryFindById(AutomationElement root, string automationId)
    {
        var cond = new PropertyCondition(AutomationElement.AutomationIdProperty, automationId);
        return root.FindFirst(TreeScope.Descendants, cond);
    }

    private static void SetText(AutomationElement element, string value)
    {
        var vp = (ValuePattern)element.GetCurrentPattern(ValuePattern.Pattern);
        vp.SetValue(value);
    }

    private static void Invoke(AutomationElement element)
    {
        var ip = (InvokePattern)element.GetCurrentPattern(InvokePattern.Pattern);
        ip.Invoke();
    }

    private static string GetNameOrText(AutomationElement element) => element.Current.Name ?? "";

    private static void WaitUntil(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
                return;
            Thread.Sleep(100);
        }
        throw new TimeoutException("Timed out waiting for out-of-process UIA condition.");
    }

    private static bool IsTcpPortListening(int port)
    {
        return IPGlobalProperties.GetIPGlobalProperties()
            .GetActiveTcpListeners()
            .Any(ep => ep.Port == port);
    }

    private sealed class IsolatedProcessSession : IDisposable
    {
        private readonly IntPtr _jobHandle;
        public Process Process { get; }

        public IsolatedProcessSession(Process process)
        {
            Process = process;
            _jobHandle = CreateJobObject(IntPtr.Zero, null);
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = 0x2000 // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                }
            };
            var len = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            var ptr = Marshal.AllocHGlobal(len);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                SetInformationJobObject(_jobHandle, 9, ptr, (uint)len);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
            AssignProcessToJobObject(_jobHandle, process.Handle);
        }

        public void ShutdownCleanly()
        {
            if (Process.HasExited)
                return;

            // Close all visible top-level windows belonging to this PID cleanly via WM_CLOSE
            // (includes borderless WS_EX_TOOLWINDOW PetWindow as well as CommandCenterWindow).
            var targetPid = (uint)Process.Id;
            var hwnds = new List<IntPtr>();
            _ = EnumWindows((hwnd, lParam) =>
            {
                if (IsWindowVisible(hwnd))
                {
                    _ = GetWindowThreadProcessId(hwnd, out var pid);
                    if (pid == targetPid)
                        hwnds.Add(hwnd);
                }
                return true;
            }, IntPtr.Zero);

            foreach (var hwnd in hwnds)
            {
                _ = PostMessage(hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
            }

            if (!Process.WaitForExit(10000))
                throw new TimeoutException($"AemeathDesktopPet.exe did not exit cleanly within 10 seconds (closed {hwnds.Count} windows).");
        }

        public void Dispose()
        {
            try
            {
                if (!Process.HasExited)
                {
                    Process.Kill(entireProcessTree: true);
                    Process.WaitForExit(3000);
                }
            }
            catch
            {
                // Best effort
            }
            Process.Dispose();
            if (_jobHandle != IntPtr.Zero)
                CloseHandle(_jobHandle);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll")]
        private static extern bool SetInformationJobObject(IntPtr hJob, int infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll")]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr hObject);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }
    }
}
