using Microsoft.Win32;

namespace LanCamera.App;

/// <summary>
/// 「Windows の起動時に自動で開始」: the entry of this user. Windows keeps its own switch for it (Task Manager), which counts
/// too. A test profile uses a place that Windows never reads.
/// </summary>
internal sealed class Autostart(bool test)
{
    public const string BackgroundArgument = "--background";
    private const string Name = "LanCamera";
    private readonly string _run = test ? @"Software\LanCamera.Test\Run" : @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly string _approved = test ? @"Software\LanCamera.Test\Approved" : @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    private static string Command => $"\"{Environment.ProcessPath}\" {BackgroundArgument}";

    public bool On
    {
        get
        {
            using var run = Registry.CurrentUser.OpenSubKey(_run);
            using var approved = Registry.CurrentUser.OpenSubKey(_approved);
            return run?.GetValue(Name) is string command && string.Equals(command, Command, StringComparison.OrdinalIgnoreCase)
                && !(approved?.GetValue(Name) is byte[] { Length: > 0 } state && (state[0] & 1) == 1); // odd: switched off in Windows
        }
        set
        {
            using var run = Registry.CurrentUser.CreateSubKey(_run);
            if (!value) { run.DeleteValue(Name, throwOnMissingValue: false); return; }
            run.SetValue(Name, Command);
            using var approved = Registry.CurrentUser.OpenSubKey(_approved, writable: true);
            approved?.DeleteValue(Name, throwOnMissingValue: false);
        }
    }
}
