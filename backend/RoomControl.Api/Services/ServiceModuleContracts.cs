namespace RoomControl.Api.Services;

/// <summary>服务模块标识，与状态接口返回的模块名称保持一致。</summary>
public static class ServiceModuleIds
{
    /// <summary>核心 API 服务模块标识。</summary>
    public const string Api = "api";
    /// <summary>独立媒体服务模块标识。</summary>
    public const string Media = "media";
    /// <summary>CIP 控制器网关模块标识。</summary>
    public const string ControllerGateway = "controller-gateway";
    /// <summary>独立实时状态宿主模块标识。</summary>
    public const string Realtime = "realtime";
    /// <summary>独立定时任务宿主模块标识。</summary>
    public const string Scheduler = "scheduler";
    /// <summary>由媒体宿主托管的 MediaMTX 进程模块标识。</summary>
    public const string MediaMtx = "mediamtx";
}

/// <summary>状态页可下发的模块控制操作。</summary>
public enum ModuleControlAction
{
    /// <summary>启动模块。</summary>
    Start,
    /// <summary>停止模块。</summary>
    Stop,
    /// <summary>重启模块。</summary>
    Restart
}

/// <summary>模块控制结果；Pending 表示操作已受理但服务即将中断，需要稍后重新读取状态。</summary>
/// <param name="Pending">是否属于异步受理且当前进程即将中断的操作。</param>
/// <param name="Message">面向用户的结果说明。</param>
public sealed record ModuleControlResult(bool Pending, string Message);

/// <summary>模块控制执行失败（如外部进程无法启动或服务控制命令失败）。</summary>
/// <param name="message">错误说明。</param>
/// <param name="innerException">导致失败的内部异常。</param>
public sealed class ModuleControlException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>向本机托盘管理器发送控制命令并读取单行响应。</summary>
public interface ITrayCommandClient
{
    /// <summary>向托盘管理器发送单行控制命令并读取单行响应。</summary>
    /// <param name="command">命令文本，如 module 命令。</param>
    /// <param name="timeout">连接、写入与读取的总超时时间。</param>
    /// <param name="cancellationToken">调用方取消令牌。</param>
    /// <returns>托盘管理器返回的单行响应，无响应时为 null。</returns>
    /// <remarks>超时抛出 <see cref="TimeoutException"/>，连接失败等 I/O 异常向上传播。</remarks>
    Task<string?> SendAsync(string command, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>控制独立宿主模块或 API 自身：服务模式直接操作 Windows 服务，托盘模式委托托盘管理器。</summary>
public interface IModuleHostController
{
    /// <summary>对指定模块执行启动、停止或重启。</summary>
    /// <param name="moduleId">模块标识，见 <see cref="ServiceModuleIds"/>。</param>
    /// <param name="action">控制操作。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>控制结果；API 自身停止/重启时 Pending 为 true。</returns>
    /// <remarks>模块为进程内模式、状态冲突或外部环境不可用时抛出 <see cref="ConflictException"/>；执行失败抛出 <see cref="ModuleControlException"/>。</remarks>
    Task<ModuleControlResult> ControlAsync(
        string moduleId,
        ModuleControlAction action,
        CancellationToken cancellationToken);
}
