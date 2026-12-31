namespace RoomControl.Gateway;

/// <summary>协议层校验上限；与 API 的模型校验保持相同的 Join/IPID 范围。</summary>
internal static class CipLimits
{
    /// <summary>对外 Join 编号下限，报文内部使用从 0 开始的编号。</summary>
    public const int MinJoinNumber = 1;
    /// <summary>数字 Join 编号上限（报文中最高位用于表示电平）。</summary>
    public const int MaxJoinNumber = 32768;
    /// <summary>允许的 Crestron IPID 最大值（范围 0–254）。</summary>
    public const int MaxIpid = 254;
}

/// <summary>已拆出的 CIP Raw 消息类型与负载；TCP 帧头在拆包时已移除。</summary>
public sealed record CipMessage(byte Type, byte[] Payload);

/// <summary>构造并解析当前适配器使用的 CIP Raw 消息，不处理 TCP 连接生命周期。</summary>
public static class CipProtocolCodec
{
    /// <summary>Join Event 消息类型。</summary>
    private const byte JoinEvent = 0x05;
    /// <summary>Join Event 中的数字状态 Join 类型。</summary>
    private const byte DigitalJoin = 0x00;
    /// <summary>Join Event 中的模拟状态/设置 Join 类型。</summary>
    private const byte AnalogJoin = 0x14;
    /// <summary>Join Event 中的数字按钮/脉冲 Join 类型。</summary>
    private const byte DigitalButtonJoin = 0x27;
    /// <summary>Join Event 中的状态请求/回放结束 Join 类型。</summary>
    private const byte UpdateJoin = 0x03;
    /// <summary>状态回放结束标记数据字节。</summary>
    private const byte UpdateEnded = 0x16;
    /// <summary>模拟与串口 Join 编号上限（16 位无符号编号从 0 开始计，共 65536 个）。</summary>
    private const int MaxAnalogOrSerialJoin = ushort.MaxValue + 1;

    /// <summary>构造 Sign On 报文；IPID 写入负载第 2 字节。</summary>
    /// <param name="ipid">Crestron IPID，范围 0–254。</param>
    /// <returns>签名报文字节数组。</returns>
    public static byte[] BuildSignOn(int ipid)
    {
        if (ipid is < 0 or > CipLimits.MaxIpid)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ipid), $"CIP IPID must be between 0 and {CipLimits.MaxIpid}.");
        }

        // 负载固定 11 字节，IPID 位于第 2 字节，其余字段保持 0。
        var payload = new byte[11];
        payload[1] = (byte)ipid;
        return BuildMessage(0x0A, payload);
    }

    /// <summary>构造全量状态回放请求（Update Join 事件，数据为 00）。</summary>
    public static byte[] BuildUpdateRequest() => BuildJoinEvent(0x03, [0x00]);

    /// <summary>按 3 字节头 + 负载封装一条 Raw CIP 消息。</summary>
    private static byte[] BuildMessage(byte type, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > byte.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), "A raw CIP payload cannot exceed 255 bytes.");
        }

        // 3 字节前缀依次为 Type、保留字节（固定 0x00）和 Payload 长度。
        var message = new byte[payload.Length + 3];
        message[0] = type;
        message[1] = 0;
        message[2] = (byte)payload.Length;
        payload.CopyTo(message.AsSpan(3));
        return message;
    }

    /// <summary>构造数字按钮脉冲：按下帧后紧跟释放帧，Join 编号在报文中从 0 开始。</summary>
    /// <param name="joinNumber">Join 号，范围 1–32768。</param>
    /// <returns>按下与释放两帧组成的脉冲字节数组。</returns>
    public static byte[] BuildDigitalPulseCommand(int joinNumber)
    {
        if (joinNumber is < CipLimits.MinJoinNumber or > CipLimits.MaxJoinNumber)
        {
            throw new ArgumentOutOfRangeException(
                nameof(joinNumber),
                $"Join number must be between {CipLimits.MinJoinNumber} and {CipLimits.MaxJoinNumber}.");
        }

        // CIP 在报文中使用从 0 开始的 Join 索引，并以按下/释放两帧组成脉冲。
        var zeroBasedJoin = joinNumber - 1;
        var joinLowByte = (byte)zeroBasedJoin;
        // 高字节最高位表示释放状态：0 为按下，1 为释放。
        var joinHighByte = (byte)((zeroBasedJoin >> 8) & 0x7F);
        var press = BuildJoinEvent(DigitalButtonJoin, [joinLowByte, joinHighByte]);
        var release = BuildJoinEvent(DigitalButtonJoin, [joinLowByte, (byte)(joinHighByte | 0x80)]);
        // 按下帧与释放帧首尾拼接为一次脉冲写入。
        var pulse = new byte[press.Length + release.Length];
        press.CopyTo(pulse, 0);
        release.CopyTo(pulse, press.Length);
        return pulse;
    }

    /// <summary>构造模拟 Join 设置报文；Join 号从 1 开始，值范围为 0–65535。</summary>
    public static byte[] BuildAnalogCommand(int joinNumber, ushort value)
    {
        ValidateWideJoinNumber(joinNumber);
        var zeroBasedJoin = joinNumber - 1;
        // Join 编号与数值均以大端序 16 位整数写入。
        return BuildJoinEvent(
            AnalogJoin,
            [
                (byte)(zeroBasedJoin >> 8),
                (byte)zeroBasedJoin,
                (byte)(value >> 8),
                (byte)value
            ]);
    }

    /// <summary>构造串口 Join 设置报文；字符串必须是 ASCII，单帧最多 247 字节。</summary>
    public static byte[] BuildSerialCommand(int joinNumber, string value)
    {
        ValidateWideJoinNumber(joinNumber);
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > byte.MaxValue - 8)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "A CIP serial value cannot exceed 247 ASCII bytes.");
        }
        if (value.Any(character => character > 0x7F))
        {
            throw new ArgumentException("CIP serial values must contain ASCII characters only.", nameof(value));
        }

        var text = System.Text.Encoding.ASCII.GetBytes(value);
        var zeroBasedJoin = joinNumber - 1;
        // 负载按固定前缀布局：4 字节前缀（payload[3] 记录后续长度）、0x34 类型字节、大端 Join 编号、0x03 与 ASCII 文本。
        var payload = new byte[8 + text.Length];
        payload[3] = checked((byte)(text.Length + 4));
        payload[4] = 0x34;
        payload[5] = (byte)(zeroBasedJoin >> 8);
        payload[6] = (byte)zeroBasedJoin;
        payload[7] = 0x03;
        text.CopyTo(payload, 8);
        return BuildMessage(0x12, payload);
    }

    /// <summary>解析数字、模拟或串口 Join 上报；不匹配或报文不完整时返回 <c>null</c>。</summary>
    /// <param name="message">CIP 消息。</param>
    /// <returns>Join 状态更新，不匹配时返回 null。</returns>
    public static AdapterJoinUpdate? ParseJoinUpdate(CipMessage message)
    {
        if (message.Type == 0x12)
        {
            var serialPayload = message.Payload;
            if (serialPayload.Length < 8)
            {
                return null;
            }

            // 校验长度字段与类型字节：payload[3] 表示除前 4 字节前缀外的剩余长度，payload[4] 固定为 0x34。
            // 避免把截断或尾部携带任意 ASCII 的畸形报文当作有效串口状态。
            if (serialPayload[3] != serialPayload.Length - 4 || serialPayload[4] != 0x34)
            {
                return null;
            }

            // 串口 Join 编号为 payload[5..6] 的大端 16 位索引，对外加 1；文本从 payload[8] 开始。
            var serialJoin = ((serialPayload[5] << 8) | serialPayload[6]) + 1;
            var serialValue = serialPayload.AsSpan(8);
            // 仅接受 ASCII 文本，含非 ASCII 字节的报文视为无效并忽略。
            foreach (var character in serialValue)
            {
                if (character > 0x7F)
                {
                    return null;
                }
            }

            return AdapterJoinUpdate.Serial(
                serialJoin,
                System.Text.Encoding.ASCII.GetString(serialValue));
        }

        if (message.Type != JoinEvent || message.Payload.Length < 4)
        {
            return null;
        }

        // payload[2] 为数据区长度（含 1 字节 Join 类型），减 1 后仅取 Join 数据部分。
        var payload = message.Payload;
        var dataLength = Math.Min(payload.Length - 4, Math.Max(0, payload[2] - 1));
        var data = payload.AsSpan(4, dataLength);

        if (payload[3] == DigitalJoin && data.Length >= 2)
        {
            // 数字 Join 编号为小端 15 位索引，高字节最高位表示电平（0 高、1 低）。
            var join = (data[0] | ((data[1] & 0x7F) << 8)) + 1;
            return new AdapterJoinUpdate(join, (data[1] & 0x80) == 0);
        }

        if (payload[3] == AnalogJoin && data.Length >= 4)
        {
            // 模拟 Join 编号与数值均为大端序 16 位整数，编号对外加 1。
            var join = ((data[0] << 8) | data[1]) + 1;
            var value = (ushort)((data[2] << 8) | data[3]);
            return AdapterJoinUpdate.Analog(join, value);
        }

        return null;
    }

    /// <summary>判断是否为一次状态回放的结束标记。</summary>
    /// <param name="message">CIP 消息。</param>
    /// <returns>若为回放结束标记返回 <c>true</c>。</returns>
    public static bool IsUpdateEnded(CipMessage message) =>
        message.Type == JoinEvent &&
        message.Payload.Length >= 5 &&
        message.Payload[3] == UpdateJoin &&
        message.Payload[4] == UpdateEnded;

    /// <summary>把一段原始字节拆成完整 CIP 消息；截断的尾部数据会被忽略。</summary>
    /// <param name="data">原始字节。</param>
    /// <returns>解析出的 CIP 消息列表。</returns>
    public static IReadOnlyList<CipMessage> SplitRawMessages(ReadOnlySpan<byte> data)
    {
        var messages = new List<CipMessage>();
        var offset = 0;
        // 循环按 3 字节头（Type、Reserved、长度）切分；尾部不足一帧的数据直接丢弃。
        while (offset + 3 <= data.Length)
        {
            var length = data[offset + 2];
            if (offset + 3 + length > data.Length)
            {
                break;
            }

            messages.Add(new CipMessage(data[offset], data.Slice(offset + 3, length).ToArray()));
            offset += 3 + length;
        }

        return messages;
    }

    /// <summary>为通讯监视生成原始字节的可读摘要；一次写入可能包含多帧（如脉冲的按下与释放）。</summary>
    /// <param name="data">原始字节。</param>
    /// <returns>可读的报文摘要。</returns>
    public static string DescribeRaw(ReadOnlySpan<byte> data)
    {
        var messages = SplitRawMessages(data);
        return messages.Count == 0
            ? $"无法解析（{data.Length} 字节）"
            : string.Join("；", messages.Select(Describe));
    }

    /// <summary>生成单条报文类型的可读描述。</summary>
    /// <param name="message">CIP 消息。</param>
    /// <returns>可读的报文描述。</returns>
    public static string Describe(CipMessage message) => message.Type switch
    {
        0x0A => $"注册到IPID {(message.Payload.Length > 1 ? message.Payload[1] : 0)}",
        0x0F => "连接请求",
        0x02 => IsAccepted(message) ? "注册应答：已接受" : IsRefused(message) ? "注册应答：已拒绝" : "注册应答",
        0x0D => "心跳请求",
        0x0E => "心跳应答",
        JoinEvent => DescribeJoinEvent(message),
        0x12 => DescribeSerialJoin(message),
        _ => $"报文类型 0x{message.Type:X2}",
    };

    /// <summary>生成 Join Event 消息的可读描述，区分状态请求/结束与具体 Join 更新。</summary>
    private static string DescribeJoinEvent(CipMessage message)
    {
        var payload = message.Payload;
        if (payload.Length < 5)
        {
            return "Join 事件";
        }

        if (payload[3] == UpdateJoin)
        {
            return payload[4] == UpdateEnded ? "状态回放结束" : "请求状态回放";
        }

        var dataLength = Math.Min(payload.Length - 4, Math.Max(0, payload[2] - 1));
        var data = payload.AsSpan(4, dataLength);
        if (data.Length < 2)
        {
            return "Join 事件";
        }

        var join = (data[0] | ((data[1] & 0x7F) << 8)) + 1;
        if (payload[3] == DigitalJoin)
        {
            return $"Join {join} = {((data[1] & 0x80) == 0 ? "高电平" : "低电平")}";
        }

        if (payload[3] == AnalogJoin && data.Length >= 4)
        {
            var analogJoin = ((data[0] << 8) | data[1]) + 1;
            var value = (data[2] << 8) | data[3];
            return $"模拟 Join {analogJoin} = {value}";
        }

        if (payload[3] == DigitalButtonJoin)
        {
            return $"按键 Join {join} {((data[1] & 0x80) == 0 ? "按下" : "释放")}";
        }

        return $"Join 事件 0x{payload[3]:X2}";
    }

    /// <summary>生成串口 Join 消息的可读描述，无法解析时退化为类型名。</summary>
    private static string DescribeSerialJoin(CipMessage message)
    {
        if (ParseJoinUpdate(message) is not { Kind: AdapterJoinKind.Serial, SerialValue: { } value } update)
        {
            return "串口 Join";
        }

        return $"串口 Join {update.JoinNumber} = {value}";
    }

    /// <summary>校验模拟/串口 Join 编号是否在 1–65536 范围内。</summary>
    private static void ValidateWideJoinNumber(int joinNumber)
    {
        if (joinNumber is < CipLimits.MinJoinNumber or > MaxAnalogOrSerialJoin)
        {
            throw new ArgumentOutOfRangeException(
                nameof(joinNumber),
                $"Join number must be between {CipLimits.MinJoinNumber} and {MaxAnalogOrSerialJoin}.");
        }
    }

    /// <summary>注册被接受（设备返回 00 00 00 03、00 00 00 1F 或 00 00 00）。</summary>
    /// <param name="message">CIP 消息。</param>
    /// <returns>若注册被接受返回 <c>true</c>。</returns>
    public static bool IsAccepted(CipMessage message) =>
        message.Type == 0x02
        && message.Payload.Length >= 3
        && message.Payload[0] == 0
        && message.Payload[1] == 0
        && message.Payload[2] == 0
        && (message.Payload.Length == 3 || message.Payload[3] == 0x03 || message.Payload[3] == 0x1F);

    /// <summary>注册被拒绝（Type 0x02，负载 FF FF 02）。</summary>
    /// <param name="message">CIP 消息。</param>
    /// <returns>若注册被拒绝返回 <c>true</c>。</returns>
    public static bool IsRefused(CipMessage message) =>
        message.Type == 0x02
        && message.Payload.Length == 3
        && message.Payload[0] == 0xFF
        && message.Payload[1] == 0xFF
        && message.Payload[2] == 0x02;

    /// <summary>封装 Join Event 消息：payload[2] 为含类型字节的数据长度，payload[3] 为 Join 类型。</summary>
    private static byte[] BuildJoinEvent(byte joinType, ReadOnlySpan<byte> data)
    {
        var payload = new byte[data.Length + 4];
        payload[2] = checked((byte)(data.Length + 1));
        payload[3] = joinType;
        data.CopyTo(payload.AsSpan(4));
        return BuildMessage(JoinEvent, payload);
    }
}
