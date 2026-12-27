using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Hardcodet.Wpf.TaskbarNotification;

namespace RoomControl.Tray
{
    /// <summary>表示Tray Application Context相关的数据和职责。</summary>
    internal sealed class TrayApplicationContext : IDisposable
    {
        /// <summary>保存所属实例的store状态。</summary>
        private readonly TraySettingsStore _store;
        /// <summary>保存所属实例的controller状态。</summary>
        private readonly PlatformController _controller;
        /// <summary>保存所属实例的host状态。</summary>
        private readonly TrayHost _host;
        /// <summary>保存所属实例的timer状态。</summary>
        private readonly DispatcherTimer _timer;
        /// <summary>保存所属实例的activation Server状态。</summary>
        private readonly ActivationServer _activationServer;
        /// <summary>保存所属实例的dispatcher状态。</summary>
        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

        /// <summary>保存所属实例的settings状态。</summary>
        private TraySettings _settings;
        /// <summary>保存所属实例的last Status状态。</summary>
        private PlatformStatus _lastStatus = new PlatformStatus { State = PlatformState.Stopped };
        /// <summary>保存所属实例的operation Running状态。</summary>
        private bool _operationRunning;
        /// <summary>保存所属实例的refreshing Status状态。</summary>
        private bool _refreshingStatus;
        /// <summary>保存所属实例的settings Open状态。</summary>
        private bool _settingsOpen;
        /// <summary>保存所属实例的disposed状态。</summary>
        private bool _disposed;

        /// <summary>执行Tray Application Context的具体处理。</summary>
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

            _activationServer = new ActivationServer(HandlePipeCommand);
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

        /// <summary>释放Dispose。</summary>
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

        /// <summary>执行Begin Invoke的具体处理。</summary>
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
            // ex：当前捕获并用于诊断的异常对象。
            catch (Exception ex)
            {
                TrayLog.Warn("无法调度托盘界面操作：" + ex.Message);
            }
        }

        /// <summary>处理On Timer Tick事件并执行相应副作用。</summary>
        private void OnTimerTick(object? sender, EventArgs e)
        {
            RefreshStatusAsync();
        }

        /// <summary>执行刷新Status处理。</summary>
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

        /// <summary>应用Status并更新当前状态。</summary>
        private void ApplyStatus(PlatformStatus status)
        {
            if (_disposed) return;

            _lastStatus = status;
            // display：保存display值。
            var display = GetStatusDisplay(status);
            _host.SetIconSource(TrayIconFactory.Get(status.State));
            _host.SetTooltipText("RoomControl - " + display + "\nMediaMTX：" + status.MediaMtxStatus);
            UpdateMenuItemState();

            // detail：保存detail值。
            var detail = GetDetailDisplay(status);
            _host.UpdateStatusText("状态：" + display, status.MediaMtxStatus, string.IsNullOrEmpty(detail) ? null : detail);
        }

        /// <summary>获取Status Display。</summary>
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

        /// <summary>获取Detail Display。</summary>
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

        /// <summary>更新Menu Item State。</summary>
        private void UpdateMenuItemState()
        {
            // running：保存running值。
            var running = _lastStatus.IsRunning;
            _host.UpdateMenuState(running, _operationRunning, _settings.AutoStartWithWindows);
        }

        /// <summary>处理On Open Clicked事件并执行相应副作用。</summary>
        public void OnOpenClicked() => _controller.OpenBrowser();

        /// <summary>处理On Start Clicked事件并执行相应副作用。</summary>
        public void OnStartClicked() => StartPlatform(false);

        /// <summary>处理On Stop Clicked事件并执行相应副作用。</summary>
        public void OnStopClicked() => RunOperation("正在停止平台...", PlatformState.Stopped, _controller.Stop, false);

        /// <summary>处理On Restart Clicked事件并执行相应副作用。</summary>
        public void OnRestartClicked() => RunOperation("正在重启平台...", PlatformState.Starting, _controller.Restart, false);

        /// <summary>处理On Settings Clicked事件并执行相应副作用。</summary>
        public void OnSettingsClicked() => ShowSettings();

        /// <summary>处理On Logs Clicked事件并执行相应副作用。</summary>
        public void OnLogsClicked() => _controller.OpenLogs();

        /// <summary>处理On Exit Clicked事件并执行相应副作用。</summary>
        public void OnExitClicked() => ExitApplication();

        /// <summary>执行启动Platform处理。</summary>
        private void StartPlatform(bool silent)
        {
            RunOperation("正在启动平台...", PlatformState.Starting, _controller.Start, silent);
        }

        /// <summary>在托盘界面调度器上执行指定操作。</summary>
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

        /// <summary>打开设置窗口。</summary>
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
                        // currentStatus：current Status状态值。
                        var currentStatus = _controller.GetStatus();
                        if (currentStatus.IsRunning)
                        {
                            _lastStatus = currentStatus;
                        }
                    }
                    // ex：当前捕获并用于诊断的异常对象。
                    catch (Exception ex)
                    {
                        TrayLog.Warn("打开设置前刷新平台状态失败：" + ex.Message);
                    }
                }

                // before：保存before值。
                var before = _settings.Clone();
                // window：保存window值。
                var window = new SettingsWindow(_settings.Clone(), _store.ConfigPath);
                if (window.ShowDialog() != true) return;

                // migrateStorage：保存migrate Storage值。
                var migrateStorage = !string.IsNullOrWhiteSpace(before.DataDir)
                    && (before.IsConfigured || File.Exists(before.DatabasePath))
                    && StorageMigration.IsRequired(before, window.Settings);
                if (migrateStorage)
                {
                    await MigrateStorageAsync(before, window.Settings);
                    return;
                }

                // changedForRunningProcess：保存changed For Running Process值。
                var changedForRunningProcess = _lastStatus.IsRunning
                    && (!string.Equals(before.InstallDir, window.Settings.InstallDir, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(before.DataDir, window.Settings.DataDir, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(before.RecordingRoot, window.Settings.RecordingRoot, StringComparison.OrdinalIgnoreCase)
                        || before.Port != window.Settings.Port
                        || !string.Equals(before.ListenHost, window.Settings.ListenHost, StringComparison.OrdinalIgnoreCase));

                // restart：保存布尔控制状态。
                var restart = false;
                if (changedForRunningProcess)
                {
                    restart = ConfirmQuestion(
                        "安装目录、数据目录、录像目录或监听设置已更改，需要重启平台才能生效。\n\n是否立即重启平台？选择“否”将停止平台，新配置在下次启动时生效。");
                }

                if (changedForRunningProcess && _lastStatus.IsRunning)
                {
                    // stopResult：保存操作结果。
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
            // ex：当前捕获并用于诊断的异常对象。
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

        /// <summary>执行存储迁移并返回迁移是否改变数据。</summary>
        private async Task MigrateStorageAsync(TraySettings before, TraySettings after)
        {
            _operationRunning = true;
            UpdateMenuItemState();
            // migration：保存migration值。
            var migration = new StorageMigration();
            try
            {
                await Task.Run(() =>
                {
                    if (_controller.IsServiceInstalled())
                        throw new InvalidOperationException("当前安装由 Windows 服务管理，请使用部署工具修改数据和录像目录。");
                    // result：本次操作产生的结果。
                    var result = _controller.Stop();
                    if (!result.Success) throw new InvalidOperationException(result.Message);
                    _controller.VerifyStoppedForMigration();
                    migration.Prepare(before, after);
                    if (!_store.Save(after))
                        throw new IOException("无法保存新配置：" + _store.ConfigPath);
                });
            }
            // ex：当前捕获并用于诊断的异常对象。
            catch (Exception ex)
            {
                TrayLog.Error("迁移数据失败。", ex);
                try
                {
                    await Task.Run(() => migration.Rollback());
                }
                // rollbackError：当前捕获并用于诊断的异常对象。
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
            // ex：当前捕获并用于诊断的异常对象。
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
            // ex：当前捕获并用于诊断的异常对象。
            catch (Exception ex)
            {
                TrayLog.Error("更新开机自动启动失败。", ex);
                ShowWarning("数据已迁移，但无法更新开机自动启动设置：" + ex.Message);
            }
            _operationRunning = false;
            StartPlatform(false);
        }

        /// <summary>停止托盘及平台组件并退出应用。</summary>
        private void ExitApplication()
        {
            if (_operationRunning || _disposed) return;

            // status：本次操作的状态码或状态值。
            var status = _lastStatus;
            if (_settings.IsConfigured)
            {
                try
                {
                    status = _controller.GetStatus();
                }
                // ex：当前捕获并用于诊断的异常对象。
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
                    // result：保存异步任务及其后续完成结果。
                    var result = Task.Run(() => _controller.Stop()).GetAwaiter().GetResult();
                    if (!result.Success)
                    {
                        ShowWarning(result.Message);
                        _operationRunning = false;
                        return;
                    }
                }
                // ex：当前捕获并用于诊断的异常对象。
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

        /// <summary>处理On Activated事件并执行相应副作用。</summary>
        private void OnActivated()
        {
            BeginInvoke(ShowSettings);
        }

        /// <summary>处理托盘命名管道命令：显示设置或控制单个服务模块。</summary>
        private string? HandlePipeCommand(string command)
        {
            if (string.Equals(command, "show-settings", StringComparison.OrdinalIgnoreCase))
            {
                BeginInvoke(ShowSettings);
                return null;
            }

            if (!command.StartsWith("module ", StringComparison.OrdinalIgnoreCase))
            {
                return "error:未知的托盘命令。";
            }

            // parts：module、模块标识与操作名。
            var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3)
            {
                return "error:托盘命令格式无效。";
            }

            var module = parts[1].ToLowerInvariant();
            var action = parts[2].ToLowerInvariant();
            var operation = ResolveModuleOperation(module, action);
            if (operation == null)
            {
                return "error:不支持的模块或操作。";
            }

            if (!TryBeginExternalOperation())
            {
                return "busy:托盘正在执行其他操作，请稍后再试。";
            }

            if (module == "api" && (action == "stop" || action == "restart"))
            {
                // 先回复 API 再执行停止，避免调用方进程被终止时请求无响应。
                Task.Run(() =>
                {
                    Thread.Sleep(600);
                    RunExternalOperation(operation);
                });
                return "ok:" + (action == "restart" ? "API 服务正在重启。" : "API 服务正在停止。");
            }

            var result = RunExternalOperation(operation);
            return result.Success ? "ok:" + result.Message : "error:" + result.Message;
        }

        /// <summary>按模块与操作名查找托盘控制方法。</summary>
        private Func<PlatformOperationResult>? ResolveModuleOperation(string module, string action) =>
            (module, action) switch
            {
                ("api", "start") => _controller.StartApi,
                ("api", "stop") => _controller.StopApi,
                ("api", "restart") => _controller.RestartApi,
                ("media", "start") => _controller.StartMediaHost,
                ("media", "stop") => _controller.StopMediaHost,
                ("media", "restart") => _controller.RestartMediaHost,
                ("controller-gateway", "start") => _controller.StartControllerGateway,
                ("controller-gateway", "stop") => _controller.StopControllerGateway,
                ("controller-gateway", "restart") => _controller.RestartControllerGateway,
                _ => null
            };

        /// <summary>执行模块控制操作并结束托盘忙碌状态。</summary>
        private PlatformOperationResult RunExternalOperation(Func<PlatformOperationResult> operation)
        {
            PlatformOperationResult result;
            try
            {
                result = operation();
                if (result.Success)
                {
                    TrayLog.Info(result.Message);
                }
                else
                {
                    TrayLog.Warn(result.Message);
                }
            }
            catch (Exception ex)
            {
                TrayLog.Error("执行模块控制命令失败。", ex);
                result = PlatformOperationResult.Fail(ex.Message);
            }
            finally
            {
                EndExternalOperation();
            }

            return result;
        }

        /// <summary>在托盘界面线程上占用操作互斥标记。</summary>
        private bool TryBeginExternalOperation()
        {
            var started = false;
            try
            {
                _dispatcher.Invoke(() =>
                {
                    if (_operationRunning || _disposed) return;
                    _operationRunning = true;
                    UpdateMenuItemState();
                    started = true;
                });
            }
            catch (Exception ex)
            {
                TrayLog.Warn("无法调度托盘模块操作：" + ex.Message);
            }

            return started;
        }

        /// <summary>释放托盘操作互斥标记并刷新状态。</summary>
        private void EndExternalOperation()
        {
            BeginInvoke(() =>
            {
                _operationRunning = false;
                UpdateMenuItemState();
                RefreshStatusAsync();
            });
        }

        /// <summary>显示托盘气泡通知。</summary>
        private void ShowBalloon(string title, string text, BalloonIcon icon)
        {
            if (_disposed) return;

            try
            {
                _host.ShowBalloon(title, text, icon);
            }
            // ex：当前捕获并用于诊断的异常对象。
            catch (Exception ex)
            {
                TrayLog.Warn("显示托盘通知失败：" + ex.Message);
            }
        }

        /// <summary>显示警告提示。</summary>
        private static void ShowWarning(string message) =>
            System.Windows.MessageBox.Show(
                message,
                TrayConstants.TrayDisplayName,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

        /// <summary>显示错误提示。</summary>
        private static void ShowError(string message) =>
            System.Windows.MessageBox.Show(
                message,
                TrayConstants.TrayDisplayName,
                MessageBoxButton.OK,
                MessageBoxImage.Error);

        /// <summary>显示确认对话框并返回用户选择。</summary>
        private static bool ConfirmQuestion(string message) =>
            System.Windows.MessageBox.Show(
                message,
                TrayConstants.TrayDisplayName,
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) == MessageBoxResult.Yes;

        /// <summary>应用Auto Start并更新当前状态。</summary>
        private bool ApplyAutoStart(bool enabled)
        {
            if (AutoStartManager.SetEnabled(enabled, GetPreferredTrayPath())) return true;

            ShowWarning("无法更新开机自动启动设置，请检查当前用户的注册表权限。");
            return false;
        }

        /// <summary>同步系统开机自启动设置。</summary>
        private void SyncAutoStart()
        {
            try
            {
                // preferredPath：preferred Path文件或目录路径。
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
            // ex：当前捕获并用于诊断的异常对象。
            catch (Exception ex)
            {
                TrayLog.Error("同步开机自启动设置失败。", ex);
            }
        }

        /// <summary>获取Preferred Tray Path。</summary>
        private string GetPreferredTrayPath()
        {
            if (!string.IsNullOrWhiteSpace(_settings.InstallDir))
            {
                // installed：目标功能或组件的当前安装状态。
                var installed = Path.Combine(_settings.InstallDir, TrayConstants.TrayExeFileName);
                if (Path.IsPathRooted(installed) && File.Exists(installed))
                {
                    // installed：目标功能或组件的当前安装状态。
                    return installed;
                }
            }

            return Process.GetCurrentProcess().MainModule?.FileName ?? AppContext.BaseDirectory;
        }
    }
}