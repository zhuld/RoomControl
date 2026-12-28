using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

/// <summary>验证Admin Password Reset Command Tests相关行为及约束。</summary>
public sealed class AdminPasswordResetCommandTests
{
    /// <summary>尝试Parse Arguments_Requires A Username And No Additional Arguments；失败时返回失败状态而不抛出预期外异常。</summary>
    [Fact]
    public void TryParseArguments_RequiresAUsernameAndNoAdditionalArguments()
    {
        Assert.True(AdminPasswordResetCommand.TryParseArguments(
            ["--reset-admin-password", "admin"],
            out var username,
            out var error));
        Assert.Equal("admin", username);
        Assert.Null(error);

        Assert.False(AdminPasswordResetCommand.TryParseArguments(
            ["--reset-admin-password"],
            out username,
            out error));
        Assert.Null(username);
        Assert.NotNull(error);

        Assert.False(AdminPasswordResetCommand.TryParseArguments(
            ["--reset-admin-password", "admin", "unexpected"],
            out username,
            out error));
        Assert.NotNull(error);
    }

    /// <summary>判断是否满足Is Requested_Detects Reset Flag Without Treating Other Arguments As Recovery条件。</summary>
    [Fact]
    public void IsRequested_DetectsResetFlagWithoutTreatingOtherArgumentsAsRecovery()
    {
        Assert.True(AdminPasswordResetCommand.IsRequested(["--reset-admin-password", "admin"]));
        Assert.False(AdminPasswordResetCommand.IsRequested(["--init-database"]));
    }
}
