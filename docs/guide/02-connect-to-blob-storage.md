# Step 02 — Connect to Blob Storage

**What you'll do:** register a `BlobServiceClient` with `AddAzureClients`, create the blob container at startup, and list its blobs on `GET /files`.

## Steps

1. Add the Azure Storage Blobs SDK and the Azure client integration for dependency injection.

   ```bash
   dotnet add src/Files.Api package Azure.Storage.Blobs
   dotnet add src/Files.Api package Microsoft.Extensions.Azure
   ```

   | Package | Version | Why |
   |---|---|---|
   | `Azure.Storage.Blobs` | 12.30.2 | `BlobServiceClient`, `BlobContainerClient`, `BlobClient` |
   | `Microsoft.Extensions.Azure` | 1.14.1 | `AddAzureClients`: registers SDK clients from configuration |

2. Put the container name in [appsettings.json](../../src/Files.Api/appsettings.json).
   `Azure` logging is set to `Warning`, because the SDK logs every HTTP request at `Information`.

   ```json
   "Logging": {
     "LogLevel": {
       "Default": "Information",
       "Microsoft.AspNetCore": "Warning",
       "Azure": "Warning"
     }
   },
   "Storage": {
     "ContainerName": "uploads"
   }
   ```

3. Put the Azurite connection string in
   [appsettings.Development.json](../../src/Files.Api/appsettings.Development.json) only.

   ```json
   "Storage": {
     "Service": {
       // Azurite emulator only: this is the public, well-known development account key
       // published in the Azurite docs. It is not a secret and does not work against Azure.
       "ConnectionString": "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;BlobEndpoint=http://127.0.0.1:10000/devstoreaccount1;QueueEndpoint=http://127.0.0.1:10001/devstoreaccount1;"
     }
   }
   ```

4. Add validated options in [StorageOptions.cs](../../src/Files.Api/Storage/StorageOptions.cs).

   ```csharp
   public sealed class StorageOptions
   {
       public const string SectionName = "Storage";

       // Azure container names: 3-63 lowercase letters, digits and single hyphens.
       [Required]
       [RegularExpression("^[a-z0-9](?!.*--)[a-z0-9-]{1,61}[a-z0-9]$")]
       public string ContainerName { get; set; } = "";
   }
   ```

5. Create the container at startup with a hosted service,
   [StorageInitializer.cs](../../src/Files.Api/Storage/StorageInitializer.cs).

   ```csharp
   public sealed class StorageInitializer(BlobContainerClient container, ILogger<StorageInitializer> logger)
       : IHostedService
   {
       public async Task StartAsync(CancellationToken cancellationToken)
       {
           var response = await container.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
           if (response is not null)
           {
               logger.LogInformation("Created blob container {Container}", container.Name);
           }
       }

       public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
   }
   ```

6. Register the options, the client, the container and the initializer in
   [Program.cs](../../src/Files.Api/Program.cs).

   ```csharp
   builder.Services.AddOptions<StorageOptions>()
       .BindConfiguration(StorageOptions.SectionName)
       .ValidateDataAnnotations()
       .ValidateOnStart();

   builder.Services.AddAzureClients(clients =>
   {
       clients.AddBlobServiceClient(builder.Configuration.GetSection("Storage:Service"));
   });

   builder.Services.AddSingleton(sp =>
   {
       var options = sp.GetRequiredService<IOptions<StorageOptions>>().Value;
       return sp.GetRequiredService<BlobServiceClient>().GetBlobContainerClient(options.ContainerName);
   });

   builder.Services.AddHostedService<StorageInitializer>();
   ```

7. List blobs in [FileEndpoints.cs](../../src/Files.Api/Files/FileEndpoints.cs) and map the group with
   `app.MapFileEndpoints()`. [FileSummary.cs](../../src/Files.Api/Files/FileSummary.cs) is the response record.

   ```csharp
   private static async Task<IResult> ListFiles(BlobContainerClient container, CancellationToken ct)
   {
       var result = new List<FileSummary>();
       await foreach (var blob in container.GetBlobsAsync(cancellationToken: ct))
       {
           result.Add(new FileSummary(
               blob.Name,
               blob.Properties.ContentLength,
               blob.Properties.ContentType,
               blob.Properties.LastModified));
       }

       return TypedResults.Ok(result);
   }
   ```

## Check it works

```bash
docker compose up -d --wait
dotnet run --project src/Files.Api
```

The first start logs that it created the container:

```text
info: Files.Api.Storage.StorageInitializer[0]
      Created blob container uploads
info: Microsoft.Hosting.Lifetime[14]
      Now listening on: http://localhost:5080
```

```bash
curl -i http://localhost:5080/files
```

```text
HTTP/1.1 200 OK
Content-Type: application/json; charset=utf-8

[]
```

The container is empty for now; step 03 adds uploads. Restart the app: the log line does not
appear again, because `CreateIfNotExistsAsync` returns `null` when the container already exists.

Bad configuration fails at startup, not on the first request:

```bash
dotnet run --project src/Files.Api -- --Storage:ContainerName=Bad_Name
```

```text
Unhandled exception. Microsoft.Extensions.Options.OptionsValidationException: DataAnnotation validation failed
for 'StorageOptions' members: 'ContainerName' with the error: 'The field ContainerName must match the regular expression ...
```

## Why it works

The Blob SDK has three client types, one per level:

| Client | Points at | Used for |
|---|---|---|
| `BlobServiceClient` | The storage account's blob service | Containers, account properties, SAS keys |
| `BlobContainerClient` | One container | Creating it, listing blobs |
| `BlobClient` | One blob | Upload, download, properties, metadata, delete |

All three are thread-safe and keep a pool of HTTP connections. Create them once and reuse them:
a new client per request wastes connections. `AddAzureClients` registers `BlobServiceClient` as a
singleton, and the container client is built from it once, also as a singleton.

`AddBlobServiceClient(IConfiguration)` reads the client from a configuration section. A
`ConnectionString` key gives it the account endpoint and key. A **connection string** with an
account key grants full access to the whole account, so a real one is a secret: it belongs in
`dotnet user-secrets` or Azure Key Vault, never in a file you commit. Here the only connection
string is Azurite's public development key, and it lives only in the Development settings file.

**Validated options** bind a settings section to a class and check it. `ValidateOnStart` runs the
checks when the host starts, so a typo in the container name stops the app at once instead of
failing on the first upload.

A **hosted service** (`IHostedService`) runs code when the host starts and stops. ASP.NET Core
starts your hosted services before Kestrel listens, so the container exists before any request.
In production you would often create containers with infrastructure as code instead, and give the
app no permission to create them.

`GetBlobsAsync` returns an `AsyncPageable<BlobItem>`. The SDK fetches pages of up to 5,000 blobs and
`await foreach` walks through them, requesting the next page only when needed.
