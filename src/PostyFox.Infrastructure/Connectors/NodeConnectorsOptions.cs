namespace PostyFox.Infrastructure.Connectors;

public sealed class NodeConnectorsOptions
{
    public const string SectionName = "NodeConnectors";
    public string BaseUrl { get; set; } = "http://connectors-node:8090";
    /// <summary>Shared internal token sent as X-Internal-Token to the Node service.</summary>
    public string? InternalToken { get; set; }
    /// <summary>Limit for operations a user may be waiting on (auth checks, limits, targets, …).</summary>
    public int TimeoutSeconds { get; set; } = 100;
    /// <summary>
    /// Limit for deliver, repost and delete. Giving up while the Node service is still working makes the
    /// retry a possible duplicate, so this must exceed a Cloudflare solve (CF_SOLVER_TIMEOUT_MS, 180s), a
    /// second solve after a rejected clearance, FurAffinity's 70s post interval and the upload. Keep it
    /// below RabbitMQ's 30-minute consumer ack timeout.
    /// </summary>
    public int DeliveryTimeoutSeconds { get; set; } = 600;
}
