using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Endpoints;

/// <summary>升级旧数据库时补建位置选项。</summary>
internal static class LocationSeeder
{
    /// <summary>升级旧库时依据已有教室的楼栋/楼层字段补建位置选项；仅在尚未配置任何楼栋时执行。</summary>
    internal static async Task SeedLocationsAsync(ControlDbContext db, CancellationToken cancellationToken)
    {
        // 升级旧数据库时，从已有教室字段补建楼栋/楼层选项；新库不预置空数据。
        if (await db.Buildings.AnyAsync(cancellationToken))
        {
            return;
        }

        var pairs = await db.Rooms.AsNoTracking()
            .Where(room => room.Building != "" && room.Floor != "")
            .Select(room => new { room.Building, room.Floor })
            .Distinct()
            .ToListAsync(cancellationToken);
        if (pairs.Count == 0)
        {
            return;
        }

        var buildings = new Dictionary<string, Building>();
        var sortIndex = 0;
        // 按名称排序生成稳定的初始顺序，同一楼栋只创建一次，楼层按去重后加入。
        foreach (var pair in pairs.OrderBy(item => item.Building).ThenBy(item => item.Floor))
        {
            if (!buildings.TryGetValue(pair.Building, out var building))
            {
                building = new Building { Name = pair.Building, SortOrder = sortIndex++ };
                buildings[pair.Building] = building;
                db.Buildings.Add(building);
            }

            if (building.Floors.All(floor => floor.Name != pair.Floor))
            {
                building.Floors.Add(new Floor { Name = pair.Floor });
            }
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
