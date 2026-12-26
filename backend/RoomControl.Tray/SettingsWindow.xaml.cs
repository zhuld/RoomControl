using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace RoomControl.Tray
{
    /// <summary>表示Settings Window相关的数据和职责。</summary>
    public partial class SettingsWindow : Window
    {
        /// <summary>获取或设置Settings的当前值。</summary>
        public TraySettings Settings { get; private set; }
        /// <summary>保存所属实例的config Path状态。</summary>
        private readonly string _configPath;
        /// <summary>保存所属实例的initial Install Dir状态。</summary>
        private readonly string _initialInstallDir;
        /// <summary>保存所属实例的initial Data Dir状态。</summary>
        private readonly string _initialDataDir;
        /// <summary>保存所属实例的initial Recording Root状态。</summary>
        private readonly string _initialRecordingRoot;

        /// <summary>设置tings Window。</summary>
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

        /// <summary>处理On Directory Changed事件并执行相应副作用。</summary>
        private void OnDirectoryChanged(object sender, TextChangedEventArgs e)
        {
            DirectoryRestartHint.Visibility =
                SameDirectory(InstallDirTextBox.Text, _initialInstallDir)
                && SameDirectory(DataDirTextBox.Text, _initialDataDir)
                && SameDirectory(RecordingRootTextBox.Text, _initialRecordingRoot)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
        }

        /// <summary>判断两个目录是否指向同一位置。</summary>
        private static bool SameDirectory(string first, string second) =>
            string.Equals(Path.TrimEndingDirectorySeparator(first.Trim().Replace('/', '\\')),
                Path.TrimEndingDirectorySeparator(second.Trim().Replace('/', '\\')),
                StringComparison.OrdinalIgnoreCase);

        /// <summary>加载Settings。</summary>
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
            AutoStartCheckBox.IsChecked = settings.AutoStartWithWindows;
            StartWithTrayCheckBox.IsChecked = settings.StartPlatformOnTrayLaunch;
            ConfigPathTextBlock.Text = "配置文件：" + _configPath;
        }

        /// <summary>处理On Browse Install Dir事件并执行相应副作用。</summary>
        private void OnBrowseInstallDir(object sender, RoutedEventArgs e)
        {
            BrowseFolder("选择 RoomControl 安装目录", InstallDirTextBox);
        }

        /// <summary>处理On Browse Data Dir事件并执行相应副作用。</summary>
        private void OnBrowseDataDir(object sender, RoutedEventArgs e)
        {
            BrowseFolder("选择 RoomControl 数据目录", DataDirTextBox);
        }

        /// <summary>处理On Browse Recording Root事件并执行相应副作用。</summary>
        private void OnBrowseRecordingRoot(object sender, RoutedEventArgs e)
        {
            BrowseFolder("选择录像保存目录", RecordingRootTextBox);
        }

        /// <summary>打开目录选择窗口并返回所选路径。</summary>
        private void BrowseFolder(string description, TextBox target)
        {
            // dialog：保存dialog值。
            using var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = description,
                ShowNewFolderButton = true
            };
            if (Directory.Exists(target.Text))
                dialog.SelectedPath = target.Text;

            // wrapper：保存wrapper值。
            var wrapper = new WindowWrapper(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            if (dialog.ShowDialog(wrapper) == System.Windows.Forms.DialogResult.OK)
                target.Text = dialog.SelectedPath;
        }

        /// <summary>处理On Save Clicked事件并执行相应副作用。</summary>
        private void OnSaveClicked(object sender, RoutedEventArgs e)
        {
            try
            {
                // candidate：新创建的 待验证或选择的候选值。
                var candidate = new TraySettings
                {
                    InstallDir = InstallDirTextBox.Text,
                    DataDir = DataDirTextBox.Text,
                    RecordingRoot = RecordingRootTextBox.Text,
                    Port = int.TryParse(PortTextBox.Text, out var port) ? port : TrayConstants.DefaultPort,
                    ListenHost = ListenHostComboBox.Text,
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

                Settings = candidate;
                DialogResult = true;
                Close();
            }
            // ex：当前捕获并用于诊断的异常对象。
            catch (Exception ex)
            {
                ErrorTextBlock.Text = ex.Message;
            }
        }

        /// <summary>处理On Cancel Clicked事件并执行相应副作用。</summary>
        private void OnCancelClicked(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        /// <summary>表示Window Wrapper相关的数据和职责。</summary>
        private sealed class WindowWrapper : System.Windows.Forms.IWin32Window
        {
            /// <summary>保存所属实例的handle状态。</summary>
            private readonly IntPtr _handle;
            /// <summary>执行Window Wrapper的具体处理。</summary>
            public WindowWrapper(IntPtr handle) => _handle = handle;
            /// <summary>获取或设置Handle的当前值。</summary>
            public IntPtr Handle => _handle;
        }
    }
}