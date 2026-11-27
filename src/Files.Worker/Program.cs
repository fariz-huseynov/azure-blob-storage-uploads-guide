using Azure.Storage.Queues;
using Files.Worker;
using Microsoft.Extensions.Azure;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddOptions<WorkerOptions>()
    .BindConfiguration(WorkerOptions.SectionName)
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddAzureClients(clients =>
{
    // Retry policy and timeouts for every Azure client, from the AzureDefaults section.
    clients.ConfigureDefaults(builder.Configuration.GetSection("AzureDefaults"));

    var storage = builder.Configuration.GetSection("Storage:Service");
    clients.AddBlobServiceClient(storage);
    // Must match the API: messages are Base64-encoded, as Azure Functions expects.
    clients.AddQueueServiceClient(storage)
        .ConfigureOptions((o, services) =>
        {
            o.MessageEncoding = QueueMessageEncoding.Base64;
            UndecodableMessages.MoveToPoison(o, services);
        });
});

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHostedService<FileProcessor>();

var host = builder.Build();
host.Run();
