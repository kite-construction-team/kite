package dev.kite.sample

import io.ktor.client.request.get
import io.ktor.client.request.post
import io.ktor.client.request.setBody
import io.ktor.client.statement.bodyAsText
import io.ktor.http.ContentType
import io.ktor.http.HttpStatusCode
import io.ktor.http.contentType
import io.ktor.server.testing.testApplication
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertTrue

class ApplicationTest {
    @Test
    fun resolveBindAddressHonorsPortFlagAndEnv() {
        val fromArgs = resolveBindAddress(arrayOf("--port", "9191"), emptyMap())
        assertEquals(9191, fromArgs.port)

        val fromUrl = resolveBindAddress(arrayOf("--urls", "http://127.0.0.1:9292"), emptyMap())
        assertEquals("127.0.0.1", fromUrl.host)
        assertEquals(9292, fromUrl.port)

        val fromEnv = resolveBindAddress(emptyArray(), mapOf("HOST" to "127.0.0.1", "PORT" to "9393"))
        assertEquals(9393, fromEnv.port)
    }

    @Test
    fun coreEndpointsHealthInfoEchoAndSseRespondCleanly() = testApplication {
        application {
            configureKiteSample(5103)
        }

        val health = client.get("/healthz")
        assertEquals(HttpStatusCode.OK, health.status)
        assertTrue(health.bodyAsText().contains("Sample.KtorApi"))

        val root = client.get("/?check=1")
        assertEquals(HttpStatusCode.OK, root.status)
        assertTrue(root.bodyAsText().contains("kotlin-ktor-netty"))
        assertEquals("OutOfProcessProxy", root.headers["X-Kite-Hosting-Mode"])

        val info = client.get("/api/info")
        assertEquals(HttpStatusCode.OK, info.status)
        assertTrue(info.bodyAsText().contains("heapUsedBytes"))

        val echo = client.post("/api/echo") {
            contentType(ContentType.Application.Json)
            setBody("""{"hello":"kite"}""")
        }
        assertEquals(HttpStatusCode.OK, echo.status)
        assertTrue(echo.bodyAsText().contains("hello"))

        val sse = client.get("/sse/events")
        assertEquals(HttpStatusCode.OK, sse.status)
        val sseBody = sse.bodyAsText()
        assertTrue(sseBody.contains("event: ready"))
        assertTrue(sseBody.contains("event: tick"))
    }
}
