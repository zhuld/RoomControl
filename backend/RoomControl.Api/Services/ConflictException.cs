namespace RoomControl.Api.Services;

/// <summary>业务规则或资源状态冲突时抛出，API 将其映射为 409 响应。</summary>
public sealed class ConflictException(string message, Exception? innerException = null)
    : Exception(message, innerException);
