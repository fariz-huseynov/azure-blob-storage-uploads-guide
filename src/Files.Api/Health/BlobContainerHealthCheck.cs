using Azure.Storage.Blobs;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Files.Api.Health;

// Reuses the registered container client: same credentials, same connection pool.
public sealed class BlobContainerHealthCheck(BlobContainerClient container) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        try
        {
            var exists = await container.ExistsAsync(cancellationToken);
            return exists.Value
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy($"Container '{container.Name}' does not exist.");
        }
        // On timeout the token is cancelled and the health check framework reports it.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Unhealthy("Blob service unreachable.", ex);
        }
    }
}
