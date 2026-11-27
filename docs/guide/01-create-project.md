# Step 01 — Create the project

**What you'll do:** create a .NET 10 solution with a minimal API, and run Azurite, the Azure Storage emulator, in Docker Compose.

## Steps

1. Create a folder, pin the SDK and add a `.gitignore`.

   ```bash
   mkdir azure-blob-storage-uploads-guide && cd azure-blob-storage-uploads-guide
   git init
   dotnet new globaljson --sdk-version 10.0.401 --roll-forward latestFeature
   dotnet new gitignore
   ```

   [global.json](../../global.json) pins the SDK so everyone builds with the same compiler.
   `latestFeature` lets a newer 10.0.x feature band roll in.

2. Create the solution and the API project.

   ```bash
   dotnet new sln -n AzureBlobUploads
   dotnet new web -n Files.Api -o src/Files.Api
   dotnet sln add src/Files.Api/Files.Api.csproj
   ```

   In .NET 10, `dotnet new sln` writes the new XML-based `AzureBlobUploads.slnx` format.
   In [Files.Api.csproj](../../src/Files.Api/Files.Api.csproj), add `<LangVersion>latest</LangVersion>`
   next to the `Nullable` and `ImplicitUsings` lines the template already has.

3. Replace [Program.cs](../../src/Files.Api/Program.cs) with a root endpoint that names the service.

   ```csharp
   var builder = WebApplication.CreateBuilder(args);
   var app = builder.Build();

   app.MapGet("/", () => TypedResults.Ok(new { service = "Files.Api" }));

   app.Run();
   ```

4. Give the API a fixed port. In [launchSettings.json](../../src/Files.Api/Properties/launchSettings.json)
   set the `http` profile's `applicationUrl` to `http://localhost:5080`, the `https` profile's to
   `https://localhost:7080;http://localhost:5080`, and `launchBrowser` to `false` in both.

5. Add [docker-compose.yml](../../docker-compose.yml) at the repo root to run Azurite.

   ```yaml
   services:
     azurite:
       # Pinned so a new Azurite release never changes behaviour under you.
       image: mcr.microsoft.com/azure-storage/azurite:3.38.0
       container_name: azurite
       command: >
         azurite --blobHost 0.0.0.0 --queueHost 0.0.0.0 --tableHost 0.0.0.0
         --location /data
       ports:
         - "10000:10000" # Blob service
         - "10001:10001" # Queue service
       volumes:
         - azurite-data:/data
       healthcheck:
         test: ["CMD-SHELL", "nc -z 127.0.0.1 10000 && nc -z 127.0.0.1 10001"]
         interval: 5s
         timeout: 3s
         retries: 10

   volumes:
     azurite-data:
   ```

6. Start Azurite and wait until it is healthy.

   ```bash
   docker compose up -d --wait
   ```

## Check it works

```bash
dotnet build
dotnet run --project src/Files.Api
```

The build reports `0 Warning(s)` and `0 Error(s)`. In a second terminal:

```bash
curl -i http://localhost:5080/
```

```text
HTTP/1.1 200 OK
Content-Type: application/json; charset=utf-8

{"service":"Files.Api"}
```

Azurite answers too. A request without credentials is refused, which proves the blob service is up:

```bash
curl -i "http://127.0.0.1:10000/devstoreaccount1?comp=list"
```

```text
HTTP/1.1 403 Server failed to authenticate the request. ...
Server: Azurite-Blob/3.38.0
x-ms-error-code: AuthorizationFailure
```

`docker compose ps` shows the `azurite` container as `healthy`. Stop the API with <kbd>Ctrl</kbd>+<kbd>C</kbd>.
Leave Azurite running for the next step, or stop it with `docker compose down`
(your files stay in the `azurite-data` volume).

## Why it works

**Azure Storage** is a set of services behind one **storage account**. A storage account is the
top-level resource with a unique name; every URL starts with it. This guide uses two of its services:

| Term | What it is |
|---|---|
| Blob service | Stores files, called **blobs**. |
| Container | A folder-like group of blobs inside an account. Permissions and lifecycle rules apply per container. |
| Blob | One file plus its properties (size, content type, ETag) and your own **metadata** (key/value pairs). |
| Block blob | The blob type for ordinary files. It is uploaded in blocks, so large files upload in parts. |
| Queue service | Stores small messages that one app sends and another app reads later. |

**Azurite** is Microsoft's official emulator for Blob, Queue and Table Storage. It speaks the same
REST API as Azure, so the Azure SDK code you write later runs unchanged against both. It uses a
fixed development account called `devstoreaccount1`, which is why the URL above starts with it.
Blob listens on port 10000 and Queue on 10001.

The image tag is pinned (`3.38.0`) instead of `latest`, so the emulator only changes when you
decide. The health check makes `docker compose up --wait` return only when both ports accept
connections. The `azurite-data` volume keeps your blobs and queues when the container restarts.

`TypedResults.Ok(...)` returns a typed result. Minimal APIs use the type to write the response and
to describe the endpoint, and the compiler catches a wrong return type.
