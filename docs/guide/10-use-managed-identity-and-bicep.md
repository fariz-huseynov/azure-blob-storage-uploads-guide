# Step 10 — Use managed identity and Bicep

**What you'll do:** let both apps use `DefaultAzureCredential` and service URIs on Azure while keeping the Azurite connection string locally, issue user delegation SAS URLs when there is no account key, and describe the storage account, identity and roles in Bicep.

::: warning What was run and what was not
Everything in this step builds, and the **Azurite path runs** as before. The **Azure path was not run**:
`DefaultAzureCredential`, RBAC role assignments, user delegation SAS and `allowSharedKeyAccess: false`
need a real Azure subscription, and this guide never signs in to Azure or deploys anything.
`infra/main.bicep` was compiled with `az bicep build`, not deployed.
:::

## Steps

1. Add Azure Identity to both apps.

   ```bash
   dotnet add src/Files.Api package Azure.Identity
   dotnet add src/Files.Worker package Azure.Identity
   ```

   `Azure.Identity` is version 1.21.0.

2. Split the configuration into "Azure" (committed placeholders) and "Azurite" (Development only).
   [API appsettings.json](../../src/Files.Api/appsettings.json):

   ```json
   "Storage": {
     "ContainerName": "uploads",
     "Blob": {
       "ServiceUri": "https://<storage-account>.blob.core.windows.net"
     },
     "Queue": {
       "ServiceUri": "https://<storage-account>.queue.core.windows.net"
     }
   }
   ```

   [API appsettings.Development.json](../../src/Files.Api/appsettings.Development.json) moves the
   connection string from `Storage:Service:ConnectionString` to `Storage:ConnectionString` and turns on
   resource creation:

   ```json
   "Storage": {
     "CreateIfMissing": true,
     // Azurite emulator only: this is the public, well-known development account key
     // published in the Azurite docs. It is not a secret and does not work against Azure.
     "ConnectionString": "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=...;BlobEndpoint=http://127.0.0.1:10000/devstoreaccount1;QueueEndpoint=http://127.0.0.1:10001/devstoreaccount1;"
   }
   ```

   The worker's [appsettings.json](../../src/Files.Worker/appsettings.json) gets the same `Storage:Blob`
   and `Storage:Queue` placeholders; its
   [appsettings.Development.json](../../src/Files.Worker/appsettings.Development.json) has
   `Storage:ConnectionString` and `"Worker": { "CreateQueuesIfMissing": true }`.

3. Choose the client setup from configuration, in
   [StorageClientRegistration.cs](../../src/Files.Api/Storage/StorageClientRegistration.cs)
   (the worker has the same file in its own namespace,
   [StorageClientRegistration.cs](../../src/Files.Worker/StorageClientRegistration.cs), whose queue
   options also attach the step 07 `UndecodableMessages` handler).

   ```csharp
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
   ```

   Both `Program.cs` files now register clients with one line:

   ```csharp
   builder.Services.AddAzureClients(clients => clients.AddStorageClients(builder.Configuration));
   ```

4. Create storage resources only against Azurite.
   [StorageOptions.cs](../../src/Files.Api/Storage/StorageOptions.cs) gains a flag, and
   [StorageInitializer.cs](../../src/Files.Api/Storage/StorageInitializer.cs) returns early without it:

   ```csharp
   // True for Azurite. On Azure, Bicep creates the container and queues, and the app's
   // identity has data access only, without permission to create them.
   public bool CreateIfMissing { get; set; }
   ```

   ```csharp
   if (!options.Value.CreateIfMissing) return;
   ```

   The worker does the same with `WorkerOptions.CreateQueuesIfMissing` before its two `CreateIfNotExistsAsync` calls.

5. Sign SAS URLs with a user delegation key when the client has no account key
   ([UploadUrlEndpoint.cs](../../src/Files.Api/UploadUrls/UploadUrlEndpoint.cs)). The handler is now
   `async` and also takes the `BlobServiceClient`.

   ```csharp
   Uri uploadUrl;
   if (blob.CanGenerateSasUri)
   {
       // Key-based client (Azurite): a service SAS signed with the account key.
       uploadUrl = blob.GenerateSasUri(builder);
   }
   else
   {
       // Entra ID client (Azure): ask storage for a user delegation key, valid only for this
       // SAS's lifetime, and sign with it. Needs generateUserDelegationKey, which
       // Storage Blob Data Contributor includes.
       var key = await blobService.GetUserDelegationKeyAsync(startsOn, expiresOn, ct);
       uploadUrl = new BlobUriBuilder(blob.Uri)
       {
           Sas = builder.ToSasQueryParameters(key.Value, blobService.AccountName),
       }.ToUri();
   }
   ```

   The `BlobSasBuilder` (permissions, blob name, start, expiry, protocol) is unchanged and used by both branches.

6. Describe the Azure resources in [infra/main.bicep](../../infra/main.bicep).

   | Resource | Name | Settings |
   |---|---|---|
   | User-assigned managed identity | `id-files-dev` | Both apps run as this identity |
   | Storage account | `stfilesdev<unique>` | `allowSharedKeyAccess: false`, `defaultToOAuthAuthentication: true`, `allowBlobPublicAccess: false`, HTTPS only, TLS 1.2 |
   | Blob container | `uploads` | `publicAccess: None` |
   | Queues | `files-uploaded`, `files-uploaded-poison` | |
   | Lifecycle rule | `delete-old-uploads` | Delete block blobs under `uploads/` 30 days after their last change |
   | Role assignments | 4, on the storage account | See the table below |

   The account itself:

   ```bicep
   resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' = {
     name: storageAccountName
     location: location
     kind: 'StorageV2'
     sku: {
       name: 'Standard_LRS'
     }
     properties: {
       // No account keys: connection strings, account SAS and service SAS stop working.
       // Clients authenticate with Microsoft Entra ID; SAS URLs must be user delegation SAS.
       allowSharedKeyAccess: false
       defaultToOAuthAuthentication: true
       allowBlobPublicAccess: false
       supportsHttpsTrafficOnly: true
       minimumTlsVersion: 'TLS1_2'
       accessTier: 'Hot'
     }
   }
   ```

   The role assignments, one per built-in role:

   ```bicep
   resource dataRoles 'Microsoft.Authorization/roleAssignments@2022-04-01' = [
     for roleId in roleAssignments: {
       name: guid(storage.id, identity.id, roleId)
       scope: storage
       properties: {
         roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roleId)
         principalId: identity.properties.principalId
         principalType: 'ServicePrincipal'
       }
     }
   ]
   ```

   The template outputs `blobServiceUri` and `queueServiceUri` (the values for `Storage:Blob:ServiceUri`
   and `Storage:Queue:ServiceUri`) and the identity's `identityClientId`.

## Check it works

Compile the Bicep file. This checks syntax, types and resource schemas; it deploys nothing:

```bash
az bicep build --file infra/main.bicep --stdout > /dev/null
```

It finishes with no warnings or errors (the Azure CLI may print a notice that a newer Bicep release is
available). If you have only the standalone Bicep CLI, use `bicep build infra/main.bicep --stdout`.

Then confirm the local path is unchanged. With Azurite, the API and the worker running:

| Check | Result |
|---|---|
| `curl http://localhost:5080/health/ready` | `{"status":"Healthy", ...}` |
| Multipart upload | `201`, then the worker logs `Processed (sha256 f7255779...)` |
| `POST /files/upload-url`, then `PUT` to the URL | A service SAS (`sp=cw`) and `201` from Azurite |

To run on Azure you would deploy the template, attach the identity to the hosts that run the API and the
worker (App Service, Container Apps, AKS...), set `Storage:Blob:ServiceUri`, `Storage:Queue:ServiceUri` and
`AZURE_CLIENT_ID` from the outputs, and run without the Development settings. That part is outside this guide.

## Why it works

**Why account keys are risky.** An account key (and any connection string or SAS signed with it) grants
full control of every container and queue in the account. It never expires on its own, it is easy to
leak in a config file or a log, and rotating it breaks every client that holds it. Nothing records *who*
used it.

**Microsoft Entra ID and managed identity.** With Entra ID, a client sends an OAuth access token instead of
a key. A **managed identity** is an identity Azure creates for your app and manages the secrets of: the
host (App Service, Container Apps, a VM) gets tokens for it from a local endpoint, so there is no secret in
your configuration at all. A **user-assigned** identity is a standalone resource you can attach to several
hosts and create before them, which is why the Bicep file creates one for both apps.

**`DefaultAzureCredential`** tries a chain of credential sources in order: environment variables, workload
identity, managed identity, then developer tools (Visual Studio, Azure CLI, Azure PowerShell, azd). The same
code therefore runs on Azure with the managed identity and on a laptop with a developer's sign-in. With a
user-assigned identity, set `AZURE_CLIENT_ID` to its client ID so the right identity is used. In production
you can narrow it to `ManagedIdentityCredential` to skip the other probes.

**RBAC.** Azure role-based access control grants an identity a **role** on a **scope**. Storage has
data-plane roles that allow only data operations, nothing about the account itself:

| Role | Used for |
|---|---|
| Storage Blob Data Contributor | Upload, read, delete and set metadata on blobs; get a user delegation key |
| Storage Queue Data Reader | The API's readiness check reads queue properties |
| Storage Queue Data Message Sender | The API sends `FileUploaded`; the worker sends to the poison queue |
| Storage Queue Data Message Processor | The worker receives and deletes messages |

None of them can create queues, which is why `CreateIfMissing` is off on Azure and Bicep creates the
container and queues. For tighter access, assign the blob role on the container and the queue roles on
each queue, or give the API and the worker separate identities.

**User delegation SAS.** With `allowSharedKeyAccess: false` there is no key to sign a service SAS, but
direct uploads still need a URL. The API asks Blob Storage for a **user delegation key** with its Entra ID
token (`GetUserDelegationKeyAsync`), valid only for the SAS's lifetime, and signs the same `BlobSasBuilder`
with it. The resulting URL looks like the step 05 one with extra `skoid`, `sktid` and similar parameters.
It is tied to the identity that requested it: removing that identity's role invalidates the SAS, and
storage logs show who issued it. Each request fetches a new key here; a busy API could cache one key for
several minutes.

**Lifecycle management.** A **lifecycle rule** runs once a day inside the storage service and applies
actions (move to cool or archive tier, delete) to blobs that match a filter. Here, uploads older than 30
days are deleted, so storage costs and old personal data do not pile up. The rule runs in Azure only;
Azurite does not apply lifecycle rules.

**Bicep and AVM naming.** Bicep is Azure's language for infrastructure as code; `az bicep build` compiles it
to an ARM JSON template. Names follow the Azure Verified Modules / Cloud Adoption Framework abbreviations
(`st` for storage accounts, `id` for managed identities). `uniqueString(resourceGroup().id)` makes the
storage account name globally unique but stable for the same resource group, and role assignment names use
`guid(...)` so a redeploy updates the same assignments instead of creating duplicates.
