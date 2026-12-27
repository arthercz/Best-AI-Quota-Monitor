using System.Net.Http;

namespace ClaudeUsageWidgetProvider;

/// <summary>
/// Shared HTTP infrastructure. All production HttpClients ride on one SocketsHttpHandler
/// so connection pools (TCP/TLS sessions) are reused across clients and refresh cycles.
/// Never dispose the handler — clients must be created with disposeHandler: false.
/// </summary>
internal static class SharedHttp
{
    private static readonly SocketsHttpHandler Handler = new()
    {
        // Recycle connections periodically so DNS/TLS state does not go stale
        // during multi-day uptimes.
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        MaxConnectionsPerServer = 8,
    };

    public static HttpClient Create(TimeSpan timeout) =>
        new(Handler, disposeHandler: false) { Timeout = timeout };
}
