namespace ForgeFleet.Integrations.Tests;

/// <summary>Writes a private key to a temporary path with restrictive permissions, then removes it.</summary>
public sealed class TemporaryPrivateKey : IDisposable
{
    public TemporaryPrivateKey(string pem, UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite)
    {
        Directory = System.IO.Directory.CreateTempSubdirectory("forgefleet-key-");
        Path = System.IO.Path.Combine(Directory.FullName, "app.pem");
        File.WriteAllText(Path, pem);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Path, mode);
        }
    }

    public DirectoryInfo Directory { get; }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a leftover temp directory is not a test failure.
        }
    }
}
