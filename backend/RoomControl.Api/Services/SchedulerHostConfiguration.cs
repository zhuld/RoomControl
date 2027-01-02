using RoomControl.Gateway;

namespace RoomControl.Api.Services;

public static class SchedulerHostConfiguration
{
    public const string InProcess = "InProcess";
    public const string Remote = "Remote";

    public static bool IsRemote(IConfiguration configuration) =>
        string.Equals(
            configuration["SchedulerHost:Mode"] ?? InProcess,
            Remote,
            StringComparison.OrdinalIgnoreCase);

    public static Uri ResolveEndpoint(IConfiguration configuration)
    {
        var value = configuration["SchedulerHost:Endpoint"];
        if (!Uri.TryCreate(value, UriKind.Absolute, out var endpoint) ||
            (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("SchedulerHost:Endpoint 必须是有效的 HTTP 或 HTTPS URL。");
        }

        return endpoint;
    }

    public static string ResolveKey(IConfiguration configuration) =>
        InternalHttpSecurity.ValidateSharedKey(
            configuration["SchedulerHost:SharedKey"],
            "SchedulerHost:SharedKey");
}
