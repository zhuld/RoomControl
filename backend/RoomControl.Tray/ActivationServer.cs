using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;

namespace RoomControl.Tray
{
    internal static class ActivationClient
    {
        public static void NotifyExisting()
        {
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

    internal sealed class ActivationServer : IDisposable
    {
        private readonly Action _onActivate;
        private readonly object _syncRoot = new object();
        private Thread? _thread;
        private NamedPipeServerStream? _pipe;
        private volatile bool _running;

        public ActivationServer(Action onActivate)
        {
            _onActivate = onActivate;
        }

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

        private void ListenLoop()
        {
            while (_running)
            {
                try
                {
                    using (var pipe = new NamedPipeServerStream(
                        TrayConstants.ActivatePipeName,
                        PipeDirection.In,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.None))
                    {
                        lock (_syncRoot)
                        {
                            _pipe = pipe;
                        }

                        pipe.WaitForConnection();
                        using (var reader = new StreamReader(pipe))
                        {
                            reader.ReadLine();
                        }

                        if (_running)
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
