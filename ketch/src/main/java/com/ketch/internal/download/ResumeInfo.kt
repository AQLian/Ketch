package com.ketch.internal.download

import okhttp3.Headers
import java.text.SimpleDateFormat
import java.util.Locale
import java.util.TimeZone

internal data class ResumeInfo(
    val etag: String = "",
    val lastModified: String? = null,
    val date: String? = null,
    val total: Long = 0
) {
    fun ifRange(): String? {
        if (etag.isNotEmpty()) return etag.takeIf { strongTag.matches(it) }
        // Conservative clock-skew allowance. Accept only canonical HTTP dates.
        val modified = httpTime(lastModified) ?: return null
        val sent = httpTime(date) ?: return null
        return lastModified.takeIf { sent - modified >= 60_000L }
    }

    fun fromResponse(headers: Headers, length: Long, partial: Boolean): ResumeInfo {
        val tag = headers["ETag"].orEmpty()
        val modified = headers["Last-Modified"]
        // A 206 may omit representation headers. Never advance Date on its own.
        if (partial && ifRange() != null) return copy(total = length)
        return ResumeInfo(tag, modified, headers["Date"], length)
    }

    private fun httpTime(value: String?): Long? {
        if (value == null || value.length != 29) return null
        val format = SimpleDateFormat("EEE, dd MMM yyyy HH:mm:ss 'GMT'", Locale.US)
        format.timeZone = TimeZone.getTimeZone("GMT")
        format.isLenient = false
        val parsed = try { format.parse(value) } catch (_: java.text.ParseException) { null }
        return parsed?.takeIf { format.format(it) == value }?.time
    }

    companion object {
        private val strongTag = Regex("\"[!#-~\\x80-\\xFF]*\"")
    }
}
