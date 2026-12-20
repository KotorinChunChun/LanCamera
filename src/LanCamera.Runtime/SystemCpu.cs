namespace LanCamera.Runtime;

/// <summary>Whole-machine CPU use since the previous call (to tell external load from our own, review §3.3).</summary>
public sealed partial class SystemCpu
{
    private long _idle, _kernel, _user;

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out long idle, out long kernel, out long user);

    public double? Sample()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return null;
        var di = idle - _idle;
        var total = kernel - _kernel + (user - _user); // kernel time includes idle time
        var first = _kernel == 0;
        (_idle, _kernel, _user) = (idle, kernel, user);
        return first || total <= 0 ? null : Math.Round(100.0 * (total - di) / total, 1);
    }
}
