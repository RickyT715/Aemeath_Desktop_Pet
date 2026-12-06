using System.IO;
using System.Threading;
using System.Windows;
using AemeathDesktopPet.Host;
using AemeathDesktopPet.Services;

namespace AemeathDesktopPet;

public partial class App : Application
{
    private Mutex? _instanceMutex;

    public static AssistantHost? AssistantHost { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        var dataDir = AppDataRoot.ResolveDataDirectory();
        Directory.CreateDirectory(dataDir);

        // Headless MCP JSON-RPC 2.0 stdio server mode (`AemeathDesktopPet.exe --mcp-server`)
        if (e.Args.Any(a => string.Equals(a, "--mcp-server", StringComparison.OrdinalIgnoreCase)))
        {
            RunStdioMcpServer(dataDir);
            Shutdown(0);
            return;
        }

        var mutexName = AppDataRoot.GetSingleInstanceMutexName(dataDir);
        _instanceMutex = new Mutex(initiallyOwned: true, name: mutexName, createdNew: out var createdNew);
        if (!createdNew)
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
            Shutdown(0);
            return;
        }

        AssistantHost = Host.AssistantHost.BuildAndStart(dataDir);
        ThemeService.ApplyTheme(
            AssistantHost.Config.Config.Theme,
            AssistantHost.Config.Config.ReduceMotion,
            this);

        DispatcherUnhandledException += (_, args) =>
        {
            try
            {
                AssistantHost?.Database.AppendAudit(
                    "ui",
                    "unhandled_exception",
                    "recovered",
                    $"{args.Exception.GetType().Name}: {args.Exception.Message}");
            }
            catch
            {
                // Ignore audit write failure during error recovery
            }
            args.Handled = true;
        };

        base.OnStartup(e);

        // Launch companion apps before the main window shows (honoring per-device plugin flags)
        CompanionLauncherService.LaunchCompanions(
            AssistantHost.Config.Config.CompanionApps,
            AssistantHost.Plugins);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AssistantHost?.Dispose();
        AssistantHost = null;

        if (_instanceMutex != null)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch
            {
                // Ignore if already released
            }
            _instanceMutex.Dispose();
            _instanceMutex = null;
        }

        base.OnExit(e);
    }

    private static void RunStdioMcpServer(string dataDir)
    {
        using var host = Host.AssistantHost.BuildAndStart(dataDir);
        using var reader = Console.In;
        using var writer = Console.Out;
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var response = Services.McpServer.AemeathPetTools.HandleJsonRpcLine(line, host);
            if (!string.IsNullOrEmpty(response))
            {
                writer.WriteLine(response);
                writer.Flush();
            }
        }
    }
}
