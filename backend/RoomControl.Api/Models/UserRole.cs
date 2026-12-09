namespace RoomControl.Api.Models;

/// <summary>应用内授权角色；名称转换由扩展方法统一映射到 API 字符串。</summary>
public enum UserRole
{
    /// <summary>管理员，拥有全部权限。</summary>
    Admin = 0,
    /// <summary>操作员，可下发控制指令。</summary>
    Operator = 1,
    /// <summary>观看员，仅可查看状态。</summary>
    Viewer = 2,
}

/// <summary>集中处理角色的 API 标识与界面显示名称转换。</summary>
public static class UserRoleExtensions
{
    /// <summary>管理员的 API 标识名称。</summary>
    public const string AdminName = "admin";
    /// <summary>操作员的 API 标识名称。</summary>
    public const string OperatorName = "operator";
    /// <summary>观看员的 API 标识名称。</summary>
    public const string ViewerName = "viewer";

    /// <summary>获取角色的界面显示名称。</summary>
    /// <param name="role">用户角色。</param>
    /// <returns>对应的中文显示名称。</returns>
    public static string DisplayName(this UserRole role) => role switch
    {
        UserRole.Admin => "管理员",
        UserRole.Operator => "操作员",
        UserRole.Viewer => "观看员",
        _ => role.ToString(),
    };

    /// <summary>尝试将名称解析为用户角色。</summary>
    /// <param name="name">API 标识名称。</param>
    /// <param name="role">解析成功时输出的角色。</param>
    /// <returns>若解析成功返回 <c>true</c>，否则返回 <c>false</c>。</returns>
    public static bool TryFromName(string? name, out UserRole role)
    {
        switch (name?.Trim().ToLowerInvariant())
        {
            case AdminName:
                role = UserRole.Admin;
                return true;
            case OperatorName:
                role = UserRole.Operator;
                return true;
            case ViewerName:
                role = UserRole.Viewer;
                return true;
            default:
                // 返回值通过 false 表示解析失败；Viewer 仅用于满足 out 参数，不代表接受未知角色。
                role = UserRole.Viewer;
                return false;
        }
    }

    /// <summary>获取角色的 API 标识名称。</summary>
    /// <param name="role">用户角色。</param>
    /// <returns>对应的 API 标识名称。</returns>
    public static string ToName(this UserRole role) => role switch
    {
        UserRole.Admin => AdminName,
        UserRole.Operator => OperatorName,
        UserRole.Viewer => ViewerName,
        _ => ViewerName,
    };
}
