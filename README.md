# AdaskoTheBeAsT.FileScan

Engine-agnostic, multi-engine malware and content scanning platform for .NET 10 / .NET 11 (`LangVersion 15.0`).

Provides a unified `IScanEngine` abstraction, composite parallel scanning over a single download/spool, 4 cloud/local payload stores, 10 messaging brokers, an SSRF-hardened signed webhook verdict sink, typed HTTP + gRPC clients, and two hardened deployable hosts (`FileScan.Worker` and `FileScan.WebApi`).

## Architecture & Packages

### Core Contracts & Abstractions
| Package | Description |
|---|---|
| `AdaskoTheBeAsT.FileScan.Contracts` | Engine-agnostic DTOs (`ScanVerdict`, `ScanFailureCode`, `ScanFinding`, `ScanEngineResult`, `ScanJob`, `ScanJobResult`, `ScanResponse`, `ReferenceScanResult`, `EnginesStatusResponse`) with AOT-safe `FileScanJsonSerializerContext`. |
| `AdaskoTheBeAsT.FileScan.Abstractions` | `IScanEngine`, `IPayloadStore`, `IScanJobSource`, `IVerdictSink`, `IPostScanAction`, `IReferenceScannerService`, `IScanJobProcessor`, `FileScanSpoolManager`, `ScanVerdictPrecedence`, and OpenTelemetry instrumentation (`FileScanTelemetry`). |

### Pluggable Scan Engines (`IScanEngine`)
| Package | Engine | Native Dependencies |
|---|---|---|
| `AdaskoTheBeAsT.FileScan.Engine.YaraX` | In-process YARA-X via `AdaskoTheBeAsT.YaraX.Interop.Core` | `AdaskoTheBeAsT.YaraX.Native` (Rust `libyara_x_capi`) |
| `AdaskoTheBeAsT.FileScan.Engine.YaraX.Remote` | Remote YARA-X via `AdaskoTheBeAsT.YaraX.Client.Grpc` or `Client.Http` | None (pure managed C#) |
| `AdaskoTheBeAsT.FileScan.Engine.ClamAV` | ClamAV `clamd` via `AdaskoTheBeAsT.ClamAV.Client` (`zINSTREAM`, optional `:ro` `zSCAN`, `zRELOAD`) | None (pure managed C#, MIT-licensed TCP/Unix socket client) |
| `AdaskoTheBeAsT.FileScan.Engine.Composite` | Parallel multi-engine fan-out over a single download/spool using lock-free `RandomAccess` views and fail-closed unanimous-clean verdict aggregation (`Infected > Failed > Incomplete > Clean`) | None |

### Storage, Messaging, and Verdict Sinks
| Category | Packages |
|---|---|
| Payload Stores (`IPayloadStore` + `IPostScanAction`) | `Storage.FileSystem`, `Storage.Azure` (Blob Storage), `Storage.Aws` (S3), `Storage.GoogleCloud` (GCS) |
| Messaging (`IScanJobSource` + `IVerdictSink`) | `Messaging.AzureServiceBus`, `Messaging.AzureStorageQueue`, `Messaging.AzureEventHubs`, `Messaging.AwsSqs`, `Messaging.AwsSns`, `Messaging.AwsEventBridge`, `Messaging.GoogleCloudPubSub`, `Messaging.Kafka`, `Messaging.RabbitMq`, `Messaging.RabbitMq.Streams` |
| Webhooks (`IVerdictSink`) | `Verdict.Webhook` (HMAC-SHA256 signed, SSRF/DNS-rebinding protected) |
| Typed Clients | `Client.Http` (`IFileScanScannerClient`), `Client.Grpc` (`IFileScanGrpcScannerClient`) |

### Deployable Hosts (4 Hardened Dockerfiles Each)
| Host | Purpose | Dockerfiles |
|---|---|---|
| `AdaskoTheBeAsT.FileScan.Worker` | Headless queue-driven scanning worker with `/health/live` & `/health/ready`, build-time `-p:ScanWorkerProviders=...` and `-p:ScanEngines=...` scoping | `Dockerfile` (Windows Nano Server), `Dockerfile.chiseled` (Ubuntu Chiseled), `Dockerfile.alpine` (Alpine musl), `Dockerfile.debian` (Debian glibc) |
| `AdaskoTheBeAsT.FileScan.WebApi` | Synchronous REST (`/api/v1/filescan/*`) + gRPC (`FileScanScanner`) scanning gateway with Entra ID auth, rate limiting, security headers, RFC 9457 ProblemDetails, and `-p:ScanEngines=...` scoping | `Dockerfile` (Windows Nano Server), `Dockerfile.chiseled` (Ubuntu Chiseled), `Dockerfile.alpine` (Alpine musl), `Dockerfile.debian` (Debian glibc) |

## Deployment Topologies

- **Topology A (Combined Dual-Engine Worker, 3 containers):** Build `FileScan.Worker` with `-p:ScanEngines=yarax,clamav` + `clamav/clamav` sidecar. Single download/spool scanned concurrently by in-process YARA-X and ClamAV via `CompositeScanEngine`.
- **Topology B (Dedicated Per-Engine Workers):** Deploy separate `FileScan.Worker` instances built with `-p:ScanEngines=clamav` (zero native binaries) and `-p:ScanEngines=yarax` on independent queues/subscriptions so each engine scales independently.
- **Topology C (Managed Proxy Worker + Remote YARA-X Service):** Build `FileScan.Worker` with `-p:ScanEngines=yarax-remote` or `yarax-remote,clamav` (zero native binaries in the worker) forwarding YARA-X scans over gRPC/HTTP to `AdaskoTheBeAsT.YaraX.WebApi`.

## Build-Time Scoping Examples

```powershell
# Topology A: AWS S3 + Kafka + Webhook with in-proc YARA-X + ClamAV
dotnet publish src/AdaskoTheBeAsT.FileScan.Worker/AdaskoTheBeAsT.FileScan.Worker.csproj `
  -c Release -r linux-x64 `
  "-p:ScanWorkerProviders=aws-s3+kafka+webhook" `
  "-p:ScanEngines=yarax+clamav"

# Topology B: Dedicated ClamAV worker for Azure Blob + Service Bus (zero native binaries)
dotnet publish src/AdaskoTheBeAsT.FileScan.Worker/AdaskoTheBeAsT.FileScan.Worker.csproj `
  -c Release -r linux-x64 `
  "-p:ScanWorkerProviders=azure-storage+azure-servicebus" `
  "-p:ScanEngines=clamav"

# Topology C: Pure-managed remote YARA-X worker
dotnet publish src/AdaskoTheBeAsT.FileScan.Worker/AdaskoTheBeAsT.FileScan.Worker.csproj `
  -c Release -r linux-x64 `
  "-p:ScanWorkerProviders=azure-storage+azure-servicebus" `
  "-p:ScanEngines=yarax-remote"
```

## REST & gRPC Endpoints (`FileScan.WebApi`)

- `GET /health/live` & `GET /health/ready` (anonymous)
- `GET /api/v1/filescan/engines/status` (`FileScan.Scan`)
- `POST /api/v1/filescan/scan` (`application/octet-stream`, `FileScan.Scan`)
- `POST /api/v1/filescan/scan/bytes` (`application/json`, `FileScan.Scan`)
- `POST /api/v1/filescan/scan/reference` (`application/json`, `FileScan.Scan`)
- `POST /api/v1/filescan/engines/yarax/reload` (`FileScan.Admin`, when YARA-X is compiled & enabled)
- `POST /api/v1/filescan/engines/clamav/reload` (`FileScan.Admin`, when ClamAV is compiled & enabled — sends `zRELOAD\0`)
- gRPC service `adaskothebeast.filescan.v1.FileScanScanner` (`ScanBytes`, `ScanStream`, `ScanReference`, `GetEnginesStatus`)

## Formatting & Verification

```powershell
.\format.ps1
dotnet build AdaskoTheBeAsT.FileScan.slnx --no-incremental
dotnet test AdaskoTheBeAsT.FileScan.slnx
```

## License

MIT License — see [LICENSE](LICENSE).
