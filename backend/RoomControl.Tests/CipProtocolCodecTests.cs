using RoomControl.Gateway;

namespace RoomControl.Api.Tests;

/// <summary>验证 CIP Raw 报文编码、Join 解析及协议边界条件。</summary>
public sealed class CipProtocolCodecTests
{
    /// <summary>执行构造Sign On_Uses Short Format And Places Ipid In Expected Payload Byte处理。</summary>
    [Fact]
    public void BuildSignOn_UsesShortFormatAndPlacesIpidInExpectedPayloadByte()
    {
        // message：协议或日志中构造的消息。
        var message = CipProtocolCodec.BuildSignOn(3);

        Assert.Equal(0x0A, message[0]);
        Assert.Equal(0x00, message[1]);
        Assert.Equal(11, message[2]);
        Assert.Equal(3, message[4]);
    }

    /// <summary>执行构造Digital Pulse Command_Uses Button Join Event For Press And Release处理。</summary>
    [Fact]
    public void BuildDigitalPulseCommand_UsesButtonJoinEventForPressAndRelease()
    {
        // message：协议或日志中构造的消息。
        var message = CipProtocolCodec.BuildDigitalPulseCommand(5);

        Assert.Equal(
            new byte[]
            {
                0x05, 0x00, 0x06, 0x00, 0x00, 0x03, 0x27, 0x04, 0x00,
                0x05, 0x00, 0x06, 0x00, 0x00, 0x03, 0x27, 0x04, 0x80
            },
            message);
    }

    /// <summary>执行解析Join Update_Parses Digital Analog And Serial Joins处理。</summary>
    [Fact]
    public void ParseJoinUpdate_ParsesDigitalAnalogAndSerialJoins()
    {
        // digital：保存digital值。
        var digital = CipProtocolCodec.ParseJoinUpdate(
            new CipMessage(0x05, [0x00, 0x00, 0x03, 0x00, 0x04, 0x00]));
        // analog：保存analog值。
        var analog = CipProtocolCodec.ParseJoinUpdate(
            new CipMessage(0x05, [0x00, 0x00, 0x05, 0x14, 0x00, 0x04, 0x01, 0xF4]));
        // serial：保存serial值。
        var serial = CipProtocolCodec.ParseJoinUpdate(
            new CipMessage(0x12, [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x64, 0x03, 0x4F, 0x4B]));

        Assert.Equal(new AdapterJoinUpdate(5, true), digital);
        Assert.Equal(AdapterJoinUpdate.Analog(5, 500), analog);
        Assert.Equal(AdapterJoinUpdate.Serial(101, "OK"), serial);
    }

    /// <summary>执行构造Analog And Serial Commands_Use Cip Join Layouts处理。</summary>
    [Fact]
    public void BuildAnalogAndSerialCommands_UseCipJoinLayouts()
    {
        Assert.Equal(
            new byte[] { 0x05, 0x00, 0x08, 0x00, 0x00, 0x05, 0x14, 0x00, 0x04, 0x01, 0xF4 },
            CipProtocolCodec.BuildAnalogCommand(5, 500));
        Assert.Equal(
            new byte[]
            {
                0x12, 0x00, 0x0A, 0x00, 0x00, 0x00, 0x06, 0x34, 0x00, 0x64, 0x03, 0x4F, 0x4B
            },
            CipProtocolCodec.BuildSerialCommand(101, "OK"));
    }

    /// <summary>执行构造Analog And Serial Commands_Validate Join Range And Ascii Payload处理。</summary>
    [Fact]
    public void BuildAnalogAndSerialCommands_ValidateJoinRangeAndAsciiPayload()
    {
        Assert.Equal((byte)0xFF, CipProtocolCodec.BuildAnalogCommand(65536, ushort.MaxValue)[7]);
        Assert.Throws<ArgumentOutOfRangeException>(() => CipProtocolCodec.BuildAnalogCommand(65537, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => CipProtocolCodec.BuildSerialCommand(0, ""));
        Assert.Throws<ArgumentException>(() => CipProtocolCodec.BuildSerialCommand(1, "你好"));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => CipProtocolCodec.BuildSerialCommand(1, new string('A', 248)));
    }

    /// <summary>判断是否满足Is Update Ended_Matches Update Ended Marker Only条件。</summary>
    [Fact]
    public void IsUpdateEnded_MatchesUpdateEndedMarkerOnly()
    {
        Assert.True(CipProtocolCodec.IsUpdateEnded(new CipMessage(0x05, [0x00, 0x00, 0x02, 0x03, 0x16])));
        Assert.False(CipProtocolCodec.IsUpdateEnded(new CipMessage(0x05, [0x00, 0x00, 0x02, 0x03, 0x1C])));
        Assert.False(CipProtocolCodec.IsUpdateEnded(new CipMessage(0x05, [0x00, 0x00, 0x03, 0x00, 0x04, 0x00])));
    }

    /// <summary>判断是否满足Is Accepted_Matches Controller Reply条件。</summary>
    [Fact]
    public void IsAccepted_MatchesControllerReply()
    {
        Assert.True(CipProtocolCodec.IsAccepted(new CipMessage(0x02, [0x00, 0x00, 0x00, 0x03])));
        Assert.True(CipProtocolCodec.IsAccepted(new CipMessage(0x02, [0x00, 0x00, 0x00])));
        Assert.True(CipProtocolCodec.IsAccepted(new CipMessage(0x02, [0x00, 0x00, 0x00, 0x1F])));
        Assert.False(CipProtocolCodec.IsAccepted(new CipMessage(0x02, [0x00, 0x00])));
        Assert.False(CipProtocolCodec.IsAccepted(new CipMessage(0x02, [0x00, 0x00, 0x01])));
        Assert.False(CipProtocolCodec.IsAccepted(new CipMessage(0x05, [0x00, 0x00, 0x00])));
    }

    /// <summary>执行构造Digital Pulse Command_Rejects Out Of Range Numbers处理。</summary>
    [Fact]
    public void BuildDigitalPulseCommand_RejectsOutOfRangeNumbers()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => CipProtocolCodec.BuildDigitalPulseCommand(0));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => CipProtocolCodec.BuildDigitalPulseCommand(32769));
    }

    /// <summary>执行Describe Raw_Splits Pulse Into Press And Release的具体处理。</summary>
    [Fact]
    public void DescribeRaw_SplitsPulseIntoPressAndRelease()
    {
        Assert.Equal(
            "按键 Join 5 按下；按键 Join 5 释放",
            CipProtocolCodec.DescribeRaw(CipProtocolCodec.BuildDigitalPulseCommand(5)));
    }

    /// <summary>执行Describe Raw_Describes Sign On And State Replay的具体处理。</summary>
    [Fact]
    public void DescribeRaw_DescribesSignOnAndStateReplay()
    {
        Assert.Equal("注册到IPID 3", CipProtocolCodec.DescribeRaw(CipProtocolCodec.BuildSignOn(3)));
        Assert.Equal("请求状态回放", CipProtocolCodec.DescribeRaw(CipProtocolCodec.BuildUpdateRequest()));
        Assert.Equal(
            "状态回放结束",
            CipProtocolCodec.DescribeRaw([0x05, 0x00, 0x05, 0x00, 0x00, 0x02, 0x03, 0x16]));
    }

    /// <summary>执行Describe Raw_Describes Digital Join Level的具体处理。</summary>
    [Fact]
    public void DescribeRaw_DescribesDigitalJoinLevel()
    {
        Assert.Equal(
            "Join 5 = 高电平",
            CipProtocolCodec.DescribeRaw([0x05, 0x00, 0x06, 0x00, 0x00, 0x03, 0x00, 0x04, 0x00]));
        Assert.Equal(
            "Join 5 = 低电平",
            CipProtocolCodec.DescribeRaw([0x05, 0x00, 0x06, 0x00, 0x00, 0x03, 0x00, 0x04, 0x80]));
    }

    /// <summary>执行Describe Raw_Describes Analog And Serial Values的具体处理。</summary>
    [Fact]
    public void DescribeRaw_DescribesAnalogAndSerialValues()
    {
        Assert.Equal(
            "模拟 Join 5 = 500",
            CipProtocolCodec.DescribeRaw([0x05, 0x00, 0x08, 0x00, 0x00, 0x05, 0x14, 0x00, 0x04, 0x01, 0xF4]));
        Assert.Equal(
            "串口 Join 101 = OK",
            CipProtocolCodec.DescribeRaw([0x12, 0x00, 0x0A, 0, 0, 0, 0x06, 0x34, 0, 0x64, 3, 0x4F, 0x4B]));
    }

    [Theory]
    [InlineData(new byte[] { 0x0D, 0x00, 0x00 }, "心跳请求")]
    [InlineData(new byte[] { 0x0E, 0x00, 0x02, 0x00, 0x00 }, "心跳应答")]
    /// <summary>执行Describe Raw_Identifies Common Frames的具体处理。</summary>
    [InlineData(new byte[] { 0x02, 0x00, 0x04, 0x00, 0x00, 0x00, 0x03 }, "注册应答：已接受")]
    /// <summary>执行Describe Raw_Identifies Common Frames的具体处理。</summary>
    [InlineData(new byte[] { 0x02, 0x00, 0x03, 0xFF, 0xFF, 0x02 }, "注册应答：已拒绝")]
    public void DescribeRaw_IdentifiesCommonFrames(byte[] raw, string expected)
    {
        Assert.Equal(expected, CipProtocolCodec.DescribeRaw(raw));
    }

    /// <summary>执行Describe Raw_Reports Truncated Data的具体处理。</summary>
    [Fact]
    public void DescribeRaw_ReportsTruncatedData()
    {
        Assert.Equal("无法解析（2 字节）", CipProtocolCodec.DescribeRaw([0x0D, 0x00]));
    }
}
