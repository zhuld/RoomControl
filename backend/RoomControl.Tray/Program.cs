using System;
using System.Threading;
using System.Windows.Forms;

namespace RoomControl.Tray
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (sender, eventArgs) =>
            {
                TrayLog.Error("托盘界面未处理异常。", eventArgs.Exception);
                MessageBox.Show(
                    "RoomControl 托盘程序遇到错误：" + eventArgs.Exception.Message + "\n\n详细信息已写入日志：" + TrayLog.LogPath,
                    TrayConstants.TrayDisplayName,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            };
            AppDomain.CurrentDomain.UnhandledException += (sender, eventArgs) =>
            {
                TrayLog.Error("托盘后台未处理异常。", eventArgs.ExceptionObject as Exception);
            };

            var options = TrayLaunchOptions.Parse(args);
            using (var mutex = new Mutex(true, TrayConstants.SingleInstanceMutexName, out var createdNew))
            {
                if (!createdNew)
                {
                    // 已有实例：通知它打开设置窗口，然后直接退出。
                    ActivationClient.NotifyExisting();
                    return;
                }

                using (var context = new TrayApplicationContext(options))
                {
                    Application.Run(context);
                }
            }
        }
    }
}
