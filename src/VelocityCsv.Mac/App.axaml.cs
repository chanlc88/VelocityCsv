using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace VelocityCsv.Mac;

public partial class App : Application
{
    public static WindowIcon? SharedWindowIcon { get; private set; }
    public static Bitmap? SharedLogoBitmap { get; private set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        LoadBrandingAssets();
    }

    private static void LoadBrandingAssets()
    {
        try
        {
            var uri = new Uri("avares://VelocityCsv/Assets/VelocityCsvLogo.png");
            using Stream s1 = AssetLoader.Open(uri);
            SharedLogoBitmap = new Bitmap(s1);

            using Stream s2 = AssetLoader.Open(uri);
            SharedWindowIcon = new WindowIcon(s2);
        }
        catch
        {
            // Ignore in headless test environments
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            string[] args = Program.StartupArgs;
            bool justUpdated = args.Any(a => a.Equals("--updated", StringComparison.OrdinalIgnoreCase));
            string? initialFile = args.FirstOrDefault(a => !a.StartsWith('-') && File.Exists(a));

            desktop.MainWindow = new MainWindow(initialFile, justUpdated);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
