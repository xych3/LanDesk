using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace LanDesk;

internal enum ThemeKind { Dark, Light }

internal sealed record ThemePalette(
    ThemeKind Kind,
    Color Background,
    Color Rail,
    Color Surface,
    Color SurfaceHover,
    Color Field,
    Color Line,
    Color LineStrong,
    Color Text,
    Color Muted,
    Color Disabled,
    Color Accent,
    Color AccentHover,
    Color Ink,
    Color Blue,
    Color Warning,
    Color WarningBg,
    Color Danger,
    Color DangerBg,
    Color SuccessBg);

internal static class DeskStyle
{
    private static readonly ThemePalette DarkPalette = new(
        Kind: ThemeKind.Dark,
        Background: Color.FromArgb(15, 20, 29),       // #0F141D
        Rail: Color.FromArgb(20, 27, 39),             // #141B27
        Surface: Color.FromArgb(26, 35, 50),          // #1A2332
        SurfaceHover: Color.FromArgb(34, 46, 66),     // #222E42
        Field: Color.FromArgb(18, 25, 36),            // #121924
        Line: Color.FromArgb(43, 57, 79),             // #2B394F
        LineStrong: Color.FromArgb(63, 82, 112),      // #3F5270
        Text: Color.FromArgb(238, 243, 250),          // #EEF3FA
        Muted: Color.FromArgb(148, 166, 191),         // #94A6BF
        Disabled: Color.FromArgb(93, 110, 133),       // #5D6E85
        Accent: Color.FromArgb(61, 214, 181),         // #3DD6B5
        AccentHover: Color.FromArgb(84, 224, 194),    // #54E0C2
        Ink: Color.FromArgb(11, 31, 28),              // #0B1F1C
        Blue: Color.FromArgb(109, 164, 255),          // #6DA4FF
        Warning: Color.FromArgb(245, 180, 97),        // #F5B461
        WarningBg: Color.FromArgb(48, 39, 27),
        Danger: Color.FromArgb(242, 116, 116),        // #F27474
        DangerBg: Color.FromArgb(52, 28, 33),
        SuccessBg: Color.FromArgb(20, 48, 45));

    private static readonly ThemePalette LightPalette = new(
        Kind: ThemeKind.Light,
        Background: Color.FromArgb(243, 245, 249),    // #F3F5F9
        Rail: Color.FromArgb(235, 240, 246),          // #EBF0F6
        Surface: Color.FromArgb(255, 255, 255),       // #FFFFFF
        SurfaceHover: Color.FromArgb(242, 246, 251),  // #F2F6FB
        Field: Color.FromArgb(255, 255, 255),         // #FFFFFF
        Line: Color.FromArgb(218, 226, 236),          // #DAE2EC
        LineStrong: Color.FromArgb(182, 195, 212),    // #B6C3D4
        Text: Color.FromArgb(20, 28, 39),             // #141C27
        Muted: Color.FromArgb(91, 107, 130),          // #5B6B82
        Disabled: Color.FromArgb(154, 166, 184),      // #9AA6B8
        Accent: Color.FromArgb(15, 138, 115),         // #0F8A73
        AccentHover: Color.FromArgb(12, 116, 97),     // #0C7461
        Ink: Color.FromArgb(255, 255, 255),           // #FFFFFF
        Blue: Color.FromArgb(29, 100, 216),           // #1D64D8
        Warning: Color.FromArgb(184, 107, 0),         // #B86B00
        WarningBg: Color.FromArgb(254, 246, 232),
        Danger: Color.FromArgb(200, 50, 50),          // #C83232
        DangerBg: Color.FromArgb(253, 236, 236),
        SuccessBg: Color.FromArgb(230, 247, 243));

    private static ThemePalette palette = ResolvePalette("system");

    internal static event Action? ThemeChanged;

    internal static ThemePalette Palette => palette;
    internal static bool Animations { get; set; } = true;
    internal static bool MotionEnabled => Animations && !SystemInformation.HighContrast &&
        SystemInformation.IsMenuAnimationEnabled;
    internal static bool IsDark => palette.Kind == ThemeKind.Dark;
    internal static Color Background => palette.Background;
    internal static Color Rail => palette.Rail;
    internal static Color Surface => palette.Surface;
    internal static Color SurfaceHover => palette.SurfaceHover;
    internal static Color Field => palette.Field;
    internal static Color Line => palette.Line;
    internal static Color LineStrong => palette.LineStrong;
    internal static Color Text => palette.Text;
    internal static Color Muted => palette.Muted;
    internal static Color Disabled => palette.Disabled;
    internal static Color Accent => palette.Accent;
    internal static Color AccentHover => palette.AccentHover;
    internal static Color Ink => palette.Ink;
    internal static Color Blue => palette.Blue;
    internal static Color Warning => palette.Warning;
    internal static Color WarningBg => palette.WarningBg;
    internal static Color Danger => palette.Danger;
    internal static Color DangerBg => palette.DangerBg;
    internal static Color SuccessBg => palette.SuccessBg;

    private static readonly string UiFontFamily = PickFont("Microsoft YaHei UI", "Segoe UI");
    private static readonly string MonoFontFamily = PickFont("Cascadia Mono", "Consolas");
    private static readonly string IconFontFamily = PickFont("Segoe Fluent Icons", "Segoe MDL2 Assets");

    internal static double DpiScale { get; } = DetectDpiScale();
    internal static int S(int dip) => Math.Max(1, (int)Math.Round(dip * DpiScale));
    internal static Size Sz(int w, int h) => new(S(w), S(h));
    internal static Padding Pad(int all) => new(S(all));
    internal static Padding Pad(int left, int top, int right, int bottom) =>
        new(S(left), S(top), S(right), S(bottom));

    private static double DetectDpiScale()
    {
        try
        {
            var dpi = GetDpiForSystem();
            if (dpi >= 96 && dpi <= 480)
                return Math.Clamp(dpi / 96.0, 1.0, 2.5);
        }
        catch { }
        return 1.0;
    }

    internal static readonly Font Body = new(UiFontFamily, 9.5f, FontStyle.Regular);
    internal static readonly Font BodyStrong = new(UiFontFamily, 9.5f, FontStyle.Bold);
    internal static readonly Font Small = new(UiFontFamily, 8.75f, FontStyle.Regular);
    internal static readonly Font Strong = new(UiFontFamily, 11f, FontStyle.Bold);
    internal static readonly Font Heading = new(UiFontFamily, 19f, FontStyle.Bold);
    internal static readonly Font Brand = new(UiFontFamily, 14f, FontStyle.Bold);
    internal static readonly Font Mono = new(MonoFontFamily, 9.5f, FontStyle.Regular);
    internal static readonly Font MonoSmall = new(MonoFontFamily, 8.75f, FontStyle.Regular);
    internal static readonly Font CodeHero = new(MonoFontFamily, 25f, FontStyle.Bold);
    internal static readonly Font Glyph = new(IconFontFamily, 12f, FontStyle.Regular);
    internal static readonly Font GlyphSmall = new(IconFontFamily, 10.5f, FontStyle.Regular);

    private static string PickFont(string preferred, string fallback)
    {
        try
        {
            using var test = new Font(preferred, 9f);
            if (string.Equals(test.Name, preferred, StringComparison.OrdinalIgnoreCase)) return preferred;
        }
        catch { }
        return fallback;
    }

    internal static ThemePalette ResolvePalette(string mode) => mode switch
    {
        "light" => LightPalette,
        "dark" => DarkPalette,
        _ => SystemPrefersLight() ? LightPalette : DarkPalette
    };

    internal static void ApplyTheme(string mode)
    {
        var next = ResolvePalette(mode);
        if (ReferenceEquals(next, palette)) return;
        palette = next;
        ThemeChanged?.Invoke();
    }

    internal static ThemePalette TrayPalette()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("SystemUsesLightTheme") is int value) return value == 0 ? DarkPalette : LightPalette;
        }
        catch (System.Security.SecurityException) { }
        return ResolvePalette("system");
    }

    private static bool SystemPrefersLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value) return value != 0;
        }
        catch { }
        return false;
    }

    internal static Icon LoadIcon(int pixelSize = 32)
    {
        using var resource = typeof(DeskStyle).Assembly.GetManifestResourceStream("LanDesk.ico")!;
        var size = Math.Max(16, pixelSize);
        return new Icon(resource, new Size(size, size));
    }

    internal static Icon LoadSystemBigIcon() => LoadIcon(Math.Max(S(32), GetMetricForSystemDpi(11, 48)));
    internal static Icon LoadSystemSmallIcon() => LoadIcon(Math.Max(S(16), GetMetricForSystemDpi(49, 24)));

    private static int GetMetricForSystemDpi(int index, int fallback)
    {
        try
        {
            var dpi = Math.Max(96u, GetDpiForSystem());
            var m = GetSystemMetricsForDpi(index, dpi);
            if (m > 0) return m;
        }
        catch { }
        var legacy = GetSystemMetrics(index);
        return legacy > 0 ? legacy : fallback;
    }

    internal static void ApplyWindowIcons(Form form, Icon bigIcon, Icon smallIcon)
    {
        if (!form.IsHandleCreated) return;
        // Load PE-embedded 32-bit ARGB icon natively (no RelaunchIconResource override, which can blank Win10/11 taskbar).
        var hMod = GetModuleHandleW(null);
        var cxBig = Math.Max(S(32), GetMetricForSystemDpi(11, 48));
        var cxSmall = Math.Max(S(16), GetMetricForSystemDpi(49, 24));
        var nativeBig = hMod != IntPtr.Zero ? LoadImageW(hMod, new IntPtr(32512), 1, cxBig, cxBig, 0x8000) : IntPtr.Zero;
        var nativeSmall = hMod != IntPtr.Zero ? LoadImageW(hMod, new IntPtr(32512), 1, cxSmall, cxSmall, 0x8000) : IntPtr.Zero;
        var hBig = nativeBig != IntPtr.Zero ? nativeBig : bigIcon.Handle;
        var hSmall = nativeSmall != IntPtr.Zero ? nativeSmall : smallIcon.Handle;
        SetClassLongPtrW(form.Handle, -14, hBig);   // GCLP_HICON
        SetClassLongPtrW(form.Handle, -34, hSmall); // GCLP_HICONSM
        SendMessageW(form.Handle, 0x0080, new IntPtr(1), hBig);   // WM_SETICON ICON_BIG
        SendMessageW(form.Handle, 0x0080, IntPtr.Zero, hSmall);   // WM_SETICON ICON_SMALL
    }

    internal static void SetRedraw(Control control, bool enabled)
    {
        if (!control.IsHandleCreated) return;
        SendMessageW(control.Handle, 0x000B, enabled ? new IntPtr(1) : IntPtr.Zero, IntPtr.Zero);
        if (enabled) control.Invalidate(true);
    }

    internal static Icon CreateStatusTrayIcon(Icon baseIcon, Color? dotColor)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawIcon(baseIcon, new Rectangle(0, 0, 32, 32));
            if (dotColor is { } color)
            {
                using var ring = new SolidBrush(Color.FromArgb(240, 15, 20, 29));
                using var fill = new SolidBrush(color);
                g.FillEllipse(ring, 18, 18, 13, 13);
                g.FillEllipse(fill, 20, 20, 9, 9);
            }
        }
        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally { DestroyIcon(hIcon); }
    }

    internal static Label Label(string text, Font? font = null, Color? color = null) => new()
    {
        Text = text, Font = font ?? Body, ForeColor = color ?? Text, AutoSize = true, BackColor = Color.Transparent
    };

    internal static GraphicsPath Rounded(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        var d = Math.Max(1, Math.Min(radius * 2, Math.Min(rect.Width, rect.Height)));
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    internal static void Caption(Form form)
    {
        if (SystemInformation.HighContrast || !form.IsHandleCreated) return;
        var dark = IsDark ? 1 : 0;
        if (DwmSetWindowAttribute(form.Handle, 20, ref dark, sizeof(int)) != 0)
            DwmSetWindowAttribute(form.Handle, 19, ref dark, sizeof(int));
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            var border = ColorTranslator.ToWin32(Line);
            var caption = ColorTranslator.ToWin32(Background);
            var text = ColorTranslator.ToWin32(Text);
            var corner = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(form.Handle, 34, ref border, sizeof(int));
            DwmSetWindowAttribute(form.Handle, 35, ref caption, sizeof(int));
            DwmSetWindowAttribute(form.Handle, 36, ref text, sizeof(int));
            DwmSetWindowAttribute(form.Handle, 33, ref corner, sizeof(int));
        }
    }

    internal static void NativeTheme(Control control)
    {
        control.HandleCreated += (_, _) => ApplyNativeTheme(control);
        ApplyNativeTheme(control);
    }

    internal static void ApplyNativeTheme(Control control)
    {
        if (control.IsHandleCreated)
            SetWindowTheme(control.Handle, IsDark ? "DarkMode_Explorer" : "Explorer", null);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int length);
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr window, string? subAppName, string? subIdList);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? moduleName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImageW(IntPtr hInst, IntPtr name, uint type, int cx, int cy, uint flags);
    [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW")]
    private static extern IntPtr SetClassLongPtrW(IntPtr hwnd, int index, IntPtr newLong);
}
