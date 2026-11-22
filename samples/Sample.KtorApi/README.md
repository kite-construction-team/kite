# Sample.KtorApi

Kotlin **Ktor 3 (Netty)** HTTP, JSON (`kotlinx.serialization`), and native Server-Sent Events (SSE) sample hosted via Kite's `OutOfProcessProxy` supervisor.

## Endpoints
- `GET /` — Returns runtime metadata (`service`, `kotlinVersion`, `javaVersion`, `pid`, forwarded headers)
- `GET /healthz` — Lightweight readiness/liveness probe
- `GET /api/info` — JVM heap metrics, CPU count, uptime, and Kite Log Store env metadata
- `GET /sse/events` — Ktor 3 native `text/event-stream` pass-through demo (`ready` + 3 `tick` events)
- `POST /api/echo` — Echoes request body back as JSON and emits a structured JSON log line for Kite's Log Store

## Building & Testing
Requires **JDK 21+** and **Gradle 8.10+** (or run `gradle wrapper` once to generate `gradlew` / `gradlew.bat`):

```bash
# Run Ktor unit tests and package standalone runnable fat JAR
gradle test buildFatJar
```

This produces `build/libs/sample-ktor-api-all.jar`.

## Hosting with Kite
1. Build the fat JAR (`gradle buildFatJar`).
2. Create or copy `kite.pool.json` (`ktor-pool`) and `kite.site.json` (`sample-ktor-api`) into `<KITE_HOME>/config/pools/` and `<KITE_HOME>/config/sites/`, or configure in **Sites & App Pools**:
   - **Workload Hosting Mode**: `OutOfProcessProxy`
   - **Physical Storage Root Path**: `<repo>/samples/Sample.KtorApi`
   - **Process Executable**: `java` (full path if not on system `PATH`)
   - **Process Arguments**: `-jar build/libs/sample-ktor-api-all.jar --port {port}`
   - Enable **Unbuffered SSE / gRPC / Streaming Pass-Through** for `/sse/events`.
3. Startup and request logs are automatically emitted as structured JSON lines on `stdout` so Kite's Log Store (`kite logs --app sample-ktor-api`) captures levels, `traceId`, and structured fields immediately.
4. Alternatively run standalone: `gradle run` (defaults to `127.0.0.1:5103`).
