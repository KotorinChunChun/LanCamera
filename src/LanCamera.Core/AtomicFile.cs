namespace LanCamera.Core;

/// <summary>Atomic file replacement that tolerates short-lived locks (antivirus scanners, search indexer).</summary>
public static class AtomicFile
{
    public static void Replace(string tempPath, string destinationPath)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(tempPath, destinationPath, true);
                return;
            }
            catch (Exception ex) when ((ex is UnauthorizedAccessException or IOException) && attempt < 20)
            {
                Thread.Sleep(10 + attempt * 10);
            }
        }
    }

    public static void WriteAllText(string path, string contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(tmp, contents);
        Replace(tmp, path);
    }
}
