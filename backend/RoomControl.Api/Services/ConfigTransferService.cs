using Microsoft.EntityFrameworkCore;
using Quartz;
using RoomControl.Api.Contracts;
using RoomControl.Api.Data;
using RoomControl.Api.Integrations;
using RoomControl.Api.Models;

namespace RoomControl.Api.Services;

/// <summary>
/// 以 JSON 备份站点配置，并在导入时整体替换现有配置。
/// 账号、操作日志与任务执行记录不属于配置，始终不参与导入导出。
/// </summary>
public sealed class ConfigTransferService(
    /// <summary>数据库上下文工厂。</summary>
    IDbContextFactory<ControlDbContext> contextFactory,
    /// <summary>计划任务服务。</summary>
    ScheduleService scheduleService,
    /// <summary>Quartz 调度器工厂。</summary>
    ISchedulerFactory schedulerFactory,
    /// <summary>站点时区。</summary>
    SiteTimeZone siteTimeZone,
    /// <summary>摄像头密码加密器。</summary>
    ICameraSecretProtector secretProtector,
    /// <summary>MediaMTX 动态流配置客户端。</summary>
    MediaMtxClient mediaMtx,
    /// <summary>录像回收站与并发保护。</summary>
    IMediaService recordings,
    MediaOperationCoordinator mediaCoordinator,
    /// <summary>中控配置变更通知。</summary>
    ControllerConfigNotifier configNotifier,
    /// <summary>日志记录器。</summary>
    ILogger<ConfigTransferService> logger)
{
    private readonly ConfigExporter _exporter = new(contextFactory, secretProtector);
    private readonly ConfigImportPlanner _planner = new(secretProtector, siteTimeZone);

    /// <summary>读取全部业务配置并整理成可移植文档。</summary>
    /// <param name="includeSecrets">是否包含摄像头密码；默认脱敏，避免备份文件泄露凭据。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>可导出的配置文档。</returns>
    /// <remarks>输出顺序固定（楼栋按排序号、楼层按名称规则、教室按位置、控制点按排序号），保证同一配置导出的文件稳定可比。</remarks>
    public Task<ConfigDocument> ExportAsync(bool includeSecrets, CancellationToken cancellationToken) =>
        _exporter.ExportAsync(includeSecrets, cancellationToken);

    /// <summary>用文件内容整体替换现有配置；失败时不修改数据库。</summary>
    /// <param name="document">要导入的配置文档。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>导入结果汇总。</returns>
    /// <remarks>
    /// 与录像/回收站操作共用媒体操作互斥锁，确保导入清空教室时不会有录像操作穿插。
    /// 所有格式校验在打开写事务前完成，任何校验失败都会抛出 <see cref="ArgumentException"/> 且不修改数据库。
    /// </remarks>
    public async Task<ConfigImportSummary> ReplaceAsync(ConfigDocument? document, CancellationToken cancellationToken)
        => await mediaCoordinator.RunExclusiveAsync(() => ReplaceCoreAsync(document, cancellationToken), cancellationToken);

    /// <summary>导入核心：先校验并构建完整实体计划，再把旧录像转入回收站、清理 MediaMTX 旧路径，并在单个事务内替换全部配置。</summary>
    /// <param name="document">要导入的配置文档。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>导入结果汇总。</returns>
    /// <remarks>调度器重建发生在事务提交之后并尽力执行，失败只记日志，不推翻已提交的配置。</remarks>
    private async Task<ConfigImportSummary> ReplaceCoreAsync(ConfigDocument? document, CancellationToken cancellationToken)
    {
        // 先完整校验并构造实体计划；校验失败时尚未触碰数据库和文件系统。
        var plan = _planner.BuildPlan(document);

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // 旧任务删除后 Quartz Job 仍会按原计划触发，先记下 ID 供导入完成后清理。
        var previousScheduleIds = await db.Schedules.AsNoTracking()
            .Select(schedule => schedule.Id)
            .ToListAsync(cancellationToken);
        // 先记下旧配置中接入摄像头的教室与多摄像头，事务后需要移除 MediaMTX 中的对应路径。
        var previousCameraRoomIds = await db.Rooms.AsNoTracking()
            .Where(room => room.CameraRtspUrl != string.Empty || room.CameraHost != string.Empty)
            .Select(room => room.Id)
            .ToListAsync(cancellationToken);
        var previousCameras = await db.RoomCameras.AsNoTracking()
            .Select(camera => new { camera.RoomId, camera.Id })
            .ToListAsync(cancellationToken);
        var allRoomIds = await db.Rooms.AsNoTracking().Select(room => room.Id).ToArrayAsync(cancellationToken);
        // 教室将被整体删除，先把所有录像片段移入回收站，避免文件成为无主数据。
        await recordings.TrashRoomsAsync(allRoomIds, cancellationToken);
        foreach (var roomId in previousCameraRoomIds)
        {
            await mediaMtx.RemovePathAsync(roomId, cancellationToken);
        }
        foreach (var camera in previousCameras)
        {
            await mediaMtx.RemovePathAsync(camera.RoomId, cancellationToken, camera.Id);
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await db.SaveChangesAsync(cancellationToken);
            // 从子表到父表依次清空，兼容开启外键约束的 SQLite 与 PostgreSQL。
            await db.ScheduleExecutions.ExecuteDeleteAsync(cancellationToken);
            await db.Schedules.ExecuteDeleteAsync(cancellationToken);
            await db.ManualTaskExecutions.ExecuteDeleteAsync(cancellationToken);
            await db.ManualTaskTargets.ExecuteDeleteAsync(cancellationToken);
            await db.ManualTasks.ExecuteDeleteAsync(cancellationToken);
            await db.JoinSnapshots.ExecuteDeleteAsync(cancellationToken);
            await db.JoinMappings.ExecuteDeleteAsync(cancellationToken);
            await db.Controllers.ExecuteDeleteAsync(cancellationToken);
            await db.RoomCameras.ExecuteDeleteAsync(cancellationToken);
            await db.Rooms.ExecuteDeleteAsync(cancellationToken);
            await db.Floors.ExecuteDeleteAsync(cancellationToken);
            await db.Buildings.ExecuteDeleteAsync(cancellationToken);

            db.Buildings.AddRange(plan.Buildings);
            db.Floors.AddRange(plan.Floors);
            db.Rooms.AddRange(plan.Rooms);
            db.RoomCameras.AddRange(plan.Cameras);
            db.Controllers.AddRange(plan.Controllers);
            db.JoinMappings.AddRange(plan.Joins);
            db.Schedules.AddRange(plan.Schedules);
            db.ManualTasks.AddRange(plan.ManualTasks);
            db.ManualTaskTargets.AddRange(plan.ManualTargets);

            var settings = await db.SiteSettings
                .SingleOrDefaultAsync(item => item.Id == SiteSettings.SingletonId, cancellationToken);
            if (settings is null)
            {
                db.SiteSettings.Add(plan.Settings);
            }
            else
            {
                // 保留日志保留天数等非配置字段，仅覆盖品牌信息。
                settings.DisplayName = plan.Settings.DisplayName;
                settings.Subtitle = plan.Settings.Subtitle;
                settings.LogoDataUrl = plan.Settings.LogoDataUrl;
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        // 导入会整体替换中控连接，提交后立即让连接管理器按新配置对齐。
        configNotifier.Notify();

        // 配置已提交；调度重建失败时保留新配置并记录日志，避免向界面返回误导性的失败。
        try
        {
            var scheduler = await schedulerFactory.GetScheduler(cancellationToken);
            // 删除旧任务对应的 Quartz Job，防止旧定义在导入后继续触发。
            foreach (var scheduleId in previousScheduleIds)
            {
                await scheduler.DeleteJob(new JobKey(scheduleId.ToString()), cancellationToken);
            }
            // 按导入后的定义重建调度；过期的一次性任务已在导入时停用，不会补发。
            await scheduleService.RestoreAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Failed to rebuild schedule jobs after configuration import.");
        }

        var summary = new ConfigImportSummary(
            plan.Buildings.Count,
            plan.Rooms.Count,
            plan.Controllers.Count,
            plan.Joins.Count,
            plan.Schedules.Count,
            plan.ManualTasks.Count,
            plan.Cameras.Count);
        logger.LogInformation(
            "Configuration imported: {Buildings} buildings, {Rooms} rooms, {Cameras} cameras, {Controllers} controllers, {Joins} joins, {Schedules} schedules, {ManualTasks} manual tasks.",
            summary.BuildingCount,
            summary.RoomCount,
            summary.CameraCount,
            summary.ControllerCount,
            summary.JoinCount,
            summary.ScheduleCount,
            summary.ManualTaskCount);
        return summary;
    }
}
