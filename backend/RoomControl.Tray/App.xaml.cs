using System;
using System.Threading;
using System.Windows;

namespace RoomControl.Tray
{
    /// <summary>WPF 应用程序入口，以单实例托盘形式运行，不显示主窗口。</summary>
    public partial class App : Application
    {
        /// <summary>托盘应用程序上下文。</summary>
        private TrayApplicationContext? _context;
        /// <summary>单实例互斥体。</summary>
        private Mutex? _singleInstanceMutex;

        /// <summary>处理On Startup事件并执行相应副作用。</summary>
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

        /// <summary>处理On Exit事件并执行相应副作用。</summary>
        protected override void OnExit(ExitEventArgs e)
        {
            _context?.Dispose();
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
            base.OnExit(e);
        }
    }
}