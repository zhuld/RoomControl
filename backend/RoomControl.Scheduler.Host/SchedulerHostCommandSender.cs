using Microsoft.EntityFrameworkCore;
using System.Net.Http.Json;
using RoomControl.Api.Data;
using RoomControl.Api.Models;
using RoomControl.Api.Services;

namespace RoomControl.Scheduler.Host;

public sealed class SchedulerHostCommandSender(
    HttpClient httpClient,
    IDbContextFactory<ControlDbContext> contextFactory) : IControlCommandSender
{
    public async Task SendDigitalPulseAsync(
        Guid mappingId,
        bool enforceEnableJoin,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var mapping = await db.JoinMappings.AsNoTracking()
            .Where(item => item.Id == mappingId)
            .Select(item => new
            {
                item.Kind,
                item.ControllerId,
                item.SendJoinNumber,
                item.EnableJoinNumber,
                ControllerOnline = item.Controller != null && item.Controller.IsOnline
            })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException("控制点不存在，可能已被删除。");

        if (mapping.Kind != JoinKind.Digital)
        {
            throw new ConflictException("下发脉冲需要数字控制点。");
        }

        if (!mapping.ControllerOnline)
        {
            throw new ControllerUnavailableException("教室中控离线，无法下发指令。");
        }

        if (enforceEnableJoin && mapping.EnableJoinNumber > 0 &&
            !await db.JoinSnapshots.AsNoTracking().AnyAsync(snapshot =>
                snapshot.ControllerId == mapping.ControllerId &&
                snapshot.Kind == JoinKind.Digital &&
                snapshot.JoinNumber == mapping.EnableJoinNumber &&
                snapshot.DigitalValue, cancellationToken))
        {
            throw new ConflictException("使能 Join 未上报高电平，该控制点当前不可操作。");
        }

        await SendAsync(
            $"internal/v1/controllers/{mapping.ControllerId:D}/pulse",
            new { joinNumber = mapping.SendJoinNumber },
            cancellationToken);
    }

    public async Task SendAnalogAsync(
        Guid mappingId,
        ushort value,
        CancellationToken cancellationToken)
    {
        var mapping = await LoadMappingAsync(mappingId, JoinKind.Analog, cancellationToken);
        await SendAsync(
            $"internal/v1/controllers/{mapping.ControllerId:D}/analog",
            new { joinNumber = mapping.SendJoinNumber, value },
            cancellationToken);
    }

    public async Task SendSerialAsync(
        Guid mappingId,
        string value,
        CancellationToken cancellationToken)
    {
        var mapping = await LoadMappingAsync(mappingId, JoinKind.Serial, cancellationToken);
        await SendAsync(
            $"internal/v1/controllers/{mapping.ControllerId:D}/serial",
            new { joinNumber = mapping.SendJoinNumber, value },
            cancellationToken);
    }

    private async Task<(Guid ControllerId, int SendJoinNumber)> LoadMappingAsync(
        Guid mappingId,
        JoinKind kind,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var mapping = await db.JoinMappings.AsNoTracking()
            .Where(item => item.Id == mappingId)
            .Select(item => new
            {
                item.Kind,
                item.ControllerId,
                item.SendJoinNumber
            })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException("控制点不存在，可能已被删除。");

        if (mapping.Kind != kind)
        {
            throw new ConflictException("控制点类型不匹配。");
        }

        return (mapping.ControllerId, mapping.SendJoinNumber);
    }

    private async Task SendAsync(
        string path,
        object body,
        CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(path, body, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
        {
            throw new ControllerUnavailableException("教室中控离线，无法下发指令。");
        }

        response.EnsureSuccessStatusCode();
    }
}
