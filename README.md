# Azure Blob Storage file uploads in ASP.NET Core (.NET 10), step by step

[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Guide website](https://img.shields.io/badge/guide-website-0f3b6e)](https://fariz-huseynov.github.io/azure-blob-storage-uploads-guide/)
[![License: MIT](https://img.shields.io/badge/license-MIT-green)](LICENSE)

Build an ASP.NET Core minimal API in .NET 10 that uploads, lists, streams and deletes files in
**Azure Blob Storage**, hands out short-lived **SAS URLs** for direct uploads, and processes every
file through **Azure Queue Storage** with a worker service: SHA-256 checksums, poison queues,
ETag concurrency, SDK retries and health checks. Part 2 switches to **managed identity** with
`DefaultAzureCredential`, user delegation SAS and **Bicep**. Everything runs locally on **Azurite**,
the official Azure Storage emulator, in Docker. Each step is one git commit and tag.

**[Read it as a website](https://fariz-huseynov.github.io/azure-blob-storage-uploads-guide/)**

![Architecture: a client calls Files.Api, which writes to the uploads blob container and the files-uploaded queue; Files.Worker reads the queue, hashes blobs and writes metadata; failures go to files-uploaded-poison; SAS uploads go straight to the container](docs/guide/images/architecture.svg)

## Quick start

Prerequisites: [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and Docker.

```bash
git clone https://github.com/fariz-huseynov/azure-blob-storage-uploads-guide.git
cd azure-blob-storage-uploads-guide
docker compose up -d --wait           # Azurite: blob 10000, queue 10001
dotnet run --project src/Files.Api    # http://localhost:5080
dotnet run --project src/Files.Worker # in a second terminal
curl -F "file=@./sample.pdf;type=application/pdf" http://localhost:5080/files
curl http://localhost:5080/files      # "status":"processed" a moment later
```

## Steps

| Step | What you do | Guide |
|---|---|---|
| 01 | Create the solution and a minimal API, and run Azurite in Docker Compose | [Create the project](docs/guide/01-create-project.md) |
| 02 | Register `BlobServiceClient` with `AddAzureClients`, create the container and list blobs | [Connect to Blob Storage](docs/guide/02-connect-to-blob-storage.md) |
| 03 | Accept multipart uploads, validate size and type, and stream them into a blob | [Upload files](docs/guide/03-upload-files.md) |
| 04 | Stream blobs back with range requests and ETags, and delete them | [Download and delete files](docs/guide/04-download-and-delete-files.md) |
| 05 | Issue a short-lived, write-only SAS URL so clients upload straight to Blob Storage | [Upload directly with a SAS URL](docs/guide/05-upload-with-sas-url.md) |
| 06 | Send a queue message after each upload and process it in a worker service | [Process uploads with a queue](docs/guide/06-process-uploads-with-a-queue.md) |
| 07 | Use the dequeue count to move repeatedly failing messages to a poison queue | [Handle poison messages](docs/guide/07-handle-poison-messages.md) |
| 08 | Use `If-None-Match` and `If-Match` so concurrent writers never overwrite each other | [Prevent overwrites with ETags](docs/guide/08-prevent-overwrites-with-etags.md) |
| 09 | Tune the SDK retry policy and add liveness and readiness checks | [Add retries and health checks](docs/guide/09-add-retries-and-health-checks.md) |
| 10 | Switch to `DefaultAzureCredential` and user delegation SAS, and describe storage in Bicep | [Use managed identity and Bicep](docs/guide/10-use-managed-identity-and-bicep.md) |

Check out any step with `git checkout step-01` … `git checkout step-10`.

- [Testing locally](docs/guide/testing-locally.md): a checklist for every feature, with expected results.
- [Troubleshooting](docs/guide/troubleshooting.md): real errors, what they mean and how to fix them.

The Microsoft Entra ID path of step 10 (managed identity, RBAC, user delegation SAS) builds but needs a
real Azure storage account; it was not run for this guide, and nothing here deploys to Azure.

## License

[MIT](LICENSE)
