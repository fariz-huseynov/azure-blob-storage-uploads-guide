# Step 09 — Add retries and health checks

**What you'll do:** set the Azure SDK retry policy from configuration, add `/health/live` and `/health/ready` endpoints with checks for the blob container and the queue, and make the worker log its health.

## Steps

1. Add an `AzureDefaults` section to both apps'
   [API appsettings.json](../../src/Files.Api/appsettings.json) and
   [worker appsettings.json](../../src/Files.Worker/appsettings.json).

   ```json
   "AzureDefaults": {
     "Retry": {
       "Mode": "Exponential",
       "MaxRetries": 3,
       "Delay": "00:00:00.500",
       "MaxDelay": "00:00:10",
       "NetworkTimeout": "00:00:30"
     }
   }
   ```

   | Setting | Value | Meaning |
   |---|---|---|
   | `Mode` | `Exponential` | Wait longer after each failure (0.5 s, 1 s, 2 s, ...) with random jitter |
   | `MaxRetries` | `3` | Retries after the first try: 4 requests at most |
   | `Delay` | 0.5 s | First wait |
   | `MaxDelay` | 10 s | Longest wait between tries |
   | `NetworkTimeout` | 30 s | Per-try timeout for one HTTP request |

2. Apply it to every client in both [API Program.cs](../../src/Files.Api/Program.cs) and
   [worker Program.cs](../../src/Files.Worker/Program.cs).

   ```csharp
   builder.Services.AddAzureClients(clients =>
   {
       // Retry policy and timeouts for every Azure client, from the AzureDefaults section.
       clients.ConfigureDefaults(builder.Configuration.GetSection("AzureDefaults"));

       var storage = builder.Configuration.GetSection("Storage:Service");
       // ...
   });
   ```

3. Write one health check per dependency, reusing the registered clients.
   [BlobContainerHealthCheck.cs](../../src/Files.Api/Health/BlobContainerHealthCheck.cs):

   ```csharp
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
   ```

   [QueueHealthCheck.cs](../../src/Files.Api/Health/QueueHealthCheck.cs) is the same with
   `queue.ExistsAsync`.

4. Register them with a `ready` tag and a timeout.

   ```csharp
   // The timeout caps a check while the SDK is still retrying an unreachable endpoint.
   builder.Services.AddHealthChecks()
       .AddCheck<BlobContainerHealthCheck>("blob", tags: [HealthEndpoints.ReadyTag], timeout: TimeSpan.FromSeconds(5))
       .AddCheck<QueueHealthCheck>("queue", tags: [HealthEndpoints.ReadyTag], timeout: TimeSpan.FromSeconds(5));
   ```

5. Map two endpoints in [HealthEndpoints.cs](../../src/Files.Api/Health/HealthEndpoints.cs) and call
   `app.MapHealthEndpoints()`.

   ```csharp
   // Liveness: the process runs and answers. No dependencies, so a storage outage
   // never makes the orchestrator restart a healthy process.
   app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });

   // Readiness: storage is reachable, so send traffic here.
   app.MapHealthChecks("/health/ready", new HealthCheckOptions
   {
       Predicate = check => check.Tags.Contains(ReadyTag),
       ResponseWriter = WriteJsonAsync,
   });
   ```

   `WriteJsonAsync` writes the overall status and each check's status and description, without exception details.

6. Make the worker log health changes once, in [FileProcessor.cs](../../src/Files.Worker/FileProcessor.cs).

   ```csharp
   // Log health changes once, not on every failed poll, so an outage does not flood the logs.
   var healthy = true;
   using var timer = new PeriodicTimer(_options.PollInterval, time);
   do
   {
       try
       {
           await DrainQueueAsync(stoppingToken);
           if (!healthy)
           {
               healthy = true;
               logger.LogInformation("Worker healthy: queue {Queue} reachable again", _queue.Name);
           }
       }
       catch (Exception ex) when (ex is not OperationCanceledException)
       {
           // The SDK has already retried with backoff; wait for the next tick and try again.
           if (healthy)
           {
               healthy = false;
               logger.LogError(ex, "Worker unhealthy: polling {Queue} failed, retrying every {PollInterval}",
                   _queue.Name, _options.PollInterval);
           }
       }
   }
   while (await timer.WaitForNextTickAsync(stoppingToken));
   ```

## Check it works

Run Azurite, the API and the worker.

```bash
curl -i http://localhost:5080/health/ready
```

```text
HTTP/1.1 200 OK
Content-Type: application/json; charset=utf-8
Cache-Control: no-store, no-cache

{"status":"Healthy","checks":{"blob":{"status":"Healthy","description":null},"queue":{"status":"Healthy","description":null}}}
```

![GET /health/ready in a browser: status Healthy, with the blob and queue checks both Healthy](./images/health-ready.png)

`curl http://localhost:5080/health/live` answers `200 Healthy` as plain text. Now simulate an outage:

```bash
docker compose stop
curl -i -w "\ntime %{time_total}s\n" http://localhost:5080/health/ready
```

```text
HTTP/1.1 503 Service Unavailable

{"status":"Unhealthy","checks":{"blob":{"status":"Unhealthy","description":"Blob service unreachable."},"queue":{"status":"Unhealthy","description":"Queue service unreachable."}}}
time 3.639804s
```

The 3.6 seconds are the retry policy at work: the first try, then three retries after about 0.5, 1 and 2
seconds. `/health/live` still answers `200`. The worker logs one error, not one per poll:

```text
fail: Files.Worker.FileProcessor[0]
      Worker unhealthy: polling files-uploaded failed, retrying every 00:00:02
      System.AggregateException: Retry failed after 4 tries. ... (Connection refused (127.0.0.1:10001)) ...
```

Bring storage back:

```bash
docker compose start
```

`/health/ready` returns `200` again, and the worker logs:

```text
info: Files.Worker.FileProcessor[0]
      Worker healthy: queue files-uploaded reachable again
```

## Why it works

**Transient faults.** Cloud services fail briefly all the time: a dropped connection, a `503 Server Busy`,
a `429` throttling answer, a timeout during a failover. Retrying after a short wait usually succeeds.
Every Azure SDK client has a built-in **retry policy** that retries these errors (and not, say, a `404`
or `412`, which a retry cannot fix).

**Exponential backoff with jitter.** Retrying immediately and repeatedly makes an overloaded service worse.
Exponential mode doubles the wait each time, up to `MaxDelay`, and adds randomness so many clients do not
retry at the same instant. `NetworkTimeout` limits each try, so a hung connection does not block forever.

**`ConfigureDefaults`** applies one `ClientOptions` section to every client created by `AddAzureClients`.
Retry settings now live in configuration and can differ per environment without code changes; a single
client can still override them with its own `ConfigureOptions`.

**Liveness vs readiness.** Orchestrators such as Kubernetes and Azure Container Apps ask two questions:

| Probe | Question | On failure |
|---|---|---|
| Liveness (`/health/live`) | Is the process stuck? | Restart the container |
| Readiness (`/health/ready`) | Can it do useful work now? | Stop sending traffic until it recovers |

A storage outage is a readiness problem. If liveness checked storage, every replica would be restarted
during an outage, which fixes nothing and adds cold starts. So liveness runs no checks
(`Predicate = _ => false`) and readiness runs the tagged ones.

**Health checks that reuse clients.** The checks take the same singleton `BlobContainerClient` and
`QueueClient` as the endpoints, so they test the real configuration (endpoint, credentials, retry policy)
and add no connections. `ExistsAsync` is a cheap metadata request. The 5-second timeout caps a check
while the SDK is still retrying. Health responses are sent with `Cache-Control: no-store`, so proxies
never cache a stale answer, and the JSON omits exception messages, which can leak internal host names.

**Worker health.** The worker has no HTTP endpoint, so it reports health through its logs: one error when
polling starts failing, one information line when it recovers. Alerting on the error line is enough to
notice an outage, and logs are not flooded while it lasts.
