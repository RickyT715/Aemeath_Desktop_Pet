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

        // Launch companion apps before the main window shows
        CompanionLauncherService.LaunchCompanions(AssistantHost.Config.Config.CompanionApps);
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
}
