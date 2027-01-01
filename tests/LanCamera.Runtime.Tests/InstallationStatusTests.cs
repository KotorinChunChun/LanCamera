namespace LanCamera.Runtime.Tests;

public sealed class InstallationStatusTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lcm-installs-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void Detects_installations_and_missing_registered_file_without_loading_it(bool managed, bool machine, bool missing)
    {
        var user = Directory.CreateDirectory(Path.Combine(_root, "Managed")).FullName;
        var system = Directory.CreateDirectory(Path.Combine(_root, "Machine")).FullName;
        var userExe = Path.Combine(user, "LanCamera.exe");
        var msiExe = Path.Combine(system, "LanCamera.exe");
        var dll = Path.Combine(system, "LanCamera.VirtualCamera.dll");
        var assembly = typeof(InstallationStatus).Assembly.Location;
        if (managed) File.Copy(assembly, userExe);
        if (machine) File.Copy(assembly, msiExe);
        if (machine && !missing) File.WriteAllText(dll, "not executable");
        var info = InstallationStatus.Inspect(managed ? userExe : msiExe, user, system, machine ? $"\"{dll}\"" : null);
        Assert.Equal(managed ? "KotorinToys管理版" : "MSI版", info.RunningFrom);
        Assert.Equal(managed, info.ManagedVersion is not null);
        Assert.Equal(machine, info.MsiVersion is not null);
        Assert.Equal(managed && machine, info.Multiple);
        Assert.Equal(machine, info.CameraInMsiFolder);
        Assert.Equal(missing, info.CameraFileMissing);
        Assert.False(info.Incomplete);
        if (machine && !missing) Assert.Equal("not executable", File.ReadAllText(dll));
    }

    [Theory]
    [InlineData(@"\\server.invalid\share\missing.dll")]
    [InlineData(@"..\relative.dll")]
    [InlineData(@"\\?\UNC\server.invalid\share\missing.dll")]
    public void Unknown_location_is_not_probed_or_attributed_to_msi(string source)
    {
        var info = InstallationStatus.Inspect(null, _root, _root, source);
        Assert.True(info.Incomplete);
        Assert.Null(info.CameraPath);
        Assert.False(info.CameraInMsiFolder);
        Assert.False(info.CameraFileMissing);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
