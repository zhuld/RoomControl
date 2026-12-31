namespace RoomControl.Api.Contracts;

/// <summary>摄像头 WebRTC 播放失败时返回的中文错误，供前端直接展示并判断是否可重试。</summary>
/// <param name="Code">稳定的错误代码，供前端分支与诊断使用。</param>
/// <param name="Message">面向操作人员的中文错误说明与排查建议，不透出 MediaMTX 英文原文。</param>
/// <param name="Retryable">是否建议用户直接点击重新连接后重试。</param>
public sealed record CameraPlaybackErrorResponse(string Code, string Message, bool Retryable);
