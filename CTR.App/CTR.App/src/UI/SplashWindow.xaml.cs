// =============================================================================
// CTR.App — Startup Splash Screen
// =============================================================================
// A borderless, transparent WPF window shown briefly right after Revit's own
// splash closes (driven from CtrApplication.ApplicationInitialized). Shows
// Resources\Sprites\Splash.png with the running assembly version painted in the
// lower-right corner.
//
// Dismiss triggers: a one-shot timer (auto-close after DisplaySeconds) OR a
// left-click anywhere on the image. Both route through Dismiss(), which fades
// the window out and then closes it. Shown non-modally so it never blocks Revit.
//
// Image is loaded from the deploy folder (same convention as RibbonIcons),
// not embedded — keeps it swappable without a rebuild.
// =============================================================================

using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace CTR.App.UI;

public partial class SplashWindow : Window
{
    /// <summary>How long the splash stays up before auto-dismissing.</summary>
    private static readonly TimeSpan DisplayTime = TimeSpan.FromSeconds(2.5);

    private DispatcherTimer? _timer;
    private bool _dismissing;

    public SplashWindow()
    {
        InitializeComponent();

        VersionText.Text = $"v{GetVersionString()}";

        var image = LoadSplashImage();
        if (image != null)
        {
            SplashImage.Source = image;
            // Keep the artwork's own proportions: the window is 800 wide and
            // as tall as the image needs, so any splash size shows unstretched.
            if (image.PixelWidth > 0 && image.PixelHeight > 0)
                Height = Width * image.PixelHeight / image.PixelWidth;
        }

        Loaded += OnLoaded;
    }

    /// <summary>
    /// Show the splash non-modally and own its lifetime. Wrapped so a failure
    /// to display the splash can never take down Revit startup. Call from the
    /// UI thread (e.g. inside ApplicationInitialized).
    /// </summary>
    public static void ShowSplash()
    {
        try
        {
            // Respect the user's machine-local "show on startup" preference.
            if (!SplashConfig.GetShowOnStartup())
                return;

            var splash = new SplashWindow();
            splash.Show();
        }
        catch
        {
            // Best-effort — the splash is purely cosmetic.
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        CenterOnRevitWindow();

        _timer = new DispatcherTimer { Interval = DisplayTime };
        _timer.Tick += (_, _) => Dismiss();
        _timer.Start();
    }

    /// <summary>
    /// Position the splash centered over Revit's main window so it lands on the
    /// monitor Revit opened on — not the primary monitor (which is what WPF's
    /// CenterScreen would pick). Best-effort: if the main window or its rect
    /// can't be resolved, the window keeps its default placement.
    /// </summary>
    private void CenterOnRevitWindow()
    {
        try
        {
            IntPtr revitHwnd = Process.GetCurrentProcess().MainWindowHandle;
            if (revitHwnd == IntPtr.Zero || !GetWindowRect(revitHwnd, out RECT rect))
                return;

            // GetWindowRect is in device pixels; WPF Left/Top are in DIPs.
            // Convert via this window's own device→DIP transform.
            var source = PresentationSource.FromVisual(this);
            Matrix toDip = source?.CompositionTarget?.TransformFromDevice
                           ?? Matrix.Identity;

            Point topLeft     = toDip.Transform(new Point(rect.Left,  rect.Top));
            Point bottomRight = toDip.Transform(new Point(rect.Right, rect.Bottom));

            double centerX = (topLeft.X + bottomRight.X) / 2.0;
            double centerY = (topLeft.Y + bottomRight.Y) / 2.0;

            Left = centerX - (Width  / 2.0);
            Top  = centerY - (Height / 2.0);
        }
        catch
        {
            // Best-effort — leave default placement on any failure.
        }
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => Dismiss();

    /// <summary>Fade out, then close. Idempotent — safe to call twice.</summary>
    private void Dismiss()
    {
        if (_dismissing) return;
        _dismissing = true;

        _timer?.Stop();
        _timer = null;

        var fade = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(300));
        fade.Completed += (_, _) => { try { Close(); } catch { } };
        BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>
    /// Load Splash.png from the deploy folder. Returns null if missing or
    /// undecodable so the window still shows (just without artwork).
    /// </summary>
    private static BitmapImage? LoadSplashImage()
    {
        try
        {
            string assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
            string path = Path.Combine(assemblyDir, "Resources", "Sprites", "Splash.png");
            if (!File.Exists(path))
                return null;

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.EndInit();
            if (bitmap.CanFreeze) bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The product version, trimmed to the meaningful parts. Reads the
    /// assembly's FileVersion (set from &lt;Version&gt; in the csproj).
    /// </summary>
    private static string GetVersionString()
    {
        try
        {
            // Short form like the installer: 1.5.0.0 -> 1.5, 1.5.2.0 -> 1.5.2.
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            if (version == null) return string.Empty;
            string text = $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}";
            while (text.EndsWith(".0") && text.Split('.').Length > 2)
                text = text[..^2];
            return text;
        }
        catch
        {
            return string.Empty;
        }
    }

    // -- Win32 interop for placing the splash over Revit's main window --------

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
