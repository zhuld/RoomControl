namespace RoomControl.Api.Services;

/// <summary>向单个控制点下发脉冲的发送能力；自动任务与手动任务共用同一实现。</summary>
public interface IControlCommandSender
{
    /// <summary>向指定控制点下发数字脉冲。</summary>
    /// <param name="mappingId">控制点映射主键。</param>
    /// <param name="enforceEnableJoin">是否强制检查使能 Join。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task SendDigitalPulseAsync(Guid mappingId, bool enforceEnableJoin, CancellationToken cancellationToken);
}
