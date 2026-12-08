namespace RoomControl.Api.Integrations;

/// <summary>中控链路上一条原始报文的方向。</summary>
public enum AdapterTrafficDirection
{
    Received,
    Sent,
}

/// <summary>适配器在读写链路上捕获到的原始字节，用于管理员实时监视通讯。</summary>
public sealed record AdapterTrafficFrame(AdapterTrafficDirection Direction, byte[] Data);
