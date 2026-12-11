using System.Diagnostics.Metrics;

namespace RoomControl.Api.Services;

/// <summary>
/// 运行期计数与指标。计数用于管理端诊断接口，同时通过 <see cref="Meter"/> 暴露给外部采集器。
/// </summary>
public sealed class RoomControlDiagnostics
{
    private readonly Counter<long> _pulseCounter;
    private readonly Counter<long> _joinUpdateCounter;
    private readonly Counter<long> _connectionChangeCounter;
    private long _pulseSuccess;
    private long _pulseFailure;
    private long _joinUpdates;
    private long _connectionChanges;
    private long _cameraSessions;
    private long _cameraSessionsRejected;

    public RoomControlDiagnostics()
    {
        // 持有 Meter 实例，避免被 GC 回收导致外部采集器失去订阅。
        var meter = new Meter("RoomControl", "1.0");
        _pulseCounter = meter.CreateCounter<long>(
            "roomcontrol.pulses", "count", "Digital pulse commands sent to controllers");
        _joinUpdateCounter = meter.CreateCounter<long>(
            "roomcontrol.join_updates", "count", "Join state updates received from controllers");
        _connectionChangeCounter = meter.CreateCounter<long>(
            "roomcontrol.connection_changes", "count", "Controller online/offline transitions");
    }

    public void RecordPulse(bool succeeded)
    {
        if (succeeded)
        {
            Interlocked.Increment(ref _pulseSuccess);
        }
        else
        {
            Interlocked.Increment(ref _pulseFailure);
        }

        _pulseCounter.Add(1, new KeyValuePair<string, object?>("result", succeeded ? "success" : "failure"));
    }

    public void RecordJoinUpdate() => RecordJoinUpdates(1);

    public void RecordJoinUpdates(int count)
    {
        if (count <= 0)
        {
            return;
        }

        Interlocked.Add(ref _joinUpdates, count);
        _joinUpdateCounter.Add(count);
    }

    public void RecordConnectionChange()
    {
        Interlocked.Increment(ref _connectionChanges);
        _connectionChangeCounter.Add(1);
    }

    /// <summary>共享摄像头会话开始（每个会话对应一条摄像头上游连接）。</summary>
    public void RecordCameraSessionStarted() => Interlocked.Increment(ref _cameraSessions);

    /// <summary>共享摄像头会话结束。</summary>
    public void RecordCameraSessionEnded() => Interlocked.Decrement(ref _cameraSessions);

    /// <summary>因达到全局会话上限而拒绝的预览请求。</summary>
    public void RecordCameraSessionRejected() => Interlocked.Increment(ref _cameraSessionsRejected);

    public DiagnosticsSnapshot Snapshot() =>
        new(
            Interlocked.Read(ref _pulseSuccess),
            Interlocked.Read(ref _pulseFailure),
            Interlocked.Read(ref _joinUpdates),
            Interlocked.Read(ref _connectionChanges),
            Interlocked.Read(ref _cameraSessions),
            Interlocked.Read(ref _cameraSessionsRejected));
}

public sealed record DiagnosticsSnapshot(
    long PulseSuccess,
    long PulseFailure,
    long JoinUpdates,
    long ConnectionChanges,
    long CameraSessions,
    long CameraSessionsRejected);
