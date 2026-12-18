namespace RoomControl.Api.Integrations;

/// <summary>摄像头或其中转服务不可用，API 将其映射为 503 响应。</summary>
public sealed class CameraUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);
