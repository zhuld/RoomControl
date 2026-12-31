using System.Diagnostics.Metrics;

namespace RoomControl.Api.Services;

/// <summary>
/// 运行期计数与指标。计数用于管理端诊断接口，同时通过 <see cref="Meter"/> 暴露给外部采集器。
/// </summary>
public sealed class RoomControlDiagnostics
{
    /// <summary>脉冲指令结果 Meter 计数器，按 result 标签区分成功与失败。</summary>
    private readonly Counter<long> _pulseCounter;
    /// <summary>Join 状态更新条数 Meter 计数器。</summary>
    private readonly Counter<long> _joinUpdateCounter;
    /// <summary>中控连接状态变化次数 Meter 计数器。</summary>
    private readonly Counter<long> _connectionChangeCounter;
    /// <summary>进程内累计的成功脉冲数，供诊断接口读取。</summary>
    private long _pulseSuccess;
    /// <summary>进程内累计的失败脉冲数，供诊断接口读取。</summary>
    private long _pulseFailure;
    /// <summary>进程内累计的 Join 状态更新条数，供诊断接口读取。</summary>
    private long _joinUpdates;
    /// <summary>进程内累计的连接状态变化次数，供诊断接口读取。</summary>
    private long _connectionChanges;

    /// <summary>创建 Meter 并注册脉冲、Join 更新与连接变化三个计数器。</summary>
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

    /// <summary>记录一次数字脉冲发送结果，同时更新进程内计数与 Meter 标签计数。</summary>
    /// <param name="succeeded">指令是否发送成功。</param>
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

    /// <summary>累加一批 Join 状态更新数量；非正数直接忽略。</summary>
    /// <param name="count">本次收到的更新条数。</param>
    public void RecordJoinUpdates(int count)
    {
        if (count <= 0)
        {
            return;
        }

        Interlocked.Add(ref _joinUpdates, count);
        _joinUpdateCounter.Add(count);
    }

    /// <summary>记录一次中控连接状态变化（上线或离线）。</summary>
    public void RecordConnectionChange()
    {
        Interlocked.Increment(ref _connectionChanges);
        _connectionChangeCounter.Add(1);
    }

    /// <summary>原子读取当前进程内累计计数并生成诊断快照。</summary>
    /// <returns>当前的累计计数快照。</returns>
    public DiagnosticsSnapshot Snapshot() =>
        new(
            Interlocked.Read(ref _pulseSuccess),
            Interlocked.Read(ref _pulseFailure),
            Interlocked.Read(ref _joinUpdates),
            Interlocked.Read(ref _connectionChanges));
}

/// <summary>诊断接口返回的累计计数快照。</summary>
/// <param name="PulseSuccess">成功发送的数字脉冲数。</param>
/// <param name="PulseFailure">发送失败的数字脉冲数。</param>
/// <param name="JoinUpdates">累计收到的 Join 状态更新条数。</param>
/// <param name="ConnectionChanges">累计发生的中控连接状态变化次数。</param>
public sealed record DiagnosticsSnapshot(
    long PulseSuccess,
    long PulseFailure,
    long JoinUpdates,
    long ConnectionChanges);
