using System.Diagnostics;
using System.Security;
using Microsoft.Win32;

namespace LanCamera.Runtime;

/// <summary>Read-only snapshot for the output settings. Does not load the COM server or start another copy.</summary>
public sealed record InstallationStatus(
    string RunningFrom, string? ManagedVersion, string? MsiVersion, string? CameraPath,
    bool CameraFileMissing, bool CameraInMsiFolder, bool Incomplete)
{
    private const string ManagedKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\KotorinToys.LanCamera_is1";
    private const string SourceKey = @"SOFTWARE\Classes\CLSID\{24B627AD-423E-4969-9527-7B82393C219F}\InprocServer32";
    public bool Multiple => ManagedVersion is not null && MsiVersion is not null;

    public static InstallationStatus Read()
    {
        try
        {
            using var installed = Registry.CurrentUser.OpenSubKey(ManagedKey);
            using var source = Registry.LocalMachine.OpenSubKey(SourceKey);
            var managed = installed?.GetValue("InstallLocation") as string
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "LanCamera");
            var machine = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LanCamera");
            return Inspect(Environment.ProcessPath, managed, machine, source?.GetValue(null) as string);
        }
        catch (Exception e) when (e is IOException or SecurityException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return new("確認できません", null, null, null, false, false, true);
        }
    }

    // Accept only local drive paths. Never contact a remote share from a registry value.
    private static string? LocalPath(string? value)
    {
        var path = value?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path[1] != ':') return null;
        var full = Path.GetFullPath(path);
        return new DriveInfo(Path.GetPathRoot(full)!).DriveType == DriveType.Fixed ? full : null;
    }

    internal static InstallationStatus Inspect(string? process, string managed, string machine, string? server)
    {
        static bool Same(string? a, string? b) => a is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        static string? VersionAt(string? file)
        {
            if (!File.Exists(file)) return null;
            var v = FileVersionInfo.GetVersionInfo(file);
            return v.FileVersion is null ? "版不明" : $"v{v.FileMajorPart}.{v.FileMinorPart}.{v.FileBuildPart}";
        }

        var userExe = LocalPath(Path.Combine(managed, "LanCamera.exe"));
        var systemExe = LocalPath(Path.Combine(machine, "LanCamera.exe"));
        var from = Same(userExe, process) ? "KotorinToys管理版" : Same(systemExe, process) ? "MSI版" : "その他のフォルダー";
        var dll = LocalPath(server);
        return new(from, VersionAt(userExe), VersionAt(systemExe), dll,
            dll is not null && !File.Exists(dll),
            Same(dll, Path.Combine(machine, "LanCamera.VirtualCamera.dll")),
            userExe is null || systemExe is null || (server is not null && dll is null));
    }
}
