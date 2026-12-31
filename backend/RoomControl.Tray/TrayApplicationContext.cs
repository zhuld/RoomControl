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
    /// <summary>托盘应用主控制器：加载配置、创建托盘图标与定时刷新、处理菜单操作、设置迁移及命名管道命令。</summary>
    /// <remarks>除后台任务中的 <see cref="PlatformController"/> 调用外，界面状态字段（<_lastStatus>、<_operationRunning> 等）均在 WPF Dispatcher 线程上访问。</remarks>
    internal sealed class TrayApplicationContext : IDisposable
    {
        /// <summary>托盘配置持久化存储。</summary>
        private readonly TraySettingsStore _store;
        /// <summary>平台进程、独立宿主和健康检查控制器。</summary>
        private readonly PlatformController _controller;
        /// <summary>承载托盘图标和右键菜单的宿主窗口。</summary>
        private readonly TrayHost _host;
        /// <summary>每 5 秒触发一次状态刷新的 UI 定时器。</summary>
        private readonly DispatcherTimer _timer;
        /// <summary>接收新实例激活或设置页模块控制命令的命名管道服务端。</summary>
        private readonly ActivationServer _activationServer;
        /// <summary>创建上下文时的 WPF Dispatcher，用于把后台结果切回 UI 线程。</summary>
        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

        /// <summary>当前生效的托盘配置，保存设置或迁移完成后更新。</summary>
        private TraySettings _settings;
        /// <summary>最近一次已知平台状态，用于决定菜单启用项和退出前确认。</summary>
        private PlatformStatus _lastStatus = new PlatformStatus { State = PlatformState.Stopped };
        /// <summary>是否有启动/停止/迁移或模块控制操作正在进行，防止并发操作。</summary>
        private bool _operationRunning;
        /// <summary>是否已有一次后台状态查询在途，避免定时器重叠触发。</summary>
        private bool _refreshingStatus;
        /// <summary>设置窗口是否已打开，避免重复弹窗。</summary>
        private bool _settingsOpen;
        /// <summary>上下文是否已释放，释放后忽略延迟回调与管道命令。</summary>
        private bool _disposed;

        /// <summary>初始化托盘：加载配置、创建图标与管道服务、同步自启动并按启动参数决定是否启动平台或打开设置。</summary>
        /// <param name="options">命令行解析结果（<c>--autostart</c>/<c>--start</c>/<c>--settings</c>/<c>--config</c>）。</param>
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

            // 命令处理器模式下同时兼容旧版 show-settings 激活与设置页发来的 module 控制命令。
            _activationServer = new ActivationServer(HandlePipeCommand);
            _activationServer.Start();

            SyncAutoStart();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(5000) };
            _timer.Tick += OnTimerTick;
            _timer.Start();

            RefreshStatusAsync();

            // 注册表自启动（--autostart）不阻止 startPlatformOnTrayLaunch；--start 可强制尝试启动。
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

        /// <summary>停止定时器、关闭管道与托盘窗口并释放控制器及图标缓存。</summary>
        /// <remarks>幂等；释放后 <see cref="BeginInvoke"/> 会丢弃尚未执行的界面回调。</remarks>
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

        /// <summary>安全地将操作投递到 WPF Dispatcher 线程；上下文已释放或 Dispatcher 正在关闭时忽略。</summary>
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

        /// <summary>定时器回调：触发一次平台状态刷新。</summary>
        private void OnTimerTick(object? sender, EventArgs e)
        {
            RefreshStatusAsync();
        }

        /// <summary>在后台线程查询平台状态并切回 UI 线程更新图标与菜单；查询失败时标记为错误状态。</summary>
        /// <remarks>通过 <see cref="_refreshingStatus"/> 保证同一时间只有一次在途查询，避免慢速健康检查堆积。</remarks>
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

        /// <summary>在 UI 线程应用最新平台状态：更新托盘图标、悬停提示、菜单启用项和状态详情。</summary>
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

        /// <summary>将平台状态枚举转换为菜单中显示的中文状态文本；运行中附带 PID。</summary>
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

        /// <summary>生成状态菜单下的附加详情：运行中显示管理地址，异常显示日志提示，未配置显示操作引导。</summary>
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

        /// <summary>根据最近状态与操作锁刷新托盘菜单项可用性。</summary>
        private void UpdateMenuItemState()
        {
            var running = _lastStatus.IsRunning;
            _host.UpdateMenuState(running, _operationRunning, _settings.AutoStartWithWindows);
        }

        /// <summary>菜单“打开管理界面”：用默认浏览器打开本机管理地址。</summary>
        public void OnOpenClicked() => _controller.OpenBrowser();

        /// <summary>菜单“启动平台”：手动启动并显示结果通知。</summary>
        public void OnStartClicked() => StartPlatform(false);

        /// <summary>菜单“停止平台”：在后台停止 API、CIP 网关和独立媒体服务。</summary>
        public void OnStopClicked() => RunOperation("正在停止平台...", PlatformState.Stopped, _controller.Stop, false);

        /// <summary>菜单“重启平台”：后台先停止再启动全部组件。</summary>
        public void OnRestartClicked() => RunOperation("正在重启平台...", PlatformState.Starting, _controller.Restart, false);

        /// <summary>菜单“设置”：打开设置对话框。</summary>
        public void OnSettingsClicked() => ShowSettings();

        /// <summary>菜单“打开日志目录”：在资源管理器中打开数据目录下的 logs。</summary>
        public void OnLogsClicked() => _controller.OpenLogs();

        /// <summary>菜单“退出（停止平台）”：确认后停止平台并退出托盘。</summary>
        public void OnExitClicked() => ExitApplication();

        /// <summary>启动平台；<paramref name="silent"/> 为 true 时使用托盘气泡而非模态对话框提示结果。</summary>
        private void StartPlatform(bool silent)
        {
            RunOperation("正在启动平台...", PlatformState.Starting, _controller.Start, silent);
        }

        /// <summary>在后台线程执行平台操作，并在 UI 线程恢复菜单、提示结果并刷新状态。</summary>
        /// <remarks>执行期间置 <see cref="_operationRunning"/> 防止重复进入；静默模式（启动时自动启动）用气泡提示失败和成功，否则用模态警告框。</remarks>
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

        /// <summary>打开设置窗口，并按用户保存结果执行存储迁移、重启平台或应用新配置。</summary>
        /// <remarks>数据目录或录像目录变化时进入迁移流程；仅安装目录/监听设置变化且平台运行时询问是否立即重启。新配置先应用到控制器，再持久化到配置文件。</remarks>
        private async void ShowSettings()
        {
            if (_disposed || _operationRunning || _settingsOpen) return;

            _settingsOpen = true;
            try
            {
                // 打开前补查一次运行状态，避免定时刷新延迟导致误判平台已停止而跳过重启确认。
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

                // 仅当旧配置确实关联已有数据目录/数据库时才迁移，首次配置安装目录不会触发。
                var migrateStorage = !string.IsNullOrWhiteSpace(before.DataDir)
                    && (before.IsConfigured || File.Exists(before.DatabasePath))
                    && StorageMigration.IsRequired(before, window.Settings);
                if (migrateStorage)
                {
                    await MigrateStorageAsync(before, window.Settings);
                    return;
                }

                // 除自启动偏好外，安装目录、数据目录、录像目录或监听设置变化都需要重启平台才生效。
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

                // 先用旧配置停止平台，再更新内存配置，确保进程按旧路径被正确终止。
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

                // 自启动设置变化或注册表项缺失时同步写入；开机启动项指向安装目录中的托盘 exe。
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

        /// <summary>在后台执行存储迁移的完整生命周期：停平台、校验、准备、保存配置、清理旧文件并重新启动平台。</summary>
        /// <param name="before">迁移前配置。</param>
        /// <param name="after">设置窗口确认的新配置。</param>
        /// <remarks>服务部署拒绝由托盘迁移；任一准备阶段异常都会回滚并保持旧配置。迁移成功后更新内存配置与控制器并尝试启动平台。</remarks>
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
                    // 停止后再次确认 API 与两个独立宿主均已退出，防止数据库仍被占用时开始复制。
                    _controller.VerifyStoppedForMigration();
                    migration.Prepare(before, after);
                    // 配置文件在新目录数据就绪后才落盘；失败时由下面的 Rollback 清理已写入内容，旧配置保持有效。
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

        /// <summary>退出托盘前按需确认并同步停止平台，然后关闭定时器、管道服务和 WPF 应用。</summary>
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
                    // 退出流程同步等待停止完成，确保托盘进程退出后平台不会残留。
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

        /// <summary>已有实例通过命名管道唤醒本实例时，在 UI 线程打开设置窗口。</summary>
        private void OnActivated()
        {
            BeginInvoke(ShowSettings);
        }

        /// <summary>处理托盘命名管道命令：<c>show-settings</c> 激活设置窗口，或 <c>module &lt;api|media|controller-gateway&gt; &lt;start|stop|restart&gt;</c> 控制单个模块。</summary>
        /// <returns>需要写回的响应文本（<c>ok:</c>/<c>error:</c>/<c>busy:</c> 前缀）；旧版 <c>show-settings</c> 返回 <c>null</c> 不写回以兼容只写客户端。</returns>
        /// <remarks>命令处理在管道监听线程上执行；占用操作锁与 UI 状态更新通过 Dispatcher 同步完成，实际启停在后台/当前线程执行。</remarks>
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
                // 先回复 API 再执行停止，避免调用方进程被终止时请求无响应；延迟 600ms 留出响应写回时间。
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

        /// <summary>按模块标识（api/media/controller-gateway）与操作名（start/stop/restart）映射到对应的控制器方法。</summary>
        /// <returns>匹配的操作委托；模块或操作不受支持时返回 <c>null</c>。</returns>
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

        /// <summary>执行模块控制操作、记录结果日志并在结束时释放托盘忙碌状态。</summary>
        /// <remarks>异常会转换为失败结果返回给命名管道调用方，保证操作锁一定被释放。</remarks>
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

        /// <summary>在 UI 线程上尝试占用操作标记并刷新菜单；已有操作进行中、已释放或调度失败时返回 <c>false</c>。</summary>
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

        /// <summary>在 UI 线程释放操作标记、恢复菜单并触发一次状态刷新。</summary>
        private void EndExternalOperation()
        {
            BeginInvoke(() =>
            {
                _operationRunning = false;
                UpdateMenuItemState();
                RefreshStatusAsync();
            });
        }

        /// <summary>显示托盘气泡通知；已释放或显示失败时忽略（仅记录警告）。</summary>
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

        /// <summary>以警告图标显示模态消息框。</summary>
        private static void ShowWarning(string message) =>
            System.Windows.MessageBox.Show(
                message,
                TrayConstants.TrayDisplayName,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

        /// <summary>以错误图标显示模态消息框。</summary>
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

        /// <summary>把自启动开关写入当前用户注册表；失败时弹出警告并返回 <c>false</c>。</summary>
        private bool ApplyAutoStart(bool enabled)
        {
            if (AutoStartManager.SetEnabled(enabled, GetPreferredTrayPath())) return true;

            ShowWarning("无法更新开机自动启动设置，请检查当前用户的注册表权限。");
            return false;
        }

        /// <summary>启动时使注册表自启动项与配置保持一致：启用时刷新为当前托盘路径，禁用时删除残留项。</summary>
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

        /// <summary>优先返回安装目录中的 <c>RoomControl.Tray.exe</c> 作为自启动入口；不存在时退回当前进程路径。</summary>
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