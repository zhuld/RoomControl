namespace RoomControl.Api.Services;

public sealed record MediaHostCommand(
    string Operation,
    Guid? RoomId = null,
    Guid? RecordingId = null,
    Guid? SegmentId = null,
    Guid? UserId = null,
    Guid[]? RoomIds = null,
    string? Actor = null,
    string? Building = null,
    string? Floor = null,
    DateTimeOffset? StartUtc = null,
    DateTimeOffset? EndUtc = null,
    bool IsAdmin = false,
    bool OnlyIfEmpty = false,
    int? Days = null);

public sealed record MediaHostError(string Message);

public sealed record MediaHostFileInfo(string FileName, long Length);

public sealed record MediaCatalogRequest(Guid[] RoomIds, bool IncludeCameraCredentials);
