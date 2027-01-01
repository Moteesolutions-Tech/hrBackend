namespace Motee.Api.Http;

internal static class RequestContextKeys
{
    public const string RequestId = "RequestId";
    public const string CorrelationId = "CorrelationId";
    public const string IpAddress = "IpAddress";
    public const string StartedAt = "StartedAt";
}
