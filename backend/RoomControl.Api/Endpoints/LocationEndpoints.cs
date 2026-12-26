using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>定义Location Endpoints相关的 HTTP API。</summary>
internal static class LocationEndpoints
{
    /// <summary>注册Location Endpoints相关的 HTTP 路由。</summary>
    public static IEndpointRouteBuilder MapLocationEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/buildings", async (ControlDbContext db, CancellationToken cancellationToken) =>
        {
            // buildings：保存buildings值。
            var buildings = await db.Buildings.AsNoTracking()
                .Include(building => building.Floors)
                .OrderBy(building => building.SortOrder)
                .ThenBy(building => building.Name)
                .ToListAsync(cancellationToken);
            return Results.Ok(buildings.Select(building => new
            {
                building.Id,
                building.Name,
                building.SortOrder,
                Floors = building.Floors
                    .OrderBy(floor => floor.Name, FloorOrdering.NameComparer)
                    .Select(floor => new { floor.Id, floor.Name })
            }));
        });

        api.MapPost("/buildings", async (
            CreateBuildingRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            // name：用于匹配或展示的名称。
            var name = EndpointHelpers.NormalizeLocationName(request.Name, "楼栋");
            if (request.FloorCount is < 0 or > Limits.MaxAutoFloors)
            {
                throw new ArgumentException($"楼层数需在 0–{Limits.MaxAutoFloors} 之间。");
            }

            if (await db.Buildings.AnyAsync(building => building.Name == name, cancellationToken))
            {
                throw new ConflictException($"楼栋「{name}」已存在。");
            }

            // nextSortOrder：保存next Sort Order值。
            var nextSortOrder = await db.Buildings.AnyAsync(cancellationToken)
                ? await db.Buildings.MaxAsync(building => building.SortOrder, cancellationToken) + 1
                : 0;
            // building：保存building值。
            var building = new Building { Name = name, SortOrder = nextSortOrder };
            if (request.FloorCount > 0)
            {
                // 沿用站点已有楼层的命名习惯；新站点默认使用「1楼…N楼」。
                var floorNameSample = await db.Floors
                    .Select(floor => floor.Name)
                    .FirstOrDefaultAsync(
                        floorName => floorName.EndsWith("楼") || floorName.EndsWith("层")
                            || floorName.EndsWith("F") || floorName.EndsWith("f"),
                        cancellationToken);
                // floorSuffix：保存floor Suffix值。
                var floorSuffix = FloorNaming.InferSuffix(floorNameSample);

                // floorNumber：循环使用的局部状态或迭代变量。
                for (var floorNumber = 1; floorNumber <= request.FloorCount; floorNumber++)
                {
                    building.Floors.Add(new Floor { Name = $"{floorNumber}{floorSuffix}" });
                }
            }

            db.Buildings.Add(building);
            await db.SaveChangesAsync(cancellationToken);
            return Results.Created($"/api/buildings/{building.Id}", new { building.Id, building.Name });
        }).RequireAuthorization("AdminOnly");

        api.MapPut("/buildings/{buildingId:guid}", async (
            Guid buildingId,
            LocationNameRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            // name：用于匹配或展示的名称。
            var name = EndpointHelpers.NormalizeLocationName(request.Name, "楼栋");
            // building：保存building值。
            var building = await db.Buildings.SingleOrDefaultAsync(item => item.Id == buildingId, cancellationToken)
                ?? throw new KeyNotFoundException("楼栋不存在，可能已被删除。");
            if (building.Name == name)
            {
                return Results.NoContent();
            }
            if (await db.Buildings.AnyAsync(item => item.Id != buildingId && item.Name == name, cancellationToken))
            {
                throw new ConflictException($"楼栋「{name}」已存在。");
            }

            // rooms：保存rooms值。
            var rooms = await db.Rooms.Where(room => room.Building == building.Name).ToListAsync(cancellationToken);
            // room：当前循环迭代出的元素。
            foreach (var room in rooms)
            {
                room.Building = name;
            }

            building.Name = name;
            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        api.MapDelete("/buildings/{buildingId:guid}", async (
            Guid buildingId,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            // building：保存building值。
            var building = await db.Buildings.Include(item => item.Floors)
                .SingleOrDefaultAsync(item => item.Id == buildingId, cancellationToken)
                ?? throw new KeyNotFoundException("楼栋不存在，可能已被删除。");
            // roomCount：异步操作返回的 room Count数量。
            var roomCount = await db.Rooms.CountAsync(room => room.Building == building.Name, cancellationToken);
            if (roomCount > 0)
            {
                throw new ConflictException($"楼栋「{building.Name}」下仍有 {roomCount} 个教室，请先调整这些教室的所在楼栋。");
            }

            db.Buildings.Remove(building);
            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        api.MapPut("/buildings/order", async (
            ReorderBuildingsRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            // buildings：保存buildings值。
            var buildings = await db.Buildings
                .Where(building => request.BuildingIds.Contains(building.Id))
                .ToListAsync(cancellationToken);
            if (buildings.Count != request.BuildingIds.Count ||
                buildings.Count != await db.Buildings.CountAsync(cancellationToken))
            {
                throw new ArgumentException("楼栋排序列表必须包含全部楼栋且不得重复。");
            }

            // buildingById：building By Id唯一标识。
            var buildingById = buildings.ToDictionary(building => building.Id);
            // index：循环使用的局部状态或迭代变量。
            for (var index = 0; index < request.BuildingIds.Count; index++)
            {
                buildingById[request.BuildingIds[index]].SortOrder = index;
            }

            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        api.MapPost("/buildings/{buildingId:guid}/floors", async (
            Guid buildingId,
            LocationNameRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            // name：用于匹配或展示的名称。
            var name = EndpointHelpers.NormalizeLocationName(request.Name, "楼层");
            // building：保存building值。
            var building = await db.Buildings.SingleOrDefaultAsync(item => item.Id == buildingId, cancellationToken)
                ?? throw new KeyNotFoundException("楼栋不存在，可能已被删除。");
            if (await db.Floors.AnyAsync(
                    floor => floor.BuildingId == buildingId && floor.Name == name,
                    cancellationToken))
            {
                throw new ConflictException($"楼栋「{building.Name}」下已存在楼层「{name}」。");
            }

            // floor：保存floor值。
            var floor = new Floor { BuildingId = buildingId, Name = name };
            db.Floors.Add(floor);
            await db.SaveChangesAsync(cancellationToken);
            return Results.Created($"/api/floors/{floor.Id}", new { floor.Id, floor.BuildingId, floor.Name });
        }).RequireAuthorization("AdminOnly");

        api.MapPut("/floors/{floorId:guid}", async (
            Guid floorId,
            LocationNameRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            // name：用于匹配或展示的名称。
            var name = EndpointHelpers.NormalizeLocationName(request.Name, "楼层");
            // floor：保存floor值。
            var floor = await db.Floors.Include(item => item.Building)
                .SingleOrDefaultAsync(item => item.Id == floorId, cancellationToken)
                ?? throw new KeyNotFoundException("楼层不存在，可能已被删除。");
            if (floor.Name == name)
            {
                return Results.NoContent();
            }
            if (await db.Floors.AnyAsync(
                    item => item.Id != floorId && item.BuildingId == floor.BuildingId && item.Name == name,
                    cancellationToken))
            {
                throw new ConflictException($"楼栋「{floor.Building.Name}」下已存在楼层「{name}」。");
            }

            // rooms：保存rooms值。
            var rooms = await db.Rooms
                .Where(room => room.Building == floor.Building.Name && room.Floor == floor.Name)
                .ToListAsync(cancellationToken);
            // room：当前循环迭代出的元素。
            foreach (var room in rooms)
            {
                room.Floor = name;
            }

            floor.Name = name;
            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        api.MapDelete("/floors/{floorId:guid}", async (
            Guid floorId,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            // floor：保存floor值。
            var floor = await db.Floors.Include(item => item.Building)
                .SingleOrDefaultAsync(item => item.Id == floorId, cancellationToken)
                ?? throw new KeyNotFoundException("楼层不存在，可能已被删除。");
            // roomCount：异步操作返回的 room Count数量。
            var roomCount = await db.Rooms.CountAsync(
                room => room.Building == floor.Building.Name && room.Floor == floor.Name,
                cancellationToken);
            if (roomCount > 0)
            {
                throw new ConflictException($"楼层「{floor.Name}」下仍有 {roomCount} 个教室，请先调整这些教室的所在楼层。");
            }

            db.Floors.Remove(floor);
            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        // api：保存api值。
        return api;
    }
}
