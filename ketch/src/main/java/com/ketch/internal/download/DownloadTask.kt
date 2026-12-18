package com.ketch.internal.download

import com.ketch.internal.network.DownloadService
import retrofit2.Response
import okhttp3.ResponseBody
import com.ketch.internal.utils.FileUtil
import java.io.File
import kotlinx.coroutines.ensureActive
import java.io.FileOutputStream
import java.io.IOException

internal class DownloadTask(
    private val url: String,
    private val path: String,
    private val fileName: String,
    private val supportPauseResume: Boolean = true,
    private val downloadService: DownloadService,
    private val expectedFileLength: Long? = null,
    private val expectedMd5: String? = null,
    private val expectedSha256: String? = null,
) {

    companion object {
        private const val TIME_TO_TRIGGER_PROGRESS = 1500
    }

    suspend fun download(
        headers: MutableMap<String, String> = mutableMapOf(),
        previous: ResumeInfo = ResumeInfo(),
        beforeWrite: suspend () -> Unit = {},
        onResponse: suspend (ResumeInfo, Long) -> Unit = { _, _ -> },
        onStart: suspend (totalBytes: Long) -> Unit,
        onProgress: suspend (progressBytes: Long, totalBytes: Long, speed: Float) -> Unit
    ): Long {

        val file = File(path, fileName)
        val tempFile = FileUtil.getTempFileForFile(file)
        val validator = previous.ifRange()
        val hasDigest = !expectedMd5.isNullOrBlank() || !expectedSha256.isNullOrBlank()
        val local = tempFile.length()
        var offset = if (supportPauseResume && (validator != null || hasDigest) &&
            (previous.total <= 0 || local < previous.total) &&
            (expectedFileLength == null || local < expectedFileLength)) local else 0L

        // OkHttp may transparently decompress a full GET but not a ranged GET.
        // Keep the same identity representation for both, without mutating caller headers.
        val base = headers.filterKeys { key ->
            !key.equals("Range", true) && !key.equals("If-Range", true) &&
                !key.equals("Accept-Encoding", true)
        } + ("Accept-Encoding" to "identity")
        val request = base.toMutableMap()
        if (offset > 0) {
            request["Range"] = "bytes=$offset-"
            if (validator != null) request["If-Range"] = validator
        }
        var response = downloadService.getUrl(url, request)
        if (offset > 0 && response.code() == 416) {
            response.errorBody()?.close()
            offset = 0L
            response = downloadService.getUrl(url, base)
        }
        if (response.code() == 200) offset = 0L
        val body = response.body() ?: run {
            response.errorBody()?.close()
            throw IOException("Download HTTP ${response.code()}")
        }
        val expectedLength = body.use { responseBody ->
            val length = validate(response, responseBody.contentLength(), previous, offset)
            val totalBytes = if (supportPauseResume && length > 0) length else 0L
            val info = previous.fromResponse(response.headers(), totalBytes, offset > 0)
            kotlin.coroutines.coroutineContext.ensureActive()
            beforeWrite()
            if (offset > 0 && tempFile.length() != offset)
                throw IOException("Temporary file changed during request")
            // Truncate old bytes before recording a replacement validator.
            FileOutputStream(tempFile, offset > 0).use { outputStream ->
                onResponse(info, offset)
                onStart(totalBytes)
                var progressBytes = offset
                val inputStream = responseBody.byteStream()
                val buffer = ByteArray(DEFAULT_BUFFER_SIZE)
                var bytes = inputStream.read(buffer)
                var tempBytes = 0L
                var progressInvokeTime = System.currentTimeMillis()
                var speed: Float

                onProgress.invoke(offset, totalBytes, 0F)

                while (bytes >= 0) {

                    kotlin.coroutines.coroutineContext.ensureActive()
                    if (length >= 0 && bytes > length - progressBytes)
                        throw IOException("Response exceeds declared download length")
                    outputStream.write(buffer, 0, bytes)
                    progressBytes += bytes
                    tempBytes += bytes
                    bytes = inputStream.read(buffer)
                    val finalTime = System.currentTimeMillis()
                    if (finalTime - progressInvokeTime >= TIME_TO_TRIGGER_PROGRESS) {

                        speed = tempBytes.toFloat() / ((finalTime - progressInvokeTime).toFloat())
                        tempBytes = 0L
                        progressInvokeTime = System.currentTimeMillis()
                        if(totalBytes > 0) {
                            onProgress.invoke(
                                progressBytes,
                                totalBytes,
                                speed
                            )
                        }
                    }
                }
            }
            length
        }

        if (expectedLength >= 0 && tempFile.length() != expectedLength) {
            throw IOException("Temporary file length mismatch")
        }
        val tempFileLength = tempFile.length()
        try {
            kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
                if (expectedFileLength != null && tempFileLength != expectedFileLength)
                    throw IOException("Expected file length mismatch")
                val digests = listOfNotNull(
                    expectedMd5?.let { java.security.MessageDigest.getInstance("MD5") to it },
                    expectedSha256?.let { java.security.MessageDigest.getInstance("SHA-256") to it }
                )
                if (digests.isNotEmpty()) {
                    tempFile.inputStream().buffered().use { input ->
                        val buffer = ByteArray(65536)
                        while (true) {
                            kotlin.coroutines.coroutineContext.ensureActive()
                            val count = input.read(buffer)
                            if (count < 0) break
                            digests.forEach { it.first.update(buffer, 0, count) }
                        }
                    }
                    for ((digest, expected) in digests) {
                        val actual = digest.digest().joinToString("") { "%02x".format(it.toInt() and 255) }
                        if (!actual.equals(expected, ignoreCase = true))
                            throw IOException("${digest.algorithm} mismatch")
                    }
                }
            }
        } catch (e: IOException) {
            tempFile.delete()
            throw e
        }
        require(tempFile.renameTo(file)) { "Temp file rename failed" }

        onProgress.invoke(tempFileLength, tempFileLength, 0F)
        return tempFileLength
    }

    private fun validate(
        response: Response<ResponseBody>, bodyLength: Long, previous: ResumeInfo, offset: Long
    ): Long {
        val headers = response.headers()
        if (headers.values("Content-Encoding").any { !it.equals("identity", true) })
            throw IOException("Unexpected content encoding")
        val length = when (response.code()) {
            200 -> {
                if (headers["Content-Range"] != null) throw IOException("Content-Range on full GET")
                if (bodyLength >= 0) bodyLength else expectedFileLength ?: -1L
            }
            206 -> {
                val range = headers.values("Content-Range").singleOrNull().orEmpty().trim()
                val match = Regex("bytes ([0-9]+)-([0-9]+)/([0-9]+)", RegexOption.IGNORE_CASE)
                    .matchEntire(range)
                val start = match?.groupValues?.get(1)?.toLongOrNull()
                val end = match?.groupValues?.get(2)?.toLongOrNull()
                val total = match?.groupValues?.get(3)?.toLongOrNull()
                if (offset <= 0 || start != offset || end == null || total == null ||
                    end < offset || end != total - 1 ||
                    (previous.total > 0 && total != previous.total) ||
                    (bodyLength >= 0 && bodyLength != total - offset))
                    throw IOException("Invalid Content-Range for download")
                val validator = previous.ifRange()
                if (validator != null) {
                    val key = if (previous.etag.isEmpty()) "Last-Modified" else "ETag"
                    if (headers.values(key).any { it != validator })
                        throw IOException("Conflicting $key on resumed download")
                }
                total
            }
            else -> throw IOException("Unexpected download response: ${response.code()}")
        }
        if (expectedFileLength != null && length != expectedFileLength)
            throw IOException("Expected file length mismatch")
        return length
    }
}
