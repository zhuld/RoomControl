namespace RoomControl.Api.Services;

/// <summary>向单个控制点下发脉冲的发送能力；定时任务与手动任务共用同一实现。</summary>
public interface IControlCommandSender
{
    /// <summary>向指定控制点下发数字脉冲。</summary>
    /// <param name="mappingId">控制点映射主键。</param>
    /// <param name="enforceEnableJoin">是否强制检查使能 Join 后才发送。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>脉冲发送完成的任务。</returns>
    /// <remarks>控制点不存在、类型不匹配或下发失败时抛出异常，由调用方按目标记录失败结果。</remarks>
    Task SendDigitalPulseAsync(Guid mappingId, bool enforceEnableJoin, CancellationToken cancellationToken);
}
