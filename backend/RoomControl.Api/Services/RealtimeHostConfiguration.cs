namespace RoomControl.Api.Services;

public static class RealtimeHostConfiguration
{
    public const string InProcess = "InProcess";
    public const string Remote = "Remote";

    public static bool IsRemote(IConfiguration configuration) =>
        string.Equals(
            configuration["RealtimeHost:Mode"] ?? InProcess,
            Remote,
            StringComparison.OrdinalIgnoreCase);

    public static Uri ResolveEndpoint(IConfiguration configuration) =>
        MediaTransportSecurity.ValidateEndpoint(configuration["RealtimeHost:Endpoint"], "RealtimeHost:Endpoint");

    public static string ResolveKey(IConfiguration configuration)
    {
        return RoomControl.Gateway.InternalHttpSecurity.ValidateSharedKey(
            configuration["RealtimeHost:SharedKey"],
            "RealtimeHost:SharedKey");
    }
}
