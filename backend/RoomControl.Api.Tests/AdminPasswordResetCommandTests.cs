using RoomControl.Api.Services;

namespace RoomControl.Api.Tests;

public sealed class AdminPasswordResetCommandTests
{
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

    [Fact]
    public void IsRequested_DetectsResetFlagWithoutTreatingOtherArgumentsAsRecovery()
    {
        Assert.True(AdminPasswordResetCommand.IsRequested(["--reset-admin-password", "admin"]));
        Assert.False(AdminPasswordResetCommand.IsRequested(["--init-database"]));
    }
}
