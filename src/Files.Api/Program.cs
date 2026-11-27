using Azure.Storage.Blobs;
using Files.Api.Files;
using Files.Api.Storage;
using Microsoft.Extensions.Azure;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOptions<StorageOptions>()
    .BindConfiguration(StorageOptions.SectionName)
    .ValidateDataAnnotations()
    .ValidateOnStart();

// One BlobServiceClient for the whole app: Azure SDK clients are thread-safe
// and reuse their HTTP connections, so they are registered as singletons.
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

var app = builder.Build();

app.MapGet("/", () => TypedResults.Ok(new { service = "Files.Api" }));
app.MapFileEndpoints();

app.Run();
