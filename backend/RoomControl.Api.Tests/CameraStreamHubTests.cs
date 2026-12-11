using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RoomControl.Api.Integrations;
using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证多个浏览器标签共享同一条摄像头上游连接，并限制观看人数与会话总数。</summary>
public sealed class CameraStreamHubTests
{
    [Fact]
    public async Task ConcurrentSubscribersReuseOneUpstreamConnection()
    {
        var payload = Encoding.ASCII.GetBytes(
            "--frame\r\nContent-Type: image/jpeg\r\nContent-Length: 3\r\n\r\nabc\r\n" +
            "--frame\r\nContent-Type: image/jpeg\r\nContent-Length: 3\r\n\r\ndef\r\n" +
            "--frame\r\n");
        var handler = new CountingHandler(payload);
        using var client = new HikvisionCameraClient(handler);
        var diagnostics = new RoomControlDiagnostics();
        await using var hub = new CameraStreamHub(
            client,
            BuildConfiguration(maxViewers: 4),
            diagnostics,
            NullLogger<CameraStreamHub>.Instance);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var settings = new HikvisionCameraSettings("127.0.0.1", 80, 1, 2, "admin", "password");
        var roomId = Guid.NewGuid();

        using var first = await hub.SubscribeAsync(roomId, settings, cancellation.Token);
        using var second = await hub.SubscribeAsync(roomId, settings, cancellation.Token);

        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(1, diagnostics.Snapshot().CameraSessions);
        var firstFrame = await first.Frames.ReadAsync(cancellation.Token);
        var secondFrame = await second.Frames.ReadAsync(cancellation.Token);
        Assert.Contains("Content-Type: image/jpeg", Encoding.ASCII.GetString(firstFrame));
        Assert.Contains("Content-Type: image/jpeg", Encoding.ASCII.GetString(secondFrame));
    }

    [Fact]
    public async Task RejectsSubscriberAboveConfiguredLimit()
    {
        var payload = Encoding.ASCII.GetBytes(
            "--frame\r\nContent-Type: image/jpeg\r\nContent-Length: 3\r\n\r\nabc\r\n" +
            "--frame\r\n");
        var handler = new CountingHandler(payload);
        using var client = new HikvisionCameraClient(handler);
        await using var hub = new CameraStreamHub(
            client,
            BuildConfiguration(maxViewers: 1),
            new RoomControlDiagnostics(),
            NullLogger<CameraStreamHub>.Instance);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var roomId = Guid.NewGuid();
        var settings = new HikvisionCameraSettings("127.0.0.1", 80, 1, 2, "admin", "password");

        using var first = await hub.SubscribeAsync(roomId, settings, cancellation.Token);
        var exception = await Assert.ThrowsAsync<CameraUnavailableException>(
            () => hub.SubscribeAsync(roomId, settings, cancellation.Token));
        Assert.Contains("上限", exception.Message);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task RejectsNewSessionAboveGlobalSessionLimit()
    {
        var payload = Encoding.ASCII.GetBytes(
            "--frame\r\nContent-Type: image/jpeg\r\nContent-Length: 3\r\n\r\nabc\r\n" +
            "--frame\r\n");
        var handler = new CountingHandler(payload);
        using var client = new HikvisionCameraClient(handler);
        var diagnostics = new RoomControlDiagnostics();
        await using var hub = new CameraStreamHub(
            client,
            BuildConfiguration(maxViewers: 4, maxSessions: 1),
            diagnostics,
            NullLogger<CameraStreamHub>.Instance);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var settings = new HikvisionCameraSettings("127.0.0.1", 80, 1, 2, "admin", "password");

        using var first = await hub.SubscribeAsync(Guid.NewGuid(), settings, cancellation.Token);
        var exception = await Assert.ThrowsAsync<CameraUnavailableException>(
            () => hub.SubscribeAsync(Guid.NewGuid(), settings, cancellation.Token));

        Assert.Contains("上限", exception.Message);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(1, diagnostics.Snapshot().CameraSessionsRejected);
    }

    [Fact]
    public async Task FirstFrameTimeoutReportsUnavailableInsteadOfHanging()
    {
        // 上游已建立连接但一直不出图：必须按首帧超时失败，而不是让请求悬挂。
        var handler = new CountingHandler([]);
        using var client = new HikvisionCameraClient(handler);
        await using var hub = new CameraStreamHub(
            client,
            BuildConfiguration(maxViewers: 4, firstFrameTimeoutSeconds: 1),
            new RoomControlDiagnostics(),
            NullLogger<CameraStreamHub>.Instance);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var settings = new HikvisionCameraSettings("127.0.0.1", 80, 1, 2, "admin", "password");

        var exception = await Assert.ThrowsAsync<CameraUnavailableException>(
            () => hub.SubscribeAsync(Guid.NewGuid(), settings, cancellation.Token));

        Assert.Contains("没有返回画面", exception.Message);
    }

    private static IConfiguration BuildConfiguration(
        int maxViewers,
        int maxSessions = 32,
        int firstFrameTimeoutSeconds = 15) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Camera:MaxViewersPerRoom"] = maxViewers.ToString(),
                ["Camera:MaxSessions"] = maxSessions.ToString(),
                ["Camera:FirstFrameTimeoutSeconds"] = firstFrameTimeoutSeconds.ToString()
            })
            .Build();

    private sealed class CountingHandler(byte[] payload) : HttpMessageHandler
    {
        private int _requestCount;

        public int RequestCount => Volatile.Read(ref _requestCount);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new BlockingStream(payload))
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("multipart/x-mixed-replace")
            {
                Parameters = { new NameValueHeaderValue("boundary", "frame") }
            };
            return Task.FromResult(response);
        }
    }

    private sealed class BlockingStream(byte[] data) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < data.Length)
            {
                var count = Math.Min(buffer.Length, data.Length - _position);
                data.AsMemory(_position, count).CopyTo(buffer);
                _position += count;
                return count;
            }

            // 模拟长连接：数据读完就等待取消，而不是返回 0 让预览结束。
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
