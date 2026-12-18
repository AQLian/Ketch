package com.ketch.internal.worker

import android.content.Context
import androidx.work.CoroutineWorker
import androidx.work.WorkerParameters
import androidx.work.workDataOf
import com.ketch.Status
import com.ketch.internal.database.DatabaseInstance
import com.ketch.internal.download.DownloadTask
import com.ketch.internal.download.ResumeInfo
import com.ketch.internal.network.RetrofitInstance
import com.ketch.internal.notification.DownloadNotificationManager
import com.ketch.internal.utils.DownloadConst
import com.ketch.internal.utils.ExceptionConst
import com.ketch.internal.utils.FileUtil
import com.ketch.internal.utils.UserAction
import com.ketch.internal.utils.WorkUtil
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.withContext
import java.net.SocketTimeoutException
import java.net.ConnectException
import java.net.UnknownHostException
import java.net.SocketException
import java.io.File

internal class DownloadWorker(
    private val context: Context,
    private val workerParameters: WorkerParameters
) :
    CoroutineWorker(context, workerParameters) {

    companion object {
        private const val MAX_PERCENT = 100
    }

    private var downloadNotificationManager: DownloadNotificationManager? = null
    private val downloadDao = DatabaseInstance.getInstance(context).downloadDao()

    override suspend fun doWork(): Result {

        val downloadRequest =
            WorkUtil.jsonToDownloadRequest(
                inputData.getString(DownloadConst.KEY_DOWNLOAD_REQUEST)
                    ?: return Result.failure(
                        workDataOf(ExceptionConst.KEY_EXCEPTION to ExceptionConst.EXCEPTION_FAILED_DESERIALIZE)
                    )
            )

        val notificationConfig =
            WorkUtil.jsonToNotificationConfig(
                inputData.getString(DownloadConst.KEY_NOTIFICATION_CONFIG) ?: ""
            )

        val id = downloadRequest.id
        val url = downloadRequest.url
        val dirPath = downloadRequest.path
        val fileName = downloadRequest.fileName
        val headers = downloadRequest.headers
        val supportPauseResume = downloadRequest.supportPauseResume // in case of false, we will not store total length info in DB

        if (notificationConfig.enabled) {
            downloadNotificationManager = DownloadNotificationManager(
                context = context,
                notificationConfig = notificationConfig,
                requestId = id,
                fileName = fileName
            )
        }

        val downloadService = RetrofitInstance.getDownloadService()
        val workUuid = workerParameters.id.toString()
        suspend fun currentEntity() = downloadDao.find(id)?.takeIf { it.uuid == workUuid }
        val initial = currentEntity() ?: return Result.failure()
        val activeAction = initial.userAction
        if (activeAction == UserAction.PAUSE.toString() || activeAction == UserAction.CANCEL.toString())
            return Result.failure()
        suspend fun writeState(status: String, total: Long? = null, downloaded: Long? = null,
                               speed: Float? = null, reason: String? = null, etag: String? = null,
                               action: String = activeAction): Boolean =
            downloadDao.updateWorkerState(id, workUuid, action, status, System.currentTimeMillis(),
                total, downloaded, speed, reason, etag) == 1
        suspend fun requireState(status: String, total: Long? = null, downloaded: Long? = null,
                                 speed: Float? = null, etag: String? = null) {
            if (!writeState(status, total, downloaded, speed, etag = etag))
                throw CancellationException("Download ownership or user action changed")
        }

        return try {
            downloadNotificationManager?.sendUpdateNotification()?.let {
                setForeground(
                    it
                )
            }

            var progressPercentage = -1

            val totalLength = DownloadTask(
                url = url,
                path = dirPath,
                fileName = fileName,
                supportPauseResume = supportPauseResume,
                downloadService = downloadService,
                expectedFileLength = downloadRequest.expectedLength,
                expectedMd5 = downloadRequest.expectedMd5,
                expectedSha256 = downloadRequest.expectedSha256
            ).download(
                headers = headers,
                previous = ResumeInfo(initial.eTag, initial.remoteLastModified,
                    initial.responseDate, initial.totalBytes),
                beforeWrite = {
                    if (currentEntity()?.userAction != activeAction)
                        throw CancellationException("Download ownership or user action changed")
                },
                onResponse = { info, offset ->
                    if (downloadDao.startResponse(id, workUuid, activeAction, Status.STARTED.toString(),
                            System.currentTimeMillis(), info.total, offset, info.etag,
                            info.lastModified, info.date) != 1)
                        throw CancellationException("Download ownership or user action changed")
                },
                onStart = { _ ->

                    setProgress(
                        workDataOf(
                            DownloadConst.KEY_STATE to DownloadConst.STARTED
                        )
                    )
                },
                onProgress = { downloadedBytes, length, speed ->

                    val progress = if (length != 0L) {
                        ((downloadedBytes * 100) / length).toInt()
                    } else {
                        0
                    }

                    if (progressPercentage != progress) {

                        progressPercentage = progress

                        requireState(Status.PROGRESS.toString(), downloaded = downloadedBytes, speed = speed)

                    }

                    setProgress(
                        workDataOf(
                            DownloadConst.KEY_STATE to DownloadConst.PROGRESS,
                            DownloadConst.KEY_PROGRESS to progress
                        )
                    )
                    downloadNotificationManager?.sendUpdateNotification(
                        progress = progress,
                        speedInBPerMs = speed,
                        length = length,
                        update = true
                    )?.let {
                        setForeground(
                            it
                        )
                    }
                }
            )

            val total = if (totalLength > 0) totalLength else File(dirPath, fileName).length()

            if (!writeState(Status.SUCCESS.toString(), total = total, downloaded = total, speed = 0f, reason = "")) return Result.failure()

            downloadNotificationManager?.sendDownloadSuccessNotification(
                totalLength = total
            )
            Result.success()
        } catch (e: CancellationException) {
            withContext(NonCancellable) {
                val entity = currentEntity()
                when (entity?.userAction) {
                    UserAction.PAUSE.toString() -> {
                        if (!writeState(Status.PAUSED.toString(), action = entity.userAction)) return@withContext
                        val progress = if (entity.totalBytes > 0)
                            ((entity.downloadedBytes.toDouble() / entity.totalBytes) * MAX_PERCENT).toInt().coerceIn(0, MAX_PERCENT)
                        else 0
                        downloadNotificationManager?.sendDownloadPausedNotification(currentProgress = progress)
                    }
                    UserAction.CANCEL.toString() -> {
                        if (!writeState(Status.CANCELLED.toString(), action = entity.userAction)) return@withContext
                        FileUtil.deleteFileIfExists(dirPath, fileName)
                        downloadNotificationManager?.sendDownloadCancelledNotification()
                    }
                    else -> {
                        // WorkManager stopped the worker; preserve the partial file.
                        if (entity != null) writeState(Status.QUEUED.toString(), action = entity.userAction)
                    }
                }
            }
            throw e
        } catch (e: Exception) {
            val entity = currentEntity() ?: return Result.failure()
            val transient = e is SocketTimeoutException || e is ConnectException ||
                e is UnknownHostException || e is SocketException
            if (transient && runAttemptCount < 3 &&
                entity.userAction != UserAction.CANCEL.toString() &&
                entity.userAction != UserAction.PAUSE.toString()) {
                if (!writeState(Status.QUEUED.toString(), reason = e.message ?: "")) return Result.failure()
                return Result.retry()
            }
            if (!writeState(Status.FAILED.toString(), reason = e.message ?: "")) return Result.failure()
            val progress = if (entity.totalBytes > 0)
                ((entity.downloadedBytes.toDouble() / entity.totalBytes) * MAX_PERCENT).toInt().coerceIn(0, MAX_PERCENT)
            else 0
            downloadNotificationManager?.sendDownloadFailedNotification(currentProgress = progress)
            Result.failure(workDataOf(ExceptionConst.KEY_EXCEPTION to e.message))
        }
    }
}
