using System.Diagnostics.Metrics;

namespace RoomControl.Api.Services;

/// <summary>
/// 运行期计数与指标。计数用于管理端诊断接口，同时通过 <see cref="Meter"/> 暴露给外部采集器。
/// </summary>
public sealed class RoomControlDiagnostics
{
    /// <summary>保存所属实例的pulse Counter状态。</summary>
    private readonly Counter<long> _pulseCounter;
    /// <summary>保存所属实例的join Update Counter状态。</summary>
    private readonly Counter<long> _joinUpdateCounter;
    /// <summary>保存所属实例的connection Change Counter状态。</summary>
    private readonly Counter<long> _connectionChangeCounter;
    /// <summary>保存所属实例的pulse Success状态。</summary>
    private long _pulseSuccess;
    /// <summary>保存所属实例的pulse Failure状态。</summary>
    private long _pulseFailure;
    /// <summary>保存所属实例的join Updates状态。</summary>
    private long _joinUpdates;
    /// <summary>保存所属实例的connection Changes状态。</summary>
    private long _connectionChanges;

    /// <summary>执行Room Control Diagnostics的具体处理。</summary>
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

    /// <summary>执行Record Pulse的具体处理。</summary>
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

    /// <summary>执行Record Join Updates的具体处理。</summary>
    public void RecordJoinUpdates(int count)
    {
        if (count <= 0)
        {
            return;
        }

        Interlocked.Add(ref _joinUpdates, count);
        _joinUpdateCounter.Add(count);
    }

    /// <summary>执行Record Connection Change的具体处理。</summary>
    public void RecordConnectionChange()
    {
        Interlocked.Increment(ref _connectionChanges);
        _connectionChangeCounter.Add(1);
    }

    /// <summary>执行Snapshot的具体处理。</summary>
    public DiagnosticsSnapshot Snapshot() =>
        new(
            Interlocked.Read(ref _pulseSuccess),
            Interlocked.Read(ref _pulseFailure),
            Interlocked.Read(ref _joinUpdates),
            Interlocked.Read(ref _connectionChanges));
}

/// <summary>表示Diagnostics Snapshot相关的数据和职责。</summary>
/// <summary>执行Diagnostics Snapshot的具体处理。</summary>
public sealed record DiagnosticsSnapshot(
    long PulseSuccess,
    long PulseFailure,
    long JoinUpdates,
    long ConnectionChanges);
