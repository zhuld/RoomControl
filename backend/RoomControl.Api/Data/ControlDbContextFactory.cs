using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace RoomControl.Api.Data;

public sealed class ControlDbContextFactory : IDesignTimeDbContextFactory<ControlDbContext>
{
    public ControlDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<ControlDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;

        return new ControlDbContext(options);
    }
}
