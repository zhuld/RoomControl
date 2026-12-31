using System;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace RoomControl.Tray
{
    /// <summary>向已运行的托盘实例发送激活信号（显示设置窗口）。</summary>
    internal static class ActivationClient
    {
        /// <summary>通知已运行的现有实例打开设置窗口。</summary>
        /// <remarks>运行实例可能刚启动尚未就绪，因此最多重试 5 次，每次连接超时 1 秒、失败后等待 200 毫秒；全部失败只记录警告，不阻止当前进程退出。</remarks>
        public static void NotifyExisting()
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    using (var client = new NamedPipeClientStream(".", TrayConstants.ActivatePipeName, PipeDirection.Out))
                    {
                        // 旧版激活协议只写一行命令、不读取响应，服务端据此识别为“显示设置”请求。
                        client.Connect(1000);
                        using (var writer = new StreamWriter(client))
                        {
                            writer.WriteLine("show-settings");
                            writer.Flush();
                        }
                    }

                    return;
                }
                catch (Exception ex)
                {
                    if (attempt == 4)
                    {
                        TrayLog.Warn("无法通知已运行的托盘程序：" + ex.Message);
                    }
                    else
                    {
                        Thread.Sleep(200);
                    }
                }
            }
        }
    }

    /// <summary>命名管道服务端，监听来自新实例的激活请求。</summary>
    internal sealed class ActivationServer : IDisposable
    {
        /// <summary>收到旧版激活信号（无命令处理器时）要执行的回调。</summary>
        private readonly Action _onActivate;
            /// <summary>扩展命令处理器；返回非空文本时写回调用方，返回 null 表示不响应。</summary>
            private readonly Func<string, string?>? _commandHandler;
        /// <summary>保护当前管道引用，使 Dispose 能与监听线程并发关闭管道。</summary>
        private readonly object _syncRoot = new object();
        /// <summary>后台监听线程，设为后台线程避免阻止进程退出。</summary>
        private Thread? _thread;
        /// <summary>当前正在等待连接或处理请求的管道实例。</summary>
        private NamedPipeServerStream? _pipe;
        /// <summary>监听循环是否应继续运行；停止后管道异常不再记日志。</summary>
        private volatile bool _running;

        /// <summary>创建仅处理旧版激活信号的管道服务端。</summary>
        /// <param name="onActivate">收到激活请求时的回调。</param>
        public ActivationServer(Action onActivate)
        {
            _onActivate = onActivate;
        }

        /// <summary>创建支持命令请求-响应协议的管道服务端。</summary>
        /// <remarks>处理器的返回值按 UTF-8 行文本写回；返回 <c>null</c> 时按旧版激活协议不写回，用于兼容只写不读的客户端。</remarks>
            public ActivationServer(Func<string, string?> commandHandler)
            {
                _onActivate = () => { };
                _commandHandler = commandHandler;
            }

        /// <summary>启动后台监听线程，开始接受命名管道连接。</summary>
        public void Start()
        {
            _running = true;
            _thread = new Thread(ListenLoop)
            {
                IsBackground = true,
                Name = "RoomControl.Tray.Activation"
            };
            _thread.Start();
        }

        /// <summary>停止监听并关闭当前管道以解除阻塞的连接等待。</summary>
        public void Dispose()
        {
            _running = false;
            lock (_syncRoot)
            {
                try
                {
                    if (_pipe != null)
                    {
                        _pipe.Dispose();
                        _pipe = null;
                    }
                }
                catch (Exception)
                {
                    // 忽略管道关闭异常。
                }
            }
        }

        /// <summary>构造托盘管道的显式安全描述符；只授予当前交互用户、管理员和本机服务账号完全控制权。</summary>
        private static PipeSecurity CreatePipeSecurity()
        {
            var security = new PipeSecurity();
            void Allow(SecurityIdentifier sid)
            {
                security.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.FullControl, AccessControlType.Allow));
            }

            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser is not null)
            {
                Allow(currentUser);
            }
            Allow(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
            Allow(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            Allow(new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null));
            Allow(new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null));
            return security;
        }

        /// <summary>串行接受命名管道连接，逐行读取命令并写回响应。</summary>
        /// <remarks>管道最大实例数为 1，一次只处理一个请求；消息帧为 UTF-8 文本行（以换行符分隔），读写均使用 <c>leaveOpen</c> 以便同一连接先读后写。</remarks>
        private void ListenLoop()
        {
            while (_running)
            {
                try
                {
                    // 每次只创建一个服务端实例，处理完即释放并重新创建；显式 ACL 仅允许当前用户、
                    // 管理员与本机服务账号（LocalService/NetworkService/LocalSystem）连接，拒绝其他普通用户。
                    using (var pipe = NamedPipeServerStreamAcl.Create(
                        TrayConstants.ActivatePipeName,
                        PipeDirection.InOut,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.FirstPipeInstance,
                        4096,
                        4096,
                        CreatePipeSecurity(),
                        HandleInheritability.None,
                        0))
                    {
                        lock (_syncRoot)
                        {
                            _pipe = pipe;
                        }

                        pipe.WaitForConnection();
                        string? command;
                        using (var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true))
                        {
                            command = reader.ReadLine();
                        }

                        if (_commandHandler != null)
                        {
                            // 空命令不触发处理器，也不写回响应。
                            var response = string.IsNullOrWhiteSpace(command) ? null : _commandHandler(command.Trim());
                            if (response != null)
                            {
                                try
                                {
                                    // 写回使用无 BOM 的 UTF-8 文本行，与读取方 StreamReader 的帧格式一致。
                                    using (var writer = new StreamWriter(
                                        pipe, new UTF8Encoding(false), 1024, leaveOpen: true))
                                    {
                                        writer.WriteLine(response);
                                        writer.Flush();
                                    }
                                }
                                // 旧版激活客户端只写不读，写回失败不影响托盘。
                                catch (IOException)
                                {
                                }
                            }
                        }
                        else if (_running)
                        {
                            _onActivate();
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (_running)
                    {
                        TrayLog.Warn("托盘激活管道异常：" + ex.Message);
                        Thread.Sleep(500);
                    }
                }
                finally
                {
                    lock (_syncRoot)
                    {
                        _pipe = null;
                    }
                }
            }
        }
    }
}
