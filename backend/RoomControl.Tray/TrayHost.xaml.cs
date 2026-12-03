using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Hardcodet.Wpf.TaskbarNotification;

namespace RoomControl.Tray
{
    internal partial class TrayHost : Window
    {
        private readonly TrayApplicationContext _context;

        public TaskbarIcon TrayIcon => TrayIconControl;

        internal TrayHost(TrayApplicationContext context)
        {
            _context = context;
            InitializeComponent();
        }

        private void OnOpenClicked(object sender, RoutedEventArgs e) => _context.OnOpenClicked();
        private void OnStartClicked(object sender, RoutedEventArgs e) => _context.OnStartClicked();
        private void OnStopClicked(object sender, RoutedEventArgs e) => _context.OnStopClicked();
        private void OnRestartClicked(object sender, RoutedEventArgs e) => _context.OnRestartClicked();
        private void OnAutoStartClicked(object sender, RoutedEventArgs e) => _context.OnAutoStartClicked();
        private void OnSettingsClicked(object sender, RoutedEventArgs e) => _context.OnSettingsClicked();
        private void OnLogsClicked(object sender, RoutedEventArgs e) => _context.OnLogsClicked();
        private void OnExitClicked(object sender, RoutedEventArgs e) => _context.OnExitClicked();

        public void SetIconSource(ImageSource? icon)
        {
            TrayIconControl.IconSource = icon;
        }

        public void SetTooltipText(string text)
        {
            TrayIconControl.ToolTipText = text.Length > 63 ? text.Substring(0, 63) : text;
        }

        public void ShowBalloon(string title, string text, BalloonIcon icon)
        {
            if (text.Length > 255)
                text = text.Substring(0, 255);
            if (title.Length > 63)
                title = title.Substring(0, 63);
            TrayIconControl.ShowBalloonTip(title, text, icon);
        }

        public void UpdateMenuState(bool running, bool operationRunning, bool autoStart)
        {
            OpenItem.IsEnabled = running && !operationRunning;
            StartItem.IsEnabled = !running && !operationRunning;
            StopItem.IsEnabled = running && !operationRunning;
            RestartItem.IsEnabled = running && !operationRunning;
            SettingsItem.IsEnabled = !operationRunning;
            AutoStartItem.IsEnabled = !operationRunning;
            AutoStartItem.IsChecked = autoStart;
            ExitItem.IsEnabled = !operationRunning;
        }

        public void UpdateStatusText(string statusText, string? detailText)
        {
            StatusItem.Header = statusText;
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