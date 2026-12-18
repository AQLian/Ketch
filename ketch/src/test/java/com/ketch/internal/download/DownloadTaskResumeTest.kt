package com.ketch.internal.download

import com.ketch.internal.network.DownloadService
import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.junit.*
import org.junit.Assert.*
import org.junit.rules.TemporaryFolder
import retrofit2.Retrofit
import java.io.File
import java.io.IOException

class DownloadTaskResumeTest {
    @get:Rule val folder = TemporaryFolder()
    private val server = MockWebServer()
    private val file get() = File(folder.root, "asset")
    private val temp get() = File(folder.root, "asset.temp")
    private val strong = ResumeInfo("\"v1\"", total = 6)
    private var saved = ResumeInfo()

    @Before fun setup() {
        server.start()
        temp.writeText("abc")
    }

    @After fun stop() = server.shutdown()

    private fun download(info: ResumeInfo = strong, md5: String? = null) {
        val service = Retrofit.Builder().baseUrl(server.url("/")).build()
            .create(DownloadService::class.java)
        runBlocking {
            DownloadTask(server.url("/asset").toString(), folder.root.path, "asset",
                downloadService = service, expectedMd5 = md5).download(
                headers = mutableMapOf("range" to "bytes=1-", "if-range" to "stale"),
                previous = info,
                onResponse = { snapshot, _ -> saved = snapshot },
                onStart = {}, onProgress = { _, _, _ -> })
        }
    }

    private fun partial() = MockResponse().setResponseCode(206)
        .setHeader("Content-Range", "bytes 3-5/6").setBody("def")

    @Test fun resumesWithOneGetAndKeepsOmittedTag() {
        server.enqueue(partial())
        download()
        assertEquals(1, server.requestCount)
        val request = server.takeRequest()
        assertEquals("GET", request.method)
        assertEquals("identity", request.getHeader("Accept-Encoding"))
        assertEquals("bytes=3-", request.getHeader("Range"))
        assertEquals(strong.etag, request.getHeader("If-Range"))
        assertEquals(strong, saved)
        assertEquals("abcdef", file.readText())
    }

    @Test fun fullResponseReplacesBytesAndTag() {
        server.enqueue(MockResponse().setHeader("ETag", "\"v2\"").setBody("new"))
        download()
        assertEquals("new", file.readText())
        assertEquals("\"v2\"", saved.etag)
        assertEquals(1, server.requestCount)
    }

    @Test fun unsatisfiedRangeRetriesOnceWithoutEitherHeader() {
        server.enqueue(MockResponse().setResponseCode(416))
        server.enqueue(MockResponse().setBody("new"))
        download()
        server.takeRequest()
        val retry = server.takeRequest()
        assertNull(retry.getHeader("Range"))
        assertNull(retry.getHeader("If-Range"))
        assertEquals("new", file.readText())
    }

    @Test fun weakTagDoesNotFallBackToDate() {
        server.enqueue(MockResponse().setBody("new"))
        download(dated().copy(etag = "W/\"v1\""))
        assertNull(server.takeRequest().getHeader("Range"))
    }

    private fun dated() = ResumeInfo(lastModified = "Wed, 16 Dec 2026 08:30:00 GMT",
        date = "Wed, 16 Dec 2026 08:32:00 GMT", total = 6)

    @Test fun usesConservativeDateFallback() {
        assertNull(dated().copy(date = "Wed, 16 Dec 2026 08:30:01 GMT").ifRange())
        server.enqueue(partial())
        download(dated())
        assertEquals(dated().lastModified, server.takeRequest().getHeader("If-Range"))
    }

    @Test fun hashAllowsRangeWithoutValidator() {
        server.enqueue(partial())
        download(ResumeInfo(), "e80b5017098950fc58aad83c8c14978e")
        val request = server.takeRequest()
        assertEquals("bytes=3-", request.getHeader("Range"))
        assertNull(request.getHeader("If-Range"))
        assertEquals("abcdef", file.readText())
    }

    @Test fun rejectsInvalidHeadersBeforeAppend() {
        for (bad in listOf(partial().setHeader("ETag", "W/\"v1\""),
            partial().setHeader("Content-Range", "bytes 0-5/6"),
            partial().setHeader("Content-Range", "bytes 3-6/7").setBody("defg"),
            partial().setHeader("Content-Encoding", "gzip"),
            partial().setBody("xy"), MockResponse().setResponseCode(503))) {
            server.enqueue(bad)
            assertThrows(IOException::class.java) { download() }
            assertEquals("abc", temp.readText())
            assertFalse(file.exists())
        }
    }

    @Test fun rejectsChunkedOverrunBeforeWritingExcess() {
        server.enqueue(partial().setChunkedBody("defx", 4))
        assertThrows(IOException::class.java) { download() }
        assertTrue(temp.length() <= 6)
        assertFalse(file.exists())
    }

    @Test fun interruptedGetProvidesValidatorForNextRequest() {
        temp.delete()
        server.enqueue(MockResponse().setHeader("ETag", strong.etag)
            .setHeader("Last-Modified", dated().lastModified!!)
            .setHeader("Date", dated().date!!)
            .setBody("abcdef").setSocketPolicy(okhttp3.mockwebserver.SocketPolicy.DISCONNECT_DURING_RESPONSE_BODY))
        assertThrows(IOException::class.java) { download(ResumeInfo()) }
        assertEquals("abc", temp.readText())
        assertEquals(strong.etag, saved.etag)
        assertEquals(dated().date, saved.date)
        assertEquals(dated().lastModified, saved.lastModified)
        server.enqueue(partial())
        download(saved)
        assertEquals("abcdef", file.readText())
        assertEquals(2, server.requestCount)
    }

    @Test fun failedFallbackPreservesPartialAndDoesNotLoop() {
        repeat(2) { server.enqueue(MockResponse().setResponseCode(416)) }
        assertThrows(IOException::class.java) { download() }
        assertEquals(2, server.requestCount)
        assertEquals("abc", temp.readText())
    }
}
