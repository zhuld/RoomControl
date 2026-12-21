using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Hardcodet.Wpf.TaskbarNotification;

namespace RoomControl.Tray
{
    internal sealed class TrayApplicationContext : IDisposable
    {
        private readonly TraySettingsStore _store;
        private readonly PlatformController _controller;
        private readonly TrayHost _host;
        private readonly DispatcherTimer _timer;
        private readonly ActivationServer _activationServer;
        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

        private TraySettings _settings;
        private PlatformStatus _lastStatus = new PlatformStatus { State = PlatformState.Stopped };
        private bool _operationRunning;
        private bool _refreshingStatus;
        private bool _settingsOpen;
        private bool _disposed;

        public TrayApplicationContext(TrayLaunchOptions options)
        {
            TrayLog.Initialize();
            TrayLog.Info("托盘启动。参数：" + string.Join(" ", Environment.GetCommandLineArgs()));

            _store = new TraySettingsStore(options.ConfigPath);
            _settings = _store.Load();
            TrayLog.Info("配置文件：" + _store.ConfigPath);

            _controller = new PlatformController(_settings);

            _host = new TrayHost(this);
            _host.Show();

            _activationServer = new ActivationServer(OnActivated);
            _activationServer.Start();

            SyncAutoStart();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(5000) };
            _timer.Tick += OnTimerTick;
            _timer.Start();

            RefreshStatusAsync();

            if (_settings.IsConfigured && (_settings.StartPlatformOnTrayLaunch || options.StartPlatform))
            {
                StartPlatform(true);
            }

            if (options.OpenSettings)
            {
                BeginInvoke(ShowSettings);
            }
            else if (!_settings.IsConfigured && !options.AutoStart)
            {
                ShowBalloon("需要完成设置", "请右键托盘图标，选择“设置”指定 RoomControl 安装目录。", BalloonIcon.Warning);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _timer.Stop();
            _timer.Tick -= OnTimerTick;
            _activationServer.Dispose();
            _host.SetIconSource(null);
            _host.Close();
            _controller.Dispose();
            TrayIconFactory.DisposeAll();
        }

        private void BeginInvoke(Action action)
        {
            if (_disposed) return;

            try
            {
                if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
                {
                    _dispatcher.BeginInvoke(action);
                }
            }
            catch (Exception ex)
            {
                TrayLog.Warn("无法调度托盘界面操作：" + ex.Message);
            }
        }

        private void OnTimerTick(object? sender, EventArgs e)
        {
            RefreshStatusAsync();
        }

        private void RefreshStatusAsync()
        {
            if (_refreshingStatus || _disposed) return;

            _refreshingStatus = true;
            Task.Run(() => _controller.GetStatus())
                .ContinueWith(task =>
                {
                    _refreshingStatus = false;
                    if (task.IsFaulted)
                    {
                        TrayLog.Error("刷新平台状态失败。", task.Exception);
                        BeginInvoke(() => ApplyStatus(new PlatformStatus
                        {
                            State = PlatformState.Error,
                            Message = "无法获取平台状态"
                        }));
                        return;
                    }

                    BeginInvoke(() => ApplyStatus(task.Result));
                });
        }

        private void ApplyStatus(PlatformStatus status)
        {
            if (_disposed) return;

            _lastStatus = status;
            var display = GetStatusDisplay(status);
            _host.SetIconSource(TrayIconFactory.Get(status.State));
            _host.SetTooltipText("RoomControl - " + display + "\nMediaMTX：" + status.MediaMtxStatus);
            UpdateMenuItemState();

            var detail = GetDetailDisplay(status);
            _host.UpdateStatusText("状态：" + display, status.MediaMtxStatus, string.IsNullOrEmpty(detail) ? null : detail);
        }

        private static string GetStatusDisplay(PlatformStatus status)
        {
            switch (status.State)
            {
                case PlatformState.Running:
                    return status.ProcessId > 0 ? "运行中 (PID " + status.ProcessId + ")" : "运行中";
                case PlatformState.Unhealthy:
                    return "运行异常";
                case PlatformState.Starting:
                    return "启动中...";
                case PlatformState.NotConfigured:
                    return "未配置";
                case PlatformState.Error:
                    return "状态未知";
                default:
                    return "已停止";
            }
        }

        private string GetDetailDisplay(PlatformStatus status)
        {
            switch (status.State)
            {
                case PlatformState.Running:
                    return _settings.BrowserUrl;
                case PlatformState.Unhealthy:
                    return "健康检查未通过，请查看日志";
                case PlatformState.NotConfigured:
                    return "请右键选择“设置”指定安装目录";
                case PlatformState.Error:
                    return status.Message;
                default:
                    return string.Empty;
            }
        }

        private void UpdateMenuItemState()
        {
            var running = _lastStatus.IsRunning;
            _host.UpdateMenuState(running, _operationRunning, _settings.AutoStartWithWindows);
        }

        public void OnOpenClicked() => _controller.OpenBrowser();

        public void OnStartClicked() => StartPlatform(false);

        public void OnStopClicked() => RunOperation("正在停止平台...", PlatformState.Stopped, _controller.Stop, false);

        public void OnRestartClicked() => RunOperation("正在重启平台...", PlatformState.Starting, _controller.Restart, false);

        public void OnSettingsClicked() => ShowSettings();

        public void OnLogsClicked() => _controller.OpenLogs();

        public void OnExitClicked() => ExitApplication();

        private void StartPlatform(bool silent)
        {
            RunOperation("正在启动平台...", PlatformState.Starting, _controller.Start, silent);
        }

        private void RunOperation(string progressText, PlatformState progressState, Func<PlatformOperationResult> operation, bool silent)
        {
            if (_operationRunning || _disposed) return;

            _operationRunning = true;
            ApplyStatus(new PlatformStatus
            {
                State = progressState,
                Message = progressText
            });

            Task.Run(operation)
                .ContinueWith(task =>
                {
                    BeginInvoke(() =>
                    {
                        _operationRunning = false;
                        if (task.IsFaulted)
                        {
                            TrayLog.Error("托盘操作失败。", task.Exception);
                            if (!silent)
                            {
                                ShowError("操作失败：" + (task.Exception == null ? "未知错误" : task.Exception.GetBaseException().Message));
                            }
                        }
                        else if (!task.Result.Success)
                        {
                            TrayLog.Warn(task.Result.Message);
                            if (silent)
                            {
                                ShowBalloon("RoomControl", task.Result.Message, BalloonIcon.Warning);
                            }
                            else
                            {
                                ShowWarning(task.Result.Message);
                            }
                        }
                        else if (!silent)
                        {
                            ShowBalloon("RoomControl", task.Result.Message, BalloonIcon.Info);
                        }

                        RefreshStatusAsync();
                    });
                });
        }

        private async void ShowSettings()
        {
            if (_disposed || _operationRunning || _settingsOpen) return;

            _settingsOpen = true;
            try
            {
                if (_settings.IsConfigured && !_lastStatus.IsRunning)
                {
                    try
                    {
                        var currentStatus = _controller.GetStatus();
                        if (currentStatus.IsRunning)
                        {
                            _lastStatus = currentStatus;
                        }
                    }
                    catch (Exception ex)
                    {
                        TrayLog.Warn("打开设置前刷新平台状态失败：" + ex.Message);
                    }
                }

                var before = _settings.Clone();
                var window = new SettingsWindow(_settings.Clone(), _store.ConfigPath);
                if (window.ShowDialog() != true) return;

                var migrateStorage = !string.IsNullOrWhiteSpace(before.DataDir)
                    && (before.IsConfigured || File.Exists(before.DatabasePath))
                    && StorageMigration.IsRequired(before, window.Settings);
                if (migrateStorage)
                {
                    await MigrateStorageAsync(before, window.Settings);
                    return;
                }

                var changedForRunningProcess = _lastStatus.IsRunning
                    && (!string.Equals(before.InstallDir, window.Settings.InstallDir, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(before.DataDir, window.Settings.DataDir, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(before.RecordingRoot, window.Settings.RecordingRoot, StringComparison.OrdinalIgnoreCase)
                        || before.Port != window.Settings.Port
                        || !string.Equals(before.ListenHost, window.Settings.ListenHost, StringComparison.OrdinalIgnoreCase));

                var restart = false;
                if (changedForRunningProcess)
                {
                    restart = ConfirmQuestion(
                        "安装目录、数据目录、录像目录或监听设置已更改，需要重启平台才能生效。\n\n是否立即重启平台？选择“否”将停止平台，新配置在下次启动时生效。");
                }

                if (changedForRunningProcess && _lastStatus.IsRunning)
                {
                    var stopResult = _controller.Stop();
                    if (!stopResult.Success)
                    {
                        ShowWarning(stopResult.Message);
                        return;
                    }
                }

                _settings = window.Settings;
                _controller.UpdateSettings(_settings);
                if (!_store.Save(_settings))
                {
                    ShowWarning("配置已应用到当前会话，但无法保存到配置文件：" + _store.ConfigPath);
                }

                if (_settings.AutoStartWithWindows != before.AutoStartWithWindows
                    || (_settings.AutoStartWithWindows && !AutoStartManager.IsEnabled()))
                {
                    ApplyAutoStart(_settings.AutoStartWithWindows);
                }

                if (restart)
                {
                    StartPlatform(false);
                }
                else
                {
                    UpdateMenuItemState();
                    RefreshStatusAsync();
                }
            }
            catch (Exception ex)
            {
                TrayLog.Error("处理托盘设置失败。", ex);
                ShowError("处理设置失败：" + ex.Message);
            }
            finally
            {
                _settingsOpen = false;
            }
        }

        private async Task MigrateStorageAsync(TraySettings before, TraySettings after)
        {
            _operationRunning = true;
            UpdateMenuItemState();
            var migration = new StorageMigration();
            try
            {
                await Task.Run(() =>
                {
                    if (_controller.IsServiceInstalled())
                        throw new InvalidOperationException("当前安装由 Windows 服务管理，请使用部署工具修改数据和录像目录。");
                    var result = _controller.Stop();
                    if (!result.Success) throw new InvalidOperationException(result.Message);
                    _controller.VerifyStoppedForMigration();
                    migration.Prepare(before, after);
                    if (!_store.Save(after))
                        throw new IOException("无法保存新配置：" + _store.ConfigPath);
                });
            }
            catch (Exception ex)
            {
                TrayLog.Error("迁移数据失败。", ex);
                try
                {
                    await Task.Run(() => migration.Rollback());
                }
                catch (Exception rollbackError)
                {
                    TrayLog.Error("迁移回滚失败。", rollbackError);
                    ShowError("迁移失败，回滚也失败；请勿启动平台并检查原目录和目标目录：" + rollbackError.Message);
                    _operationRunning = false;
                    RefreshStatusAsync();
                    return;
                }
                ShowError("迁移失败，未应用新配置；请检查平台状态：" + ex.Message);
                _operationRunning = false;
                RefreshStatusAsync();
                return;
            }

            _settings = after;
            _controller.UpdateSettings(after);
            try
            {
                await Task.Run(() => migration.Complete(before, after));
            }
            catch (Exception ex)
            {
                TrayLog.Error("清理迁移后的原文件失败。", ex);
                ShowWarning("数据已迁移，但部分原文件未能删除，请检查原目录：" + ex.Message);
            }
            try
            {
                if (after.AutoStartWithWindows != before.AutoStartWithWindows
                    || (after.AutoStartWithWindows && !AutoStartManager.IsEnabled()))
                    ApplyAutoStart(after.AutoStartWithWindows);
            }
            catch (Exception ex)
            {
                TrayLog.Error("更新开机自动启动失败。", ex);
                ShowWarning("数据已迁移，但无法更新开机自动启动设置：" + ex.Message);
            }
            _operationRunning = false;
            StartPlatform(false);
        }

        private void ExitApplication()
        {
            if (_operationRunning || _disposed) return;

            var status = _lastStatus;
            if (_settings.IsConfigured)
            {
                try
                {
                    status = _controller.GetStatus();
                }
                catch (Exception ex)
                {
                    TrayLog.Warn("退出前刷新平台状态失败：" + ex.Message);
                }
            }

            if (status.IsRunning)
            {
                if (!ConfirmQuestion("退出托盘程序会同时停止 RoomControl 平台，是否继续？")) return;

                _operationRunning = true;
                try
                {
                    var result = Task.Run(() => _controller.Stop()).GetAwaiter().GetResult();
                    if (!result.Success)
                    {
                        ShowWarning(result.Message);
                        _operationRunning = false;
                        return;
                    }
                }
                catch (Exception ex)
                {
                    TrayLog.Error("退出时停止平台失败。", ex);
                    ShowWarning("退出时停止平台失败：" + ex.Message);
                    _operationRunning = false;
                    return;
                }

                _operationRunning = false;
            }

            _timer.Stop();
            _activationServer.Dispose();
            Application.Current.Shutdown();
        }

        private void OnActivated()
        {
            BeginInvoke(ShowSettings);
        }

        private void ShowBalloon(string title, string text, BalloonIcon icon)
        {
            if (_disposed) return;

            try
            {
                _host.ShowBalloon(title, text, icon);
            }
            catch (Exception ex)
            {
                TrayLog.Warn("显示托盘通知失败：" + ex.Message);
            }
        }

        private static void ShowWarning(string message) =>
            System.Windows.MessageBox.Show(
                message,
                TrayConstants.TrayDisplayName,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

        private static void ShowError(string message) =>
            System.Windows.MessageBox.Show(
                message,
                TrayConstants.TrayDisplayName,
                MessageBoxButton.OK,
                MessageBoxImage.Error);

        private static bool ConfirmQuestion(string message) =>
            System.Windows.MessageBox.Show(
                message,
                TrayConstants.TrayDisplayName,
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) == MessageBoxResult.Yes;

        private bool ApplyAutoStart(bool enabled)
        {
            if (AutoStartManager.SetEnabled(enabled, GetPreferredTrayPath())) return true;

            ShowWarning("无法更新开机自动启动设置，请检查当前用户的注册表权限。");
            return false;
        }

        private void SyncAutoStart()
        {
            try
            {
                var preferredPath = GetPreferredTrayPath();
                if (_settings.AutoStartWithWindows)
                {
                    if (!AutoStartManager.SetEnabled(true, preferredPath))
                    {
                        TrayLog.Warn("无法写入开机自启动注册表项。");
                    }
                }
                else if (AutoStartManager.IsEnabled())
                {
                    AutoStartManager.SetEnabled(false);
                }
            }
            catch (Exception ex)
            {
                TrayLog.Error("同步开机自启动设置失败。", ex);
            }
        }

        private string GetPreferredTrayPath()
        {
            if (!string.IsNullOrWhiteSpace(_settings.InstallDir))
            {
                var installed = Path.Combine(_settings.InstallDir, TrayConstants.TrayExeFileName);
                if (Path.IsPathRooted(installed) && File.Exists(installed))
                {
                    return installed;
                }
            }

            return Process.GetCurrentProcess().MainModule?.FileName ?? AppContext.BaseDirectory;
        }
    }
}