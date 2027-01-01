using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Api.Endpoints;

/// <summary>楼栋与楼层管理接口：查询、新建、重命名、删除及排序，楼层按中文数字习惯排序。</summary>
internal static class LocationEndpoints
{
    /// <summary>注册楼栋与楼层相关的 HTTP 路由。</summary>
    public static IEndpointRouteBuilder MapLocationEndpoints(this IEndpointRouteBuilder api)
    {
        // GET /api/buildings：返回全部楼栋及各楼层；楼栋按 SortOrder 排序，楼层按名称自然顺序排列。
        api.MapGet("/buildings", async (ControlDbContext db, CancellationToken cancellationToken) =>
        {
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

        // POST /api/buildings：新建楼栋，可同时按站点既有命名习惯批量生成 1…N 个楼层。
        api.MapPost("/buildings", async (
            CreateBuildingRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            var name = EndpointValidation.NormalizeLocationName(request.Name, "楼栋");
            if (request.FloorCount is < 0 or > Limits.MaxAutoFloors)
            {
                throw new ArgumentException($"楼层数需在 0–{Limits.MaxAutoFloors} 之间。");
            }

            if (await db.Buildings.AnyAsync(building => building.Name == name, cancellationToken))
            {
                throw new ConflictException($"楼栋「{name}」已存在。");
            }

            // 新楼栋默认追加到列表末尾。
            var nextSortOrder = await db.Buildings.AnyAsync(cancellationToken)
                ? await db.Buildings.MaxAsync(building => building.SortOrder, cancellationToken) + 1
                : 0;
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
                var floorSuffix = FloorNaming.InferSuffix(floorNameSample);

                for (var floorNumber = 1; floorNumber <= request.FloorCount; floorNumber++)
                {
                    building.Floors.Add(new Floor { Name = $"{floorNumber}{floorSuffix}" });
                }
            }

            db.Buildings.Add(building);
            await db.SaveChangesAsync(cancellationToken);
            return Results.Created($"/api/buildings/{building.Id}", new { building.Id, building.Name });
        }).RequireAuthorization("AdminOnly");

        // PUT /api/buildings/{buildingId}：重命名楼栋，并同步更新该楼栋下所有教室的冗余楼栋名称字段。
        api.MapPut("/buildings/{buildingId:guid}", async (
            Guid buildingId,
            LocationNameRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            var name = EndpointValidation.NormalizeLocationName(request.Name, "楼栋");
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

            // 教室表按名称冗余保存楼栋/楼层，重命名时需同步更新以保持目录筛选一致。
            var rooms = await db.Rooms.Where(room => room.Building == building.Name).ToListAsync(cancellationToken);
            foreach (var room in rooms)
            {
                room.Building = name;
            }

            building.Name = name;
            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        // DELETE /api/buildings/{buildingId}：楼栋下仍有教室时拒绝删除，避免产生孤立教室。
        api.MapDelete("/buildings/{buildingId:guid}", async (
            Guid buildingId,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            var building = await db.Buildings.Include(item => item.Floors)
                .SingleOrDefaultAsync(item => item.Id == buildingId, cancellationToken)
                ?? throw new KeyNotFoundException("楼栋不存在，可能已被删除。");
            var roomCount = await db.Rooms.CountAsync(room => room.Building == building.Name, cancellationToken);
            if (roomCount > 0)
            {
                throw new ConflictException($"楼栋「{building.Name}」下仍有 {roomCount} 个教室，请先调整这些教室的所在楼栋。");
            }

            db.Buildings.Remove(building);
            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        // PUT /api/buildings/order：按提交顺序重写全部楼栋的 SortOrder。
        api.MapPut("/buildings/order", async (
            ReorderBuildingsRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            if (request.BuildingIds is null)
            {
                throw new ArgumentException("楼栋排序列表必须包含全部楼栋且不得重复。");
            }
            var buildings = await db.Buildings
                .Where(building => request.BuildingIds.Contains(building.Id))
                .ToListAsync(cancellationToken);
            if (buildings.Count != request.BuildingIds.Count ||
                buildings.Count != await db.Buildings.CountAsync(cancellationToken))
            {
                throw new ArgumentException("楼栋排序列表必须包含全部楼栋且不得重复。");
            }

            var buildingById = buildings.ToDictionary(building => building.Id);
            for (var index = 0; index < request.BuildingIds.Count; index++)
            {
                buildingById[request.BuildingIds[index]].SortOrder = index;
            }

            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        // POST /api/buildings/{buildingId}/floors：在指定楼栋下新增楼层，同楼栋内名称不能重复。
        api.MapPost("/buildings/{buildingId:guid}/floors", async (
            Guid buildingId,
            LocationNameRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            var name = EndpointValidation.NormalizeLocationName(request.Name, "楼层");
            var building = await db.Buildings.SingleOrDefaultAsync(item => item.Id == buildingId, cancellationToken)
                ?? throw new KeyNotFoundException("楼栋不存在，可能已被删除。");
            if (await db.Floors.AnyAsync(
                    floor => floor.BuildingId == buildingId && floor.Name == name,
                    cancellationToken))
            {
                throw new ConflictException($"楼栋「{building.Name}」下已存在楼层「{name}」。");
            }

            var floor = new Floor { BuildingId = buildingId, Name = name };
            db.Floors.Add(floor);
            await db.SaveChangesAsync(cancellationToken);
            return Results.Created($"/api/floors/{floor.Id}", new { floor.Id, floor.BuildingId, floor.Name });
        }).RequireAuthorization("AdminOnly");

        // PUT /api/floors/{floorId}：重命名楼层，并同步更新该楼层下所有教室的冗余楼层名称字段。
        api.MapPut("/floors/{floorId:guid}", async (
            Guid floorId,
            LocationNameRequest request,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            var name = EndpointValidation.NormalizeLocationName(request.Name, "楼层");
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

            var rooms = await db.Rooms
                .Where(room => room.Building == floor.Building.Name && room.Floor == floor.Name)
                .ToListAsync(cancellationToken);
            foreach (var room in rooms)
            {
                room.Floor = name;
            }

            floor.Name = name;
            await db.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization("AdminOnly");

        // DELETE /api/floors/{floorId}：楼层下仍有教室时拒绝删除。
        api.MapDelete("/floors/{floorId:guid}", async (
            Guid floorId,
            ControlDbContext db,
            CancellationToken cancellationToken) =>
        {
            var floor = await db.Floors.Include(item => item.Building)
                .SingleOrDefaultAsync(item => item.Id == floorId, cancellationToken)
                ?? throw new KeyNotFoundException("楼层不存在，可能已被删除。");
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

        return api;
    }
}
