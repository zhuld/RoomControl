using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Hardcodet.Wpf.TaskbarNotification;

namespace RoomControl.Tray
{
    /// <summary>表示Tray Host相关的数据和职责。</summary>
    internal partial class TrayHost : Window
    {
        /// <summary>保存所属实例的context状态。</summary>
        private readonly TrayApplicationContext _context;

        /// <summary>执行Tray Host的具体处理。</summary>
        internal TrayHost(TrayApplicationContext context)
        {
            _context = context;
            InitializeComponent();
            VersionItem.Header = "版本：v" + typeof(TrayHost).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }

        /// <summary>处理On Open Clicked事件并执行相应副作用。</summary>
        private void OnOpenClicked(object sender, RoutedEventArgs e) => _context.OnOpenClicked();
        /// <summary>处理On Start Clicked事件并执行相应副作用。</summary>
        private void OnStartClicked(object sender, RoutedEventArgs e) => _context.OnStartClicked();
        /// <summary>处理On Stop Clicked事件并执行相应副作用。</summary>
        private void OnStopClicked(object sender, RoutedEventArgs e) => _context.OnStopClicked();
        /// <summary>处理On Restart Clicked事件并执行相应副作用。</summary>
        private void OnRestartClicked(object sender, RoutedEventArgs e) => _context.OnRestartClicked();
        /// <summary>处理On Settings Clicked事件并执行相应副作用。</summary>
        private void OnSettingsClicked(object sender, RoutedEventArgs e) => _context.OnSettingsClicked();
        /// <summary>处理On Logs Clicked事件并执行相应副作用。</summary>
        private void OnLogsClicked(object sender, RoutedEventArgs e) => _context.OnLogsClicked();
        /// <summary>处理On Exit Clicked事件并执行相应副作用。</summary>
        private void OnExitClicked(object sender, RoutedEventArgs e) => _context.OnExitClicked();

        /// <summary>设置Icon Source。</summary>
        public void SetIconSource(ImageSource? icon)
        {
            TrayIconControl.IconSource = icon;
        }

        /// <summary>设置Tooltip Text。</summary>
        public void SetTooltipText(string text)
        {
            TrayIconControl.ToolTipText = text.Length > 63 ? text.Substring(0, 63) : text;
        }

        /// <summary>显示托盘气泡通知。</summary>
        public void ShowBalloon(string title, string text, BalloonIcon icon)
        {
            if (text.Length > 255)
                text = text.Substring(0, 255);
            if (title.Length > 63)
                title = title.Substring(0, 63);
            TrayIconControl.ShowBalloonTip(title, text, icon);
        }

        /// <summary>更新Menu State。</summary>
        public void UpdateMenuState(bool running, bool operationRunning, bool autoStart)
        {
            OpenItem.IsEnabled = running && !operationRunning;
            StartItem.IsEnabled = !running && !operationRunning;
            StopItem.IsEnabled = running && !operationRunning;
            RestartItem.IsEnabled = running && !operationRunning;
            SettingsItem.IsEnabled = !operationRunning;
            ExitItem.IsEnabled = !operationRunning;
        }

        /// <summary>更新Status Text。</summary>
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