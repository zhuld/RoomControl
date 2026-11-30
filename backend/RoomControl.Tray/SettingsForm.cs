using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace RoomControl.Tray
{
    internal sealed class SettingsForm : Form
    {
        private readonly TextBox _installDir = new TextBox();
        private readonly TextBox _dataDir = new TextBox();
        private readonly NumericUpDown _port = new NumericUpDown();
        private readonly ComboBox _listenHost = new ComboBox();
        private readonly TextBox _adminUser = new TextBox();
        private readonly CheckBox _autoStart = new CheckBox();
        private readonly CheckBox _startWithTray = new CheckBox();
        private readonly Label _errorLabel = new Label();

        public SettingsForm(TraySettings settings, string configPath)
        {
            Settings = settings.Clone();
            BuildLayout(configPath);
            LoadSettings(Settings);
        }

        public TraySettings Settings { get; private set; }

        private void BuildLayout(string configPath)
        {
            Text = "RoomControl 托盘设置";
            Icon = TrayIconFactory.BaseIcon;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            Font = SystemFonts.MessageBoxFont;
            // 布局按 96 DPI 设计；WinForms 会按当前显示器 DPI 等比缩放。
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScroll = true;
            // 高度由内容决定，避免固定高度在高 DPI 下裁掉最后一行。
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            MinimumSize = new Size(700, 0);
            ClientSize = new Size(700, 430);

            var table = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                Padding = new Padding(20),
                ColumnCount = 3,
                RowCount = 0,
                AutoSize = true
            };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170f));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140f));

            AddRow(table, "安装目录", _installDir, CreateBrowseButton(OnBrowseInstallDir));
            AddRow(table, "数据目录", _dataDir, CreateBrowseButton(OnBrowseDataDir));

            _port.Minimum = 1;
            _port.Maximum = 65535;
            AddRow(table, "监听端口", _port, null);
            _port.Dock = DockStyle.Left;
            _port.Width = 120;

            _listenHost.DropDownStyle = ComboBoxStyle.DropDown;
            _listenHost.Items.AddRange(new object[] { "0.0.0.0", "127.0.0.1" });
            _listenHost.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            AddRow(table, "监听地址", _listenHost, null);

            AddRow(table, "管理员用户名", _adminUser, null);

            var hint = new Label
            {
                Text = "0.0.0.0 允许局域网访问；127.0.0.1 仅本机访问。修改监听或目录设置后需要重启平台。",
                AutoSize = true,
                MaximumSize = new Size(600, 0),
                ForeColor = SystemColors.GrayText,
                Margin = new Padding(3, 0, 3, 10)
            };
            var hintRow = NextRow(table);
            table.Controls.Add(hint, 0, hintRow);
            table.SetColumnSpan(hint, 3);

            _autoStart.Text = "开机时自动启动托盘程序";
            _autoStart.AutoSize = true;
            _startWithTray.Text = "托盘启动时自动启动平台";
            _startWithTray.AutoSize = true;
            AddSpanningControl(table, _autoStart);
            AddSpanningControl(table, _startWithTray);

            var configLabel = new Label
            {
                Text = "配置文件：" + configPath,
                AutoSize = false,
                AutoEllipsis = true,
                Dock = DockStyle.Fill,
                Height = 20,
                ForeColor = SystemColors.GrayText,
                Margin = new Padding(3, 8, 3, 4)
            };
            var configRow = NextRow(table);
            table.Controls.Add(configLabel, 0, configRow);
            table.SetColumnSpan(configLabel, 3);

            _errorLabel.AutoSize = true;
            _errorLabel.MaximumSize = new Size(610, 0);
            _errorLabel.ForeColor = Color.Firebrick;
            _errorLabel.Margin = new Padding(3, 4, 3, 4);
            var errorRow = NextRow(table);
            table.Controls.Add(_errorLabel, 0, errorRow);
            table.SetColumnSpan(_errorLabel, 3);

            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.RightToLeft,
                AutoSize = true,
                Margin = new Padding(0, 10, 0, 0)
            };
            var cancelButton = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(88, 30) };
            var okButton = new Button { Text = "保存", AutoSize = true, MinimumSize = new Size(88, 30) };
            okButton.Click += OnSaveClicked;
            buttons.Controls.Add(cancelButton);
            buttons.Controls.Add(okButton);
            var buttonRow = NextRow(table);
            table.Controls.Add(buttons, 0, buttonRow);
            table.SetColumnSpan(buttons, 3);

            Controls.Add(table);
            AcceptButton = okButton;
            CancelButton = cancelButton;
        }

        private void LoadSettings(TraySettings settings)
        {
            _installDir.Text = settings.InstallDir;
            _dataDir.Text = settings.DataDir;
            _port.Value = Math.Min(_port.Maximum, Math.Max(_port.Minimum, settings.Port));
            _listenHost.Text = settings.ListenHost;
            _adminUser.Text = settings.AdminUser;
            _autoStart.Checked = settings.AutoStartWithWindows;
            _startWithTray.Checked = settings.StartPlatformOnTrayLaunch;
        }

        private static void AddRow(TableLayoutPanel table, string labelText, Control control, Control? trailingControl)
        {
            var label = new Label
            {
                Text = labelText,
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(3, 8, 3, 4)
            };
            control.Dock = DockStyle.Fill;
            control.Margin = new Padding(3, 4, 3, 4);

            var row = NextRow(table);
            table.Controls.Add(label, 0, row);
            table.Controls.Add(control, 1, row);
            if (trailingControl != null)
            {
                trailingControl.Dock = DockStyle.Fill;
                trailingControl.Margin = new Padding(3, 4, 3, 4);
                table.Controls.Add(trailingControl, 2, row);
            }
        }

        private static void AddSpanningControl(TableLayoutPanel table, Control control)
        {
            control.Margin = new Padding(3, 4, 3, 4);
            var row = NextRow(table);
            table.Controls.Add(control, 0, row);
            table.SetColumnSpan(control, 3);
        }

        private static int NextRow(TableLayoutPanel table)
        {
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.RowCount++;
            return table.RowCount - 1;
        }

        private Button CreateBrowseButton(EventHandler handler)
        {
            var button = new Button { Text = "浏览...", AutoSize = true, MinimumSize = new Size(80, 26) };
            button.Click += handler;
            return button;
        }

        private void OnBrowseInstallDir(object? sender, EventArgs e)
        {
            BrowseFolder("选择 RoomControl 安装目录", _installDir);
        }

        private void OnBrowseDataDir(object? sender, EventArgs e)
        {
            BrowseFolder("选择 RoomControl 数据目录", _dataDir);
        }

        private void BrowseFolder(string description, TextBox target)
        {
            using (var dialog = new FolderBrowserDialog())
            {
                dialog.Description = description;
                dialog.ShowNewFolderButton = true;
                if (Directory.Exists(target.Text))
                {
                    dialog.SelectedPath = target.Text;
                }

                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    target.Text = dialog.SelectedPath;
                }
            }
        }

        private void OnSaveClicked(object? sender, EventArgs e)
        {
            try
            {
                var candidate = new TraySettings
                {
                    InstallDir = _installDir.Text,
                    DataDir = _dataDir.Text,
                    Port = (int)_port.Value,
                    ListenHost = _listenHost.Text,
                    AdminUser = _adminUser.Text,
                    AutoStartWithWindows = _autoStart.Checked,
                    StartPlatformOnTrayLaunch = _startWithTray.Checked
                };
                candidate.Normalize();

                if (string.IsNullOrWhiteSpace(candidate.InstallDir) || !Directory.Exists(candidate.InstallDir))
                {
                    throw new InvalidOperationException("安装目录不存在，请选择包含 RoomControl.Api.dll 的目录。");
                }

                if (!File.Exists(candidate.ApiDllPath))
                {
                    throw new InvalidOperationException("安装目录中未找到 " + TrayConstants.ApiDllFileName + "。");
                }

                if (string.IsNullOrWhiteSpace(candidate.DataDir))
                {
                    throw new InvalidOperationException("数据目录不能为空。");
                }

                Directory.CreateDirectory(candidate.DataDir);
                if (string.IsNullOrWhiteSpace(candidate.ListenHost))
                {
                    throw new InvalidOperationException("监听地址不能为空。");
                }

                if (string.IsNullOrWhiteSpace(candidate.AdminUser))
                {
                    throw new InvalidOperationException("管理员用户名不能为空。");
                }

                Settings = candidate;
                DialogResult = DialogResult.OK;
                Close();
            }
            catch (Exception ex)
            {
                _errorLabel.Text = ex.Message;
            }
        }
    }
}
