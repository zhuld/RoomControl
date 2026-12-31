namespace RoomControl.Api.Services;

/// <summary>解析并读取仅供服务器本机使用的管理员密码重置命令。</summary>
internal static class AdminPasswordResetCommand
{
    /// <summary>触发管理员密码重置模式的命令行参数名。</summary>
    public const string ArgumentName = "--reset-admin-password";

    /// <summary>判断命令行参数中是否出现管理员密码重置命令（不区分大小写）。</summary>
    /// <param name="args">进程启动参数。</param>
    /// <returns>出现重置命令时返回 <c>true</c>。</returns>
    public static bool IsRequested(string[] args) =>
        args.Any(argument => string.Equals(argument, ArgumentName, StringComparison.OrdinalIgnoreCase));

    /// <summary>解析管理员密码重置命令及其用户名参数。</summary>
    /// <param name="args">进程启动参数。</param>
    /// <param name="username">解析成功时输出的管理员用户名。</param>
    /// <param name="error">命令存在但格式错误时输出的用法说明。</param>
    /// <returns>未出现重置命令时返回 <c>false</c> 且 <paramref name="error"/> 为 null；命令格式正确时返回 <c>true</c>。</returns>
    /// <remarks>只接受“命令 + 用户名”两个参数，避免误解析其他启动选项。</remarks>
    public static bool TryParseArguments(string[] args, out string? username, out string? error)
    {
        username = null;
        error = null;
        if (!IsRequested(args))
        {
            return false;
        }

        if (args.Length != 2 ||
            !string.Equals(args[0], ArgumentName, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(args[1]))
        {
            error = $"用法：RoomControl.Api {ArgumentName} <管理员用户名>";
            return false;
        }

        username = args[1];
        return true;
    }

    /// <summary>从交互式终端读取不回显的密码输入。</summary>
    /// <param name="prompt">输入提示文本。</param>
    /// <returns>输入的密码；用户按 Esc 放弃时返回 null。</returns>
    /// <remarks>输入被重定向时无法逐键读取且避免密码留在管道中，因此直接抛出 <see cref="InvalidOperationException"/>。</remarks>
    public static string? ReadHiddenPassword(string prompt)
    {
        if (Console.IsInputRedirected)
        {
            throw new InvalidOperationException("此命令需要交互式终端，不能从重定向输入读取密码。");
        }

        Console.Write(prompt);
        // 仅在本机内存中累积按键，退格时移除末尾字符。
        var characters = new List<char>();
        while (true)
        {
            // intercept 为 true 时按键不会回显到终端。
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return new string(characters.ToArray());
            }

            if (key.Key == ConsoleKey.Escape)
            {
                Console.WriteLine();
                return null;
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (characters.Count > 0)
                {
                    characters.RemoveAt(characters.Count - 1);
                }
                continue;
            }

            if (!char.IsControl(key.KeyChar))
            {
                characters.Add(key.KeyChar);
            }
        }
    }
}
