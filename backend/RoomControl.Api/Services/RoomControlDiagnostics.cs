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

    public DiagnosticsSnapshot Snapshot() =>
        new(
            Interlocked.Read(ref _pulseSuccess),
            Interlocked.Read(ref _pulseFailure),
            Interlocked.Read(ref _joinUpdates),
            Interlocked.Read(ref _connectionChanges));
}

public sealed record DiagnosticsSnapshot(
    long PulseSuccess,
    long PulseFailure,
    long JoinUpdates,
    long ConnectionChanges);
