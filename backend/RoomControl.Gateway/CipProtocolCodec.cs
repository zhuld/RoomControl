namespace RoomControl.Gateway;

/// <summary>协议层校验上限；与 API 的模型校验保持相同的 Join/IPID 范围。</summary>
internal static class CipLimits
{
    /// <summary>编译时常量；初始化值为 1。</summary>
    public const int MinJoinNumber = 1;
    /// <summary>编译时常量；初始化值为 32768。</summary>
    public const int MaxJoinNumber = 32768;
    /// <summary>编译时常量；初始化值为 254。</summary>
    public const int MaxIpid = 254;
}

/// <summary>已拆出的 CIP Raw 消息类型与负载；TCP 帧头在拆包时已移除。</summary>
public sealed record CipMessage(byte Type, byte[] Payload);

/// <summary>构造并解析当前适配器使用的 CIP Raw 消息，不处理 TCP 连接生命周期。</summary>
public static class CipProtocolCodec
{
    /// <summary>编译时常量；初始化值为 0x05。</summary>
    private const byte JoinEvent = 0x05;
    /// <summary>编译时常量；初始化值为 0x00。</summary>
    private const byte DigitalJoin = 0x00;
    /// <summary>编译时常量；初始化值为 0x14。</summary>
    private const byte AnalogJoin = 0x14;
    /// <summary>编译时常量；初始化值为 0x27。</summary>
    private const byte DigitalButtonJoin = 0x27;
    /// <summary>编译时常量；初始化值为 0x03。</summary>
    private const byte UpdateJoin = 0x03;
    /// <summary>编译时常量；初始化值为 0x16。</summary>
    private const byte UpdateEnded = 0x16;
    /// <summary>编译时常量；初始化值为 ushort.MaxValue + 1。</summary>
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

        // payload：新创建的 协议或请求中实际传递的负载。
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

        // message：新创建的 协议或日志中构造的消息。
        var message = new byte[payload.Length + 3];
        message[0] = type;
        message[1] = 0;
        message[2] = (byte)payload.Length;
        payload.CopyTo(message.AsSpan(3));
        // message：协议或日志中构造的消息。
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
        // joinLowByte：保存join Low Byte值。
        var joinLowByte = (byte)zeroBasedJoin;
        // joinHighByte：保存join High Byte值。
        var joinHighByte = (byte)((zeroBasedJoin >> 8) & 0x7F);
        // press：保存press值。
        var press = BuildJoinEvent(DigitalButtonJoin, [joinLowByte, joinHighByte]);
        // release：保存release值。
        var release = BuildJoinEvent(DigitalButtonJoin, [joinLowByte, (byte)(joinHighByte | 0x80)]);
        // pulse：保存pulse值。
        var pulse = new byte[press.Length + release.Length];
        press.CopyTo(pulse, 0);
        release.CopyTo(pulse, press.Length);
        // pulse：保存pulse值。
        return pulse;
    }

    /// <summary>构造模拟 Join 设置报文；Join 号从 1 开始，值范围为 0–65535。</summary>
    public static byte[] BuildAnalogCommand(int joinNumber, ushort value)
    {
        ValidateWideJoinNumber(joinNumber);
        // zeroBasedJoin：保存zero Based Join值。
        var zeroBasedJoin = joinNumber - 1;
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

        // text：保存text值。
        var text = System.Text.Encoding.ASCII.GetBytes(value);
        // zeroBasedJoin：保存zero Based Join值。
        var zeroBasedJoin = joinNumber - 1;
        // payload：新创建的 协议或请求中实际传递的负载。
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
            // serialPayload：保存serial Payload值。
            var serialPayload = message.Payload;
            if (serialPayload.Length < 8)
            {
                return null;
            }

            // serialJoin：保存serial Join值。
            var serialJoin = ((serialPayload[5] << 8) | serialPayload[6]) + 1;
            // serialValue：保存serial Value值。
            var serialValue = serialPayload.AsSpan(8);
            // character：当前循环迭代出的元素。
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

        // Payload[2] 含 Join 类型字节；扣除后只解析其后的 Join 数据。
        var payload = message.Payload;
        // dataLength：保存data Length值。
        var dataLength = Math.Min(payload.Length - 4, Math.Max(0, payload[2] - 1));
        // data：保存data值。
        var data = payload.AsSpan(4, dataLength);

        if (payload[3] == DigitalJoin && data.Length >= 2)
        {
            // join：保存join值。
            var join = (data[0] | ((data[1] & 0x7F) << 8)) + 1;
            return new AdapterJoinUpdate(join, (data[1] & 0x80) == 0);
        }

        if (payload[3] == AnalogJoin && data.Length >= 4)
        {
            // join：保存join值。
            var join = ((data[0] << 8) | data[1]) + 1;
            // value：经判断或转换后的单个值。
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
        // messages：保存messages值。
        var messages = new List<CipMessage>();
        // offset：保存offset值。
        var offset = 0;
        while (offset + 3 <= data.Length)
        {
            // length：保存length值。
            var length = data[offset + 2];
            if (offset + 3 + length > data.Length)
            {
                break;
            }

            messages.Add(new CipMessage(data[offset], data.Slice(offset + 3, length).ToArray()));
            offset += 3 + length;
        }

        // messages：保存messages值。
        return messages;
    }

    /// <summary>为通讯监视生成原始字节的可读摘要；一次写入可能包含多帧（如脉冲的按下与释放）。</summary>
    /// <param name="data">原始字节。</param>
    /// <returns>可读的报文摘要。</returns>
    public static string DescribeRaw(ReadOnlySpan<byte> data)
    {
        // messages：保存messages值。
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

    /// <summary>执行Describe Join Event的具体处理。</summary>
    private static string DescribeJoinEvent(CipMessage message)
    {
        // payload：协议或请求中实际传递的负载。
        var payload = message.Payload;
        if (payload.Length < 5)
        {
            return "Join 事件";
        }

        if (payload[3] == UpdateJoin)
        {
            return payload[4] == UpdateEnded ? "状态回放结束" : "请求状态回放";
        }

        // dataLength：保存data Length值。
        var dataLength = Math.Min(payload.Length - 4, Math.Max(0, payload[2] - 1));
        // data：保存data值。
        var data = payload.AsSpan(4, dataLength);
        if (data.Length < 2)
        {
            return "Join 事件";
        }

        // join：保存join值。
        var join = (data[0] | ((data[1] & 0x7F) << 8)) + 1;
        if (payload[3] == DigitalJoin)
        {
            return $"Join {join} = {((data[1] & 0x80) == 0 ? "高电平" : "低电平")}";
        }

        if (payload[3] == AnalogJoin && data.Length >= 4)
        {
            // analogJoin：保存analog Join值。
            var analogJoin = ((data[0] << 8) | data[1]) + 1;
            // value：经判断或转换后的单个值。
            var value = (data[2] << 8) | data[3];
            return $"模拟 Join {analogJoin} = {value}";
        }

        if (payload[3] == DigitalButtonJoin)
        {
            return $"按键 Join {join} {((data[1] & 0x80) == 0 ? "按下" : "释放")}";
        }

        return $"Join 事件 0x{payload[3]:X2}";
    }

    /// <summary>执行Describe Serial Join的具体处理。</summary>
    private static string DescribeSerialJoin(CipMessage message)
    {
        if (ParseJoinUpdate(message) is not { Kind: AdapterJoinKind.Serial, SerialValue: { } value } update)
        {
            return "串口 Join";
        }

        return $"串口 Join {update.JoinNumber} = {value}";
    }

    /// <summary>验证Wide Join Number是否满足约束。</summary>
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

    /// <summary>执行构造Join Event处理。</summary>
    private static byte[] BuildJoinEvent(byte joinType, ReadOnlySpan<byte> data)
    {
        // payload：新创建的 协议或请求中实际传递的负载。
        var payload = new byte[data.Length + 4];
        payload[2] = checked((byte)(data.Length + 1));
        payload[3] = joinType;
        data.CopyTo(payload.AsSpan(4));
        return BuildMessage(JoinEvent, payload);
    }
}
