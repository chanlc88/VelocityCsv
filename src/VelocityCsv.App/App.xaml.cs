using System.Windows;

namespace VelocityCsv.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 1. Atomic self-update apply mode: --apply-update <oldPid> <targetExePath>
        if (e.Args.Length >= 3 &&
            e.Args[0].Equals("--apply-update", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(e.Args[1], out int oldPid))
        {
            SelfUpdateCoordinator.ExecuteApplyUpdateMode(oldPid, e.Args[2]);
            Shutdown(0);
            return;
        }

        // 2. Post-update staging cleanup flag: --updated-cleanup <stagedExePath>
        bool justUpdated = false;
        if (e.Args.Length >= 2 && e.Args[0].Equals("--updated-cleanup", StringComparison.OrdinalIgnoreCase))
        {
            SelfUpdateCoordinator.CleanupStagedFileInBackground(e.Args[1]);
            justUpdated = true;
        }

        bool isSilent = e.Args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase) ||
                                        a.Equals("/S", StringComparison.OrdinalIgnoreCase));

        if (e.Args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            SetupInstaller.RunUninstall(isSilent);
            Shutdown(0);
            return;
        }

        if (!justUpdated && SetupInstaller.ShouldLaunchSetupMode(e.Args))
        {
            if (isSilent)
            {
                SetupInstaller.PerformInstall(SetupInstaller.DefaultInstallDirectory, true, true, true);
                Shutdown(0);
                return;
            }

            var setupWindow = new SetupWindow(SetupInstaller.DefaultInstallDirectory);
            MainWindow = setupWindow;
            setupWindow.Show();
            return;
        }

        string? startupFile = (!justUpdated && e.Args.Length > 0 && System.IO.File.Exists(e.Args[0]))
            ? e.Args[0]
            : null;

        var mainWindow = new MainWindow(startupFile, justUpdated);
        MainWindow = mainWindow;
        mainWindow.Show();
    }
}
