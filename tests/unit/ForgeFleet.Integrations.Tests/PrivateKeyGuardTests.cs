namespace ForgeFleet.Integrations.Tests;

/// <summary>
/// The guard is what makes "the App key stays outside source control and off the agent
/// filesystem" a checked property rather than a convention. SPEC §17 SEC-05, §18.1.
/// </summary>
public sealed class PrivateKeyGuardTests
{
    [Fact]
    public void AKeyInsideTheRepository_IsRejected()
    {
        using var key = new TemporaryPrivateKey(TestAppKey.CreatePem());
        var guard = new PrivateKeyGuard([key.Directory.FullName]);

        var error = Assert.Throws<PrivateKeyRejectedException>(() => guard.AssertUsable(key.Path));

        Assert.Contains("outside source control", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AKeyOutsideTheForbiddenRoots_IsAccepted()
    {
        using var key = new TemporaryPrivateKey(TestAppKey.CreatePem());
        var guard = new PrivateKeyGuard([Path.Combine(Path.GetTempPath(), "some-checkout")]);

        guard.AssertUsable(key.Path);
    }

    [Fact]
    public void ASiblingDirectoryWithACommonPrefix_IsNotTreatedAsInsideTheRoot()
    {
        // /tmp/repo-other must not be considered inside /tmp/repo.
        using var key = new TemporaryPrivateKey(TestAppKey.CreatePem());
        var root = key.Directory.Parent!.FullName;
        var sibling = Path.Combine(root, key.Directory.Name + "-other");

        var guard = new PrivateKeyGuard([sibling]);

        guard.AssertUsable(key.Path);
    }

    [Fact]
    public void AWorldReadableKey_IsRejected()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var key = new TemporaryPrivateKey(
            TestAppKey.CreatePem(),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
        var guard = new PrivateKeyGuard([]);

        var error = Assert.Throws<PrivateKeyRejectedException>(() => guard.AssertUsable(key.Path));

        Assert.Contains("0600", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AKeyReachedThroughASymlinkFromOutsideTheRoot_IsRejected()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // The link lives outside the checkout, but it names a file inside it. Comparing the
        // paths as typed says "outside"; the file's real location says otherwise.
        using var key = new TemporaryPrivateKey(TestAppKey.CreatePem());
        var linkDirectory = Directory.CreateTempSubdirectory("forgefleet-link-");
        var link = Path.Combine(linkDirectory.FullName, "innocent.pem");
        File.CreateSymbolicLink(link, key.Path);

        try
        {
            var guard = new PrivateKeyGuard([key.Directory.FullName]);

            var error = Assert.Throws<PrivateKeyRejectedException>(() => guard.AssertUsable(link));

            Assert.Contains("outside source control", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            linkDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ACaseVariantOfTheRoot_IsStillTreatedAsInside()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        // These filesystems are case-insensitive, so "Forge-Fleet" names the same directory as
        // "forge-fleet". An Ordinal comparison would read them as different and allow the key.
        using var key = new TemporaryPrivateKey(TestAppKey.CreatePem());
        var root = key.Directory.FullName;
        var variant = root.ToUpperInvariant();

        if (string.Equals(root, variant, StringComparison.Ordinal))
        {
            // A path with no cased characters cannot demonstrate the property.
            return;
        }

        var guard = new PrivateKeyGuard([root]);

        Assert.True(Directory.Exists(variant));
        Assert.Throws<PrivateKeyRejectedException>(() => guard.AssertUsable(variant + "/app.pem"));
    }

    [Fact]
    public void AMissingPath_IsRejected()
    {
        var guard = new PrivateKeyGuard([]);

        Assert.Throws<PrivateKeyRejectedException>(() => guard.AssertUsable(null));
        Assert.Throws<PrivateKeyRejectedException>(
            () => guard.AssertUsable(Path.Combine(Path.GetTempPath(), "no-such-key.pem")));
    }
}
