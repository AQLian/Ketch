package com.ketch.unity

import android.content.Context
import androidx.annotation.Keep
import com.ketch.Ketch
import com.ketch.Status
import com.ketch.DownloadModel
import com.ketch.DownloadConfig
import com.ketch.NotificationConfig
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.collect
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicLong
import org.json.JSONObject
import org.json.JSONArray

/** JNI facade. Callbacks run on a background thread; Unity must marshal to its main thread. */
@Keep
object UnityKetchBridge {
    @Keep
    interface Callback {
        fun onSuccess(json: String)
        fun onError(message: String)
    }

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    @Volatile private var instance: Ketch? = null
    private fun api(): Ketch = checkNotNull(instance) { "Initialize Ketch first" }

    @JvmStatic @Synchronized
    fun initialize(context: Context, configJson: String) {
        if (instance != null) return
        val c = JSONObject(configJson)
        val defaults = DownloadConfig()
        val n = NotificationConfig(smallIcon = android.R.drawable.stat_sys_download)
        instance = Ketch.builder()
            .setDownloadConfig(DownloadConfig(
                c.optLong("connectTimeoutMs", defaults.connectTimeOutInMs),
                c.optLong("readTimeoutMs", defaults.readTimeOutInMs)))
            .setNotificationConfig(NotificationConfig(
                enabled = c.optBoolean("notifications", true),
                channelName = c.optString("channelName", n.channelName),
                channelDescription = c.optString("channelDescription", n.channelDescription),
                importance = c.optInt("importance", n.importance),
                showSpeed = c.optBoolean("showSpeed", true),
                showSize = c.optBoolean("showSize", true),
                showTime = c.optBoolean("showTime", true),
                smallIcon = c.optInt("smallIcon", n.smallIcon)))
            .enableLogs(c.optBoolean("logs", false))
            .build(context.applicationContext)
    }

    private fun headers(o: JSONObject): HashMap<String, String> {
        val h = o.optJSONObject("headers") ?: JSONObject()
        return hashMapOf<String, String>().apply {
            h.keys().forEach { put(it, h.getString(it)) }
        }
    }

    private fun model(m: DownloadModel): JSONObject = JSONObject().apply {
        put("id", m.id); put("url", m.url); put("path", m.path)
        put("fileName", m.fileName); put("tag", m.tag); put("status", m.status.name)
        put("total", m.total); put("progress", m.progress)
        put("speedInBytePerMs", m.speedInBytePerMs.toDouble())
        put("timeQueued", m.timeQueued); put("lastModified", m.lastModified)
        put("eTag", m.eTag); put("metaData", m.metaData); put("failureReason", m.failureReason)
        put("headers", JSONObject(m.headers))
    }

    private fun models(items: List<DownloadModel?>): String =
        JSONObject().put("items", JSONArray().apply {
            items.forEach { put(it?.let(::model) ?: JSONObject.NULL) }
        }).toString()

    private fun launch(callback: Callback, block: suspend () -> String) {
        scope.launch {
            val result = try { block() } catch (e: CancellationException) { throw e }
            catch (e: Exception) { callback.onError(e.message ?: e.javaClass.simpleName); return@launch }
            callback.onSuccess(result)
        }
    }

    @JvmStatic fun download(requestJson: String, callback: Callback) = launch(callback) {
        val r = JSONObject(requestJson)
        val url = r.getString("url")
        val id = api().downloadSync(
            url = url, path = r.getString("path"),
            fileName = r.getString("fileName"),
            tag = r.optString("tag"), metaData = r.optString("metaData"),
            headers = headers(r), supportPauseResume = r.optBoolean("supportPauseResume", true),
            expectedLength = if (r.isNull("expectedLength")) null else r.getLong("expectedLength"),
            expectedMd5 = if (r.isNull("expectedMd5")) null else r.getString("expectedMd5"),
            expectedSha256 = if (r.isNull("expectedSha256")) null else r.getString("expectedSha256"))
        JSONObject().put("id", id).toString()
    }

    @JvmStatic fun pause(id: Int) = api().pause(id)
    @JvmStatic fun resume(id: Int) = api().resume(id)
    @JvmStatic fun cancel(id: Int) = api().cancel(id)
    @JvmStatic fun retry(id: Int) = api().retry(id)
    @JvmStatic fun pauseTag(tag: String) = api().pause(tag)
    @JvmStatic fun resumeTag(tag: String) = api().resume(tag)
    @JvmStatic fun cancelTag(tag: String) = api().cancel(tag)
    @JvmStatic fun retryTag(tag: String) = api().retry(tag)
    @JvmStatic fun pauseAll() = api().pauseAll()
    @JvmStatic fun resumeAll() = api().resumeAll()
    @JvmStatic fun cancelAll() = api().cancelAll()
    @JvmStatic fun retryAll() = api().retryAll()
    @JvmStatic fun clear(id: Int, deleteFile: Boolean) = api().clearDb(id, deleteFile)
    @JvmStatic fun clearTag(tag: String, deleteFile: Boolean) = api().clearDb(tag, deleteFile)
    @JvmStatic fun clearBefore(time: Long, deleteFile: Boolean) = api().clearDb(time, deleteFile)
    @JvmStatic fun clearAll(deleteFile: Boolean) = api().clearAllDb(deleteFile)

    @JvmStatic fun queryAll(callback: Callback) = launch(callback) { models(api().getAllDownloads()) }
    @JvmStatic fun queryId(id: Int, callback: Callback) = launch(callback) {
        api().getDownloadModelById(id)?.let(::model)?.toString() ?: "null"
    }
    @JvmStatic fun queryTag(tag: String, callback: Callback) = launch(callback) { models(api().getDownloadModelByTag(tag)) }
    @JvmStatic fun queryStatus(status: String, callback: Callback) = launch(callback) { models(api().getDownloadModelByStatus(Status.valueOf(status))) }
    @JvmStatic fun queryIds(ids: IntArray, callback: Callback) = launch(callback) { models(api().getDownloadModelByIds(ids.toList())) }
    @JvmStatic fun queryTags(tags: Array<String>, callback: Callback) = launch(callback) { models(api().getDownloadModelByTags(tags.toList())) }
    @JvmStatic fun queryStatuses(statuses: Array<String>, callback: Callback) = launch(callback) { models(api().getDownloadModelByStatuses(statuses.map { Status.valueOf(it) })) }
    @JvmStatic fun contentLength(url: String, headersJson: String, callback: Callback) = launch(callback) {
        JSONObject().put("length", api().getContentLength(url, headers(JSONObject().put("headers", JSONObject(headersJson))))).toString()
    }
    @JvmStatic fun contentValid(url: String, etag: String, headersJson: String, callback: Callback) = launch(callback) {
        JSONObject().put("valid", api().isContentValid(url, headers(JSONObject().put("headers", JSONObject(headersJson))), etag)).toString()
    }

    private val nextSubscription = AtomicLong()
    private val subscriptions = ConcurrentHashMap<Long, Job>()

    @JvmStatic fun subscribeAll(callback: Callback): Long {
        val source = api()
        val token = nextSubscription.incrementAndGet()
        val job = scope.launch(start = CoroutineStart.LAZY) {
            try {
                source.observeDownloads().collect { callback.onSuccess(models(it)) }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                callback.onError(e.message ?: e.javaClass.simpleName)
            } finally {
                subscriptions.remove(token)
            }
        }
        subscriptions[token] = job
        job.start()
        return token
    }

    @JvmStatic fun unsubscribe(token: Long) {
        subscriptions.remove(token)?.cancel()
    }
}
