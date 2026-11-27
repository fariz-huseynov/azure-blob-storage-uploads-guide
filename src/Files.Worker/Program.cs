using Azure.Storage.Queues;
using Files.Contracts;
using Files.Worker;
using Microsoft.Extensions.Azure;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddOptions<WorkerOptions>()
    .BindConfiguration(WorkerOptions.SectionName)
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddAzureClients(clients =>
{
    var storage = builder.Configuration.GetSection("Storage:Service");
    clients.AddBlobServiceClient(storage);
    // Must match the API: messages are Base64-encoded, as Azure Functions expects.
    clients.AddQueueServiceClient(storage)
        .ConfigureOptions(o => o.MessageEncoding = QueueMessageEncoding.Base64);
});

builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<QueueServiceClient>().GetQueueClient(FileUploaded.QueueName));

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHostedService<FileProcessor>();

var host = builder.Build();
host.Run();
