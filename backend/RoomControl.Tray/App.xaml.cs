using System;
using System.Threading;
using System.Windows;

namespace RoomControl.Tray
{
    public partial class App : Application
    {
        private TrayApplicationContext? _context;
        private Mutex? _singleInstanceMutex;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // 托盘程序不显示主窗口，仅以托盘图标形式运行。
            // 所有 UI 由 TrayApplicationContext 通过 TaskbarIcon 管理。
            var options = TrayLaunchOptions.Parse(e.Args);

            _singleInstanceMutex = new Mutex(true, TrayConstants.SingleInstanceMutexName, out var createdNew);
            if (!createdNew)
            {
                // 已有实例：通知它打开设置窗口，然后直接退出。
                ActivationClient.NotifyExisting();
                Shutdown();
                return;
            }

            _context = new TrayApplicationContext(options);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _context?.Dispose();
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
            base.OnExit(e);
        }
    }
}