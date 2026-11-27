# Testing locally

A checklist to exercise every feature of the finished app (tag `step-10`) against Azurite. Each row says
what to run and what you should see. Nothing here needs an Azure account.

![Architecture: a client calls Files.Api, which writes to the uploads blob container and the files-uploaded queue; Files.Worker reads the queue, hashes blobs and writes metadata; failures go to files-uploaded-poison; SAS uploads go straight to the container](./images/architecture.svg)

## Start everything

```bash
docker compose up -d --wait            # Azurite: blob 10000, queue 10001
dotnet build                           # 0 Warning(s), 0 Error(s)
dotnet run --project src/Files.Api     # terminal 1, http://localhost:5080
dotnet run --project src/Files.Worker  # terminal 2
```

Create test files in an empty folder:

```bash
printf 'Hello from Azurite!\n' > hello.txt
: > empty.txt
cp /path/to/any.pdf sample.pdf
```

## API basics

| # | Run | Expected |
|---|---|---|
| 1 | `curl -i http://localhost:5080/` | `200`, `{"service":"Files.Api"}` |
| 2 | `curl http://localhost:5080/files` | `200`, a JSON array (empty on a fresh Azurite) |
| 3 | `curl -i http://localhost:5080/health/live` | `200`, `Healthy` |
| 4 | `curl -i http://localhost:5080/health/ready` | `200`, JSON with `blob` and `queue` both `Healthy` |

## Uploads (steps 03 and 08)

| # | Run | Expected |
|---|---|---|
| 5 | `curl -i -F "file=@sample.pdf;type=application/pdf" http://localhost:5080/files` | `201`, `Location: /files/<id>`, an `ETag` header, `"status":"pending"` |
| 6 | Same, with `filename=Invoice März 2026.pdf` | `201`; `GET /files` shows the name with `ä` |
| 7 | `curl -i -X POST http://localhost:5080/files` | `400` ProblemDetails, `Bad Request` |
| 8 | `curl -i -F "file=@empty.txt;type=text/plain" http://localhost:5080/files` | `400`, `Empty file` |
| 9 | `curl -i -F "file=@hello.txt;type=application/x-msdownload" http://localhost:5080/files` | `415`, `Unsupported file type` |
| 10 | Restart the API with `-- --Uploads:MaxBytes=1000`, upload a 5 KB file | `413`, `File too large` |
| 11 | Same API, upload a file over 66 KB | `413`, `Content Too Large` (Kestrel limit) |

## Processing (steps 06 and 07)

| # | Run | Expected |
|---|---|---|
| 12 | After row 5, watch the worker terminal | `Processed (sha256 …) <id>/sample.pdf` within about 2 seconds |
| 13 | `curl http://localhost:5080/files` | The file has `"status":"processed"` and a `sha256` equal to `shasum -a 256 sample.pdf` |
| 14 | Stop the worker, upload a file, start the worker | The waiting message is processed at startup |
| 15 | Stop the worker, upload `gone.txt`, `DELETE` it, start the worker with `-- --Worker:VisibilityTimeout=00:00:02 --Worker:MaxAttempts=3` | `Attempt 1/3 … 404 BlobNotFound`, `Attempt 2/3 …`, then `Moved message … to files-uploaded-poison after 3 attempt(s)` |
| 15b | (optional) With the worker stopped, send a plain-text message to `files-uploaded` with Azure Storage Explorer (encoding option off), then start the worker | `Moved message … to files-uploaded-poison: not valid Base64`; other messages keep flowing |

## Downloads and deletes (steps 04 and 08)

| # | Run | Expected |
|---|---|---|
| 16 | `curl -o out.pdf http://localhost:5080/files/<id>` then `cmp out.pdf sample.pdf` | No output from `cmp`: the files are identical |
| 17 | `curl -s -D - -o /dev/null http://localhost:5080/files/<id>` | `Accept-Ranges: bytes`, `ETag`, `Last-Modified`, `Content-Disposition: attachment; …` |
| 18 | `curl -i -r 0-7 http://localhost:5080/files/<id>` | `206`, `Content-Range: bytes 0-7/<size>`, body `%PDF-1.x` |
| 19 | `curl -i -H 'If-None-Match: "<etag>"' http://localhost:5080/files/<id>` | `304 Not Modified` |
| 20 | `curl -i http://localhost:5080/files/00000000-0000-0000-0000-000000000001` | `404` ProblemDetails |
| 21 | `DELETE` with `If-Match:` the ETag from the upload (row 5), after the worker processed it | `412`, `File changed` |
| 22 | `DELETE` with `If-Match:` the current ETag (row 17) | `204` |
| 23 | The same `DELETE` again | `404` |

## Direct uploads with SAS (steps 05 and 08)

| # | Run | Expected |
|---|---|---|
| 24 | `curl -s -H "Content-Type: application/json" -d '{"fileName":"report.pdf","contentType":"application/pdf"}' http://localhost:5080/files/upload-url` | `200`, an `uploadUrl` with `sp=cw&sr=b`, `requiredHeaders` including `If-None-Match: *` |
| 25 | `curl -i -X PUT -H "x-ms-blob-type: BlockBlob" -H "x-ms-blob-content-type: application/pdf" -H "If-None-Match: *" --data-binary @sample.pdf "<uploadUrl>"` | `201` from `Azurite-Blob/3.38.0` |
| 26 | The same PUT again | `409`, `BlobAlreadyExists` |
| 27 | `curl -i "<uploadUrl>"` (GET) | `403`: the SAS cannot read |
| 28 | PUT to a different blob name with the same query string | `403`: the signature covers one blob |
| 29 | Request with `"contentType":"application/x-msdownload"` | `415`, no URL issued |

## Resilience (step 09)

| # | Run | Expected |
|---|---|---|
| 30 | `docker compose stop`, then `curl -i http://localhost:5080/health/ready` | `503` after about 3.5 s (retries), both checks `Unhealthy` |
| 31 | `curl -i http://localhost:5080/health/live` during the outage | `200` |
| 32 | Worker terminal during the outage | One `Worker unhealthy: polling files-uploaded failed …` line, not one per poll |
| 33 | `docker compose start` | `/health/ready` back to `200`; worker logs `Worker healthy: queue files-uploaded reachable again` |

## Infrastructure (step 10)

| # | Run | Expected |
|---|---|---|
| 34 | `az bicep build --file infra/main.bicep --stdout > /dev/null` | No warnings or errors |

The Microsoft Entra ID path (`DefaultAzureCredential`, user delegation SAS, RBAC) needs a real storage
account and cannot be tested against Azurite.

## Clean up

Stop the API and the worker with <kbd>Ctrl</kbd>+<kbd>C</kbd>, then:

```bash
docker compose down        # keep the data volume
docker compose down -v     # or delete all blobs and queues too
```
