using System;
using System.Threading;
using System.Windows;

namespace RoomControl.Tray
{
    /// <summary>WPF 应用程序入口，以单实例托盘形式运行，不显示主窗口。</summary>
    public partial class App : Application
    {
        /// <summary>托盘运行上下文；非首实例或启动失败时为空。</summary>
        private TrayApplicationContext? _context;
        /// <summary>当前用户会话级命名互斥体，用于保证托盘仅运行一个实例。</summary>
        private Mutex? _singleInstanceMutex;

        /// <summary>解析启动参数、抢占单实例互斥体并创建托盘上下文。</summary>
        /// <remarks><c>Local\</c> 前缀使互斥体限定在当前登录会话内。若互斥体已存在，说明已有实例在运行，则通过命名管道请求其打开设置窗口后立即退出，不再启动后台线程或托盘图标。</remarks>
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // 托盘程序不显示主窗口，仅以托盘图标形式运行。
            // 所有 UI 由 TrayApplicationContext 通过 TaskbarIcon 管理。
            var options = TrayLaunchOptions.Parse(e.Args);

            // createdNew 为 false 表示互斥体已被其他托盘进程持有；只有首实例继续初始化。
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

        /// <summary>退出时释放托盘上下文并结束托盘图标。</summary>
        /// <remarks>释放命名互斥体后其他账户/会话逻辑上才可重新启动托盘实例。</remarks>
        protected override void OnExit(ExitEventArgs e)
        {
            _context?.Dispose();
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
            base.OnExit(e);
        }
    }
}