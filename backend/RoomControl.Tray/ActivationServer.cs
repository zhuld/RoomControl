using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;

namespace RoomControl.Tray
{
    /// <summary>向已运行的托盘实例发送激活信号（显示设置窗口）。</summary>
    internal static class ActivationClient
    {
        /// <summary>通知已运行的现有实例。</summary>
        public static void NotifyExisting()
        {
            // attempt：循环使用的局部状态或迭代变量。
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    using (var client = new NamedPipeClientStream(".", TrayConstants.ActivatePipeName, PipeDirection.Out))
                    {
                        client.Connect(1000);
                        using (var writer = new StreamWriter(client))
                        {
                            writer.WriteLine("show-settings");
                            writer.Flush();
                        }
                    }

                    return;
                }
                // ex：当前捕获并用于诊断的异常对象。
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
        /// <summary>激活时的回调委托。</summary>
        private readonly Action _onActivate;
            /// <summary>扩展命令处理器；返回非空文本时写回调用方，返回 null 表示不响应。</summary>
            private readonly Func<string, string?>? _commandHandler;
        /// <summary>管道操作的同步锁。</summary>
        private readonly object _syncRoot = new object();
        /// <summary>监听线程。</summary>
        private Thread? _thread;
        /// <summary>当前的管道服务流。</summary>
        private NamedPipeServerStream? _pipe;
        /// <summary>服务器是否正在运行。</summary>
        private volatile bool _running;

        /// <summary>创建激活管道服务端。</summary>
        /// <param name="onActivate">收到激活请求时的回调。</param>
        public ActivationServer(Action onActivate)
        {
            _onActivate = onActivate;
        }

            /// <summary>创建支持命令响应的管道服务端；处理器返回 null 时按旧版激活协议不写回。</summary>
            public ActivationServer(Func<string, string?> commandHandler)
            {
                _onActivate = () => { };
                _commandHandler = commandHandler;
            }

        /// <summary>启动监听线程。</summary>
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

        /// <summary>释放Dispose。</summary>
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

        /// <summary>列出en Loop。</summary>
        private void ListenLoop()
        {
            while (_running)
            {
                try
                {
                    using (var pipe = new NamedPipeServerStream(
                        TrayConstants.ActivatePipeName,
                        PipeDirection.InOut,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.None))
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
                            var response = string.IsNullOrWhiteSpace(command) ? null : _commandHandler(command.Trim());
                            if (response != null)
                            {
                                try
                                {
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
                // ex：当前捕获并用于诊断的异常对象。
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
