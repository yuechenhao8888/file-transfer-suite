package com.tttlab.filetransfer

import com.tttlab.filetransfer.core.platform.AndroidWifiNetworkProvider
import com.tttlab.filetransfer.core.platform.WifiSnapshot
import com.tttlab.filetransfer.core.storage.AppSettings
import com.tttlab.filetransfer.core.storage.ServerSettings
import com.tttlab.filetransfer.core.storage.TrustedWifi
import com.tttlab.filetransfer.core.transport.ReceivedTextEvent
import com.tttlab.filetransfer.core.transport.TransferItemInfo
import com.tttlab.filetransfer.core.transport.TransferItemStatus
import com.tttlab.filetransfer.core.transport.TransferMode
import com.tttlab.filetransfer.core.transport.lan.LanDiscoveryService
import com.tttlab.filetransfer.ui.BackgroundDisconnectCoordinator
import com.tttlab.filetransfer.ui.BackgroundLifecyclePolicy
import com.tttlab.filetransfer.ui.RuntimePermissionPolicy
import com.tttlab.filetransfer.ui.TextDraftPolicy
import com.tttlab.filetransfer.ui.TransferQueueReducer
import com.tttlab.filetransfer.ui.UiFileItem
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.InetAddress
import java.util.concurrent.atomic.AtomicInteger

class UiStateAndLifecycleTest {
    @Test
    fun pendingSourcesRestoredOnFailureAndClearedOnSuccess() {
        val initial = listOf(
            UiFileItem("u1", "a.bin", 10L, TransferItemStatus.Pending, "content://doc/1", isPendingSource = true),
            UiFileItem("u2", "b.bin", 20L, TransferItemStatus.Pending, "content://doc/2", isPendingSource = true)
        )
        val started = listOf(
            TransferItemInfo("a.bin", "a.bin", "file", 10L),
            TransferItemInfo("b.bin", "b.bin", "file", 20L)
        )

        val (activeList, savedBatch) = TransferQueueReducer.onSendStarted(initial, "tx1", started)
        assertEquals(2, savedBatch.size)
        assertTrue(activeList.all { !it.isPendingSource && it.status == TransferItemStatus.Active })

        val afterFail = TransferQueueReducer.onSendCompleted(activeList, "tx1", false, savedBatch)
        assertEquals(2, afterFail.size)
        assertTrue(afterFail.all { it.isPendingSource && it.status == TransferItemStatus.Pending })
        assertEquals(listOf("content://doc/1", "content://doc/2"), afterFail.map { it.sourceUriString })

        val (retryActive, retryBatch) = TransferQueueReducer.onSendStarted(afterFail, "tx2", started)
        val afterOk = TransferQueueReducer.onSendCompleted(retryActive, "tx2", true, retryBatch)
        assertEquals(2, afterOk.size)
        assertTrue(afterOk.all { !it.isPendingSource && it.status == TransferItemStatus.Completed })
    }

    @Test
    fun pendingQueueExceedingFortyNotTruncatedAndNewFilesDuringPlanningKept() {
        val history = (1..45).map { idx ->
            UiFileItem("hist-$idx", "old-$idx.bin", 10L, TransferItemStatus.Completed)
        }
        val pending = (1..48).map { idx ->
            UiFileItem("p-$idx", "new-$idx.bin", 10L, TransferItemStatus.Pending, "content://doc/$idx", isPendingSource = true)
        }
        val merged = TransferQueueReducer.mergePreservingPendingAndActive(pending, history)
        assertEquals(48, merged.count { it.isPendingSource })
        assertEquals(40, merged.count { !it.isPendingSource })

        val lockedIds = setOf("p-1", "p-2")
        val addedDuringPlan = UiFileItem("p-new", "during-plan.bin", 5L, TransferItemStatus.Pending, "content://doc/new", isPendingSource = true)
        val started = listOf(
            TransferItemInfo("new-1.bin", "new-1.bin", "file", 10L),
            TransferItemInfo("new-2.bin", "new-2.bin", "file", 10L)
        )
        val (afterStart, savedBatch) = TransferQueueReducer.onSendStarted(
            listOf(addedDuringPlan) + pending.take(2) + history,
            "tx-lock",
            started,
            lockedIds
        )
        assertEquals(setOf("p-1", "p-2"), savedBatch.map { it.id }.toSet())
        assertTrue(afterStart.any { it.id == "p-new" && it.isPendingSource })
        assertEquals(2, afterStart.count { it.id.startsWith("tx-lock:") && it.status == TransferItemStatus.Active })

        val afterOk = TransferQueueReducer.onSendCompleted(afterStart, "tx-lock", true, savedBatch)
        assertTrue(afterOk.any { it.id == "p-new" && it.isPendingSource })
        assertFalse(afterOk.any { it.id == "p-1" || it.id == "p-2" })
        assertEquals(2, afterOk.count { it.id.startsWith("tx-lock:") && it.status == TransferItemStatus.Completed })
    }

    @Test
    fun textDraftNotClearedWhenUserEditedDuringSend() {
        assertEquals("", TextDraftPolicy.afterSendSucceeded("hello", "hello"))
        assertEquals("hello world", TextDraftPolicy.afterSendSucceeded("hello world", "hello"))
        assertEquals("new draft", TextDraftPolicy.afterSendSucceeded("new draft", "old draft"))
    }

    @Test
    fun localNetworkPermissionPolicyForApi36AndApi37() {
        assertTrue(RuntimePermissionPolicy.localNetworkPermissions(36).isEmpty())
        assertEquals(listOf(RuntimePermissionPolicy.ACCESS_LOCAL_NETWORK), RuntimePermissionPolicy.localNetworkPermissions(37))
        assertTrue(RuntimePermissionPolicy.hasLocalNetworkPermission(36) { false })
        assertFalse(RuntimePermissionPolicy.hasLocalNetworkPermission(37) { false })
        assertTrue(RuntimePermissionPolicy.hasLocalNetworkPermission(37) { it == RuntimePermissionPolicy.ACCESS_LOCAL_NETWORK })
        assertTrue(RuntimePermissionPolicy.allRuntimePermissions(37).contains(RuntimePermissionPolicy.ACCESS_LOCAL_NETWORK))
        assertFalse(RuntimePermissionPolicy.allRuntimePermissions(36).contains(RuntimePermissionPolicy.ACCESS_LOCAL_NETWORK))

        val wifi = WifiSnapshot("wifi|aa|gw|24", "Home", "aa", "gw")
        val settings = AppSettings(
            inboxTreeUri = "content://tree/inbox",
            server = ServerSettings("https://example.invalid", "pin", "dev", "cert", "sig", "root"),
            trustedNetworks = listOf(TrustedWifi("wifi|aa|gw|24", "Home"))
        )
        val granted36 = RuntimePermissionPolicy.hasLocalNetworkPermission(36) { false }
        val denied37 = RuntimePermissionPolicy.hasLocalNetworkPermission(37) { false }
        val granted37 = RuntimePermissionPolicy.hasLocalNetworkPermission(37) { it == RuntimePermissionPolicy.ACCESS_LOCAL_NETWORK }

        assertTrue(BackgroundLifecyclePolicy.isModeReady(TransferMode.TrustedLan, settings, wifi, false, granted36, false))
        assertFalse(BackgroundLifecyclePolicy.isModeReady(TransferMode.TrustedLan, settings, wifi, true, denied37, true))
        assertTrue(BackgroundLifecyclePolicy.isModeReady(TransferMode.TrustedLan, settings, wifi, false, granted37, false))
    }

    @Test
    fun receivedTextEventsHaveUniqueIdsForDuplicateContentAndTimestamp() {
        val ts = 1_700_000_000_000L
        val first = ReceivedTextEvent("same text", ts, "Peer")
        val second = ReceivedTextEvent("same text", ts, "Peer")
        assertNotEquals(first.id, second.id)
    }

    @Test
    fun backgroundDisconnectPickerExemptionAndAutoReconnectPolicy() {
        assertFalse(BackgroundLifecyclePolicy.shouldScheduleDisconnect(null, false))
        assertFalse(BackgroundLifecyclePolicy.shouldScheduleDisconnect(TransferMode.TrustedLan, true))
        assertTrue(BackgroundLifecyclePolicy.shouldScheduleDisconnect(TransferMode.TrustedLan, false))
        assertTrue(BackgroundLifecyclePolicy.shouldScheduleDisconnectAfterPickerCleared(TransferMode.TrustedLan, false))
        assertFalse(BackgroundLifecyclePolicy.shouldScheduleDisconnectAfterPickerCleared(TransferMode.TrustedLan, true))
        assertFalse(BackgroundLifecyclePolicy.shouldScheduleDisconnectAfterPickerCleared(null, false))

        assertTrue(BackgroundLifecyclePolicy.shouldAutoReconnect(TransferMode.Server, true, true))
        assertFalse(BackgroundLifecyclePolicy.shouldAutoReconnect(TransferMode.Server, false, true))
        assertFalse(BackgroundLifecyclePolicy.shouldAutoReconnect(TransferMode.Server, true, false))
        assertFalse(BackgroundLifecyclePolicy.shouldAutoReconnect(null, true, true))

        val wifi = WifiSnapshot("wifi|aa|gw|24", "Home", "aa", "gw")
        val settings = AppSettings(
            inboxTreeUri = "content://tree/inbox",
            server = ServerSettings("https://example.invalid", "pin", "dev", "cert", "sig", "root"),
            trustedNetworks = listOf(TrustedWifi("wifi|aa|gw|24", "Home"))
        )
        assertTrue(BackgroundLifecyclePolicy.isModeReady(TransferMode.Server, settings, wifi, false, false, false))
        assertTrue(BackgroundLifecyclePolicy.isModeReady(TransferMode.TrustedLan, settings, wifi, false, true, false))
        assertFalse(BackgroundLifecyclePolicy.isModeReady(TransferMode.TrustedLan, settings, null, false, true, false))
        assertTrue(BackgroundLifecyclePolicy.isModeReady(TransferMode.WifiDirect, settings, null, true, false, true))
        assertFalse(BackgroundLifecyclePolicy.isModeReady(TransferMode.WifiDirect, settings, null, false, true, true))
    }

    @Test
    fun backgroundMidStopForegroundResumeTriggersReconnectAndConvergesActiveItems(): Unit = runBlocking {
        val coordinator = BackgroundDisconnectCoordinator()
        val stopStarted = CompletableDeferred<Unit>()
        val allowStopFinish = CompletableDeferred<Unit>()
        val reconnectCount = AtomicInteger(0)
        var resumedAfterStop = false

        coordinator.onBackgrounded()
        val disconnectJob = async {
            coordinator.disconnectForBackground(
                hasActiveMode = { true },
                stopAndConverge = {
                    stopStarted.complete(Unit)
                    allowStopFinish.await()
                },
                isModeReady = { true },
                onReconnect = {
                    reconnectCount.incrementAndGet()
                }
            )
        }

        withTimeout(3_000) { stopStarted.await() }
        val resumeJob = async {
            coordinator.onForegroundResumed(
                hasActiveMode = { true },
                isModeReady = { true },
                onReconnect = {
                    resumedAfterStop = true
                    reconnectCount.incrementAndGet()
                }
            )
        }
        allowStopFinish.complete(Unit)
        withTimeout(3_000) {
            disconnectJob.await()
            resumeJob.await()
        }
        assertEquals(1, reconnectCount.get())
        assertFalse(coordinator.disconnectedByBackground)
        assertFalse(resumedAfterStop)

        val pendingItem = UiFileItem("s1", "send.bin", 10L, TransferItemStatus.Pending, "content://doc/send", isPendingSource = true)
        val items = listOf(
            UiFileItem("tx-send:send.bin", "send.bin", 10L, TransferItemStatus.Active),
            UiFileItem("tx-recv:recv.bin", "recv.bin", 20L, TransferItemStatus.Active),
            UiFileItem("tx-done:done.bin", "done.bin", 30L, TransferItemStatus.Completed)
        )
        val converged = TransferQueueReducer.onBackgroundInterrupted(items, mapOf("tx-send" to listOf(pendingItem)))
        assertFalse(converged.any { it.status == TransferItemStatus.Active })
        assertTrue(converged.any { it.isPendingSource && it.sourceUriString == "content://doc/send" && it.status == TransferItemStatus.Pending })
        assertTrue(converged.any { it.id == "tx-recv:recv.bin" && it.status == TransferItemStatus.Failed })
        assertTrue(converged.any { it.id == "tx-done:done.bin" && it.status == TransferItemStatus.Completed })
    }

    @Test
    fun broadcastTargetsIncludeSubnetAndDeduplicate() {
        val subnet = InetAddress.getByName("192.168.10.255")
        val global = InetAddress.getByName("255.255.255.255")
        val loopback = InetAddress.getByName("127.0.0.1")
        val targets = LanDiscoveryService.buildBroadcastTargets(
            "239.255.77.77",
            listOf(subnet, subnet, global, loopback)
        ).mapNotNull { it.hostAddress }

        assertEquals(listOf("239.255.77.77", "255.255.255.255", "192.168.10.255"), targets)
    }

    @Test
    fun wifiSnapshotPrefersSanitizedSsidOverGatewayFallback() {
        val withBoth = AndroidWifiNetworkProvider.buildWifiSnapshot(
            gateway = "192.168.1.1",
            prefix = 24,
            dns = "192.168.1.1",
            ssid = "\"Office-5G\"",
            bssid = "AA:BB:CC:DD:EE:FF"
        )
        assertEquals("Office-5G", withBoth.displayName)
        assertEquals("Office-5G", withBoth.ssid)
        assertTrue(withBoth.hasSsid)
        assertEquals("wifi|aa:bb:cc:dd:ee:ff|192.168.1.1|24", withBoth.key)

        val ssidOnly = AndroidWifiNetworkProvider.buildWifiSnapshot(
            gateway = "192.168.1.1",
            prefix = 24,
            dns = "192.168.1.1",
            ssid = "\"HomeWiFi\"",
            bssid = "02:00:00:00:00:00"
        )
        assertEquals("HomeWiFi", ssidOnly.displayName)
        assertTrue(ssidOnly.hasSsid)
        assertEquals("route|192.168.1.1|24|192.168.1.1", ssidOnly.key)

        val unknownFallback = AndroidWifiNetworkProvider.buildWifiSnapshot(
            gateway = "192.168.1.1",
            prefix = 24,
            dns = "192.168.1.1",
            ssid = "<unknown ssid>",
            bssid = "02:00:00:00:00:00"
        )
        assertEquals("Wi-Fi · 192.168.1.1", unknownFallback.displayName)
        assertFalse(unknownFallback.hasSsid)
    }
}
