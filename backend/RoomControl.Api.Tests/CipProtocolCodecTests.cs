using RoomControl.Api.Integrations;

namespace RoomControl.Api.Tests;

/// <summary>验证 CIP Raw 报文编码、Join 解析及协议边界条件。</summary>
public sealed class CipProtocolCodecTests
{
    [Fact]
    public void BuildSignOn_UsesShortFormatAndPlacesIpidInExpectedPayloadByte()
    {
        var message = CipProtocolCodec.BuildSignOn(3);

        Assert.Equal(0x0A, message[0]);
        Assert.Equal(0x00, message[1]);
        Assert.Equal(11, message[2]);
        Assert.Equal(3, message[4]);
    }

    [Fact]
    public void BuildDigitalPulseCommand_UsesButtonJoinEventForPressAndRelease()
    {
        var message = CipProtocolCodec.BuildDigitalPulseCommand(5);

        Assert.Equal(
            new byte[]
            {
                0x05, 0x00, 0x06, 0x00, 0x00, 0x03, 0x27, 0x04, 0x00,
                0x05, 0x00, 0x06, 0x00, 0x00, 0x03, 0x27, 0x04, 0x80
            },
            message);
    }

    [Fact]
    public void ParseJoinUpdate_ParsesDigitalJoinAndIgnoresOtherJoinTypes()
    {
        var digital = CipProtocolCodec.ParseJoinUpdate(
            new CipMessage(0x05, [0x00, 0x00, 0x03, 0x00, 0x04, 0x00]));
        var analog = CipProtocolCodec.ParseJoinUpdate(
            new CipMessage(0x05, [0x00, 0x00, 0x05, 0x14, 0x00, 0x04, 0x01, 0xF4]));
        var serial = CipProtocolCodec.ParseJoinUpdate(
            new CipMessage(0x05, [0x00, 0x00, 0x06, 0x15, 0x00, 0x01, 0x03, 0x4F, 0x4B]));

        Assert.Equal(new AdapterJoinUpdate(5, true), digital);
        Assert.Null(analog);
        Assert.Null(serial);
    }

    [Fact]
    public void IsUpdateEnded_MatchesUpdateEndedMarkerOnly()
    {
        Assert.True(CipProtocolCodec.IsUpdateEnded(new CipMessage(0x05, [0x00, 0x00, 0x02, 0x03, 0x16])));
        Assert.False(CipProtocolCodec.IsUpdateEnded(new CipMessage(0x05, [0x00, 0x00, 0x02, 0x03, 0x1C])));
        Assert.False(CipProtocolCodec.IsUpdateEnded(new CipMessage(0x05, [0x00, 0x00, 0x03, 0x00, 0x04, 0x00])));
    }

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

    [Fact]
    public void BuildDigitalPulseCommand_RejectsOutOfRangeNumbers()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => CipProtocolCodec.BuildDigitalPulseCommand(0));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => CipProtocolCodec.BuildDigitalPulseCommand(32769));
    }

    [Fact]
    public void DescribeRaw_SplitsPulseIntoPressAndRelease()
    {
        Assert.Equal(
            "按键 Join 5 按下；按键 Join 5 释放",
            CipProtocolCodec.DescribeRaw(CipProtocolCodec.BuildDigitalPulseCommand(5)));
    }

    [Fact]
    public void DescribeRaw_DescribesSignOnAndStateReplay()
    {
        Assert.Equal("注册到IPID 3", CipProtocolCodec.DescribeRaw(CipProtocolCodec.BuildSignOn(3)));
        Assert.Equal("请求状态回放", CipProtocolCodec.DescribeRaw(CipProtocolCodec.BuildUpdateRequest()));
        Assert.Equal(
            "状态回放结束",
            CipProtocolCodec.DescribeRaw([0x05, 0x00, 0x05, 0x00, 0x00, 0x02, 0x03, 0x16]));
    }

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

    [Theory]
    [InlineData(new byte[] { 0x0D, 0x00, 0x00 }, "心跳请求")]
    [InlineData(new byte[] { 0x0E, 0x00, 0x02, 0x00, 0x00 }, "心跳应答")]
    [InlineData(new byte[] { 0x02, 0x00, 0x04, 0x00, 0x00, 0x00, 0x03 }, "注册应答：已接受")]
    [InlineData(new byte[] { 0x02, 0x00, 0x03, 0xFF, 0xFF, 0x02 }, "注册应答：已拒绝")]
    public void DescribeRaw_IdentifiesCommonFrames(byte[] raw, string expected)
    {
        Assert.Equal(expected, CipProtocolCodec.DescribeRaw(raw));
    }

    [Fact]
    public void DescribeRaw_ReportsTruncatedData()
    {
        Assert.Equal("无法解析（2 字节）", CipProtocolCodec.DescribeRaw([0x0D, 0x00]));
    }
}
