namespace RoomControl.Gateway;

/// <summary>中控当前未连接，无法下发指令。</summary>
public sealed class ControllerNotConnectedException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>连接参数无效；重试不会恢复，网关会放慢重试频率等待配置修正。</summary>
public sealed class ControllerConfigurationException(string message, Exception? innerException = null)
    : Exception(message, innerException);
