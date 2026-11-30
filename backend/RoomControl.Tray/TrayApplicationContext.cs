using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RoomControl.Tray
{
    internal sealed class TrayApplicationContext : ApplicationContext
    {
        private readonly TraySettingsStore _store;
        private readonly PlatformController _controller;
        private readonly NotifyIcon _notifyIcon;
        private readonly ContextMenuStrip _menu;
        private readonly ToolStripMenuItem _statusItem;
        private readonly ToolStripMenuItem _detailItem;
        private readonly ToolStripMenuItem _openItem;
        private readonly ToolStripMenuItem _startItem;
        private readonly ToolStripMenuItem _stopItem;
        private readonly ToolStripMenuItem _restartItem;
        private readonly ToolStripMenuItem _autoStartItem;
        private readonly ToolStripMenuItem _settingsItem;
        private readonly ToolStripMenuItem _logsItem;
        private readonly ToolStripMenuItem _exitItem;
        private readonly Timer _timer;
        private readonly ActivationServer _activationServer;
        private readonly Control _dispatcher = new Control();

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
            _dispatcher.CreateControl();
            // 强制创建句柄，确保后台状态刷新可以安全地调度回 UI 线程。
            _ = _dispatcher.Handle;

            _statusItem = new ToolStripMenuItem("状态：正在检查...") { Enabled = false };
            _detailItem = new ToolStripMenuItem(string.Empty) { Enabled = false, Visible = false };
            _openItem = new ToolStripMenuItem("打开管理界面", null, OnOpenClicked);
            _startItem = new ToolStripMenuItem("启动平台", null, OnStartClicked);
            _stopItem = new ToolStripMenuItem("停止平台", null, OnStopClicked);
            _restartItem = new ToolStripMenuItem("重启平台", null, OnRestartClicked);
            _autoStartItem = new ToolStripMenuItem("开机自动启动", null, OnAutoStartClicked);
            _settingsItem = new ToolStripMenuItem("设置...", null, OnSettingsClicked);
            _logsItem = new ToolStripMenuItem("打开日志目录", null, OnLogsClicked);
            _exitItem = new ToolStripMenuItem("退出（停止平台）", null, OnExitClicked);

            _menu = new ContextMenuStrip();
            _menu.Items.Add(_statusItem);
            _menu.Items.Add(_detailItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_openItem);
            _menu.Items.Add(_startItem);
            _menu.Items.Add(_stopItem);
            _menu.Items.Add(_restartItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_autoStartItem);
            _menu.Items.Add(_settingsItem);
            _menu.Items.Add(_logsItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_exitItem);
            _menu.Opening += OnMenuOpening;

            _notifyIcon = new NotifyIcon
            {
                Icon = TrayIconFactory.Get(PlatformState.Stopped),
                Text = "RoomControl",
                ContextMenuStrip = _menu,
                Visible = true
            };
            _notifyIcon.DoubleClick += OnNotifyIconDoubleClick;

            _activationServer = new ActivationServer(OnActivated);
            _activationServer.Start();

            SyncAutoStart();

            _timer = new Timer { Interval = 5000 };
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
                ShowBalloon("需要完成设置", "请右键托盘图标，选择“设置”指定 RoomControl 安装目录。", ToolTipIcon.Warning);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                _timer.Stop();
                _timer.Dispose();
                _activationServer.Dispose();
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _menu.Dispose();
                _controller.Dispose();
                _dispatcher.Dispose();
                TrayIconFactory.DisposeAll();
            }

            base.Dispose(disposing);
        }

        private void BeginInvoke(Action action)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                if (_dispatcher.IsHandleCreated && !_dispatcher.IsDisposed)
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
            if (_refreshingStatus || _disposed)
            {
                return;
            }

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
            if (_disposed)
            {
                return;
            }

            _lastStatus = status;
            var display = GetStatusDisplay(status);
            _statusItem.Text = "状态：" + display;
            _detailItem.Text = GetDetailDisplay(status);
            _detailItem.Visible = !string.IsNullOrWhiteSpace(_detailItem.Text);
            _notifyIcon.Icon = TrayIconFactory.Get(status.State);
            var tooltip = "RoomControl - " + display;
            _notifyIcon.Text = tooltip.Length > 63 ? tooltip.Substring(0, 63) : tooltip;
            UpdateMenuItemState();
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

        private void OnMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            UpdateMenuItemState();
        }

        private void UpdateMenuItemState()
        {
            var running = _lastStatus.IsRunning;
            _openItem.Enabled = running && !_operationRunning;
            _startItem.Enabled = !running && !_operationRunning && _settings.IsConfigured;
            _stopItem.Enabled = running && !_operationRunning;
            _restartItem.Enabled = running && !_operationRunning;
            _settingsItem.Enabled = !_operationRunning;
            _autoStartItem.Enabled = !_operationRunning;
            _autoStartItem.Checked = _settings.AutoStartWithWindows;
            _exitItem.Enabled = !_operationRunning;
        }

        private void OnOpenClicked(object? sender, EventArgs e)
        {
            _controller.OpenBrowser();
        }

        private void OnStartClicked(object? sender, EventArgs e)
        {
            StartPlatform(false);
        }

        private void StartPlatform(bool silent)
        {
            RunOperation(
                "正在启动平台...",
                PlatformState.Starting,
                _controller.Start,
                silent);
        }

        private void OnStopClicked(object? sender, EventArgs e)
        {
            RunOperation("正在停止平台...", PlatformState.Stopped, _controller.Stop, false);
        }

        private void OnRestartClicked(object? sender, EventArgs e)
        {
            RunOperation("正在重启平台...", PlatformState.Starting, _controller.Restart, false);
        }

        private void RunOperation(string progressText, PlatformState progressState, Func<PlatformOperationResult> operation, bool silent)
        {
            if (_operationRunning || _disposed)
            {
                return;
            }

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
                                MessageBox.Show(
                                    "操作失败：" + (task.Exception == null ? "未知错误" : task.Exception.GetBaseException().Message),
                                    TrayConstants.TrayDisplayName,
                                    MessageBoxButtons.OK,
                                    MessageBoxIcon.Error);
                            }
                        }
                        else if (!task.Result.Success)
                        {
                            TrayLog.Warn(task.Result.Message);
                            if (silent)
                            {
                                ShowBalloon("RoomControl", task.Result.Message, ToolTipIcon.Warning);
                            }
                            else
                            {
                                MessageBox.Show(
                                    task.Result.Message,
                                    TrayConstants.TrayDisplayName,
                                    MessageBoxButtons.OK,
                                    MessageBoxIcon.Warning);
                            }
                        }
                        else if (!silent)
                        {
                            ShowBalloon("RoomControl", task.Result.Message, ToolTipIcon.Info);
                        }

                        RefreshStatusAsync();
                    });
                });
        }

        private void OnAutoStartClicked(object? sender, EventArgs e)
        {
            var enabled = !_settings.AutoStartWithWindows;
            if (!AutoStartManager.SetEnabled(enabled, GetPreferredTrayPath()))
            {
                MessageBox.Show(
                    "无法更新开机自动启动设置，请检查当前用户的注册表权限。",
                    TrayConstants.TrayDisplayName,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                _autoStartItem.Checked = _settings.AutoStartWithWindows;
                return;
            }

            _settings.AutoStartWithWindows = enabled;
            _store.Save(_settings);
            UpdateMenuItemState();
        }

        private void OnSettingsClicked(object? sender, EventArgs e)
        {
            ShowSettings();
        }

        private void ShowSettings()
        {
            if (_disposed || _operationRunning || _settingsOpen)
            {
                return;
            }

            _settingsOpen = true;
            try
            {
                // 防止定时刷新尚未发现外部启动的进程，导致修改安装目录后遗留旧进程。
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
                using (var form = new SettingsForm(_settings.Clone(), _store.ConfigPath))
                {
                    if (form.ShowDialog() != DialogResult.OK)
                    {
                        return;
                    }

                    var changedForRunningProcess = _lastStatus.IsRunning
                        && (!string.Equals(before.InstallDir, form.Settings.InstallDir, StringComparison.OrdinalIgnoreCase)
                            || !string.Equals(before.DataDir, form.Settings.DataDir, StringComparison.OrdinalIgnoreCase)
                            || before.Port != form.Settings.Port
                            || !string.Equals(before.ListenHost, form.Settings.ListenHost, StringComparison.OrdinalIgnoreCase));

                    var restart = false;
                    if (changedForRunningProcess)
                    {
                        restart = MessageBox.Show(
                            "安装目录、数据目录或监听设置已更改，需要重启平台才能生效。\n\n是否立即重启平台？选择“否”将停止平台，新配置在下次启动时生效。",
                            TrayConstants.TrayDisplayName,
                            MessageBoxButtons.YesNo,
                            MessageBoxIcon.Question) == DialogResult.Yes;
                    }

                    if (changedForRunningProcess && _lastStatus.IsRunning)
                    {
                        var stopResult = _controller.Stop();
                        if (!stopResult.Success)
                        {
                            MessageBox.Show(stopResult.Message, TrayConstants.TrayDisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            return;
                        }
                    }

                    _settings = form.Settings;
                    _controller.UpdateSettings(_settings);
                    if (!_store.Save(_settings))
                    {
                        MessageBox.Show(
                            "配置已应用到当前会话，但无法保存到配置文件：" + _store.ConfigPath,
                            TrayConstants.TrayDisplayName,
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Warning);
                    }

                    if (_settings.AutoStartWithWindows != before.AutoStartWithWindows
                        || (_settings.AutoStartWithWindows && !AutoStartManager.IsEnabled()))
                    {
                        if (!AutoStartManager.SetEnabled(_settings.AutoStartWithWindows, GetPreferredTrayPath()))
                        {
                            MessageBox.Show(
                                "无法更新开机自动启动设置，请检查当前用户的注册表权限。",
                                TrayConstants.TrayDisplayName,
                                MessageBoxButtons.OK,
                                MessageBoxIcon.Warning);
                        }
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
            }
            finally
            {
                _settingsOpen = false;
            }
        }

        private void OnLogsClicked(object? sender, EventArgs e)
        {
            _controller.OpenLogs();
        }

        private void OnExitClicked(object? sender, EventArgs e)
        {
            ExitApplication();
        }

        private void ExitApplication()
        {
            if (_operationRunning || _disposed)
            {
                return;
            }

            // 退出前重新确认一次，避免刚启动的外部进程因状态尚未刷新而被遗漏。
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
                var answer = MessageBox.Show(
                    "退出托盘程序会同时停止 RoomControl 平台，是否继续？",
                    TrayConstants.TrayDisplayName,
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (answer != DialogResult.Yes)
                {
                    return;
                }

                _operationRunning = true;
                try
                {
                    var result = Task.Run(() => _controller.Stop()).GetAwaiter().GetResult();
                    if (!result.Success)
                    {
                        MessageBox.Show(result.Message, TrayConstants.TrayDisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        _operationRunning = false;
                        return;
                    }
                }
                catch (Exception ex)
                {
                    TrayLog.Error("退出时停止平台失败。", ex);
                    MessageBox.Show("退出时停止平台失败：" + ex.Message, TrayConstants.TrayDisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    _operationRunning = false;
                    return;
                }

                _operationRunning = false;
            }

            _timer.Stop();
            _activationServer.Dispose();
            _notifyIcon.Visible = false;
            ExitThread();
        }

        private void OnNotifyIconDoubleClick(object? sender, EventArgs e)
        {
            if (_lastStatus.IsRunning)
            {
                _controller.OpenBrowser();
            }
            else
            {
                ShowSettings();
            }
        }

        private void OnActivated()
        {
            BeginInvoke(ShowSettings);
        }

        private void ShowBalloon(string title, string text, ToolTipIcon icon)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                if (text.Length > 255)
                {
                    text = text.Substring(0, 255);
                }

                if (title.Length > 63)
                {
                    title = title.Substring(0, 63);
                }

                _notifyIcon.ShowBalloonTip(4000, title, text, icon);
            }
            catch (Exception ex)
            {
                TrayLog.Warn("显示托盘通知失败：" + ex.Message);
            }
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
                var installed = Path.Combine(_settings.InstallDir, "RoomControl.Tray.exe");
                if (Path.IsPathRooted(installed) && File.Exists(installed))
                {
                    return installed;
                }
            }

            return Application.ExecutablePath;
        }

    }
}
