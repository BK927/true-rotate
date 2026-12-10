using System.Runtime.InteropServices;

namespace TrueRotate;

/// <summary>
/// Where users report problems, and the last-resort path when TrueRotate can't start.
/// A startup crash reaches the developer only as an "Uncategorized" Windows Error
/// Reporting entry with no stack, and the user just sees the app vanish. So say what
/// failed, put the diagnostics on the clipboard and name the support address.
/// Plain Win32 message box: works before, and without, any WinUI window.
/// </summary>
internal static class Support
{
    public const string IssueUrl     = "https://github.com/BK927/true-rotate/issues/new?template=bug_report.yml";
    // For people who can't use GitHub. The fixed subject prefix lets the inbox filter these.
    public const string Email        = "kintsugi927@gmail.com";
    public const string EmailSubject = "[TrueRotate] Problem report";

    /// <summary>Logs the failure, copies diagnostics and tells the user. Never throws.</summary>
    public static void ShowStartupFailure(Exception ex, OrientationStore? store)
    {
        try
        {
            Environment.ExitCode = 1;
            Log.Error("Startup failed", ex);

            bool copied = false;
            try
            {
                string report = Diagnostics.BuildReport(store ?? new OrientationStore())
                    + Environment.NewLine + "--- Startup failure ---" + Environment.NewLine
                    + Diagnostics.RedactUserProfile(ex.ToString());
                var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
                data.SetText(report);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
                Windows.ApplicationModel.DataTransfer.Clipboard.Flush();   // keep it after we exit
                copied = true;
            }
            catch (Exception cex) { Log.Error("Copying startup diagnostics failed", cex); }

            string error = $"{ex.GetType().Name}: {ex.Message}";
            string text = copied
                ? Text("StartupFailedText", "TrueRotate couldn't start.\n\n{0}\n\nThe diagnostic report has been copied to the clipboard. Please paste it into an email to {1}, or into a GitHub issue.", error, Email)
                : Text("StartupFailedTextNoCopy", "TrueRotate couldn't start.\n\n{0}\n\nPlease send this message (a screenshot is fine) to {1}, or open a GitHub issue.", error, Email);
            ShowMessage(text, error: true);
        }
        catch { /* last resort: nothing more we can do */ }
    }

    /// <summary>Shows a topmost "TrueRotate" message box (blocks until dismissed).</summary>
    public static void ShowMessage(string text, bool error)
    {
        const uint MB_OK = 0x0, MB_ICONERROR = 0x10, MB_ICONINFORMATION = 0x40,
                   MB_SETFOREGROUND = 0x10000, MB_TOPMOST = 0x40000;
        try
        {
            MessageBoxW(IntPtr.Zero, text, "TrueRotate",
                MB_OK | (error ? MB_ICONERROR : MB_ICONINFORMATION) | MB_SETFOREGROUND | MB_TOPMOST);
        }
        catch { /* best-effort */ }
    }

    /// <summary>Localized text, or the English fallback when resources aren't available.</summary>
    private static string Text(string key, string fallback, params object[] args)
    {
        // The localized lookup must not be able to cost us the dialog: it's shown exactly
        // when something went wrong, possibly in the resource system itself.
        try
        {
            string format = L.Get(key);
            if (format != key) return string.Format(format, args).Replace("\\n", "\n");
        }
        catch { /* fall through to English */ }
        return string.Format(fallback, args);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
