namespace RoomControl.Api.Services;

/// <summary>解析并读取仅供服务器本机使用的管理员密码重置命令。</summary>
internal static class AdminPasswordResetCommand
{
    /// <summary>编译时常量；初始化值为 "--reset-admin-password"。</summary>
    public const string ArgumentName = "--reset-admin-password";

    /// <summary>判断是否满足Is Requested条件。</summary>
    public static bool IsRequested(string[] args) =>
        args.Any(argument => string.Equals(argument, ArgumentName, StringComparison.OrdinalIgnoreCase));

    /// <summary>尝试Parse Arguments；失败时返回失败状态而不抛出预期外异常。</summary>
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

    /// <summary>读取Hidden Password并返回结果。</summary>
    public static string? ReadHiddenPassword(string prompt)
    {
        if (Console.IsInputRedirected)
        {
            throw new InvalidOperationException("此命令需要交互式终端，不能从重定向输入读取密码。");
        }

        Console.Write(prompt);
        // characters：保存characters值。
        var characters = new List<char>();
        while (true)
        {
            // key：用于查找、加密或签名的键。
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
