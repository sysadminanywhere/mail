using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;
using SkiaSharp;

namespace Mail.App.Services;

[SupportedOSPlatform("windows")]
internal static class WindowsMailIndicators
{
    // Keep this ID in sync with the Start menu shortcut in the installer.
    private const string AppUserModelId = "SysadminAnywhere.Mail";
    private const string DisplayName = "Mail";

    public static void SetProcessIdentity()
    {
        // Register the friendly name before Windows resolves this ID for an unpackaged build.
        try
        {
            using var registration = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppUserModelId}");
            if (!string.Equals(registration.GetValue("DisplayName") as string, DisplayName, StringComparison.Ordinal))
                registration.SetValue("DisplayName", DisplayName, RegistryValueKind.String);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            Debug.WriteLine($"Could not register the Mail notification name: {ex.Message}");
            return;
        }

        var result = SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
        if (result < 0)
            Debug.WriteLine($"Could not set the Mail taskbar identity: 0x{result:X8}");
    }

    public static readonly uint TaskbarButtonCreated = RegisterWindowMessage("TaskbarButtonCreated");

    public static void SetUnreadCount(nint window, int count, string description)
    {
        var icon = count > 0 ? CreateBadgeIcon(count) : 0;
        try
        {
            var taskbar = (ITaskbarList3)new TaskbarList();
            try
            {
                taskbar.HrInit();
                taskbar.SetOverlayIcon(window, icon, description);
            }
            finally
            {
                Marshal.ReleaseComObject(taskbar);
            }
        }
        finally
        {
            if (icon != 0)
                DestroyIcon(icon);
        }
    }

    public static Task ShowNewMailAsync(string title, string message) => Task.Run(() =>
    {
        const uint userIcon = 0x4;
        const uint respectQuietTime = 0x80;
        const int cancelled = unchecked((int)0x800704C7);
        var icon = ExtractMailIcon();
        try
        {
            var notification = (IUserNotification)new UserNotification();
            try
            {
                notification.SetIconInfo(icon, DisplayName);
                notification.SetBalloonInfo(title, message, userIcon | respectQuietTime);
                notification.SetBalloonRetry(10_000, 0, 0);
                var result = notification.Show(0, 0);
                // Windows also returns ERROR_CANCELLED when the notification expires.
                if (result != cancelled)
                    Marshal.ThrowExceptionForHR(result);
            }
            finally
            {
                Marshal.ReleaseComObject(notification);
            }
        }
        finally
        {
            DestroyIcon(icon);
        }
    });

    private static nint ExtractMailIcon()
    {
        // The build embeds Assets/Mail.ico as the first icon in the native executable.
        var executable = Path.Combine(AppContext.BaseDirectory, "Mail.App.exe");
        if (ExtractIconEx(executable, 0, out var icon, 0, 1) != 1 || icon == 0)
            throw new Win32Exception("Could not load the Mail application icon.");

        return icon;
    }

    private static nint CreateBadgeIcon(int count)
    {
        const int size = 16;
        var text = count > 99 ? "99+" : count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var bitmap = new SKBitmap(size, size);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint { IsAntialias = true, Color = new SKColor(0xB9, 0x24, 0x36) };
        canvas.DrawRoundRect(new SKRect(0, 1, size, size - 1), 5, 5, paint);

        paint.Color = SKColors.White;
        using var typeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold);
        using var font = new SKFont(typeface, text.Length > 2 ? 7 : 10) { Edging = SKFontEdging.Antialias };
        font.MeasureText(text, out var bounds, paint);
        canvas.DrawText(text, (size - bounds.Left - bounds.Right) / 2,
            (size - bounds.Top - bounds.Bottom) / 2, SKTextAlign.Left, font, paint);

        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var bytes = png.ToArray();
        var icon = CreateIconFromResourceEx(bytes, (uint)bytes.Length, true, 0x00030000, size, size, 0);
        return icon != 0 ? icon : throw new Win32Exception();
    }

    [ComImport, Guid("56FDF344-FD6D-11D0-958A-006097C9A090")]
    private class TaskbarList;

    [ComImport, Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        void HrInit();
        // Slots inherited from ITaskbarList and ITaskbarList2, then earlier ITaskbarList3 methods.
        void _VtblGap1_14();
        void SetOverlayIcon(nint window, nint icon, [MarshalAs(UnmanagedType.LPWStr)] string description);
    }

    [ComImport, Guid("0010890E-8789-413C-ADBC-48F5B511B3AF")]
    private class UserNotification;

    [ComImport, Guid("BA9711BA-5893-4787-A7E1-41277151550B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUserNotification
    {
        void SetBalloonInfo([MarshalAs(UnmanagedType.LPWStr)] string title,
            [MarshalAs(UnmanagedType.LPWStr)] string message, uint flags);
        void SetBalloonRetry(uint showTime, uint interval, uint retries);
        void SetIconInfo(nint icon, [MarshalAs(UnmanagedType.LPWStr)] string tooltip);
        [PreserveSig]
        int Show(nint queryContinue, uint pollInterval);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ExtractIconEx(string fileName, int iconIndex, out nint largeIcon, nint smallIcon, uint count);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CreateIconFromResourceEx(byte[] data, uint length, bool icon,
        uint version, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);
}
