using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace RoomControl.Tray
{
    public partial class SettingsWindow : Window
    {
        public TraySettings Settings { get; private set; }
        private readonly string _configPath;
        private readonly string _initialInstallDir;
        private readonly string _initialDataDir;
        private readonly string _initialRecordingRoot;

        public SettingsWindow(TraySettings settings, string configPath)
        {
            InitializeComponent();
            Settings = settings.Clone();
            _configPath = configPath;
            LoadSettings(Settings);
            _initialInstallDir = InstallDirTextBox.Text;
            _initialDataDir = DataDirTextBox.Text;
            _initialRecordingRoot = RecordingRootTextBox.Text;
            InstallDirTextBox.TextChanged += OnDirectoryChanged;
            DataDirTextBox.TextChanged += OnDirectoryChanged;
            RecordingRootTextBox.TextChanged += OnDirectoryChanged;
        }

        private void OnDirectoryChanged(object sender, TextChangedEventArgs e)
        {
            DirectoryRestartHint.Visibility =
                SameDirectory(InstallDirTextBox.Text, _initialInstallDir)
                && SameDirectory(DataDirTextBox.Text, _initialDataDir)
                && SameDirectory(RecordingRootTextBox.Text, _initialRecordingRoot)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
        }

        private static bool SameDirectory(string first, string second) =>
            string.Equals(Path.TrimEndingDirectorySeparator(first.Trim().Replace('/', '\\')),
                Path.TrimEndingDirectorySeparator(second.Trim().Replace('/', '\\')),
                StringComparison.OrdinalIgnoreCase);

        private void LoadSettings(TraySettings settings)
        {
            InstallDirTextBox.Text = settings.InstallDir;
            DataDirTextBox.Text = settings.DataDir;
            RecordingRootTextBox.Text = string.IsNullOrWhiteSpace(settings.RecordingRoot)
                ? settings.EffectiveRecordingRoot()
                : settings.RecordingRoot;
            PortTextBox.Text = settings.Port.ToString();
            ListenHostComboBox.Items.Add("0.0.0.0");
            ListenHostComboBox.Items.Add("127.0.0.1");
            ListenHostComboBox.Text = settings.ListenHost;
            AdminUserTextBox.Text = settings.AdminUser;
            AutoStartCheckBox.IsChecked = settings.AutoStartWithWindows;
            StartWithTrayCheckBox.IsChecked = settings.StartPlatformOnTrayLaunch;
            ConfigPathTextBlock.Text = "配置文件：" + _configPath;
        }

        private void OnBrowseInstallDir(object sender, RoutedEventArgs e)
        {
            BrowseFolder("选择 RoomControl 安装目录", InstallDirTextBox);
        }

        private void OnBrowseDataDir(object sender, RoutedEventArgs e)
        {
            BrowseFolder("选择 RoomControl 数据目录", DataDirTextBox);
        }

        private void OnBrowseRecordingRoot(object sender, RoutedEventArgs e)
        {
            BrowseFolder("选择录像保存目录", RecordingRootTextBox);
        }

        private void BrowseFolder(string description, TextBox target)
        {
            using var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = description,
                ShowNewFolderButton = true
            };
            if (Directory.Exists(target.Text))
                dialog.SelectedPath = target.Text;

            var wrapper = new WindowWrapper(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            if (dialog.ShowDialog(wrapper) == System.Windows.Forms.DialogResult.OK)
                target.Text = dialog.SelectedPath;
        }

        private void OnSaveClicked(object sender, RoutedEventArgs e)
        {
            try
            {
                var candidate = new TraySettings
                {
                    InstallDir = InstallDirTextBox.Text,
                    DataDir = DataDirTextBox.Text,
                    RecordingRoot = RecordingRootTextBox.Text,
                    Port = int.TryParse(PortTextBox.Text, out var port) ? port : TrayConstants.DefaultPort,
                    ListenHost = ListenHostComboBox.Text,
                    AdminUser = AdminUserTextBox.Text,
                    AutoStartWithWindows = AutoStartCheckBox.IsChecked == true,
                    StartPlatformOnTrayLaunch = StartWithTrayCheckBox.IsChecked == true
                };
                candidate.Normalize();

                if (string.IsNullOrWhiteSpace(candidate.InstallDir) || !Directory.Exists(candidate.InstallDir))
                    throw new InvalidOperationException("安装目录不存在，请选择包含 RoomControl.Api.dll 的目录。");

                if (!File.Exists(candidate.ApiDllPath))
                    throw new InvalidOperationException("安装目录中未找到 " + TrayConstants.ApiDllFileName + "。");

                if (string.IsNullOrWhiteSpace(candidate.DataDir))
                    throw new InvalidOperationException("数据目录不能为空。");

                if (!string.IsNullOrWhiteSpace(candidate.RecordingRoot))
                {
                    candidate.RecordingRoot = Path.GetFullPath(candidate.RecordingRoot);
                    if (candidate.RecordingRoot.Length > 2048 || !Path.IsPathFullyQualified(candidate.RecordingRoot))
                        throw new InvalidOperationException("录像目录必须是长度不超过 2048 个字符的绝对路径。");
                    if (candidate.RecordingRoot.Contains('%'))
                        throw new InvalidOperationException("录像目录不能包含 %，请使用其他路径。");
                }

                Directory.CreateDirectory(candidate.DataDir);
                if (string.IsNullOrWhiteSpace(candidate.ListenHost))
                    throw new InvalidOperationException("监听地址不能为空。");

                if (string.IsNullOrWhiteSpace(candidate.AdminUser))
                    throw new InvalidOperationException("管理员用户名不能为空。");

                Settings = candidate;
                DialogResult = true;
                Close();
            }
            catch (Exception ex)
            {
                ErrorTextBlock.Text = ex.Message;
            }
        }

        private void OnCancelClicked(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private sealed class WindowWrapper : System.Windows.Forms.IWin32Window
        {
            private readonly IntPtr _handle;
            public WindowWrapper(IntPtr handle) => _handle = handle;
            public IntPtr Handle => _handle;
        }
    }
}