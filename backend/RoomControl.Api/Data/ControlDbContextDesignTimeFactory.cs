using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace RoomControl.Api.Data;

/// <summary>供 <c>dotnet ef</c> 生成迁移时使用；不启动 Web 主机，也不读取生产配置。</summary>
public sealed class ControlDbContextDesignTimeFactory : IDesignTimeDbContextFactory<ControlDbContext>
{
    public ControlDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__RoomControl")
            ?? "Data Source=roomcontrol.design.db";
        var options = new DbContextOptionsBuilder<ControlDbContext>()
            .UseSqlite(connectionString)
            .Options;
        return new ControlDbContext(options);
    }
}
