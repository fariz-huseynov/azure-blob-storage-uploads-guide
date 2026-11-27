using Azure.Identity;
using Azure.Storage.Queues;
using Microsoft.Extensions.Azure;

namespace Files.Api.Storage;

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
            clients.AddQueueServiceClient(connectionString).ConfigureOptions(UseBase64);
            return;
        }

        clients.UseCredential(new DefaultAzureCredential());
        clients.AddBlobServiceClient(configuration.GetSection("Storage:Blob"));
        clients.AddQueueServiceClient(configuration.GetSection("Storage:Queue")).ConfigureOptions(UseBase64);
    }

    // Must match the worker: messages are Base64-encoded, as Azure Functions expects.
    private static void UseBase64(QueueClientOptions options) => options.MessageEncoding = QueueMessageEncoding.Base64;
}
