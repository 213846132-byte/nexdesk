package com.nexdesk.companion.host

import android.app.Activity
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.IBinder
import androidx.core.content.IntentCompat
import com.nexdesk.companion.ui.MainActivity
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch

class NexDeskHostService : Service() {
    companion object {
        private const val CHANNEL_ID = "nexdesk_host"
        private const val ALERT_CHANNEL_ID = "nexdesk_host_assist_alert"
        private const val NOTIF_ID = 101
        private const val ALERT_NOTIF_ID = 102
        private const val STOP = "com.nexdesk.companion.host.STOP"
        private const val ACTION_APPROVE_ASSIST = "com.nexdesk.companion.host.APPROVE_ASSIST"
        private const val ACTION_REJECT_ASSIST = "com.nexdesk.companion.host.REJECT_ASSIST"
        private const val EXTRA_REQUEST_ID = "assistRequestId"
        private const val EXTRA_REMEMBER_CONTROLLER = "rememberController"
        private const val EXTRA_OPEN_HOST_TAB = "com.nexdesk.companion.OPEN_HOST_TAB"
        private const val TOKEN = "hostRunToken"
        private const val RESULT_CODE = "resultCode"
        private const val PROJECTION_DATA = "projectionData"
        private const val SERVER_URL = "serverUrl"
        private const val OWNER_TOKEN = "ownerToken"
        private const val ALLOW_OWNED_DIRECT = "allowOwnedDirect"
        private const val DEVICE_NAME = "deviceName"

        internal fun startIntent(
            context: Context,
            runToken: String,
            resultCode: Int,
            projectionData: Intent,
            serverUrl: String,
            ownerToken: String?,
            allowOwnedDirect: Boolean,
            deviceName: String,
        ): Intent = Intent(context, NexDeskHostService::class.java)
            .putExtra(TOKEN, runToken)
            .putExtra(RESULT_CODE, resultCode)
            .putExtra(PROJECTION_DATA, projectionData)
            .putExtra(SERVER_URL, serverUrl)
            .putExtra(OWNER_TOKEN, ownerToken)
            .putExtra(ALLOW_OWNED_DIRECT, allowOwnedDirect)
            .putExtra(DEVICE_NAME, deviceName)
    }

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private var runToken: String? = null
    private var capture: ScreenCaptureManager? = null
    private var startJob: Job? = null
    private var notificationJob: Job? = null
    private var lastAlertRequestId: String? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_APPROVE_ASSIST -> {
                val requestId = intent.getStringExtra(EXTRA_REQUEST_ID).orEmpty()
                NexDeskHostManager.approvePendingIfMatching(
                    requestId,
                    intent.getBooleanExtra(EXTRA_REMEMBER_CONTROLLER, true),
                )
                cancelAssistAlert()
                lastAlertRequestId = requestId
                return START_NOT_STICKY
            }
            ACTION_REJECT_ASSIST -> {
                val requestId = intent.getStringExtra(EXTRA_REQUEST_ID).orEmpty()
                NexDeskHostManager.rejectPendingIfMatching(requestId)
                cancelAssistAlert()
                lastAlertRequestId = requestId
                return START_NOT_STICKY
            }
        }
        if (intent?.action == STOP) {
            NexDeskHostManager.stopHost(applicationContext)
            return START_NOT_STICKY
        }
        val token = intent?.getStringExtra(TOKEN)
        if (intent == null || token == null || !NexDeskHostManager.ownsRun(token)) {
            if (runToken == null) stopSelf()
            return START_NOT_STICKY
        }
        if (runToken == token) return START_NOT_STICKY

        startJob?.cancel()
        notificationJob?.cancel()
        capture?.close()
        capture = null
        runToken = token
        val resultCode = intent.getIntExtra(RESULT_CODE, Activity.RESULT_CANCELED)
        val projectionData = IntentCompat.getParcelableExtra(intent, PROJECTION_DATA, Intent::class.java)
        val serverUrl = intent.getStringExtra(SERVER_URL)
        val deviceName = intent.getStringExtra(DEVICE_NAME)
        if (resultCode != Activity.RESULT_OK || projectionData == null || serverUrl == null || deviceName == null) {
            NexDeskHostManager.failRun(token, "屏幕共享授权或被控配置无效")
            return START_NOT_STICKY
        }

        val notifications = requireNotNull(getSystemService(NotificationManager::class.java))
        notifications.createNotificationChannel(
            NotificationChannel(CHANNEL_ID, "NexDesk 被控", NotificationManager.IMPORTANCE_LOW),
        )
        notifications.createNotificationChannel(
            NotificationChannel(ALERT_CHANNEL_ID, "远程协助请求提醒", NotificationManager.IMPORTANCE_HIGH).apply {
                description = "收到远程协助请求时弹出高优先级横幅提醒"
                enableVibration(true)
            },
        )
        startJob = scope.launch {
            try {
                val notification = buildNotification("正在启动屏幕共享…")
                if (Build.VERSION.SDK_INT >= 29) {
                    startForeground(NOTIF_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)
                } else {
                    startForeground(NOTIF_ID, notification)
                }

                val manager = requireNotNull(getSystemService(MediaProjectionManager::class.java))
                val projection = requireNotNull(manager.getMediaProjection(resultCode, projectionData))
                val screen = ScreenCaptureManager(applicationContext, projection) {
                    scope.launch { NexDeskHostManager.failRun(token, "系统已停止屏幕共享") }
                }
                capture = screen
                screen.start()
                NexDeskHostManager.projectionStarted(
                    token, screen, serverUrl, intent.getStringExtra(OWNER_TOKEN),
                    intent.getBooleanExtra(ALLOW_OWNED_DIRECT, true), deviceName,
                )
                notificationJob = launch {
                    var lastText: String? = null
                    NexDeskHostManager.state.collect { state ->
                        if (!NexDeskHostManager.ownsRun(token)) return@collect
                        val text = when {
                            state.activeSessions.isNotEmpty() -> "正在协助 ${state.activeSessions.size} 个主控（${state.activeSessions.joinToString("、") { it.controllerLabel.ifBlank { it.controllerId } }}）"
                            state.pendingRequest != null -> "${state.pendingRequest.controllerLabel} 请求协助，点此查看"
                            else -> state.statusText
                        }
                        if (text != lastText) {
                            notifications.notify(NOTIF_ID, buildNotification(text))
                            lastText = text
                        }
                        val pending = state.pendingRequest
                        if (pending == null) {
                            cancelAssistAlert()
                        } else if (pending.requestId != lastAlertRequestId) {
                            notifications.notify(ALERT_NOTIF_ID, buildAssistAlert(pending))
                            lastAlertRequestId = pending.requestId
                        }
                    }
                }
            } catch (error: CancellationException) {
                throw error
            } catch (_: Exception) {
                NexDeskHostManager.failRun(token, "无法启动屏幕共享，请重新授权")
            }
        }
        return START_NOT_STICKY
    }

    private fun buildNotification(text: String): Notification {
        val stop = PendingIntent.getService(
            this, 0, Intent(this, NexDeskHostService::class.java).setAction(STOP),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        val open = packageManager.getLaunchIntentForPackage(packageName)?.let { intent ->
            PendingIntent.getActivity(this, 1, intent, PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        }
        return Notification.Builder(this, CHANNEL_ID)
            .setSmallIcon(android.R.drawable.ic_menu_view)
            .setContentTitle("NexDesk 被控")
            .setContentText(text)
            .setContentIntent(open)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .addAction(Notification.Action.Builder(null, "停止被控", stop).build())
            .build()
    }

    private fun buildAssistAlert(request: PendingAssistRequest): Notification {
        val open = PendingIntent.getActivity(
            this,
            2,
            Intent(this, MainActivity::class.java)
                .putExtra(EXTRA_OPEN_HOST_TAB, true)
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        val approve = PendingIntent.getService(
            this,
            3,
            Intent(this, NexDeskHostService::class.java)
                .setAction(ACTION_APPROVE_ASSIST)
                .putExtra(EXTRA_REQUEST_ID, request.requestId)
                .putExtra(EXTRA_REMEMBER_CONTROLLER, true),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        val reject = PendingIntent.getService(
            this,
            4,
            Intent(this, NexDeskHostService::class.java)
                .setAction(ACTION_REJECT_ASSIST)
                .putExtra(EXTRA_REQUEST_ID, request.requestId),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        return Notification.Builder(this, ALERT_CHANNEL_ID)
            .setSmallIcon(android.R.drawable.ic_menu_view)
            .setContentTitle("远程协助请求")
            .setContentText("${request.controllerLabel.ifBlank { request.controllerId }} 请求查看并操控本机")
            .setCategory(Notification.CATEGORY_CALL)
            .setOnlyAlertOnce(true)
            .setAutoCancel(false)
            .setContentIntent(open)
            .addAction(Notification.Action.Builder(null, "允许并记住", approve).build())
            .addAction(Notification.Action.Builder(null, "拒绝", reject).build())
            .build()
    }

    private fun cancelAssistAlert() {
        getSystemService(NotificationManager::class.java)?.cancel(ALERT_NOTIF_ID)
        lastAlertRequestId = null
    }

    override fun onDestroy() {
        cancelAssistAlert()
        scope.cancel()
        capture?.close()
        capture = null
        runToken?.let(NexDeskHostManager::serviceDestroyed)
        stopForeground(STOP_FOREGROUND_REMOVE)
        super.onDestroy()
    }
}
