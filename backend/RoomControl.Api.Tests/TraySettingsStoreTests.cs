using RoomControl.Tray;
using System.Security.AccessControl;
using System.Security.Principal;

namespace RoomControl.Api.Tests;

public sealed class TraySettingsStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "roomcontrol-tray-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void DefaultConfigurationIsBesideTrayExecutable()
    {
        var store = new TraySettingsStore(null);

        Assert.Equal(Path.Combine(TrayConstants.ExeDirectory, "RoomControl.Tray.json"), store.ConfigPath);
    }

    [Fact]
    public void ExplicitConfigurationIsSavedAndReloaded()
    {
        var path = Path.Combine(_directory, "RoomControl.Tray.json");
        var settings = TraySettings.CreateDefault();
        settings.InstallDir = _directory;
        settings.DataDir = Path.Combine(_directory, "data");
        settings.RecordingRoot = Path.Combine(_directory, "recordings");
        var store = new TraySettingsStore(path);

        Assert.True(store.Save(settings));
        settings.Port = 5432;
        Assert.True(store.Save(settings));
        var loaded = new TraySettingsStore(path).Load();
        Assert.Equal(5432, loaded.Port);
        Assert.Equal(settings.RecordingRoot, loaded.RecordingRoot);
    }

    [Fact]
    public void LegacyAdminUserSettingIsIgnoredAndNotSaved()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "RoomControl.Tray.json");
        File.WriteAllText(path, """
            {
              "installDir": "C:\\RoomControl\\Program",
              "dataDir": "C:\\RoomControl\\Data",
              "adminUser": "legacy-admin"
            }
            """);

        var store = new TraySettingsStore(path);
        var settings = store.Load();

        Assert.True(store.Save(settings));
        Assert.DoesNotContain("adminUser", File.ReadAllText(path), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SaveFailureDoesNotRedirectToAnotherDirectory()
    {
        Directory.CreateDirectory(_directory);
        var parentFile = Path.Combine(_directory, "not-a-directory");
        File.WriteAllText(parentFile, "existing");
        var path = Path.Combine(parentFile, "RoomControl.Tray.json");
        var store = new TraySettingsStore(path);

        Assert.False(store.Save(TraySettings.CreateDefault()));
        Assert.Equal(path, store.ConfigPath);
        Assert.Equal("existing", File.ReadAllText(parentFile));
    }

    [Fact]
    public void SavesExistingFileWhenDirectoryDoesNotAllowNewFiles()
    {
        if (!OperatingSystem.IsWindows()) return;

        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "RoomControl.Tray.json");
        var store = new TraySettingsStore(path);
        var settings = TraySettings.CreateDefault();
        settings.InstallDir = _directory;
        settings.DataDir = Path.Combine(_directory, "data");
        Assert.True(store.Save(settings));

        var directory = new DirectoryInfo(_directory);
        var originalAcl = directory.GetAccessControl();
        var restrictedAcl = directory.GetAccessControl();
        using var identity = WindowsIdentity.GetCurrent();
        restrictedAcl.AddAccessRule(new FileSystemAccessRule(
            identity.User!, FileSystemRights.CreateFiles, AccessControlType.Deny));
        directory.SetAccessControl(restrictedAcl);
        try
        {
            settings.Port = 5432;
            Assert.True(store.Save(settings));
            Assert.Equal(5432, store.Load().Port);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            directory.SetAccessControl(originalAcl);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }
}
