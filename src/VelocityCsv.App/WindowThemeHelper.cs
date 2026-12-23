using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VelocityCsv.App;

internal static class WindowThemeHelper
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_CAPTION_COLOR = 35;

    private static ImageSource? _cachedWindowIcon;
    private static ImageSource? _cachedLogoPng;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void ApplyDarkTitleBar(Window window)
    {
        try
        {
            _cachedWindowIcon ??= BitmapFrame.Create(
                new Uri("pack://application:,,,/Assets/VelocityCsv.ico", UriKind.Absolute));
            window.Icon = _cachedWindowIcon;
        }
        catch
        {
            // Ignore icon load failure in headless contexts
        }

        window.SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int useDark = 1;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int));

            // COLORREF 0x00BBGGRR for #0F172A
            int captionColor = 0x002A170F;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));
        };
    }

    public static Image CreateLogoImage(double size)
    {
        var img = new Image
        {
            Width = size,
            Height = size,
            VerticalAlignment = VerticalAlignment.Center
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        try
        {
            if (_cachedLogoPng == null)
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.UriSource = new Uri("pack://application:,,,/Assets/VelocityCsvLogo.png", UriKind.Absolute);
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.EndInit();
                bi.Freeze();
                _cachedLogoPng = bi;
            }
            img.Source = _cachedLogoPng;
        }
        catch
        {
            // Fallback empty image
        }

        return img;
    }
}
