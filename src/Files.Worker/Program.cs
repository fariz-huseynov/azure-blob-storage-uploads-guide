using Files.Worker;
using Microsoft.Extensions.Azure;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddOptions<WorkerOptions>()
    .BindConfiguration(WorkerOptions.SectionName)
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddAzureClients(clients => clients.AddStorageClients(builder.Configuration));

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHostedService<FileProcessor>();

var host = builder.Build();
host.Run();
