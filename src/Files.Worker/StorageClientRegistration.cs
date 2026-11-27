using Azure.Identity;
using Azure.Storage.Queues;
using Microsoft.Extensions.Azure;

namespace Files.Worker;

public static class StorageClientRegistration
{
    // Azurite: a connection string with the emulator's well-known key.
    // Azure: service URIs and Microsoft Entra ID tokens from DefaultAzureCredential, no keys at all.
    public static void AddStorageClients(this AzureClientFactoryBuilder clients, IConfiguration configuration)
    {
        // Retry policy and timeouts for every Azure client, from the AzureDefaults section.
        clients.ConfigureDefaults(configuration.GetSection("AzureDefaults"));

        var connectionString = configuration["Storage:ConnectionString"];
        if (!string.IsNullOrEmpty(connectionString))
        {
            clients.AddBlobServiceClient(connectionString);
            clients.AddQueueServiceClient(connectionString).ConfigureOptions(ConfigureQueue);
            return;
        }

        clients.UseCredential(new DefaultAzureCredential());
        clients.AddBlobServiceClient(configuration.GetSection("Storage:Blob"));
        clients.AddQueueServiceClient(configuration.GetSection("Storage:Queue")).ConfigureOptions(ConfigureQueue);
    }

    // Must match the API: messages are Base64-encoded, as Azure Functions expects.
    // Messages that are not Base64 go to the poison queue.
    private static void ConfigureQueue(QueueClientOptions options, IServiceProvider services)
    {
        options.MessageEncoding = QueueMessageEncoding.Base64;
        UndecodableMessages.MoveToPoison(options, services);
    }
}
