using Microsoft.EntityFrameworkCore;
using RoomControl.Api.Data;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>读取教室多路摄像头的排序、查找与旧字段兼容辅助。</summary>
public static class RoomCameraResolver
{
    /// <summary>按排序号与名称返回已加载的摄像头列表。</summary>
    public static IReadOnlyList<RoomCamera> Ordered(Room room) =>
        room.Cameras.OrderBy(camera => camera.SortOrder).ThenBy(camera => camera.Name, StringComparer.Ordinal).ToList();

    /// <summary>返回教室的首个摄像头；未配置多摄像头记录时返回 null。</summary>
    public static RoomCamera? First(Room room) => Ordered(room).FirstOrDefault();

    /// <summary>判断教室是否配置了任一摄像头（含旧版字段兼容）。</summary>
    public static bool HasAnyCamera(Room room) =>
        room.Cameras.Count > 0 || room.CameraRtspUrl.Length > 0 || room.CameraHost.Length > 0;

    /// <summary>解析摄像头或旧字段的可用 RTSP 地址。</summary>
    public static string ResolveRtspUrl(Room room, RoomCamera? camera) =>
        camera is null
            ? room.CameraRtspUrl.Length > 0
                ? room.CameraRtspUrl
                : RoomCameraConfig.LegacyRtspUrl(room.CameraHost, room.CameraChannel, room.CameraStream)
            : camera.RtspUrl;

    /// <summary>解析摄像头或旧字段的登录用户名。</summary>
    public static string ResolveUsername(Room room, RoomCamera? camera) =>
        camera?.Username ?? room.CameraUsername;

    /// <summary>解析摄像头或旧字段的加密密码。</summary>
    public static string ResolvePassword(Room room, RoomCamera? camera) =>
        camera?.Password ?? room.CameraPassword;

    /// <summary>解析摄像头或旧字段的通道号。</summary>
    public static int ResolveChannel(Room room, RoomCamera? camera) =>
        camera?.Channel ?? room.CameraChannel;

    /// <summary>解析摄像头的主机地址。</summary>
    public static string ResolveHost(Room room, RoomCamera? camera) =>
        camera?.Host ?? room.CameraHost;

    /// <summary>在指定教室内按主键查找摄像头；教室不存在时抛出 404 语义异常。</summary>
    public static async Task<(Room Room, RoomCamera Camera)> FindAsync(
        ControlDbContext db,
        Guid roomId,
        Guid cameraId,
        bool tracking,
        CancellationToken cancellationToken)
    {
        var query = tracking ? db.Rooms : db.Rooms.AsNoTracking();
        var room = await query
            .Include(item => item.Cameras)
            .SingleOrDefaultAsync(item => item.Id == roomId, cancellationToken)
            ?? throw new KeyNotFoundException("教室不存在，可能已被删除。");
        var camera = room.Cameras.SingleOrDefault(item => item.Id == cameraId);
        if (camera is null)
        {
            // 兼容尚未迁移为多摄像头记录、仅填了旧字段的教室：为其补建一条记录并使用请求的 cameraId。
            if (tracking && room.Cameras.Count == 0 && (room.CameraRtspUrl.Length > 0 || room.CameraHost.Length > 0))
            {
                camera = BuildLegacyCamera(room, cameraId);
                db.RoomCameras.Add(camera);
                room.Cameras.Add(camera);
                RoomCameraConfig.MirrorToLegacy(room, camera);
                await db.SaveChangesAsync(cancellationToken);
                return (room, camera);
            }
            throw new KeyNotFoundException("摄像头不存在，可能已被删除。");
        }
        return (room, camera);
    }

    /// <summary>把旧版教室摄像头字段转换为多摄像头实体（保留指定主键）。</summary>
    public static RoomCamera BuildLegacyCamera(Room room, Guid? id = null) =>
        new()
        {
            Id = id ?? Guid.NewGuid(),
            RoomId = room.Id,
            Name = "摄像头 1",
            SortOrder = 0,
            Host = room.CameraHost,
            Port = room.CameraPort,
            Channel = room.CameraChannel,
            Stream = room.CameraStream,
            Username = room.CameraUsername,
            Password = room.CameraPassword,
            RtspUrl = room.CameraRtspUrl.Length > 0
                ? room.CameraRtspUrl
                : RoomCameraConfig.LegacyRtspUrl(room.CameraHost, room.CameraChannel, room.CameraStream)
        };

    /// <summary>将教室当前首个摄像头镜像回传统字段，保持旧接口与配置导出兼容。</summary>
    public static void SyncLegacy(Room room)
    {
        var first = First(room);
        if (first is null)
        {
            // 没有摄像头记录时同步清空旧字段。
            RoomCameraConfig.MirrorToLegacy(room, null);
            return;
        }
        RoomCameraConfig.MirrorToLegacy(room, first);
    }

    /// <summary>计算新摄像头的排序号。</summary>
    public static int NextSortOrder(Room room) =>
        room.Cameras.Count == 0 ? 0 : room.Cameras.Max(camera => camera.SortOrder) + 1;
}
