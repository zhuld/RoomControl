using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Hardcodet.Wpf.TaskbarNotification;

namespace RoomControl.Tray
{
    /// <summary>承载通知区域图标和右键菜单的隐藏 WPF 窗口，菜单事件转发给 <see cref="TrayApplicationContext"/>。</summary>
    internal partial class TrayHost : Window
    {
        /// <summary>处理菜单命令与显示状态的应用上下文。</summary>
        private readonly TrayApplicationContext _context;

        /// <summary>创建托盘宿主、初始化 XAML 控件并填充版本菜单项。</summary>
        internal TrayHost(TrayApplicationContext context)
        {
            _context = context;
            InitializeComponent();
            VersionItem.Header = "版本：v" + typeof(TrayHost).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }

        /// <summary>菜单“打开管理界面”：在默认浏览器打开平台地址。</summary>
        private void OnOpenClicked(object sender, RoutedEventArgs e) => _context.OnOpenClicked();
        /// <summary>菜单“启动平台”：启动独立宿主与 API。</summary>
        private void OnStartClicked(object sender, RoutedEventArgs e) => _context.OnStartClicked();
        /// <summary>菜单“停止平台”：停止 API、独立媒体服务与 CIP 网关。</summary>
        private void OnStopClicked(object sender, RoutedEventArgs e) => _context.OnStopClicked();
        /// <summary>菜单“重启平台”：先停止再启动。</summary>
        private void OnRestartClicked(object sender, RoutedEventArgs e) => _context.OnRestartClicked();
        /// <summary>菜单“设置...”或双击图标：打开设置窗口。</summary>
        private void OnSettingsClicked(object sender, RoutedEventArgs e) => _context.OnSettingsClicked();
        /// <summary>菜单“打开日志目录”：用资源管理器打开数据目录下的 logs。</summary>
        private void OnLogsClicked(object sender, RoutedEventArgs e) => _context.OnLogsClicked();
        /// <summary>菜单“退出（停止平台）”：确认后停止平台并退出托盘。</summary>
        private void OnExitClicked(object sender, RoutedEventArgs e) => _context.OnExitClicked();

        /// <summary>更新托盘图标图像；传入 <c>null</c> 表示清除图标。</summary>
        public void SetIconSource(ImageSource? icon)
        {
            TrayIconControl.IconSource = icon;
        }

        /// <summary>更新托盘悬停提示；Win32 通知区域提示文本上限 63 个字符，超出部分截断。</summary>
        public void SetTooltipText(string text)
        {
            TrayIconControl.ToolTipText = text.Length > 63 ? text.Substring(0, 63) : text;
        }

        /// <summary>显示托盘气泡通知；标题与正文分别按通知区域限制截断到 63 和 255 个字符。</summary>
        public void ShowBalloon(string title, string text, BalloonIcon icon)
        {
            if (text.Length > 255)
                text = text.Substring(0, 255);
            if (title.Length > 63)
                title = title.Substring(0, 63);
            TrayIconControl.ShowBalloonTip(title, text, icon);
        }

        /// <summary>根据平台是否运行、是否有操作进行中刷新菜单项的启用状态。</summary>
        /// <remarks>操作期间禁用启动、停止、重启和设置入口，避免并发控制；打开管理界面和停止/重启仅在平台运行时可用。</remarks>
        public void UpdateMenuState(bool running, bool operationRunning, bool autoStart)
        {
            OpenItem.IsEnabled = running && !operationRunning;
            StartItem.IsEnabled = !running && !operationRunning;
            StopItem.IsEnabled = running && !operationRunning;
            RestartItem.IsEnabled = running && !operationRunning;
            SettingsItem.IsEnabled = !operationRunning;
            ExitItem.IsEnabled = !operationRunning;
        }

        /// <summary>更新右键菜单中的状态、MediaMTX 状态与附加详情项；详情为空时隐藏该菜单项。</summary>
        public void UpdateStatusText(string statusText, string mediaMtxStatus, string? detailText)
        {
            StatusItem.Header = statusText;
            MediaMtxStatusItem.Header = "MediaMTX：" + mediaMtxStatus;
            if (string.IsNullOrEmpty(detailText))
            {
                DetailItem.Header = string.Empty;
                DetailItem.Visibility = Visibility.Collapsed;
            }
            else
            {
                DetailItem.Header = detailText;
                DetailItem.Visibility = Visibility.Visible;
            }
        }
    }
}