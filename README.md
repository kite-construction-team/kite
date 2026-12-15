# Kite

Kite is a `.NET 10` web server, reverse proxy, TLS/ACME gateway, and polyglot process supervisor built on Kestrel.

It borrows the parts of IIS, Caddy, and Envoy that are actually pleasant to operate—isolated application pools with overlapped recycling and scale-to-zero, automatic Let's Encrypt / On-Demand TLS, declarative gateway routing, and an indexed log store—without external daemon dependencies or opaque binary state. Everything is driven by plain JSON files in a single directory (`KITE_HOME`), a cross-platform CLI (`kite`), and an optional zero-port desktop UI on Windows (`Kite.Desktop.WinForms` + WebView2).

---

## Contents

- [Installation](#installation)
- [Quick Start](#quick-start)
- [Running Kite: `kite run` vs. `kite start` vs. `kite service install` vs. `kite admin`](#running-kite-kite-run-vs-kite-start-vs-kite-service-install-vs-kite-admin)
- [Installing & Running as a Service](#installing--running-as-a-service)
- [Core Concepts (`KITE_HOME`, Sites vs. Pools, Hot Reload)](#core-concepts)
- [Static Files, Caching, Compression & SPAs](#static-files-caching-compression--spas)
- [Dynamic Apps, Worker Pools & API Gateway](#dynamic-apps-worker-pools--api-gateway)
- [TLS, Certificates & HTTP/3](#tls-certificates--http3)
- [Automatic HTTPS (ACME v2 & On-Demand TLS)](#automatic-https-acme-v2--on-demand-tls)
- [Production Operations (Redis, WAF, Observability, Log Store & Mesh)](#production-operations)
- [Kite Grid (Opt-In Sandboxed Wasm HTTP Compute)](#kite-grid-opt-in-sandboxed-wasm-http-compute)
- [CLI Reference & Troubleshooting](#cli-reference--troubleshooting)
- [Performance & TechEmpower Benchmarks](#performance--techempower-benchmarks)
- [Development & Test Suite](#development--test-suite)

---

## Installation

Release archives are self-contained and bundle both **`kite`** (the CLI) and **`kite-server`** (`Kite.Server`). You do not need a `.NET 10` runtime installed on the target machine.

### Windows
- **Winget** ([manifest](./packaging/winget/manifests/k/KiteConstructionTeam/Kite/1.6.1)):
  ```powershell
  winget install KiteConstructionTeam.Kite
  ```
- **Portable `.zip` archive** ([GitHub Releases](https://github.com/kite-construction-team/kite/releases)):
  Download `kite-v1.6.1-win-x64.zip` (or `kite-v1.6.1-win-arm64.zip`), extract it to a directory on your `PATH`, and run `kite --version`.

### macOS
- **Release archive** ([GitHub Releases](https://github.com/kite-construction-team/kite/releases)):
  ```bash
  # Apple Silicon (swap osx-arm64 for osx-x64 on Intel Macs)
  curl -fsSLO https://github.com/kite-construction-team/kite/releases/download/v1.6.1/kite-v1.6.1-osx-arm64.tar.gz
  mkdir -p ~/.local/share/kite/app ~/.local/bin
  tar -xzf kite-v1.6.1-osx-arm64.tar.gz -C ~/.local/share/kite/app
  ln -sf ~/.local/share/kite/app/kite ~/.local/bin/kite
  ln -sf ~/.local/share/kite/app/Kite.Server ~/.local/bin/kite-server
  ```
  *(If you downloaded the tarball in a browser instead of `curl`, clear macOS Gatekeeper quarantine once with `xattr -dr com.apple.quarantine ~/.local/share/kite/app`.)*

### Linux
- **Install script** ([`scripts/install.sh`](./scripts/install.sh)):
  ```bash
  # User-local install (~/.local/share/kite/app + ~/.local/bin)
  curl -fsSL https://raw.githubusercontent.com/kite-construction-team/kite/main/scripts/install.sh | bash

  # System-wide install (/opt/kite + /usr/local/bin + systemd unit + CAP_NET_BIND_SERVICE for :80/:443)
  curl -fsSL https://raw.githubusercontent.com/kite-construction-team/kite/main/scripts/install.sh | sudo bash -s -- --with-systemd --grant-low-ports
  ```

### Verify the install
```bash
kite --version
kite paths
kite init && kite run
```

---

## Quick Start

### Option A: Windows Desktop Studio (GUI + Engine)
If you are building from source on Windows:
```bash
dotnet build Kite.slnx
dotnet run --project src/Kite.Desktop.WinForms
```
Studio hosts its UI inside WebView2 over an in-memory bridge (`http://kite.localhost` -> `KiteInMemoryHost`), opening zero local management TCP ports.

On first launch, Kite seeds `kite-data/config/server.json`, `config/pools/default-pool.pool.json`, and `config/sites/default-site.site.json` bound to `:80` and `:443` (with a local development certificate). If `:80` or `:443` is already taken by IIS/nginx or restricted by OS permissions, Kite falls back to `:8080` / `:8443` and logs the active mapping.

![Kite Manager Studio — Dashboard & Live Telemetry](./docs/images/studio-dashboard.png)

### Option B: Headless Server (Windows, macOS, Linux, Docker)
```bash
kite run --home ./kite-data
# Or from a source checkout:
dotnet run --project src/Kite.Cli -- run --home ./kite-data
```
On Linux, macOS, or remote servers where WebView2 isn't available, `KiteInMemoryHost` can be served over a loopback Kestrel listener (`HeadlessAdminHost`) protected by HTTP Basic Auth and an HMAC-signed `HttpOnly; SameSite=Strict` session cookie:
```bash
kite run --home ./kite-data --admin-port 9090 --admin-basic "admin:change-me"
```
Open `http://127.0.0.1:9090` in any browser (or forward it over SSH via `ssh -L 9090:127.0.0.1:9090 user@server`). Entering your credentials in the browser prompt—or signing in through the web login form at `/__kite/admin/login` (which also accepts `--admin-token`)—sets an `HttpOnly` session cookie so CSS, live telemetry, and form actions authenticate automatically.

You can also persist the headless Studio settings inside `config/server.json` (so `kite run` or an OS service starts it automatically) or launch it standalone against an existing `KITE_HOME` via `kite admin`:
```json
"adminUi": {
  "enabled": true,
  "port": 9090,
  "listenHost": "127.0.0.1",
  "basicAuthUsername": "admin",
  "basicAuthPassword": "change-me",
  "enableSessionCookie": true,
  "sessionCookieMaxAgeSeconds": 28800
}
```

### Included Sample Workloads
Five runnable apps sit under [`samples/`](./samples) with ready-to-copy site and pool configs:

| Sample | Runtime | `hostingMode` | What It Demonstrates |
| :--- | :--- | :--- | :--- |
| [`samples/Sample.StaticSite`](./samples/Sample.StaticSite) | Static HTML | `StaticOnly` | In-memory cached static site |
| [`samples/Sample.DotNetApi`](./samples/Sample.DotNetApi) | .NET 10 / ASP.NET Core | `KiteWorkerIpc` or `OutOfProcessProxy` | Binary Named Pipe / UDS IPC or standalone Kestrel |
| [`samples/Sample.NodeApi`](./samples/Sample.NodeApi) | Node.js (>= 18) | `OutOfProcessProxy` | Zero-dependency `node:http` API, SSE stream, `/healthz` |
| [`samples/Sample.PythonApi`](./samples/Sample.PythonApi) | Python 3 (>= 3.8) | `OutOfProcessProxy` | `ThreadingHTTPServer` API, echo & SSE stream ([`kite.site.json`](./samples/Sample.PythonApi/kite.site.json), [`kite.pool.json`](./samples/Sample.PythonApi/kite.pool.json)) |
| [`samples/Sample.KtorApi`](./samples/Sample.KtorApi) | Kotlin / Ktor 3 (JDK 21) | `OutOfProcessProxy` | Netty HTTP server, `kotlinx.serialization`, SSE & structured JSON stdout logs |

To test the Node.js or Python sample locally, copy its `kite.pool.json` into `<KITE_HOME>/config/pools/` and `kite.site.json` into `<KITE_HOME>/config/sites/` (adjusting `physicalPath` to match your checkout):
- **Node.js** (`http://localhost:8081`): `/`, `/api/telemetry`, `/sse/events`, `POST /api/echo`
- **Python** (`http://localhost:8082`): `/`, `/api/info`, `/sse/stream`, `POST /api/echo`

---

## Running Kite: `kite run` vs. `kite start` vs. `kite service install` vs. `kite admin`

Kite gives you four entrypoints depending on whether you want a foreground server, a quick background daemon, a reboot-safe OS service, or just the web management UI:

| Command | What It Starts | How It Runs | Survives Reboot / Auto-Restarts | Embedded Headless Studio (`adminUi`) | Controlled By | Best For |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| **`kite run`** | `Kite.Server` (+ optional `adminUi`) | Foreground in your current terminal (blocks until `Ctrl+C` / `SIGTERM`) | No (unless supervised by Docker/K8s) | Yes (`--admin-port` or `server.json`) | `Ctrl+C` / `SIGTERM` | Local dev, debugging, Docker / Kubernetes containers (PID 1) |
| **`kite start`** | `Kite.Server` only | Spawns a detached background process and returns immediately | No | No — pair with `kite admin` if needed | `kite status`, `kite stop` | Ad-hoc background runs, CI jobs, non-admin dev machines |
| **`kite service install`** | `kite run` by default (`Kite.Server` with `--engine-only`) | Registers with Windows SCM, Linux `systemd`, or macOS `launchd` | Yes (auto-start at boot/login + crash restart) | Yes (unless `--engine-only` is passed) | `kite service start\|stop\|restart\|status\|uninstall` (or `sc.exe` / `systemctl` / `launchctl`) | Production servers, VPSes, always-on hosts |
| **`kite admin`** | Headless Web Studio (`HeadlessAdminHost`) only | Foreground in your current terminal (does **not** start `Kite.Server` or lock `server.lock`) | No | Yes (this *is* the standalone Admin UI; reads `server.json` + `--port`/`--basic`/`--token`) | `Ctrl+C` / `SIGTERM` | Managing a `kite start` or `--engine-only` service over SSH, or editing configs / offline logs while the server is stopped |

A few practical notes so they don't trip you up:
- **`kite service install` only registers the service on Windows and Linux** — start it afterward with `kite service start` (or `sudo systemctl start kite`). On macOS it writes the LaunchAgent plist and loads it immediately.
- **Pick one server runner per `KITE_HOME`**: `kite run`, `kite start`, and `kite service` all take an exclusive lock at `<KITE_HOME>/state/server.lock`. Don't start a second server against a directory already owned by an active service—pass a separate `--home` (or `kite init` in a repo folder) if you want another local instance on the Edge Mesh.
- **`kite admin` does not take `server.lock`**: you can launch `kite admin --home /var/lib/kite --port 9090 --basic "admin:change-me"` on demand alongside a running `kite start` or `kite service`, or while the server is stopped, and shut it down as soon as you're done without touching live traffic.

---

## Installing & Running as a Service

Both `kite run` and `Kite.Server` (`kite-server`) integrate directly with the host OS service manager—no third-party service wrapper (like NSSM or `nohup`) is required. Use `kite service` to register, start, stop, restart, inspect, or remove the background service.

> [!TIP]
> Always pass `--home <path>` explicitly when running `kite service install` (and when running CLI commands like `kite validate` or `kite logs` from an interactive user account against a system service) so user shells and service accounts agree on the exact same `KITE_HOME`.

### Windows (Service Control Manager)
Kite uses `Microsoft.Extensions.Hosting.WindowsServices` (`AddWindowsService()`) to report start/stop state directly to the Windows Service Control Manager.

Open an **elevated (Administrator) PowerShell** window to register and start the `Kite` service (`KITE_HOME` defaults to `%ProgramData%\Kite\kite-data` under `LocalSystem`, with automatic boot startup and 5-second crash recovery):
```powershell
# Register the service (optionally enabling loopback Web Studio on 127.0.0.1:9090)
kite service install --home C:\ProgramData\Kite\kite-data --admin-port 9090 --admin-basic "admin:change-me"
kite service start
kite service status

# Lifecycle management
kite service restart
kite service stop
kite service uninstall
```
Pass `--name <ServiceName>` if you run multiple named services on the same Windows host, or `--engine-only` to register `Kite.Server.exe` directly without the `kite run` CLI host.

### Linux (`systemd` `Type=notify`)
On Linux, Kite speaks the native `systemd` `$NOTIFY_SOCKET` protocol (`READY=1` only after Kestrel bindings and worker pools are online, and `STOPPING=1` on graceful drain).

- **Option 1 — System install script**: [`scripts/install.sh`](./scripts/install.sh) `--with-systemd --grant-low-ports` creates a dedicated `kite` user, `/var/lib/kite`, `/etc/systemd/system/kite.service`, and `CAP_NET_BIND_SERVICE` file capabilities so Kite binds `:80` and `:443` without running as `root`:
  ```bash
  sudo systemctl status kite
  sudo journalctl -u kite -f
  ```
- **Option 2 — From an existing `kite` binary**: Generate and enable `/etc/systemd/system/kite.service` (`LimitNOFILE=1048576`, `AmbientCapabilities=CAP_NET_BIND_SERVICE`, `Restart=on-failure`) directly:
  ```bash
  sudo kite service install --home /var/lib/kite --user kite --admin-port 9090 --admin-basic "admin:change-me"
  sudo kite service start
  sudo kite service status
  ```

### macOS (`launchd`)
On macOS, `kite service install` writes a `RunAtLoad` + `KeepAlive` LaunchAgent plist to `~/Library/LaunchAgents/dev.kite.kite.plist` (routing service stdout/stderr to `<KITE_HOME>/logs/server/kite-service.{out,err}.log`) and loads it via `launchctl`:
```bash
kite service install --home "$HOME/Library/Application Support/Kite/kite-data" --admin-port 9090 --admin-basic "admin:change-me"
kite service status

# Restart, stop, or unload and delete the plist
kite service restart
kite service stop
kite service uninstall
```

### Dry-Run Inspection & Unattended Daemons (`kite start` / `kite stop`)
- **Preview before installing**: Add `--dry-run` (and optionally `--platform windows|linux|macos`) to print the exact `sc.exe` commands, `systemd` unit file, or `launchd` `.plist` XML without modifying the machine:
  ```bash
  kite service install --home /var/lib/kite --dry-run --platform linux
  ```
- **Lightweight daemon mode**: For CI pipelines, containers, or local sessions where you do not want a persistent OS service, `kite start --home ./kite-data` launches a detached `Kite.Server` process and `kite stop --home ./kite-data` writes `<KITE_HOME>/state/server.stop` so Kestrel, active worker pools, and the Log Store flush and exit cleanly before any forced kill.

---

## Core Concepts

Understanding four rules up front saves almost all configuration guesswork later:

### 1. Where `KITE_HOME` lives
Every CLI command and server process resolves `KITE_HOME` in this order:
1. `--home <path>` flag
2. `KITE_HOME` environment variable
3. Nearest `.kite/` directory walking upward from the current working directory (created via `kite init`)
4. `<repo-root>/kite-data` when running inside a checkout containing `Kite.slnx`
5. OS default:
   - **Windows**: `%LOCALAPPDATA%\Kite\kite-data` (`%ProgramData%\Kite\kite-data` when running as a Windows Service)
   - **macOS**: `~/Library/Application Support/Kite/kite-data` (`/var/lib/kite` when running as root)
   - **Linux**: `$XDG_DATA_HOME/kite/kite-data` (`~/.local/share/kite/kite-data`), or `/var/lib/kite` under root / `systemd`

Run `kite paths` anytime to see which directory won. Inside `KITE_HOME`, the layout is fixed:

```text
<KITE_HOME>/
├── config/
│   ├── server.json            # Global Kestrel limits, HTTP/3, Upstreams, TCP Streams, Redis, Server-level Features
│   ├── pools/<poolId>.pool.json  # Worker processes, WorkerCount, Autoscale Min/Max, Env Vars, Recycling, Sidecars
│   ├── sites/<siteId>.site.json  # Bindings (ports/hosts/PFX), Apps, VirtualDirs, Site-level Features & Routes
│   ├── certs/                 # ACME account (acme-account.json) & provisioned <domain>.pfx files
│   └── .history/              # Timestamped snapshots captured automatically before saves/imports
├── plugins/                   # Hot-reloadable C# IKiteEdgeMiddleware DLLs
├── state/                     # Live *.status.json telemetry snapshots written by Kite.Server
└── logs/                      # W3C/NDJSON access logs, FREB traces (logs/freb), and segmented Log Store (logs/store)
```

### 2. Sites vs. Application Pools
Kite splits configuration the same way IIS does, for good reason:
- **Sites (`config/sites/<id>.site.json`)** own *network and HTTP behavior*: port/host/TLS bindings, physical paths, `hostingMode`, executable commands, gateway routes, auth, WAF, and caching.
- **Application Pools (`config/pools/<id>.pool.json`)** own *OS processes and lifecycle*: worker count, scale-to-zero / autoscale bounds, Unix domain sockets, `.NET` GC mode, environment variables, sidecars, memory/request recycle thresholds, and crash circuit-breaking.

Every site's `rootApplication` (and any `nestedApplications`) references a `poolId`. Multiple sites can share one pool, or each microservice can sit in its own isolated pool.

### 3. Schema v1.0 & Atomic Hot Reload
All config files carry `"configVersion": "1.0"`, use **camelCase** property names and **string enums** (`"Started"`, `"OutOfProcessProxy"`, `"Http01"`), and tolerate `//` comments and trailing commas on read.

Writes use temp-file + atomic rename. `FileSystemConfigMonitor` watches `config/`, verifies changes by SHA-256 hash, records a rollback snapshot in `config/.history/`, and hot-reloads routing tables, TLS bindings, and worker pools in place.

### 4. `features.inheritServerDefaults`
Sites default to `"inheritServerDefaults": true`, which applies global settings from `server.json` -> `features`.

> [!IMPORTANT]
> Whenever you customize `features` on a specific site (`config/sites/<id>.site.json`)—such as SPA fallback, URL rewrites, custom headers, rate limits, or ACME—set `"inheritServerDefaults": false` inside that site's `"features"` object. Otherwise `server.json` defaults continue to take precedence. (Desktop Studio flips this flag automatically when you save site-scoped rules.)

When debugging config changes, reach for `kite validate` and `kite route-test <url>` before guessing.

---

## Static Files, Caching, Compression & SPAs

`StaticOnly` mode serves files straight from disk using a span-based `VirtualPathTree`, RFC 9110 `ETag` / `Last-Modified` (`304 Not Modified`), byte-range streaming (`206 Partial Content` / `416`), pre-compressed sidecars, `103 Early Hints` link headers, and an LOH-free in-memory output cache (`SegmentedBufferStream`).

### Example: Static Documentation & SPA (`config/sites/static-docs.site.json`)
```json
{
  "$schema": "../schemas/site.v1.schema.json",
  "configVersion": "1.0",
  "id": "static-docs",
  "name": "Static & SPA Docs",
  "desiredState": "Started",
  "bindings": [
    {
      "protocol": "http",
      "ipAddress": "*",
      "port": 80,
      "host": "docs.local"
    }
  ],
  "rootApplication": {
    "path": "/",
    "poolId": "default-pool",
    "physicalPath": "N:/Repo/kite/samples/Sample.StaticSite",
    "hostingMode": "StaticOnly",
    "servePrecompressedSidecars": true,
    "virtualDirectories": [
      {
        "virtualPath": "/media",
        "physicalPath": "D:/assets/media"
      }
    ]
  },
  "features": {
    "inheritServerDefaults": false,
    "defaultDocuments": ["index.html", "default.html"],
    "directoryBrowsing": false,
    "compression": {
      "enabled": true,
      "minSizeBytes": 128,
      "encodings": ["zstd", "br", "gzip", "deflate"],
      "brotliLevel": 5,
      "zstdLevel": 3,
      "gzipLevel": 7
    },
    "caching": {
      "enabled": true,
      "defaultMaxAgeSeconds": 3600,
      "maxCacheBodyBytes": 4194304,
      "maxCacheSizeMegabytes": 500
    },
    "mimeMappings": {
      "fallbackContentType": "application/octet-stream",
      "customMappings": {
        ".wasm": "application/wasm",
        ".svg": "image/svg+xml",
        ".json": "application/json; charset=utf-8"
      }
    },
    "spaFallback": {
      "enabled": true,
      "fallbackDocument": "/index.html",
      "excludePrefixes": ["/api", "/assets", "/.well-known", "/__kite"]
    },
    "redirectsAndErrors": {
      "enforceTrailingSlash": false,
      "errorMode": "CustomPages",
      "customErrorPages": {
        "404": "/404.html"
      }
    },
    "earlyHintsLinks": [
      "</assets/app.css>; rel=preload; as=style",
      "</assets/app.js>; rel=preload; as=script"
    ]
  }
}
```

### Details worth knowing
- **Pre-compressed sidecars (`servePrecompressedSidecars: true`)**: If `app.js.zst`, `app.js.br`, or `app.js.gz` sits next to `app.js` on disk, Kite negotiates `Accept-Encoding` (including `;q=0` exclusions) and serves the sidecar directly without spending CPU on dynamic compression.
- **SPA fallback without masking real 404s**: `spaFallback` only rewrites extensionless paths outside `excludePrefixes` when no file matches on disk. Missing assets (`/assets/missing.css`) and API paths (`/api/missing`) still return `404`.
- **Cache invalidation**: Output caching honors `Cache-Control: no-cache` / `no-store` and invalidates entries on unsafe HTTP methods (`POST`, `PUT`, `DELETE`). Increment `caching.flushGeneration` (or click **Purge Output Cache** in Studio) to evict a site's cache immediately.
- **URL Rewrite**: Define `Redirect301`, `Redirect302`, `Rewrite`, or `CustomResponse` rules under `features.urlRewrite.rules` using regex capture groups (`^/old/(.*)$` -> `/new/{R:1}`). When `enableAcmeHttp01PassThrough` is enabled, `/.well-known/acme-challenge/` is answered before rewrite rules run so HTTP-01 renewals don't get redirected.

---

## Dynamic Apps, Worker Pools & API Gateway

Kite supports three dynamic `hostingMode` strategies, which you can mix within a single site across `rootApplication` and `nestedApplications` (for example, a static SPA at `/`, a Python service at `/ml`, and a `.NET` API at `/api`):

| `hostingMode` | Transport | Process Supervised by Kite? | Typical Use Case |
| :--- | :--- | :--- | :--- |
| **`OutOfProcessProxy`** | HTTP/1.1, h2c, or `AF_UNIX` socket | Yes (`executable` + `arguments`) | Python (FastAPI/Uvicorn/Flask), Node.js, Kotlin/Ktor, Go, Rust, standalone Kestrel |
| **`KiteWorkerIpc`** | Binary Named Pipes / UDS (`KiteIpcProtocol`) | Yes (`Kite.Worker` / `AssemblyLoadContext`) | `.NET 10` assemblies (`entryPoint`) with per-pool GC & heap-limit controls |
| **`ExternalReverseProxy`** | Pooled HTTP/1.1, HTTP/2, gRPC, SSE | No (external backends) | Upstream clusters, containers, Kubernetes services, canary & shadow routing |

### 1. Managed Polyglot Processes (`OutOfProcessProxy`)

Here is a Python FastAPI setup that scales down to zero workers when idle, scales out to 6 workers under load, recycles gracefully at 04:00 UTC, and runs a companion Node sidecar:

**Pool (`config/pools/python-autoscale-pool.pool.json`)**:
```json
{
  "$schema": "../schemas/pool.v1.schema.json",
  "configVersion": "1.0",
  "id": "python-autoscale-pool",
  "name": "Python FastAPI Autoscale Pool",
  "desiredState": "Started",
  "processModel": {
    "workerCount": 1,
    "minWorkers": 0,
    "maxWorkers": 6,
    "scaleUpConcurrencyThreshold": 15,
    "scaleDownIdleSeconds": 90,
    "useUnixDomainSocket": false,
    "idleTimeoutMinutes": 20,
    "startMode": "OnDemand",
    "environmentVariables": {
      "PYTHONUNBUFFERED": "1",
      "APP_ENV": "production"
    },
    "sidecars": [
      {
        "id": "telemetry-relay",
        "enabled": true,
        "executable": "node",
        "arguments": "telemetry-relay.js"
      }
    ]
  },
  "recycling": {
    "periodicRestartMinutes": 1440,
    "maxMemoryMegabytes": 1024,
    "maxRequests": 50000,
    "scheduledRestartUtcTime": "04:00",
    "disallowOverlappingRotation": false
  },
  "rapidFailProtection": {
    "enabled": true,
    "maxCrashes": 5,
    "intervalMinutes": 5
  }
}
```

**Site (`config/sites/fastapi-site.site.json`)**:
```json
{
  "$schema": "../schemas/site.v1.schema.json",
  "configVersion": "1.0",
  "id": "fastapi-site",
  "name": "FastAPI Service",
  "desiredState": "Started",
  "bindings": [
    { "protocol": "http", "ipAddress": "*", "port": 8082, "host": "api.local" }
  ],
  "rootApplication": {
    "path": "/",
    "poolId": "python-autoscale-pool",
    "physicalPath": "D:/apps/my-fastapi",
    "hostingMode": "OutOfProcessProxy",
    "executable": "D:/apps/my-fastapi/.venv/Scripts/python.exe",
    "arguments": "-m uvicorn main:app --host 127.0.0.1 --port {port}",
    "enableStreamingPassThrough": true,
    "enableGrpcWebBridge": false
  }
}
```

#### How worker supervision works under the hood
- **Port & socket injection**: Before spawning a child process, Kite allocates an ephemeral loopback port (or a Unix domain socket path when `"useUnixDomainSocket": true`). It substitutes `{port}`, `{url}`, and `{socket}` in `arguments` (defaulting to `--urls http://127.0.0.1:<port>` if omitted) and sets `PORT`, `ASPNETCORE_URLS`, and `KITE_UPSTREAM_URL` (plus `KITE_UNIX_SOCKET` for UDS) in the worker's environment.
- **Windows Python quirk**: On Windows, bare `python` sometimes resolves to the `WindowsApps\python.exe` Microsoft Store alias, which exits immediately when spawned headless. Point `executable` at the real interpreter (`.venv\Scripts\python.exe` or `C:\Python312\python.exe`) and set `"PYTHONUNBUFFERED": "1"` so stdout/stderr flushes straight into Kite's logs.
- **Scale-to-zero & autoscale**: With `"minWorkers": 0` and `"startMode": "OnDemand"`, Kite terminates idle workers after `scaleDownIdleSeconds`. The next incoming request wakes a worker transparently, and concurrent bursts exceeding `scaleUpConcurrencyThreshold` spawn additional workers up to `maxWorkers`.
- **Overlapped recycling & rapid-fail protection**: When `"disallowOverlappingRotation": false`, Kite boots and health-checks replacement workers *before* draining in-flight requests from retiring workers. If a buggy deploy crashes `maxCrashes` times within `intervalMinutes`, rapid-fail protection trips (`503`) instead of fork-looping the box.
- **Blue/Green directory swaps**: Stage a new build and flip `physicalPath` atomically with zero downtime:
  ```bash
  kite deploy --site fastapi-site --path D:/releases/v2 --swap --home ./kite-data
  ```

### 2. Native `.NET 10` IPC Workers (`KiteWorkerIpc`)
Set `"hostingMode": "KiteWorkerIpc"` and point `"entryPoint"` at your compiled `.dll` (for example, `"D:/apps/MyApp/bin/Release/net10.0/MyApp.dll"`). Pool settings map directly to CoreCLR runtime knobs on the worker host:
- `"gcMode"`: `"DatasServer"` (Dynamic Adaptation To Application Sizes), `"Server"`, or `"Workstation"`.
- `"recycling.maxMemoryMegabytes"`: Configures `DOTNET_GCHeapHardLimit` alongside `DOTNET_gcServer` and `DOTNET_GCDynamicAdaptationMode`.

### 3. Reverse Proxy Clusters, Canary Splits & API Gateway (`ExternalReverseProxy`)
Define upstream backend pools in `config/server.json` -> `upstreams`, then route to them from sites or fine-grained gateway rules.

```json
// Inside config/server.json
{
  "$schema": "./schemas/server.v1.schema.json",
  "configVersion": "1.0",
  "upstreams": [
    {
      "id": "orders-v1",
      "loadBalancingPolicy": "PowerOfTwoChoices",
      "requestTimeoutSeconds": 30,
      "retryCount": 1,
      "activeHealthCheck": {
        "enabled": true,
        "intervalSeconds": 10,
        "timeoutSeconds": 3,
        "path": "/healthz",
        "expectedStatusCode": 200
      },
      "passiveCircuitBreaker": {
        "enabled": true,
        "failureThreshold": 3,
        "ejectionSeconds": 30
      },
      "destinations": [
        { "id": "node-a", "address": "http://127.0.0.1:5001", "weight": 2 },
        { "id": "node-b", "address": "http://127.0.0.1:5002", "weight": 1 }
      ]
    },
    {
      "id": "orders-v2-canary",
      "destinations": [{ "id": "canary-1", "address": "http://127.0.0.1:5003", "weight": 1 }]
    }
  ]
}
```
Load-balancing policies: `RoundRobin`, `LeastRequests`, `PowerOfTwoChoices`, and `ConsistentHash` (keyed by `stickyHeaderOrCookie`).

Inside a site's `"features"` (`"inheritServerDefaults": false`), you can layer `forwardAuth`, canary weights, non-blocking shadow mirroring, header/path rewrites, and chaos fault injection:

```json
"features": {
  "inheritServerDefaults": false,
  "forwardAuth": {
    "enabled": true,
    "endpointUrl": "http://127.0.0.1:9001/verify",
    "timeoutMilliseconds": 1500,
    "copyRequestHeaders": ["Authorization", "Cookie"],
    "copyResponseHeaders": ["X-Auth-User", "X-Auth-Roles"],
    "failOpen": false
  },
  "routes": [
    {
      "id": "orders-api",
      "enabled": true,
      "pathPrefix": "/api/v1/orders",
      "methods": ["GET", "POST"],
      "matchHeaders": { "X-Region": "eu" },
      "targetClusterId": "orders-v1",
      "canaryClusterId": "orders-v2-canary",
      "canaryWeightPercent": 10,
      "shadowClusterId": "orders-v2-canary",
      "shadowPercent": 5,
      "transform": {
        "stripPathPrefix": "/api/v1",
        "rewritePathPrefix": "/v2",
        "setRequestHeaders": { "X-Gateway": "kite" },
        "removeResponseHeaders": ["Server"]
      },
      "faultInjection": {
        "enabled": false,
        "abortPercent": 5,
        "abortStatusCode": 503
      }
    }
  ]
}
```

- **Streaming & SSE/gRPC**: Enable `"enableStreamingPassThrough": true` on the application when serving SSE or streaming RPCs so response chunks flush unbuffered.
- **gRPC-Web bridge (`enableGrpcWebBridge: true`)**: Translates browser `application/grpc-web` and base64 `application/grpc-web-text` calls to HTTP/2 gRPC upstreams, packing trailing `grpc-status`/`grpc-message` headers into `0x80` trailer frames.
- **L4 TCP & TLS SNI streams (`server.json` -> `tcpStreams`)**: Proxy raw TCP (`postgres`, `ssh`, custom TLS) or route by TLS `ClientHello` SNI (`enableTlsSniRouting: true`) without terminating TLS at Kite.

![Kite Manager Studio — Sites, Application Pools, Route Rules & Blue/Green Deployments](./docs/images/studio-sites-pools.png)

> [!TIP]
> **Test routing before sending live traffic**: Run `kite route-test http://api.local:8082/api/v1/orders` or open **Configuration & Features -> 🧪 Debugger** in Studio to trace host matching, WAF evaluation, route selection, and path transforms step by step.
>
> ![Kite Manager Studio — Interactive Pipeline Request Debugger](./docs/images/studio-pipeline-debugger.png)

---

## TLS, Certificates & HTTP/3

`CertificateProvider` selects a certificate per TLS `ClientHello` SNI hostname in this order:
1. **Explicit PKCS#12 (`.pfx`)** configured on `bindings[].tls.certificatePath` (absolute, or relative to `<KITE_HOME>/config/`).
2. **ACME certificate** stored at `<KITE_HOME>/config/certs/<sanitized-host>.pfx`.
3. **Development fallback**: Local `.NET` `localhost` developer certificate if available, or an in-memory self-signed SAN certificate for local testing.

### Manual Certificate, HSTS, `308` Redirect & mTLS (`config/sites/secure-app.site.json`)
```json
{
  "$schema": "../schemas/site.v1.schema.json",
  "configVersion": "1.0",
  "id": "secure-app",
  "name": "Production HTTPS Site",
  "desiredState": "Started",
  "bindings": [
    {
      "protocol": "http",
      "ipAddress": "*",
      "port": 80,
      "host": "app.example.com"
    },
    {
      "protocol": "https",
      "ipAddress": "*",
      "port": 443,
      "host": "app.example.com",
      "tls": {
        "certificatePath": "certs/app.example.com.pfx",
        "certificatePassword": "change-me",
        "useSelfSignedDevelopmentCert": false,
        "allowHttp2": true,
        "allowHttp3": true,
        "allowTls12": true,
        "allowTls13": true
      }
    }
  ],
  "features": {
    "inheritServerDefaults": false,
    "tlsPolicy": {
      "enforceTls13": true,
      "strictSni": true,
      "redirectHttpToHttps": true,
      "redirectHttpToHttpsStatusCode": 308,
      "mtls": {
        "clientCertificateMode": "RequireCertificate",
        "trustedThumbprints": [
          "A1B2C3D4E5F60718293A4B5C6D7E8F9012345678"
        ]
      }
    },
    "hsts": {
      "enabled": true,
      "maxAgeSeconds": 31536000,
      "includeSubDomains": true,
      "preload": false
    }
  }
}
```
Keep an `http` `:80` binding alongside `https` `:443` when `redirectHttpToHttps` is enabled (Kite defaults to `308 Permanent Redirect` so `POST` bodies and methods aren't rewritten to `GET`). Wait until HTTPS is confirmed working before turning on `hsts`, since browsers will remember `Strict-Transport-Security` for `maxAgeSeconds`.

### Converting PEM files to PFX
Kite loads PKCS#12 archives directly via `.NET` `X509CertificateLoader`. If your CA gave you `fullchain.pem` and `privkey.pem`, bundle them with OpenSSL:
```bash
openssl pkcs12 -export \
  -out kite-data/config/certs/app.example.com.pfx \
  -inkey privkey.pem \
  -in fullchain.pem \
  -passout pass:change-me
```

### HTTP/3 (QUIC)
HTTP/3 runs over UDP on `https` bindings when the host OS provides `msquic` (`libmsquic` on Linux, built into Windows 11 / Server 2022+):
```json
"transport": {
  "enableHttp3": true,
  "enableQuicZeroRtt": false,
  "altSvcMaxAgeSeconds": 86400
}
```
Kite advertises `Alt-Svc: h3=":443"; ma=86400` automatically. Leave `enableQuicZeroRtt` set to `false` unless your `GET`/`HEAD` handlers are safe against TLS 1.3 0-RTT replay.

Inspect active certificates, issuers, thumbprints, and expiry dates from the CLI or Studio:
```bash
kite certs status --home ./kite-data
```

![Kite Manager Studio — Configuration Live Inspector & Edge Modules](./docs/images/studio-config-matrix.png)

---

## Automatic HTTPS (ACME v2 & On-Demand TLS)

Kite includes a built-in RFC 8555 ACME v2 client (`AcmeCertificateManager`) with ES256 JWS account keys (`config/certs/acme-account.json`), encrypted `.pfx` storage (`config/certs/<domain>.pfx`), background renewal checks, and live certificate rotation without dropping active connections.

Configure ACME in `features.tlsPolicy.acme` (globally in `server.json` or per-site with `"inheritServerDefaults": false` and `"acceptTermsOfService": true`).

> [!WARNING]
> Start against Let's Encrypt's **staging** directory (`https://acme-staging-v02.api.letsencrypt.org/directory`) while verifying firewall/DNS setup. Switch to production (`https://acme-v02.api.letsencrypt.org/directory`) once staging issuance succeeds so you don't trip production rate limits.

### 1. HTTP-01 (`Http01`)
Needs port `80` reachable from the internet. Kite answers `/.well-known/acme-challenge/<token>` at the front of `KiteRequestPipeline` ahead of redirects, IP gates, and auth (`enableAcmeHttp01PassThrough: true`).

```json
"tlsPolicy": {
  "enableAcmeHttp01PassThrough": true,
  "redirectHttpToHttps": true,
  "acme": {
    "enabled": true,
    "directoryUrl": "https://acme-staging-v02.api.letsencrypt.org/directory",
    "contactEmail": "ops@example.com",
    "acceptTermsOfService": true,
    "challengeType": "Http01",
    "renewBeforeDays": 30,
    "autoRenewCheckIntervalMinutes": 360,
    "domains": ["app.example.com", "www.example.com"]
  }
}
```

### 2. TLS-ALPN-01 (`TlsAlpn01`) — Port 443 Only
If port `80` is blocked or used elsewhere, set `"challengeType": "TlsAlpn01"`. Kite negotiates the `acme-tls/1` ALPN protocol directly during the TLS handshake on port `443` using an ephemeral certificate carrying the `id-pe-acmeIdentifier` extension.

### 3. DNS-01 (`Dns01`) — Wildcards & Private Networks
Required for `*.example.com` wildcards or internal hosts. Kite sends `POST` (create) and `DELETE` (cleanup) requests to your DNS webhook with `{ "domain", "recordName": "_acme-challenge.<domain>", "txtValue" }`:

```json
"acme": {
  "enabled": true,
  "directoryUrl": "https://acme-v02.api.letsencrypt.org/directory",
  "contactEmail": "ops@example.com",
  "acceptTermsOfService": true,
  "challengeType": "Dns01",
  "dnsWebhookUrl": "https://dns-bot.internal/acme-txt",
  "dnsWebhookAuthToken": "Bearer super-secret-dns-token",
  "domains": ["*.example.com", "example.com"]
}
```

### 4. On-Demand TLS for Multi-Tenant SaaS (`onDemandTls`)
If customers point custom domains or CNAMEs at your cluster dynamically, Kite can issue certificates on the first TLS handshake for an unseen SNI hostname—gated by suffix rules or an internal approval endpoint so random scanners cannot trigger ACME orders:

```json
"tlsPolicy": {
  "acme": {
    "enabled": true,
    "directoryUrl": "https://acme-v02.api.letsencrypt.org/directory",
    "contactEmail": "saas@example.com",
    "acceptTermsOfService": true,
    "challengeType": "Http01"
  },
  "onDemandTls": {
    "enabled": true,
    "allowedHostSuffixes": [".tenants.example.com"],
    "askEndpointUrl": "http://127.0.0.1:9002/tls/allow-domain",
    "cacheTtlSeconds": 300
  }
}
```
If a hostname doesn't match `allowedHostSuffixes`, Kite calls `GET <askEndpointUrl>?domain=<sni-host>` and only provisions a certificate when your service responds `2xx` (caching the verdict for `cacheTtlSeconds`). Never enable `onDemandTls` in production without at least one of those two guards set.

---

## Production Operations

### Distributed Rate Limiting over Redis
A single Kite node enforces sliding-window rate limits in memory. Behind an L4 load balancer, enable `distributedState` in `config/server.json` to share counters across nodes via Kite's built-in dependency-free RESP2 client (`RedisRespClient`):

```json
{
  "serverName": "Kite-Edge-01",
  "distributedState": {
    "enabled": true,
    "redisHost": "10.0.1.50",
    "redisPort": 6379,
    "password": "redis-secret-password",
    "keyPrefix": "kite:prod:",
    "connectTimeoutMilliseconds": 1500
  }
}
```
`EdgeRateLimiterModule` increments `rl:{siteId}:{partitionKey}:{epochBucket}` atomically (`INCR` + `EXPIRE`). If Redis times out or drops off the network, Kite degrades gracefully to local per-node rate limiting rather than failing live traffic.

### Edge WAF & Request Filtering
Pair rate limiting with `SearchValues`-accelerated SIMD WAF checks and JSON payload depth guards (`server.json` or site `features`):
```json
"rateLimiting": {
  "enabled": true,
  "algorithm": "SlidingWindow",
  "permitLimit": 120,
  "windowSeconds": 10,
  "partitionByHeader": "X-Forwarded-For",
  "retryAfterSeconds": 10
},
"edgeWaf": {
  "enabled": true,
  "blockSqlInjection": true,
  "blockXss": true,
  "blockPathTraversal": true,
  "inspectRequestBody": true,
  "maxBodyInspectBytes": 65536,
  "maxJsonDepth": 32,
  "blockedUserAgents": ["sqlmap", "nikto"]
}
```

### Observability, OTLP Tracing & the Built-In Log Store
Configure metrics, probes, OpenTelemetry export, and the binary Log Store under `config/server.json` -> `observability`:
```json
"observability": {
  "enableOpenTelemetryTracing": true,
  "activitySourceName": "Kite.Server",
  "otlp": {
    "enabled": true,
    "endpointUrl": "http://127.0.0.1:4318/v1/traces",
    "exportIntervalMilliseconds": 5000,
    "maxBatchSize": 128,
    "serviceName": "Kite.Edge.Gateway",
    "headers": {
      "Authorization": "Bearer otlp-token"
    }
  },
  "logStore": {
    "enabled": true,
    "httpPort": 0,
    "listenHost": "127.0.0.1",
    "captureWorkerStdio": true,
    "parseJsonStdioLines": true,
    "captureEdgeErrors": true,
    "captureAllAccessLogs": false,
    "segmentMaxMegabytes": 16,
    "blockMaxBytes": 32768,
    "maxDiskMegabytes": 2048,
    "retentionHours": 168
  },
  "enablePrometheusMetrics": true,
  "metricsPath": "/__kite/metrics",
  "enableHealthEndpoints": true,
  "healthEndpointPath": "/__kite/healthz",
  "readyEndpointPath": "/__kite/readyz",
  "accessLogFormat": "Both"
}
```
- **Access logs & FREB**: W3C `.log` and structured `.ndjson` access logs write via pooled spans into `<KITE_HOME>/logs/sites/<siteId>/`. Failed Request Tracing (`logs/freb`) captures per-stage timings and stack traces on configurable status codes (e.g., `403, 500-599`) or slow-request thresholds.
- **Segmented Log Store (`logs/store/`)**: Each `Kite.Server` (or standalone `kite logstore`) runs a ZLib-compressed segmented log engine (`*.klog` data + 136-byte sparse `*.kidx` block headers carrying 128-bit entity and 512-bit trigram Bloom filters). Hosted workers automatically receive `KITE_LOG_URL`, `KITE_LOG_INGEST_URL`, `OTEL_EXPORTER_OTLP_LOGS_ENDPOINT`, `KITE_LOG_APP`, `KITE_LOG_POOL`, and `KITE_LOG_WORKER`. Apps can simply write JSON or plain text to `stdout`/`stderr` (Pino, Serilog, Kotlin, Python, Go) or push batches to `POST /v1/ingest` (NDJSON) and `POST /v1/logs` (OTLP/HTTP JSON). Because segments live on disk with inline indexes, `kite logs` and Studio's **Log Store Service** view work even when the server daemon is stopped.

![Kite Manager Studio — Active Worker Processes, W3C Access Logs & FREB Tracing](./docs/images/studio-workers-tracing.png)

### Config Importers & Hot-Reloadable C# Edge Plugins
- **Migrate from Nginx, Caddy, or IIS** (omit `--apply` first to preview the generated JSON):
  ```bash
  kite import --format nginx --file /etc/nginx/nginx.conf --home ./kite-data
  kite import --format caddy --file ./Caddyfile --apply --home ./kite-data
  kite import --format iis   --file ./applicationHost.config --apply --home ./kite-data
  ```
- **In-process C# Edge Middleware (`plugins/*.dll`)**: Implement `IKiteEdgeMiddleware` (from `Kite.Core`), drop the compiled DLL into `<KITE_HOME>/plugins/`, and list it under `server.json` -> `edgePlugins`. `EdgePluginHost` loads assemblies from byte buffers inside collectible `AssemblyLoadContext` instances—so DLLs on disk are never file-locked on Windows and hot-reload cleanly when overwritten.

### Multi-Instance Local Edge Mesh (`.kite/` & `kite ps`)
If you work across several repositories locally, you don't have to juggle port numbers by hand:
1. Run `kite init --host billing.localhost` inside a repo to create a local `.kite/` workspace (guarded by `<KITE_HOME>/state/server.lock`).
2. With `"mesh": { "mode": "Auto" }` (the default), the first Kite instance claims the front-door ports (`[80, 443, 8080, 8443]`) and `edge-leader.lock` (`MeshLeader`).
3. Additional `kite run` instances start on ephemeral loopback ports as `MeshPeer`s and register their `*.localhost` hostnames in `%LOCALAPPDATA%\Kite\instances\` (or `KITE_REGISTRY_DIR`). The leader proxies matching `Host` headers to the right peer (with `X-Kite-Mesh-Hop` loop detection), and if the leader exits, a surviving peer promotes itself automatically.
4. Inspect all running instances via `kite ps` or switch between them from the top-bar dropdown in Desktop Studio.

```json
"mesh": {
  "mode": "Auto",
  "frontDoorPorts": [80, 443, 8080, 8443],
  "autoDomainSuffix": ".localhost"
}
```

### Kite Grid (Opt-In Sandboxed Wasm HTTP Compute)
Kite includes an **opt-in** distributed edge-compute mesh (`Kite.Grid`, backed by `Wasmtime`) so willing Kite servers can pool spare CPU to run stateless WebAssembly HTTP workers behind any NAT or firewall without port forwarding:
- **Strictly opt-in (`grid.enabled: false` by default)**: Zero outbound connections or Wasm runtimes start until you run `kite grid enable` or opt in via `kite wizard`.
- **Hard Wasmtime sandbox**: Every request runs with instruction fuel metering, wall-clock epoch interruption, linear memory ceilings (default 16 MB), and **zero** host filesystem, environment, or network capabilities.
- **Zero separate website needed**: Running `kite grid coordinator` serves both HTTP ingress (`/{slug}/...`), the outbound WebSocket node control plane (`/__kite/grid/ws`), JSON telemetry APIs (`/__kite/grid/status`, `/__kite/grid/nodes`, `/__kite/grid/modules`), and a built-in live HTML status dashboard on `/`.
- **Post-quantum hybrid cryptography (CNSA 2.0 / NIST Level 5)**:
  - **Plugin signing**: Dual **ECDSA P-384 (SHA-384) + ML-DSA-87 (FIPS 204)** signatures (`--trust-key` / `--sign-key`); legacy P-256 keys and single-algorithm downgrades are strictly rejected.
  - **Control-plane & job encryption**: Mandatory ephemeral **ECDH P-384 + ML-KEM-1024 (FIPS 203) + HKDF-SHA384 + AES-256-GCM** session handshake on every Coordinator ↔ Node WebSocket connection with directional keys and replay-protected nonces.
- **Local-traffic priority**: Contributor nodes automatically pause accepting Grid jobs whenever local site RPS exceeds `grid.pauseAboveLocalRps`.

#### End-to-End Example: Build, Sign, and Run a Distributed Wasm HTTP Worker

Kite ships zero-dependency worker SDKs in [`sdk/rust/kite-grid-worker`](./sdk/rust/kite-grid-worker) and [`sdk/go/kitegrid`](./sdk/go/kitegrid) that parse the incoming request JSON (method, path, query params, headers, Base64/JSON body) and serialize the outgoing HTTP response automatically—no manual JSON escaping needed. *(Under the hood, Kite supports any WASI `_start` binary reading/writing JSON over stdin/stdout, as well as a direct linear-memory ABI exporting `memory`, `kite_alloc`, and `kite_handle`.)*

**1. Write and compile a Wasm HTTP worker**

*Rust (`sdk/rust/kite-grid-worker` — zero external crates):*
```rust
use kite_grid_worker::{json, Request, Response};

fn main() {
    kite_grid_worker::run(|req: Request| {
        let name = req.query_param("name").unwrap_or_else(|| "world".to_string());
        Response::json(200, json::object([
            ("greeting", json::str(format!("Hello, {name}!"))),
            ("method", json::str(req.method())),
            ("path", json::str(req.path())),
        ]))
        .header("X-Worker", "rust-sdk")
    });
}
```

```bash
rustup target add wasm32-wasip1
cargo build --manifest-path sdk/rust/kite-grid-worker/Cargo.toml --example hello --target wasm32-wasip1 --release
# Output: sdk/rust/kite-grid-worker/target/wasm32-wasip1/release/examples/hello.wasm
```

*Or in Go (`sdk/go/kitegrid` — stdlib only):*
```go
package main

import "github.com/kite-construction-team/kite/sdk/go/kitegrid"

func main() {
    kitegrid.Run(func(req *kitegrid.Request) kitegrid.Response {
        name := req.QueryParam("name")
        if name == "" {
            name = "world"
        }
        return kitegrid.JSON(200, map[string]any{
            "greeting": "Hello, " + name + "!",
            "method":   req.Method,
            "path":     req.Path,
        }).WithHeader("X-Worker", "go-wasi-sdk")
    })
}
```
```bash
GOOS=wasip1 GOARCH=wasm go build -o hello.wasm ./sdk/go/kitegrid/examples/hello
```

**2. Test the worker locally inside the exact Wasmtime sandbox**

Before deploying anywhere, run the `.wasm` locally with the same fuel, memory, and timeout caps contributor nodes enforce:

```bash
kite grid test ./hello.wasm GET "/world?name=kite" \
  --max-fuel 10000000 --max-mem-mb 16 --timeout-ms 250
```

**3. Generate a post-quantum hybrid signing keypair (`ECDSA-P384 + ML-DSA-87`)**

```bash
kite grid keygen --out ./grid-keys
# Creates:
#   ./grid-keys/kite-grid-signing.key.pem   (dual ECDSA P-384 + ML-DSA-87 private key — keep secret)
#   ./grid-keys/kite-grid-signing.pub       (canonical Base64 public key for --trust-key)
```

*(You can also run `kite grid keygen --kem --out ./grid-keys` if you need an `ECDH-P384 + ML-KEM-1024` recipient keypair for sealing confidential plugin payloads.)*

**4. Start a self-hosted Grid Coordinator (Terminal 1)**

```bash
kite grid coordinator --host 0.0.0.0 --port 8480 --token "my-grid-secret"
```

Open `http://127.0.0.1:8480/` in a browser at any time to see the Coordinator's built-in live HTML status dashboard (connected nodes, crypto suites, deployed workers, and dispatched job counters).

**5. Opt in one or more Kite servers as contributor nodes (Terminal 2)**

Run this on any machine running Kite — even behind home/corporate NAT, because the node dials out over WebSocket and negotiates an ephemeral `ECDH-P384 + ML-KEM-1024 + AES-256-GCM` session:

```bash
kite grid enable \
  --home ./node-eu-1 \
  --coordinator http://127.0.0.1:8480 \
  --region eu-central \
  --node-id contributor-eu-1 \
  --max-jobs 4 \
  --max-mem-mb 16 \
  --token "my-grid-secret" \
  --trust-key ./grid-keys/kite-grid-signing.pub

kite run --home ./node-eu-1
```

That writes a `"grid"` block into `./node-eu-1/config/server.json` (which you can also edit directly or configure via `kite wizard`):

```json
"grid": {
  "enabled": true,
  "coordinatorUrl": "ws://127.0.0.1:8480/__kite/grid/ws",
  "joinToken": "my-grid-secret",
  "region": "eu-central",
  "nodeId": "contributor-eu-1",
  "maxConcurrentJobs": 4,
  "maxMemoryMbPerJob": 16,
  "maxFuelPerJob": 10000000,
  "maxExecutionMs": 250,
  "pauseAboveLocalRps": 500.0,
  "requireSignedModules": true,
  "trustedSigningPublicKeys": ["<contents of kite-grid-signing.pub>"]
}
```

> [!NOTE]
> **Fuel vs. wall-clock timeouts**: `maxFuelPerJob` (`10000000`) is a **WebAssembly instruction budget** (10 million Wasm ops, roughly a few milliseconds of CPU time — not a time duration) used to trap infinite loops deterministically. Wall-clock limits are enforced separately: contributor nodes cap per-job execution via `maxExecutionMs` (default `250 ms`, configurable from `20 ms` up to `30,000 ms`), and the Coordinator enforces an overall HTTP dispatch timeout (`JobTimeoutMs`, default `5,000 ms`, clamped up to `60,000 ms`).

**6. Sign, deploy, and invoke the worker across the Grid (Terminal 3)**

```bash
# Confirm your contributor node connected and negotiated P-384 + ML-KEM-1024
kite grid nodes --coordinator http://127.0.0.1:8480 --token "my-grid-secret"

# Sign the .wasm with ECDSA-P384 + ML-DSA-87 and publish it at /hello
kite grid deploy ./hello.wasm \
  --name hello \
  --coordinator http://127.0.0.1:8480 \
  --token "my-grid-secret" \
  --sign-key ./grid-keys/kite-grid-signing.key.pem

# Call the deployed edge worker (optionally hint a preferred region)
curl -i -H "X-Kite-Grid-Region: eu-central" "http://127.0.0.1:8480/hello/world?name=kite"
```

Or deploy and invoke requests directly from `.NET` with `KiteGridClient` and the fluent `GridRequest` builder (`Kite.Grid`):

```csharp
using Kite.Grid;

using var client = new KiteGridClient("http://127.0.0.1:8480", joinToken: "my-grid-secret");

// Optional: sign with ECDSA-P384 + ML-DSA-87 and deploy programmatically
await client.DeployModuleAsync("hello", await File.ReadAllBytesAsync("./hello.wasm"),
    await File.ReadAllTextAsync("./grid-keys/kite-grid-signing.key.pem"));

// Build & dispatch a request with query params, headers, or JSON body
GridInvokeResult res = await client.InvokeAsync(
    "hello",
    GridRequest.Post("/world").Query("name", "kite").JsonBody("""{"msg":"hi"}"""),
    preferredRegion: "eu-central");

Console.WriteLine($"{res.StatusCode} via {res.NodeId} ({res.CryptoSuite}, {res.FuelConsumed} fuel): {res.BodyText}");
```

The Coordinator routes the request over the `ECDH-P384 + ML-KEM-1024 + AES-256-GCM` WebSocket tunnel to `contributor-eu-1`, which verifies the `ECDSA-P384 + ML-DSA-87` signature, executes the Wasm binary inside Wasmtime, and streams back the response with execution telemetry headers:

```http
HTTP/1.1 200 OK
Content-Type: application/json
X-Worker: rust-sdk
X-Kite-Grid-Node: contributor-eu-1
X-Kite-Grid-Region: eu-central
X-Kite-Grid-Crypto: ECDH-P384+ML-KEM-1024+AES-256-GCM
X-Kite-Grid-Duration-Ms: 1.42
X-Kite-Grid-Fuel: 18420
```

**7. Multi-node fan-out (`kite grid map`), Docker Coordinator, Studio UI & opt-out**

```bash
# Scaffold a new worker in Rust, Go, or TypeScript/JS
kite grid new my-worker --lang rust

# Fan out a batch of requests across all connected nodes (map-reduce)
kite grid map hello --inputs ./batch.json --coordinator http://127.0.0.1:8480 --token "my-grid-secret"

# Or run the Coordinator via Docker Compose in one command:
KITE_GRID_TOKEN="my-grid-secret" docker compose -f compose.grid.yaml up -d

# Manage Grid opt-in, live fuel/jobs, OpenTelemetry Trace Waterfall, and 1-Click Replay in Studio:
#   /?scope=grid    -> Kite Grid Compute panel
#   /?scope=traces  -> Live Request Inspector, Trace Waterfall & Replay

# Inspect local telemetry or opt back out anytime
kite grid status --home ./node-eu-1
kite grid disable --home ./node-eu-1
```

### Edge Intelligence, Real-Time & Fleet Control (`v1.6.0`)
- **Resilience & Load Shedding**:
  - **Cache Singleflight (`caching.enableSingleflightCoalescing`)**: Coalesces concurrent cache misses so only one leader request hits upstream while followers share the result.
  - **Adaptive Concurrency Limiter (`adaptiveConcurrency`)**: AIMD/Vegas limiter adjusting concurrency dynamically from live p99/EWMA latency (`503` + `Retry-After` + `X-Kite-Concurrency-Limit`).
  - **Fail2Ban AutoBan (`autoBan`)**: Auto-bans client IPs triggering repeated WAF blocks, `401`/`403` auth failures, or rate-limit bursts (syncable across nodes via Redis `distributedState`).
- **Programmable Edge**:
  - **Inline Wasm Middleware (`wasmMiddleware`)**: Runs Wasmtime directly inside a site's HTTP pipeline with zero-restart file hot reload (`X-Kite-Middleware-Action: continue` mutates headers/paths; otherwise short-circuits).
  - **Built-in Cron Scheduler (`schedules` in `server.json`)**: Standard 5-field cron firing HTTP webhooks or local `.wasm` jobs without OS cron.
  - **Signed Expiring URLs (`signedUrls` + `kite sign-url`)**: Constant-time **HMAC-SHA384** or **ECDSA-P384** expiring download URLs (`?exp=...&sig=...`) with optional client-IP binding.
- **Real-Time & Protocols**:
  - **Native SSE & WebSocket Pub-Sub Hub (`realtimeHub`)**: Built-in `/__kite/realtime/subscribe` (SSE + `Last-Event-ID` replay), `/__kite/realtime/ws` (WebSocket), and Bearer-authenticated `POST /__kite/realtime/publish` with wildcard topic routing.
  - **HTTP-to-gRPC JSON Transcoding (`grpcTranscodeRoutes`)**: Translates declarative REST paths (`/v1/users/{id}`) into HTTP/2 gRPC frames (`application/grpc+json`) and maps `grpc-status` trailers back to HTTP status codes.
  - **GeoIP MMDB & CIDR Policy (`geoIp`)**: Pure-.NET MaxMind `.mmdb` binary reader + CIDR overrides injecting `X-Kite-Country`/`X-Kite-ASN` and enforcing country allow/block lists.
- **Fleet & Operations**:
  - **Signed Fleet Config Sync (`fleetSync` + `kite fleet push`)**: Pushes `ECDSA-P384 + ML-DSA-87` signed (and optionally `ECDH-P384 + ML-KEM-1024` sealed) config bundles to followers with automatic rollback if post-apply validation fails.
  - **Operational Alerting Webhooks (`alerting`)**: Evaluates `5xx_spike`, `cert_expiry`, `pool_rapid_fail`, and `upstream_circuit_open` rules with cooldown deduplication and fires `HMAC-SHA384` signed JSON webhooks.

- **Full Desktop & Headless Studio UI (`v1.6.1`)**: Every feature above is editable straight from Studio — open **`/?scope=edge`** (*Edge Intelligence*, including a 1-click HMAC-SHA384 URL signer) and **`/?scope=fleet`** (*Realtime, Cron & Fleet*).

---

## CLI Reference & Troubleshooting

### `kite` Commands
| Command | Description |
| :--- | :--- |
| `kite --version` / `version` | Print CLI version and target RID |
| `kite paths` / `info [--home <path>]` | Show resolved `KITE_HOME`, `KITE_REGISTRY_DIR`, and binary locations |
| `kite wizard [--home <path>]` | Launch the interactive `Spectre.Console` setup wizard (workspaces, `*.site.json`, `*.pool.json`, Headless Studio, OS services) |
| `kite init [--home <path>] [--host <name.localhost>] [--wizard]` | Scaffold a `.kite/` workspace in the current project (or launch the setup wizard) |
| `kite ps` / `kite instances` | List live Kite instances on the machine (`MeshLeader`, `MeshPeer`, `Standalone`) |
| `kite run [--home <path>] [--mesh <auto\|leader\|peer\|off>] [--admin-port <port>] [--admin-basic <user:pass>] [--admin-token <token>]` | Run `Kite.Server` in the foreground (with optional Headless Web Studio) |
| `kite admin [--port <n>] [--host <ip>] [--unix-socket <path>] [--basic <user:pass>] [--token <secret>] [--home <path>]` | Run the Headless Web Studio standalone against a `KITE_HOME` |
| `kite service <install\|uninstall\|start\|stop\|restart\|status> [--name <kite>] [--home <path>] [--dry-run]` | Register and control Kite as an OS service (Windows SCM, systemd `Type=notify`, macOS `launchd`) |
| `kite start [--home <path>]` | Launch `Kite.Server` as a background daemon |
| `kite stop [--home <path>]` | Stop the background `Kite.Server` daemon |
| `kite status [--home <path>]` | Print daemon health, PID, active bindings, and request totals |
| `kite validate [--home <path>]` | Validate `server.json`, `pools/*.pool.json`, and `sites/*.site.json` schemas, filenames, and cross-references |
| `kite reload [--home <path>]` | Trigger a config check and print the active snapshot summary |
| `kite route-test <url> [--home <path>]` | Dry-run host/SNI, virtual path, gateway route, and rewrite resolution |
| `kite certs status [--home <path>]` | List bound certificates, ACME status, thumbprints, and expiration dates |
| `kite logs [--app <id>] [--pool <id>] [--worker <id>] [--level <lvl>] [--q <query>] [--trace <id>] [--since <15m\|1h>] [--lines <n>] [--tail] [--json] [--stats] [--home <path>]` | Query, filter, or live-tail the Log Store (works online or offline against disk segments) |
| `kite logstore [--port <n>] [--host <ip>] [--unix-socket <path>] [--token <secret>] [--home <path>]` | Run the Log Store as a standalone ingestion and query server |
| `kite schema <server\|pool\|site\|all> [--out <dir>]` | Export v1 JSON Schemas for editor autocomplete |
| `kite history [--home <path>]` | List automatic config backups in `config/.history/` |
| `kite rollback <snapshotId> [--home <path>]` | Atomically restore a previous config snapshot |
| `kite deploy --site <id> [--path <dir>] [--swap] [--home <path>]` | Stage and swap Blue/Green deployment directories |
| `kite import --format <nginx\|caddy\|iis> --file <path> [--apply] [--home <path>]` | Convert Nginx, Caddy, or IIS configs into `KITE_HOME` |
| `kite grid <enable\|disable\|status\|coordinator\|deploy\|map\|new\|nodes\|test\|keygen>` | Opt-in distributed sandboxed Wasm HTTP compute coordinator, map-reduce fan-out, worker scaffolding, post-quantum signing, and local sandbox runner |
| `kite upgrade [--version <latest\|x.y.z>] [--check] [--from-archive <zip>] [--verify-key <pub>] [--restart-service]` | Verify (SHA-256 + `ECDSA-P384 + ML-DSA-87`) and atomically swap Kite binaries with rollback |
| `kite sign-url <path> --secret <hmac> [--ecdsa-key <p384.pem>] [--expires 3600] [--method GET] [--ip <ip>]` | Generate an expiring HMAC-SHA384 or ECDSA-P384 signed URL |
| `kite fleet push --target <url> --sign-key <pem> [--token <secret>] [--kem-key <pub>] [--home <path>]` | Sign (and optionally ML-KEM-1024 seal) and push a fleet config bundle to a follower node |

### Quick Triage Checklist
1. **Edited a JSON file and nothing happened?** Run `kite paths` (or check the `KITE_HOME:` path in Studio's footer) to make sure you edited the directory the server is actually watching.
2. **Site-level feature rules ignored?** Run `kite validate` and verify `"inheritServerDefaults": false` is set inside that site's `"features"` block.
3. **Request hit the wrong site or backend?** Run `kite route-test <full-url>` or open Studio's **🧪 Debugger**.
4. **Worker exits right away or times out?** Check `kite logs --app <siteId>` or **Workers -> 📜 Stdout**. For Python/Node on Windows, make sure `executable` isn't the `WindowsApps` stub, set `PYTHONUNBUFFERED=1`, and confirm your app binds `PORT` / `{port}`.
5. **Bad config edit?** Run `kite history` followed by `kite rollback <snapshotId>`.

---

## Performance & TechEmpower Benchmarks

Kite includes a [TechEmpower FrameworkBenchmarks (TFB)](./benchmarks/techempower) harness ([`kite.dockerfile`](./benchmarks/techempower/kite.dockerfile), [`kite-ipc.dockerfile`](./benchmarks/techempower/kite-ipc.dockerfile), [`kite-proxy.dockerfile`](./benchmarks/techempower/kite-proxy.dockerfile), [`benchmark_config.json`](./benchmarks/techempower/benchmark_config.json), [`TechEmpowerEdgeMiddleware`](./benchmarks/techempower/Kite.TechEmpower.Plugin/TechEmpowerEdgeMiddleware.cs), and [`Kite.TechEmpower.App`](./benchmarks/techempower/Kite.TechEmpower.App/Program.cs)) tested with the upstream `./tfb` Docker, PostgreSQL 18, and `wrk` runner.

### 1. Pipeline Overhead (`plaintext` & `json`)

Measured sequentially on the same single-host WSL2 Docker setup (`12` `wrk` threads, 15s per concurrency step, HTTP/1.1 keep-alive; `plaintext` uses HTTP pipelining depth `16`):

| Framework / Mode | Plaintext Peak (`req/s`) | Plaintext Tier | JSON Peak (`req/s`) | JSON Tier | Notes |
| :--- | ---: | :--- | ---: | :--- | :--- |
| **`aspnetcore`** [Platform] | 2,480,704.25 | `c=4096` | 231,117.47 | `c=256` | Raw Kestrel `IHttpConnection` socket baseline (no `HttpContext` or middleware; reference run) |
| **`aspnetcore-minimal`** | 1,372,088.53 | `c=1024` | 199,275.67 | `c=512` | Bare Kestrel + Minimal APIs (no multi-tenant routing, modules, or telemetry) |
| **`kite`** [Edge Plugin] | **1,093,996.00** | `c=4096` | **187,939.60** | `c=512` | Full `HostRouteTable`, header/security modules, `[ThreadStatic]` telemetry & `EdgePluginHost` (`1,238,830` req/s in 5s burst) |
| `nginx` [Static] | 367,905.80 | `c=256` | — | — | Stock TFB `nginx` profile (**2.97x** slower than `kite` on plaintext in this environment) |
| **`kite-ipc`** (`KiteWorkerIpc`) | **90,452.69** | `c=256` | **71,978.53** | `c=512` | `Kite.Server` over persistent `NamedPipe`/UDS `KiteIpcProtocol` into an isolated `AssemblyLoadContext` |
| **`kite-proxy`** (`OutOfProcessProxy`) | **86,622.67** | `c=1024` | **59,574.25** | `c=512` | `Kite.Server` reverse-proxying HTTP/1.1 over Unix domain sockets to child `Kite.TechEmpower.App` (`kite-ipc` is **+4.4%** plaintext / **+20.8%** JSON faster) |

> [!TIP]
> Against bare `aspnetcore-minimal`, running Kite's full front-door pipeline (`HostRouteTable`, RFC 9112 `Host` validation, security/compliance headers, thread-local telemetry, and `EdgePluginHost` dispatch) retains **94.3%** of Minimal API throughput on JSON serialization (**187,940** vs **199,276 req/s**) and **79.7%** on `16x`-pipelined plaintext (**1,093,996** vs **1,372,089 req/s**). Staying in-process via an Edge Plugin is **12.1x–12.6x** faster on plaintext than crossing an IPC or proxy hop.

### 2. Where the Throughput Goes (Comparing Against `aspnetcore`)

The gaps in the table come down to three distinct architectural boundaries:

1. **`aspnetcore` Platform (~2.48M) vs. `aspnetcore-minimal` (1.37M) and `kite` (1.09M)**
   TechEmpower's `aspnetcore` Platform entry isn't a normal ASP.NET Core app—it implements Kestrel's low-level transport connection callback directly and writes pre-formatted HTTP wire bytes to the socket `PipeWriter`, skipping `WebApplication`, `HttpContext`, `IHeaderDictionary`, and `RequestDelegate` altogether. On `16x`-pipelined 13-byte `/plaintext`, almost 100% of CPU time is HTTP framing. As soon as per-request serialization work enters on `/json`, `kite` reaches **81.3%** of raw Platform (**187,940** vs **231,117 req/s**) and **94.3%** of `aspnetcore-minimal`.

2. **`kite` (1.09M Plaintext) vs. `aspnetcore-minimal` (1.37M Plaintext)**
   [`TechEmpowerEdgeMiddleware`](./benchmarks/techempower/Kite.TechEmpower.Plugin/TechEmpowerEdgeMiddleware.cs) writes synchronously to `context.Response.BodyWriter` and returns `ValueTask.FromResult(false)`, just like a Minimal API endpoint. The ~20% difference on pipelined plaintext is the cost of Kite's multi-tenant server work around each request:
   - **Pre-pipeline WebSocket check** ([`KiteServerEngine.cs`](./src/Kite.Server/Hosting/KiteServerEngine.cs)): Every request passes through `app.Run(ctx => ctx.Request.Headers.Upgrade.Count > 0 ? wsPipelineDelegate(ctx) : _pipeline.ExecuteAsync(ctx))`, adding an `Upgrade` header lookup and delegate hop.
   - **Telemetry counters & latency sampling** ([`KiteRequestPipeline.cs`](./src/Kite.Server/Pipeline/KiteRequestPipeline.cs)): Fetches the `[ThreadStatic]` `ThreadTelemetrySlot`, runs `Volatile.Write` updates on `Entered`, `siteSlot.Requests`, `Status2xx` (global + site), and `Completed`, inspects `ContentLength` and `Path.Value`, and samples `Stopwatch.GetTimestamp()` once every 64 requests (`(entered & 63) == 1`).
   - **RFC 9112 `Host` validation & virtual-host routing** ([`HostRouteTable.cs`](./src/Kite.Core/Routing/HostRouteTable.cs)): Validates single `Host` header presence (`ValidateHostHeader`) and queries `FrozenDictionary<int, PortRouteGroup>` (`TryMatchSite`, checking named hosts before falling back to wildcard `*`).
   - **Default security headers on every response** ([`CustomHeadersAndCorsModule.cs`](./src/Kite.Server/HttpModules/CustomHeadersAndCorsModule.cs)): With `stripServerHeader: false` in [`server.json`](./benchmarks/techempower/kite-data/config/server.json) and `inheritServerDefaults: true` in [`default-site.site.json`](./benchmarks/techempower/kite-data/config/sites/default-site.site.json), Kite writes `Server: Kite/2.0` and `X-Content-Type-Options: nosniff` onto every response—two extra header mutations and extra wire bytes that `aspnetcore-minimal` omits.
   - **Collectible `AssemblyLoadContext` dispatch & socket scheduling** ([`EdgePluginHost.cs`](./src/Kite.Server/Plugins/EdgePluginHost.cs), [`ConfigModels.cs`](./src/Kite.Core/Models/ConfigModels.cs)): Dispatches through `IKiteEdgeMiddleware` and `FinalizeRequest`. In addition, `TransportConfig.EnableInlineSocketScheduling` defaults to `false` (and is left at default in `server.json`), so Kestrel's `UnsafePreferInlineScheduling` stays off and socket continuations bounce through the `.NET` ThreadPool instead of running inline on I/O threads.

3. **`kite-ipc` (90.5k) & `kite-proxy` (86.6k) vs. In-Process `kite` (1.09M)**
   Neither worker mode short-circuits at the plugin stage; both run the async `ExecutePostPluginsCoreAsync` pipeline (`Task` state machine, `RouteContextPool` rent/return, auth/cache/compression checks) and cross an async I/O boundary, which prevents Kestrel from answering 16 pipelined HTTP/1.1 requests synchronously in a tight loop:
   - **`kite-ipc`** ([`ApplicationPoolSupervisor.cs`](./src/Kite.Server/Pools/ApplicationPoolSupervisor.cs)): Rents a `NamedPipeClientStream`/UDS connection (`RentPipeConnectionAsync`), copies request headers into `List<KeyValuePair<string, string>>` + formats a `Forwarded` header, flushes binary `KiteIpcProtocol` frames to the worker `AssemblyLoadContext` (`Kite.TechEmpower.App`), and copies response headers and body frames back.
   - **`kite-proxy`** ([`HttpProxyForwarder.cs`](./src/Kite.Server/Pools/HttpProxyForwarder.cs)): Pays two full HTTP/1.1 stacks plus an OS process hop per request—front-end Kestrel parse -> `HttpRequestMessage` allocation + header copy + `Forwarded`/`X-Forwarded-*` formatting -> `SocketsHttpHandler` over UDS -> child `Kite.TechEmpower.App` Kestrel parse/serialize -> response header copy and `CopyToAsync` body stream back out.

### 3. PostgreSQL 18 Suite (`Kite [Edge Plugin]`)

Measured with `Npgsql 10.0.0` (`NpgsqlSlimDataSourceBuilder`, `NpgsqlBatch` pipelining, `No Reset On Close=true`) in [`TechEmpowerDb`](./benchmarks/techempower/Kite.TechEmpower.Plugin/TechEmpowerDb.cs) via `./tfb --test kite --type db query update fortune cached-query`:

| TFB Workload | Verification (`./tfb --mode verify`) | Peak (`req/s`) | Concurrency / Queries | Avg Latency | Details |
| :--- | :--- | ---: | :--- | ---: | :--- |
| **`db`** | **PASS** (`512/512` queries) | **45,654.87** | `c=512` | 11.01 ms | Single `SELECT id, randomnumber FROM world WHERE id = $1` |
| **`fortune`** | **PASS** (`512/512` queries) | **41,883.87** | `c=512` | 11.99 ms | Read `fortune`, append runtime row, ordinal sort, zero-alloc HTML UTF-8 encode |
| **`query`** (`queries=1`) | **PASS** (`10240/10240` @ `20`) | **41,416.88** | `queries=1` (`c=512`) | 11.38 ms | 1 random `world` row read per request |
| **`query`** (`queries=20`) | **PASS** (`10240/10240` @ `20`) | **17,635.40** | `queries=20` (`c=512`) | ~28 ms | 20 pipelined `SELECT`s per request via `NpgsqlBatch` (`352,708` SQL reads/s; **4.91x** vs unbatched `3,593.57`) |
| **`update`** (`queries=1`) | **WARN** (`10752/10752`, `0` failed tx) | **19,958.67** | `queries=1` (`c=512`) | 25.73 ms | Batched read + distinct-ID bulk `unnest` update |
| **`update`** (`queries=20`) | **WARN** (`10752/10752`, `0` failed tx) | **6,832.38** | `queries=20` (`c=512`) | ~73 ms | 20 batched `SELECT`s + sorted deadlock-free `UPDATE world ... FROM unnest($1, $2)` (**2.10x** vs `3,256.20`) |
| **`cached-query`** (`q=1`) | **PASS** | **175,054.80** | `queries=1` (`c=512`) | 2.82 ms | Pre-warmed `world` flat-array cache in `TechEmpowerEdgeMiddleware` |
| **`cached-query`** (`q=100`) | **PASS** | **119,655.87** | `queries=100` (`c=512`) | 4.07 ms | 100 cached `WorldRow` items serialized per request (**375.07 MB/s**) |

*(TFB `./tfb --mode verify` passes all 7 `kite` tests and both `kite-ipc` / `kite-proxy` profiles with zero audit failures; `update` logs `WARN` only because Postgres counts index heap fetches during the bulk `UPDATE` alongside the 20 `SELECT`s, with `10,752/10,752` statements executed and `0` failed transactions.)*

### 4. Methodology & Local WSL2 Caveats
- **Benchmark config**: [`benchmarks/techempower/kite-data/config/server.json`](./benchmarks/techempower/kite-data/config/server.json) turns off disk access logging (`w3CLoggingEnabled: false`), OpenTelemetry/Prometheus, compression, output caching, edge mesh (`mesh.mode: "Disabled"`), and min-data-rate timers so CPU/socket/Postgres throughput is measured rather than local SSD writes. Dockerfiles apply standard TFB `.NET 10` environment flags (`DOTNET_GCDynamicAdaptationMode=0`, `DOTNET_ReadyToRun=0`, `DOTNET_HillClimbing_Disable=1`).
- **Not comparable to official Citrine hardware**: All numbers above come from local single-machine runs inside Docker Desktop / **WSL2 (`Linux 6.18.58.1-microsoft-standard-WSL2`)**, where `wrk`, `Kite.Server`, worker processes, and PostgreSQL 18 share the same host CPU cores and virtual Docker bridge (`tfb`). Only compare relative numbers within the same local run, not against multi-node Citrine/Azure TFB leaderboards.

---

## Development & Test Suite

```bash
dotnet build Kite.slnx
dotnet test Kite.slnx
```

The test suite is split into three projects:
- **`Kite.UnitTests`**: Core data structures, routing trees, segmented buffers, and Log Store compression/Bloom indexing.
- **`Kite.SpecTests`**: HTTP, caching, compression, and TLS RFC compliance mapped against [`specs/rfc-requirements.json`](./specs/rfc-requirements.json).
- **`Kite.IntegrationTests`**: End-to-end polyglot workers, ACME issuance, L4 SNI passthrough, multi-instance Edge Mesh, OTLP & Log Store pipelines, CLI commands, and real WebView2 Chromium Desktop Studio E2E tests.

---

## License

Licensed under the [MIT License](./LICENSE).
