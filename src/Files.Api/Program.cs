using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using Files.Api.Files;
using Files.Api.Health;
using Files.Api.Storage;
using Files.Api.UploadUrls;
using Files.Contracts;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using BadHttpRequestException = Microsoft.AspNetCore.Http.BadHttpRequestException;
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
    // Retry policy and timeouts for every Azure client, from the AzureDefaults section.
    clients.ConfigureDefaults(builder.Configuration.GetSection("AzureDefaults"));

    var storage = builder.Configuration.GetSection("Storage:Service");
    clients.AddBlobServiceClient(storage);
    // Must match the worker: messages are Base64-encoded, as Azure Functions expects.
    clients.AddQueueServiceClient(storage)
        .ConfigureOptions(o => o.MessageEncoding = QueueMessageEncoding.Base64);
});

builder.Services.AddSingleton(sp =>
{
    var options = sp.GetRequiredService<IOptions<StorageOptions>>().Value;
    return sp.GetRequiredService<BlobServiceClient>().GetBlobContainerClient(options.ContainerName);
});
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<QueueServiceClient>().GetQueueClient(FileUploaded.QueueName));

builder.Services.AddHostedService<StorageInitializer>();

builder.Services.AddOptions<UploadOptions>()
    .BindConfiguration(UploadOptions.SectionName)
    .ValidateDataAnnotations()
    .ValidateOnStart();

// Reject oversized bodies while they stream in, before the form is buffered.
builder.Services.AddOptions<KestrelServerOptions>()
    .Configure<IOptions<UploadOptions>>((kestrel, uploads) =>
        kestrel.Limits.MaxRequestBodySize = uploads.Value.MaxBytes + UploadOptions.MultipartOverheadBytes);
builder.Services.AddOptions<FormOptions>()
    .Configure<IOptions<UploadOptions>>((form, uploads) =>
        form.MultipartBodyLengthLimit = uploads.Value.MaxBytes + UploadOptions.MultipartOverheadBytes);

builder.Services.AddOptions<SasOptions>()
    .BindConfiguration(SasOptions.SectionName)
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddSingleton(TimeProvider.System);

// The timeout caps a check while the SDK is still retrying an unreachable endpoint.
builder.Services.AddHealthChecks()
    .AddCheck<BlobContainerHealthCheck>("blob", tags: [HealthEndpoints.ReadyTag], timeout: TimeSpan.FromSeconds(5))
    .AddCheck<QueueHealthCheck>("queue", tags: [HealthEndpoints.ReadyTag], timeout: TimeSpan.FromSeconds(5));

builder.Services.AddProblemDetails();

var app = builder.Build();

// Binding and body-size errors (missing form, body over the limit) carry their own
// status code: answer 400 or 413 as ProblemDetails instead of a generic 500.
app.UseExceptionHandler(new ExceptionHandlerOptions
{
    StatusCodeSelector = ex => ex is BadHttpRequestException bad ? bad.StatusCode : StatusCodes.Status500InternalServerError,
});
app.UseStatusCodePages();

app.MapGet("/", () => TypedResults.Ok(new { service = "Files.Api" }));
app.MapFileEndpoints();
app.MapHealthEndpoints();

app.Run();
