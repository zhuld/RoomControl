using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace RoomControl.Tray
{
    /// <summary>托盘“设置”对话框：编辑安装目录、数据目录、录像目录、监听配置和自启动选项。</summary>
    public partial class SettingsWindow : Window
    {
        /// <summary>用户确认保存后的新配置副本；仅在点击保存并通过校验后更新。</summary>
        public TraySettings Settings { get; private set; }
        /// <summary>配置文件路径，仅用于在窗口底部展示。</summary>
        private readonly string _configPath;
        /// <summary>打开窗口时的安装目录文本，用于判断是否显示目录变更需重启的提示。</summary>
        private readonly string _initialInstallDir;
        /// <summary>打开窗口时的数据目录文本。</summary>
        private readonly string _initialDataDir;
        /// <summary>打开窗口时显示的录像目录文本。</summary>
        private readonly string _initialRecordingRoot;

        /// <summary>克隆传入配置并填充控件，同时记录初始目录以监听目录变化。</summary>
        /// <param name="settings">当前运行配置，不会被直接修改。</param>
        /// <param name="configPath">配置文件绝对路径。</param>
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

        /// <summary>任一目录文本与打开时不同（忽略大小写、斜杠方向和末尾分隔符）时显示“保存后需重启平台”提示。</summary>
        private void OnDirectoryChanged(object sender, TextChangedEventArgs e)
        {
            DirectoryRestartHint.Visibility =
                SameDirectory(InstallDirTextBox.Text, _initialInstallDir)
                && SameDirectory(DataDirTextBox.Text, _initialDataDir)
                && SameDirectory(RecordingRootTextBox.Text, _initialRecordingRoot)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
        }

        /// <summary>比较两个目录文本是否指向同一位置，忽略大小写和末尾分隔符。</summary>
        private static bool SameDirectory(string first, string second) =>
            string.Equals(Path.TrimEndingDirectorySeparator(first.Trim().Replace('/', '\\')),
                Path.TrimEndingDirectorySeparator(second.Trim().Replace('/', '\\')),
                StringComparison.OrdinalIgnoreCase);

        /// <summary>将配置值加载到输入控件；录像目录为空时显示当前有效录像目录而非留空。</summary>
        private void LoadSettings(TraySettings settings)
        {
            InstallDirTextBox.Text = settings.InstallDir;
            DataDirTextBox.Text = settings.DataDir;
            RecordingRootTextBox.Text = string.IsNullOrWhiteSpace(settings.RecordingRoot)
                ? settings.EffectiveRecordingRoot()
                : settings.RecordingRoot;
            PortTextBox.Text = settings.Port.ToString();
            // 仅提供常用的两种监听地址，同时允许 ComboBox 接受手动输入的其他地址。
            ListenHostComboBox.Items.Add("0.0.0.0");
            ListenHostComboBox.Items.Add("127.0.0.1");
            ListenHostComboBox.Text = settings.ListenHost;
            AutoStartCheckBox.IsChecked = settings.AutoStartWithWindows;
            StartWithTrayCheckBox.IsChecked = settings.StartPlatformOnTrayLaunch;
            ConfigPathTextBlock.Text = "配置文件：" + _configPath;
        }

        /// <summary>浏览并选择包含 <c>RoomControl.Api.dll</c> 的安装目录。</summary>
        private void OnBrowseInstallDir(object sender, RoutedEventArgs e)
        {
            BrowseFolder("选择 RoomControl 安装目录", InstallDirTextBox);
        }

        /// <summary>浏览并选择数据目录。</summary>
        private void OnBrowseDataDir(object sender, RoutedEventArgs e)
        {
            BrowseFolder("选择 RoomControl 数据目录", DataDirTextBox);
        }

        /// <summary>浏览并选择服务器上的录像保存目录。</summary>
        private void OnBrowseRecordingRoot(object sender, RoutedEventArgs e)
        {
            BrowseFolder("选择录像保存目录", RecordingRootTextBox);
        }

        /// <summary>打开 WinForms 文件夹选择对话框（以当前 WPF 窗口为所有者），确认后写回目标文本框。</summary>
        private void BrowseFolder(string description, TextBox target)
        {
            using var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = description,
                ShowNewFolderButton = true
            };
            if (Directory.Exists(target.Text))
                dialog.SelectedPath = target.Text;

            // FolderBrowserDialog 需要 IWin32Window 作为所有者才能正确置于 WPF 对话框之上并保持模态。
            var wrapper = new WindowWrapper(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            if (dialog.ShowDialog(wrapper) == System.Windows.Forms.DialogResult.OK)
                target.Text = dialog.SelectedPath;
        }

        /// <summary>校验并确认设置：保存到 <see cref="Settings"/> 并关闭窗口；校验失败时在窗口内显示错误信息。</summary>
        /// <remarks>校验安装目录存在且包含 API 程序集、数据目录非空可创建、录像目录为长度不超过 2048 的绝对路径且不含 <c>%</c>（避免被 MediaMTX 当作路径模板）、监听地址非空；非法端口在规范化时回退默认端口。</remarks>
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
            catch (Exception ex)
            {
                ErrorTextBlock.Text = ex.Message;
            }
        }

        /// <summary>取消编辑并以 <c>false</c> 关闭对话框。</summary>
        private void OnCancelClicked(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        /// <summary>将 WPF 窗口句柄包装成 WinForms 对话框所需的 <see cref="System.Windows.Forms.IWin32Window"/>。</summary>
        private sealed class WindowWrapper : System.Windows.Forms.IWin32Window
        {
            /// <summary>WPF 窗口的 HWND。</summary>
            private readonly IntPtr _handle;
            /// <summary>使用指定窗口句柄创建包装。</summary>
            public WindowWrapper(IntPtr handle) => _handle = handle;
            /// <summary>返回被包装的窗口句柄。</summary>
            public IntPtr Handle => _handle;
        }
    }
}