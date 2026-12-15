package com.ketch.internal.download

import com.ketch.internal.network.DownloadService
import com.ketch.internal.utils.DownloadConst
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
        private const val VALUE_200 = 200
        private const val VALUE_299 = 299
        private const val TIME_TO_TRIGGER_PROGRESS = 1500
    }

    suspend fun download(
        headers: MutableMap<String, String> = mutableMapOf(),
        onStart: suspend (totalBytes: Long) -> Unit,
        onProgress: suspend (progressBytes: Long, totalBytes: Long, speed: Float) -> Unit
    ): Long {

        var rangeStart = 0L
        val file = File(path, fileName)
        val tempFile = FileUtil.getTempFileForFile(file)

        if (supportPauseResume && tempFile.exists()) {
            rangeStart = tempFile.length()
        }

        if (rangeStart != 0L) {
            headers[DownloadConst.RANGE_HEADER] = "bytes=$rangeStart-"
        }

        var response = downloadService.getUrl(url, headers)
        if (response.code() == DownloadConst.HTTP_RANGE_NOT_SATISFY || isRedirection(
                response.raw().request().url().toString()
            )
        ) {
            response.body()?.close()
            response.errorBody()?.close()
            FileUtil.deleteFileIfExists(path, fileName)
            headers.remove(DownloadConst.RANGE_HEADER)
            rangeStart = 0
            response = downloadService.getUrl(url, headers)
        }

        if (rangeStart > 0 && response.code() == 200) rangeStart = 0
        val responseBody = response.body()

        if (response.code() !in VALUE_200..VALUE_299 ||
            responseBody == null
        ) {
            responseBody?.close()
            response.errorBody()?.close()
            throw IOException(
                "Something went wrong, response code: ${response.code()}, responseBody null: ${responseBody == null}"
            )
        }

        val expectedLength = if (response.code() == 206) {
            val match = Regex("bytes ([0-9]+)-([0-9]+)/([0-9]+)", RegexOption.IGNORE_CASE)
                .matchEntire(response.headers()["Content-Range"].orEmpty().trim())
            val start = match?.groupValues?.get(1)?.toLongOrNull()
            val end = match?.groupValues?.get(2)?.toLongOrNull()
            val total = match?.groupValues?.get(3)?.toLongOrNull()
            val bodyLength = responseBody.contentLength()
            if (start == null || end == null || total == null ||
                start != rangeStart || end < start || end >= total ||
                end != total - 1 || (bodyLength >= 0 && bodyLength != end - start + 1)
            ) {
                responseBody.close()
                throw IOException("Invalid Content-Range for download")
            }
            total
        } else {
            if (response.code() != 200) {
                responseBody.close()
                throw IOException("Unexpected download response: ${response.code()}")
            }
            responseBody.contentLength()
        }
        var totalBytes = responseBody.contentLength()

        // pause resume not supported if we can not get content length or not supported by user
        if (totalBytes < 0 || supportPauseResume.not()) {
            totalBytes = 0
        } else {
            totalBytes += rangeStart
        }

        var progressBytes = 0L

        responseBody.byteStream().use { inputStream ->
            FileOutputStream(tempFile, rangeStart > 0).use { outputStream ->

                if (rangeStart != 0L) {
                    progressBytes = rangeStart
                }

                onStart.invoke(totalBytes)

                val buffer = ByteArray(DEFAULT_BUFFER_SIZE)
                var bytes = inputStream.read(buffer)
                var tempBytes = 0L
                var progressInvokeTime = System.currentTimeMillis()
                var speed: Float

                onProgress.invoke(0L, 0L, 0F)

                while (bytes >= 0) {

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

    private fun isRedirection(requestUrl: String): Boolean {
        return requestUrl != url
    }
}
