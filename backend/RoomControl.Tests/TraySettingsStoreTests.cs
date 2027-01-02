using RoomControl.Tray;
using System.Security.AccessControl;
using System.Security.Principal;

namespace RoomControl.Tests;

/// <summary>验证Tray Settings Store Tests相关行为及约束。</summary>
public sealed class TraySettingsStoreTests : IDisposable
{
    /// <summary>保存所属实例的directory状态。</summary>
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "roomcontrol-tray-tests", Guid.NewGuid().ToString("N"));

    /// <summary>执行Default Configuration Is Beside Tray Executable的具体处理。</summary>
    [Fact]
    public void DefaultConfigurationIsBesideTrayExecutable()
    {
        // store：保存store值。
        var store = new TraySettingsStore(null);

        Assert.Equal(Path.Combine(TrayConstants.ExeDirectory, "RoomControl.Tray.json"), store.ConfigPath);
    }

    /// <summary>执行Explicit Configuration Is Saved And Reloaded的具体处理。</summary>
    [Fact]
    public void ExplicitConfigurationIsSavedAndReloaded()
    {
        // path：文件或资源的完整路径。
        var path = Path.Combine(_directory, "RoomControl.Tray.json");
        // settings：当前加载或待保存的设置。
        var settings = TraySettings.CreateDefault();
        settings.InstallDir = _directory;
        settings.DataDir = Path.Combine(_directory, "data");
        settings.RecordingRoot = Path.Combine(_directory, "recordings");
        // store：保存store值。
        var store = new TraySettingsStore(path);

        Assert.True(store.Save(settings));
        settings.Port = 5432;
        Assert.True(store.Save(settings));
        // loaded：保存loaded值。
        var loaded = new TraySettingsStore(path).Load();
        Assert.Equal(5432, loaded.Port);
        Assert.Equal(settings.RecordingRoot, loaded.RecordingRoot);
    }

    [Fact]
    public void RealtimeAndSchedulerModesAndHealthUrlsFollowDeploymentConfiguration()
    {
        Directory.CreateDirectory(_directory);
        var settings = TraySettings.CreateDefault();
        settings.InstallDir = _directory;
        settings.DataDir = Path.Combine(_directory, "data");

        Assert.False(settings.UsesRemoteRealtimeHost);
        Assert.False(settings.UsesRemoteSchedulerHost);

        File.WriteAllText(Path.Combine(_directory, "appsettings.Production.json"), """
            { "RealtimeHost": { "Mode": "Remote" }, "SchedulerHost": { "Mode": "Remote" },
              "MediaHost": { "Mode": "InProcess" }, "ControllerGateway": { "Mode": "InProcess" } }
            """);
        Directory.CreateDirectory(settings.RealtimeHostDirectory);
        File.WriteAllText(Path.Combine(settings.RealtimeHostDirectory, "appsettings.Production.json"), """
            { "RealtimeHost": { "ListenUrl": "http://127.0.0.1:6101/" } }
            """);
        Directory.CreateDirectory(settings.SchedulerHostDirectory);
        File.WriteAllText(Path.Combine(settings.SchedulerHostDirectory, "appsettings.Production.json"), """
            { "SchedulerHost": { "ListenUrl": "http://127.0.0.1:6102/" } }
            """);

        Assert.True(settings.UsesRemoteRealtimeHost);
        Assert.True(settings.UsesRemoteSchedulerHost);
        Assert.Equal("http://127.0.0.1:6101/health/live", settings.RealtimeHostHealthUrl);
        Assert.Equal("http://127.0.0.1:6102/health/live", settings.SchedulerHostHealthUrl);

        Directory.CreateDirectory(settings.DataDir);
        File.WriteAllText(settings.ApiDllPath, "");
        File.WriteAllText(settings.DatabasePath, "");
        Assert.Contains(settings.RealtimeHostDllPath, PlatformStartupValidator.ValidateForStart(settings));
        File.WriteAllText(settings.RealtimeHostDllPath, "");
        Assert.Contains(settings.SchedulerHostDllPath, PlatformStartupValidator.ValidateForStart(settings));
        File.WriteAllText(settings.SchedulerHostDllPath, "");
        Assert.Null(PlatformStartupValidator.ValidateForStart(settings));
    }

    /// <summary>执行Legacy Admin User Setting Is Ignored And Not Saved的具体处理。</summary>
    [Fact]
    public void LegacyAdminUserSettingIsIgnoredAndNotSaved()
    {
        Directory.CreateDirectory(_directory);
        // path：文件或资源的完整路径。
        var path = Path.Combine(_directory, "RoomControl.Tray.json");
        File.WriteAllText(path, """
            {
              "installDir": "C:\\RoomControl\\Program",
              "dataDir": "C:\\RoomControl\\Data",
              "adminUser": "legacy-admin"
            }
            """);

        // store：保存store值。
        var store = new TraySettingsStore(path);
        // settings：当前加载或待保存的设置。
        var settings = store.Load();

        Assert.True(store.Save(settings));
        Assert.DoesNotContain("adminUser", File.ReadAllText(path), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>保存Failure Does Not Redirect To Another Directory。</summary>
    [Fact]
    public void SaveFailureDoesNotRedirectToAnotherDirectory()
    {
        Directory.CreateDirectory(_directory);
        // parentFile：保存parent File值。
        var parentFile = Path.Combine(_directory, "not-a-directory");
        File.WriteAllText(parentFile, "existing");
        // path：文件或资源的完整路径。
        var path = Path.Combine(parentFile, "RoomControl.Tray.json");
        // store：保存store值。
        var store = new TraySettingsStore(path);

        Assert.False(store.Save(TraySettings.CreateDefault()));
        Assert.Equal(path, store.ConfigPath);
        Assert.Equal("existing", File.ReadAllText(parentFile));
    }

    /// <summary>保存s Existing File When Directory Does Not Allow New Files。</summary>
    [Fact]
    public void SavesExistingFileWhenDirectoryDoesNotAllowNewFiles()
    {
        if (!OperatingSystem.IsWindows()) return;

        Directory.CreateDirectory(_directory);
        // path：文件或资源的完整路径。
        var path = Path.Combine(_directory, "RoomControl.Tray.json");
        // store：保存store值。
        var store = new TraySettingsStore(path);
        // settings：当前加载或待保存的设置。
        var settings = TraySettings.CreateDefault();
        settings.InstallDir = _directory;
        settings.DataDir = Path.Combine(_directory, "data");
        Assert.True(store.Save(settings));

        // directory：新创建的 本次使用的目录。
        var directory = new DirectoryInfo(_directory);
        // originalAcl：保存original Acl值。
        var originalAcl = directory.GetAccessControl();
        // restrictedAcl：保存restricted Acl值。
        var restrictedAcl = directory.GetAccessControl();
        // identity：保存identity值。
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

    /// <summary>释放Dispose。</summary>
    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }
}
