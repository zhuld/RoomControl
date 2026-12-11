using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using RoomControl.Api.Integrations;

namespace RoomControl.Api.Services;

/// <summary>一个客户端订阅到的共享摄像头画面流。</summary>
public sealed class CameraStreamSubscription : IDisposable
{
    private readonly Action _onDispose;
    private int _disposed;

    internal CameraStreamSubscription(ChannelReader<byte[]> frames, string contentType, Action onDispose)
    {
        Frames = frames;
        ContentType = contentType;
        _onDispose = onDispose;
    }

    public ChannelReader<byte[]> Frames { get; }

    public string ContentType { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _onDispose();
        }
    }
}

/// <summary>
/// 每个教室只保持一条到摄像头的上游连接，再把完整 MJPEG 帧分发给多个浏览器标签页。
/// 这样多个操作台同时预览时不会重复占用摄像头连接与带宽。
/// </summary>
public sealed class CameraStreamHub(
    HikvisionCameraClient cameraClient,
    IConfiguration configuration,
    RoomControlDiagnostics diagnostics,
    ILogger<CameraStreamHub> logger) : IAsyncDisposable
{
    private const int MaxFrameBytes = 8 * 1024 * 1024;
    private const string NormalizedMultipartContentType = "multipart/x-mixed-replace; boundary=frame";

    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly int _maxViewers = Math.Max(1, configuration.GetValue("Camera:MaxViewersPerRoom", 4));
    // 每个会话对应一条摄像头上游连接，全局上限避免累积请求把摄像头连接数耗尽。
    private readonly int _maxSessions = Math.Max(1, configuration.GetValue("Camera:MaxSessions", 32));
    private readonly TimeSpan _firstFrameTimeout = TimeSpan.FromSeconds(
        Math.Max(1, configuration.GetValue("Camera:FirstFrameTimeoutSeconds", 15)));

    public async Task<CameraStreamSubscription> SubscribeAsync(
        Guid roomId,
        HikvisionCameraSettings settings,
        CancellationToken cancellationToken)
    {
        var key = BuildKey(roomId, settings);
        if (!_sessions.ContainsKey(key) && _sessions.Count >= _maxSessions)
        {
            diagnostics.RecordCameraSessionRejected();
            throw new CameraUnavailableException(
                $"同时预览的摄像头数量已达上限（{_maxSessions}），请先关闭其他教室的预览。");
        }

        var session = _sessions.GetOrAdd(
            key,
            _ => new Session(
                cameraClient,
                settings,
                _maxViewers,
                _firstFrameTimeout,
                diagnostics,
                logger,
                closed => Remove(key, closed)));
        return await session.SubscribeAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var session in _sessions.Values)
        {
            session.Close();
            await session.Completion;
        }
    }

    private void Remove(string key, Session session)
    {
        if (_sessions.TryGetValue(key, out var current) && ReferenceEquals(current, session))
        {
            _sessions.TryRemove(key, out _);
        }
    }

    private static string BuildKey(Guid roomId, HikvisionCameraSettings settings)
    {
        // 配置变化时使用新会话；密钥只参与内存哈希，不写入日志或磁盘。
        var fingerprint = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{settings.Host}|{settings.Port}|{settings.Channel}|{settings.Stream}|{settings.Username}|{settings.Password}"));
        return $"{roomId:N}:{Convert.ToHexString(fingerprint)}";
    }

    private sealed class Session : IAsyncDisposable
    {
        private readonly HikvisionCameraClient _cameraClient;
        private readonly HikvisionCameraSettings _settings;
        private readonly int _maxViewers;
        private readonly TimeSpan _firstFrameTimeout;
        private readonly RoomControlDiagnostics _diagnostics;
        private readonly ILogger _logger;
        private readonly Action<Session> _onClosed;
        private readonly object _gate = new();
        private readonly List<Subscriber> _subscribers = [];
        private readonly CancellationTokenSource _lifetime = new();
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _pump;
        private byte[]? _lastFrame;
        private string _contentType = "application/octet-stream";
        private bool _closed;
        private bool _pumpStarted;

        public Session(
            HikvisionCameraClient cameraClient,
            HikvisionCameraSettings settings,
            int maxViewers,
            TimeSpan firstFrameTimeout,
            RoomControlDiagnostics diagnostics,
            ILogger logger,
            Action<Session> onClosed)
        {
            _cameraClient = cameraClient;
            _settings = settings;
            _maxViewers = maxViewers;
            _firstFrameTimeout = firstFrameTimeout;
            _diagnostics = diagnostics;
            _logger = logger;
            _onClosed = onClosed;
        }

        public Task Completion => _pump ?? Task.CompletedTask;

        public async Task<CameraStreamSubscription> SubscribeAsync(CancellationToken cancellationToken)
        {
            Subscriber subscriber;
            lock (_gate)
            {
                if (_closed)
                {
                    throw new CameraUnavailableException("摄像头预览已关闭，请重新打开。");
                }

                if (_subscribers.Count >= _maxViewers)
                {
                    throw new CameraUnavailableException($"该教室同时观看摄像头的人数已达上限（{_maxViewers}）。");
                }

                subscriber = new Subscriber();
                _subscribers.Add(subscriber);
                if (_lastFrame is not null)
                {
                    subscriber.Channel.Writer.TryWrite(_lastFrame);
                }

                if (_pump is null)
                {
                    _pumpStarted = true;
                    _diagnostics.RecordCameraSessionStarted();
                    _pump = Task.Run(PumpAsync, CancellationToken.None);
                }
            }

            try
            {
                // 首帧或上游错误到达后再返回，让端点能把连接失败映射为 503；
                // 摄像头连通却长期不出图时不能无限等待，否则请求会一直占住连接。
                await _started.Task.WaitAsync(_firstFrameTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                Remove(subscriber);
                throw new CameraUnavailableException(
                    $"摄像头 {_settings.Host}:{_settings.Port} 在 {_firstFrameTimeout.TotalSeconds:0} 秒内没有返回画面，请检查通道号与码流。");
            }
            catch
            {
                Remove(subscriber);
                throw;
            }

            return new CameraStreamSubscription(subscriber.Channel.Reader, _contentType, () => Remove(subscriber));
        }

        public void Close()
        {
            Subscriber[] subscribers;
            var countedSession = false;
            lock (_gate)
            {
                if (_closed)
                {
                    return;
                }

                _closed = true;
                countedSession = _pumpStarted;
                _pumpStarted = false;
                subscribers = [.. _subscribers];
                _subscribers.Clear();
                _lifetime.Cancel();
            }

            if (countedSession)
            {
                _diagnostics.RecordCameraSessionEnded();
            }

            foreach (var subscriber in subscribers)
            {
                subscriber.Complete();
            }

            _onClosed(this);
        }

        public async ValueTask DisposeAsync()
        {
            Close();
            if (_pump is not null)
            {
                await _pump;
            }

            _lifetime.Dispose();
        }

        private void Remove(Subscriber subscriber)
        {
            var shouldClose = false;
            lock (_gate)
            {
                if (_subscribers.Remove(subscriber) && _subscribers.Count == 0)
                {
                    shouldClose = true;
                }
            }

            subscriber.Complete();
            if (shouldClose)
            {
                Close();
            }
        }

        private async Task PumpAsync()
        {
            try
            {
                using var preview = await _cameraClient.OpenPreviewAsync(_settings, _lifetime.Token);
                var boundary = GetBoundary(preview.ContentType);
                if (boundary is null)
                {
                    _contentType = preview.ContentType;
                    await PumpRawAsync(preview.Content, _lifetime.Token);
                }
                else
                {
                    _contentType = NormalizedMultipartContentType;
                    await PumpMultipartAsync(preview.Content, boundary, _lifetime.Token);
                }

                _started.TrySetException(new CameraUnavailableException("摄像头预览流已结束。"));
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                _started.TrySetCanceled(_lifetime.Token);
            }
            catch (Exception exception)
            {
                _started.TrySetException(exception);
                if (!_lifetime.IsCancellationRequested)
                {
                    _logger.LogWarning(
                        exception,
                        "摄像头 {Host}:{Port} 预览流中断",
                        _settings.Host,
                        _settings.Port);
                }
            }
            finally
            {
                Close();
            }
        }

        private async Task PumpRawAsync(Stream content, CancellationToken cancellationToken)
        {
            var buffer = new byte[32 * 1024];
            while (true)
            {
                var read = await content.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    return;
                }

                Publish(buffer.AsSpan(0, read).ToArray());
            }
        }

        private async Task PumpMultipartAsync(Stream content, string boundary, CancellationToken cancellationToken)
        {
            var reader = new MultipartReader(boundary, content);
            while (await reader.ReadNextSectionAsync(cancellationToken) is { } section)
            {
                var frame = await ReadFrameAsync(section.Body, cancellationToken);
                if (frame.Length > 0)
                {
                    Publish(BuildFrame(frame));
                }
            }
        }

        private static async Task<byte[]> ReadFrameAsync(Stream body, CancellationToken cancellationToken)
        {
            using var frame = new MemoryStream();
            var buffer = new byte[16 * 1024];
            while (true)
            {
                var read = await body.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    break;
                }

                if (frame.Length + read > MaxFrameBytes)
                {
                    throw new CameraUnavailableException("摄像头单帧数据超过 8 MB，已中止预览。");
                }

                frame.Write(buffer, 0, read);
            }

            return frame.ToArray();
        }

        private static byte[] BuildFrame(byte[] jpeg)
        {
            // MultipartReader 已去掉原始分隔符；重新封装成浏览器可连续播放的固定边界帧。
            var header = Encoding.ASCII.GetBytes("--frame\r\nContent-Type: image/jpeg\r\n\r\n");
            var footer = Encoding.ASCII.GetBytes("\r\n");
            var frame = new byte[header.Length + jpeg.Length + footer.Length];
            header.CopyTo(frame, 0);
            jpeg.CopyTo(frame, header.Length);
            footer.CopyTo(frame, header.Length + jpeg.Length);
            return frame;
        }

        private void Publish(byte[] frame)
        {
            Subscriber[] subscribers;
            lock (_gate)
            {
                if (_closed)
                {
                    return;
                }

                _lastFrame = frame;
                subscribers = [.. _subscribers];
            }

            foreach (var subscriber in subscribers)
            {
                subscriber.Channel.Writer.TryWrite(frame);
            }

            _started.TrySetResult();
        }

        private static string? GetBoundary(string contentType)
        {
            if (!MediaTypeHeaderValue.TryParse(contentType, out var mediaType) ||
                !(mediaType.MediaType.Value ?? string.Empty).StartsWith("multipart/", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var boundary = mediaType.Boundary.Value?.Trim('"');
            if (string.IsNullOrWhiteSpace(boundary))
            {
                return null;
            }

            // MultipartReader 会自行补 "--" 前缀，部分摄像头在 boundary 参数里已带两个连字符。
            return boundary.StartsWith("--", StringComparison.Ordinal) ? boundary[2..] : boundary;
        }

        private sealed class Subscriber
        {
            public Channel<byte[]> Channel { get; } = System.Threading.Channels.Channel.CreateBounded<byte[]>(
                new BoundedChannelOptions(8)
                {
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.DropWrite
                });

            public void Complete() => Channel.Writer.TryComplete();
        }
    }
}
