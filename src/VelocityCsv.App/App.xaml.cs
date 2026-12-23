using System.Windows;

namespace VelocityCsv.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool isSilent = e.Args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase) ||
                                        a.Equals("/S", StringComparison.OrdinalIgnoreCase));

        if (e.Args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            SetupInstaller.RunUninstall(isSilent);
            Shutdown(0);
            return;
        }

        if (SetupInstaller.ShouldLaunchSetupMode(e.Args))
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

        string? startupFile = e.Args.Length > 0 && System.IO.File.Exists(e.Args[0])
            ? e.Args[0]
            : null;

        var mainWindow = new MainWindow(startupFile);
        MainWindow = mainWindow;
        mainWindow.Show();
    }
}
