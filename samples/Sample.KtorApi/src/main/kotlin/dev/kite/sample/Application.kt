package dev.kite.sample

import io.ktor.http.ContentType
import io.ktor.http.HttpStatusCode
import io.ktor.serialization.kotlinx.json.json
import io.ktor.server.application.Application
import io.ktor.server.application.createApplicationPlugin
import io.ktor.server.application.install
import io.ktor.server.engine.embeddedServer
import io.ktor.server.netty.Netty
import io.ktor.server.plugins.contentnegotiation.ContentNegotiation
import io.ktor.server.request.httpMethod
import io.ktor.server.request.path
import io.ktor.server.request.queryString
import io.ktor.server.request.receiveText
import io.ktor.server.response.respond
import io.ktor.server.routing.get
import io.ktor.server.routing.post
import io.ktor.server.routing.routing
import io.ktor.server.sse.SSE
import io.ktor.server.sse.sse
import io.ktor.sse.ServerSentEvent
import kotlinx.coroutines.delay
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import java.lang.management.ManagementFactory
import java.net.URI
import kotlin.math.round

private const val SERVICE_NAME = "Sample.KtorApi"

data class BindAddress(val host: String, val port: Int)

@Serializable
data class HealthResponse(
    val status: String,
    val service: String,
    val pid: Long
)

@Serializable
data class InfoResponse(
    val service: String,
    val runtime: String,
    val kotlinVersion: String,
    val javaVersion: String,
    val pid: Long,
    val uptimeSeconds: Double,
    val processors: Int,
    val heapUsedBytes: Long,
    val heapMaxBytes: Long,
    val kiteLogApp: String? = null,
    val kiteLogPool: String? = null,
    val kiteLogUrl: String? = null
)

@Serializable
data class EchoResponse(
    val service: String,
    val method: String,
    val path: String,
    val pid: Long,
    val echo: String
)

@Serializable
data class RootResponse(
    val service: String,
    val runtime: String,
    val kotlinVersion: String,
    val javaVersion: String,
    val method: String,
    val path: String,
    val query: String,
    val pid: Long,
    val port: Int,
    val forwardedFor: String? = null,
    val forwardedProto: String? = null
)

@Serializable
data class SseReadyPayload(
    val service: String,
    val pid: Long
)

@Serializable
data class SseTickPayload(
    val service: String,
    val tick: Int,
    val pid: Long
)

@Serializable
private data class KiteLogLine(
    val level: String,
    val msg: String,
    val service: String = SERVICE_NAME,
    val pid: Long = ProcessHandle.current().pid(),
    val path: String? = null,
    val traceId: String? = null
)

private val CompactJson = Json {
    encodeDefaults = true
}

fun resolveBindAddress(
    args: Array<String>,
    env: Map<String, String> = System.getenv()
): BindAddress {
    var host = env["HOST"]?.takeIf { it.isNotBlank() } ?: "127.0.0.1"
    var port = env["PORT"]?.toIntOrNull() ?: 0

    if (port <= 0) {
        env["KITE_UPSTREAM_URL"]?.takeIf { it.isNotBlank() }?.let { raw ->
            runCatching {
                val uri = URI.create(raw)
                if (!uri.host.isNullOrBlank()) host = uri.host
                if (uri.port > 0) port = uri.port
            }
        }
    }

    var i = 0
    while (i < args.size) {
        when {
            args[i] == "--urls" && i + 1 < args.size -> {
                runCatching {
                    val uri = URI.create(args[i + 1])
                    if (!uri.host.isNullOrBlank()) host = uri.host
                    if (uri.port > 0) port = uri.port
                }
                i += 2
            }
            args[i] == "--port" && i + 1 < args.size -> {
                args[i + 1].toIntOrNull()?.let { port = it }
                i += 2
            }
            else -> i += 1
        }
    }

    if (port <= 0) {
        port = 5103
    }

    return BindAddress(host, port)
}

private fun emitKiteJsonLog(level: String, msg: String, path: String? = null, traceId: String? = null) {
    println(CompactJson.encodeToString(KiteLogLine(level = level, msg = msg, path = path, traceId = traceId)))
    System.out.flush()
}

private val KiteWorkerHeadersPlugin = createApplicationPlugin("KiteWorkerHeaders") {
    val pidStr = ProcessHandle.current().pid().toString()
    val runtimeHeader = "kotlin-${KotlinVersion.CURRENT}-jvm-${System.getProperty("java.version") ?: "unknown"}"
    onCallRespond { call, _ ->
        call.response.headers.append("X-Kite-Hosting-Mode", "OutOfProcessProxy", safeOnly = false)
        call.response.headers.append("X-Worker-Runtime", runtimeHeader, safeOnly = false)
        call.response.headers.append("X-Worker-Pid", pidStr, safeOnly = false)
    }
}

fun Application.configureKiteSample(boundPort: Int) {
    val pid = ProcessHandle.current().pid()
    val kotlinVersion = KotlinVersion.CURRENT.toString()
    val javaVersion = System.getProperty("java.version") ?: "unknown"

    install(ContentNegotiation) {
        json(CompactJson, ContentType.Application.Json)
    }
    install(SSE)
    install(KiteWorkerHeadersPlugin)

    routing {
        get("/healthz") {
            call.respond(
                HttpStatusCode.OK,
                HealthResponse(
                    status = "healthy",
                    service = SERVICE_NAME,
                    pid = pid
                )
            )
        }

        get("/api/info") {
            val rt = Runtime.getRuntime()
            val uptimeMs = ManagementFactory.getRuntimeMXBean().uptime
            call.respond(
                HttpStatusCode.OK,
                InfoResponse(
                    service = SERVICE_NAME,
                    runtime = "kotlin-ktor-netty",
                    kotlinVersion = kotlinVersion,
                    javaVersion = javaVersion,
                    pid = pid,
                    uptimeSeconds = round(uptimeMs / 10.0) / 100.0,
                    processors = rt.availableProcessors(),
                    heapUsedBytes = rt.totalMemory() - rt.freeMemory(),
                    heapMaxBytes = rt.maxMemory(),
                    kiteLogApp = System.getenv("KITE_LOG_APP"),
                    kiteLogPool = System.getenv("KITE_LOG_POOL"),
                    kiteLogUrl = System.getenv("KITE_LOG_URL")
                )
            )
        }

        sse("/sse/events") {
            val traceId = call.request.headers["X-Correlation-Id"] ?: call.request.headers["traceparent"]
            emitKiteJsonLog("info", "SSE client connected", path = "/sse/events", traceId = traceId)
            send(ServerSentEvent(event = "ready", data = CompactJson.encodeToString(SseReadyPayload(SERVICE_NAME, pid))))
            for (tick in 1..3) {
                delay(60)
                send(ServerSentEvent(event = "tick", data = CompactJson.encodeToString(SseTickPayload(SERVICE_NAME, tick, pid))))
            }
        }

        post("/api/echo") {
            val bodyText = call.receiveText()
            val traceId = call.request.headers["X-Correlation-Id"]
            emitKiteJsonLog("info", "Handled POST /api/echo (${bodyText.length} chars)", path = "/api/echo", traceId = traceId)
            call.respond(
                HttpStatusCode.OK,
                EchoResponse(
                    service = SERVICE_NAME,
                    method = "POST",
                    path = call.request.path(),
                    pid = pid,
                    echo = bodyText
                )
            )
        }

        get("{...}") {
            val queryStr = call.request.queryString().let { if (it.isBlank()) "" else "?$it" }
            call.respond(
                HttpStatusCode.OK,
                RootResponse(
                    service = SERVICE_NAME,
                    runtime = "kotlin-ktor-netty",
                    kotlinVersion = kotlinVersion,
                    javaVersion = javaVersion,
                    method = call.request.httpMethod.value,
                    path = call.request.path(),
                    query = queryStr,
                    pid = pid,
                    port = boundPort,
                    forwardedFor = call.request.headers["X-Forwarded-For"],
                    forwardedProto = call.request.headers["X-Forwarded-Proto"]
                )
            )
        }
    }
}

fun main(args: Array<String>) {
    val bind = resolveBindAddress(args)
    emitKiteJsonLog("info", "Starting $SERVICE_NAME on ${bind.host}:${bind.port}")
    embeddedServer(Netty, host = bind.host, port = bind.port) {
        configureKiteSample(bind.port)
    }.start(wait = true)
}
