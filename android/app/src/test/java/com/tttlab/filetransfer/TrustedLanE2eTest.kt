package com.tttlab.filetransfer

import com.tttlab.filetransfer.core.identity.Base64Url
import com.tttlab.filetransfer.core.platform.WifiNetworkProvider
import com.tttlab.filetransfer.core.platform.WifiSnapshot
import com.tttlab.filetransfer.core.storage.AppSettings
import com.tttlab.filetransfer.core.storage.FileInboxExporter
import com.tttlab.filetransfer.core.storage.InMemorySettingsRepository
import com.tttlab.filetransfer.core.storage.InboxExporter
import com.tttlab.filetransfer.core.storage.ManifestEntry
import com.tttlab.filetransfer.core.storage.SourcePlanner
import com.tttlab.filetransfer.core.storage.TransferManifest
import com.tttlab.filetransfer.core.storage.TransferPlan
import com.tttlab.filetransfer.core.storage.TrustedWifi
import com.tttlab.filetransfer.core.transport.ConnectionState
import com.tttlab.filetransfer.core.transport.FinalizedItem
import com.tttlab.filetransfer.core.transport.TransportEvent
import com.tttlab.filetransfer.core.transport.TransportException
import com.tttlab.filetransfer.core.transport.lan.AuthChallenge
import com.tttlab.filetransfer.core.transport.lan.AuthHello
import com.tttlab.filetransfer.core.transport.lan.LanFrameType
import com.tttlab.filetransfer.core.transport.lan.LanMulticastBinder
import com.tttlab.filetransfer.core.transport.lan.LanProtocol
import com.tttlab.filetransfer.core.transport.lan.OpenedDiscoverySocket
import com.tttlab.filetransfer.core.transport.lan.TrustedLanOptions
import com.tttlab.filetransfer.core.transport.lan.TrustedLanTransport
import kotlinx.coroutines.async
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.File
import java.io.IOException
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.nio.file.Files
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger

class TrustedLanE2eTest {
    private fun pickFreePort(): Int = DatagramSocket(0, InetAddress.getLoopbackAddress()).use { it.localPort }

    @Test
    fun firstPairConfirmAutoReconnectTextAndLargeFileWithRename(): Unit = runBlocking {
        val tempRoot = Files.createTempDirectory("ft-lan-e2e-").toFile()
        val inboxA = File(tempRoot, "inboxA").apply { mkdirs() }
        val inboxB = File(tempRoot, "inboxB").apply { mkdirs() }
        val stageA = File(tempRoot, "stageA").apply { mkdirs() }
        val stageB = File(tempRoot, "stageB").apply { mkdirs() }
        val srcDir = File(tempRoot, "src").apply { mkdirs() }

        val portA = pickFreePort()
        val portB = pickFreePort()
        val keyA = TestIdentityKeyProvider().also { it.ensureKey("a") }
        val keyB = TestIdentityKeyProvider().also { it.ensureKey("b") }
        val settingsA = InMemorySettingsRepository(AppSettings(deviceName = "Device-A", identityKeyAlias = "a"))
        val settingsB = InMemorySettingsRepository(AppSettings(deviceName = "Device-B", identityKeyAlias = "b"))

        val lanA = TrustedLanTransport(
            settingsA, keyA, null, stageA, { FileInboxExporter(inboxA) }, null,
            TrustedLanOptions(portA, bindLoopbackOnly = true, skipWifiTrustCheck = true, useLoopbackDiscovery = true, loopbackDiscoveryPorts = listOf(portB))
        )
        val lanB = TrustedLanTransport(
            settingsB, keyB, null, stageB, { FileInboxExporter(inboxB) }, null,
            TrustedLanOptions(portB, bindLoopbackOnly = true, skipWifiTrustCheck = true, useLoopbackDiscovery = true, loopbackDiscoveryPorts = listOf(portA))
        )

        try {
            lanA.start()
            lanB.start()

            val confirmA = async { withTimeout(10_000) { lanA.state.first { it.pendingPairConfirmation != null }.pendingPairConfirmation!! } }
            val confirmB = async { withTimeout(10_000) { lanB.state.first { it.pendingPairConfirmation != null }.pendingPairConfirmation!! } }
            val reqA = confirmA.await()
            val reqB = confirmB.await()
            assertEquals(reqA.confirmationCode, reqB.confirmationCode)

            lanA.respondToPairConfirmation(reqA.requestId, true)
            lanB.respondToPairConfirmation(reqB.requestId, true)

            withTimeout(10_000) { lanA.state.first { it.connectionState == ConnectionState.Connected } }
            withTimeout(10_000) { lanB.state.first { it.connectionState == ConnectionState.Connected } }
            assertEquals(1, settingsA.load().trustedLanPeers.size)
            assertEquals(1, settingsB.load().trustedLanPeers.size)

            val textChannel = kotlinx.coroutines.channels.Channel<String>(kotlinx.coroutines.channels.Channel.UNLIMITED)
            val recvDoneChannel = kotlinx.coroutines.channels.Channel<com.tttlab.filetransfer.core.transport.TransferCompletedEvent>(kotlinx.coroutines.channels.Channel.UNLIMITED)
            val eventCollector = async(kotlinx.coroutines.Dispatchers.Default) {
                lanB.events.collect { ev ->
                    when (ev) {
                        is TransportEvent.TextReceived -> textChannel.trySend(ev.event.text)
                        is TransportEvent.TransferCompleted -> {
                            if (ev.event.direction.name == "Receive") recvDoneChannel.trySend(ev.event)
                        }
                        else -> Unit
                    }
                }
            }
            kotlinx.coroutines.delay(50)

            val multilineText = buildString {
                repeat(4000) { append("Line $it: 中文🙂\r\nSecond\n") }
            }
            assertTrue(multilineText.toByteArray(Charsets.UTF_8).size > 80_000)
            lanA.sendText(multilineText)
            assertEquals(multilineText, withTimeout(10_000) { textChannel.receive() })

            val nineMib = File(srcDir, "large.bin")
            val payload = ByteArray(9 * 1024 * 1024) { (it * 31 + 7).toByte() }
            nineMib.writeBytes(payload)
            val plan = SourcePlanner.buildFilesFromLocal(listOf(nineMib))

            lanA.sendFiles(plan)
            val done1 = withTimeout(20_000) { recvDoneChannel.receive() }
            assertTrue(done1.succeeded)
            val firstFile = File(inboxB, "large.bin")
            assertTrue(firstFile.isFile)
            assertArrayEquals(payload, firstFile.readBytes())

            lanA.sendFiles(plan)
            val done2 = withTimeout(20_000) { recvDoneChannel.receive() }
            assertTrue(done2.succeeded)
            val renamedFile = File(inboxB, "large (1).bin")
            assertTrue(renamedFile.isFile)
            assertArrayEquals(payload, renamedFile.readBytes())
            eventCollector.cancel()

            val oversizedProbe = runCatching {
                LanProtocol.connect("127.0.0.1", lanB.currentListenPort).use { sock ->
                    val out = DataOutputStream(sock.getOutputStream())
                    val inp = DataInputStream(sock.getInputStream())
                    out.writeByte(LanFrameType.AuthHello.code.toInt())
                    out.writeInt(LanProtocol.MAX_FRAME_LENGTH + 1)
                    out.flush()
                    LanProtocol.readFrame(inp)
                }
            }
            assertTrue(oversizedProbe.isFailure)

            lanA.stop()
            lanB.stop()
            lanA.start()
            lanB.start()
            withTimeout(10_000) { lanA.state.first { it.connectionState == ConnectionState.Connected } }
            withTimeout(10_000) { lanB.state.first { it.connectionState == ConnectionState.Connected } }
        } finally {
            lanA.stop()
            lanB.stop()
            lanA.shutdown()
            lanB.shutdown()
            tempRoot.deleteRecursively()
        }
    }

    @Test
    fun rejectsForgedSignatureAndOversizedFrameHeader(): Unit = runBlocking {
        val tempRoot = Files.createTempDirectory("ft-lan-sec-").toFile()
        val keyA = TestIdentityKeyProvider().also { it.ensureKey("a") }
        val keyAttacker = TestIdentityKeyProvider().also { it.ensureKey("x") }
        val settingsA = InMemorySettingsRepository(AppSettings(deviceName = "Victim", identityKeyAlias = "a"))
        val lanA = TrustedLanTransport(
            settingsA, keyA, null, File(tempRoot, "stage"), { FileInboxExporter(File(tempRoot, "inbox")) }, null,
            TrustedLanOptions(pickFreePort(), bindLoopbackOnly = true, skipWifiTrustCheck = true, useLoopbackDiscovery = true)
        )
        try {
            lanA.start()
            val fakePub = keyAttacker.exportPublicKey("x")
            val wrongId = "00".repeat(16)
            LanProtocol.connect("127.0.0.1", lanA.currentListenPort).use { sock ->
                val out = DataOutputStream(sock.getOutputStream())
                val inp = DataInputStream(sock.getInputStream())
                LanProtocol.writeJson(
                    out,
                    LanFrameType.AuthHello,
                    AuthHello(2, "android", wrongId, "Fake", "1122334455667788", 40000, Base64Url.encode(fakePub), Base64Url.encode(ByteArray(32)))
                )
                val frame = LanProtocol.readFrame(inp)
                assertEquals(LanFrameType.AuthChallenge, frame.type)
                val reply = LanProtocol.decode(frame.payload, AuthChallenge::class.java)
                assertTrue(!reply.accepted)
                assertEquals("INVALID_KEY", reply.reason)
            }

            try {
                val big = java.io.ByteArrayOutputStream()
                val dos = DataOutputStream(big)
                dos.writeByte(LanFrameType.Chunk.code.toInt())
                dos.writeInt(LanProtocol.MAX_FRAME_LENGTH + 1024)
                LanProtocol.readFrame(DataInputStream(java.io.ByteArrayInputStream(big.toByteArray())))
                fail("Expected frame size rejection")
            } catch (_: TransportException) {
            }
        } finally {
            lanA.stop()
            lanA.shutdown()
            tempRoot.deleteRecursively()
        }
    }

    @Test
    fun startRollbackAllowsRetryAndSerializedNetworkChangesDoNotLeak(): Unit = runBlocking {
        val tempRoot = Files.createTempDirectory("ft-lan-retry-").toFile()
        val key = TestIdentityKeyProvider().also { it.ensureKey("a") }
        val wifi1 = WifiSnapshot("wifi|11|gw1|24", "Net1", "11", "gw1")
        val wifi2 = WifiSnapshot("wifi|22|gw2|24", "Net2", "22", "gw2")
        val currentWifi = java.util.concurrent.atomic.AtomicReference<WifiSnapshot?>(wifi1)
        val callbackRef = java.util.concurrent.atomic.AtomicReference<(() -> Unit)?>(null)
        val wifiProvider = object : WifiNetworkProvider {
            override fun current(): WifiSnapshot? = currentWifi.get()
            override fun observeChanges(onChange: () -> Unit): AutoCloseable {
                callbackRef.set(onChange)
                return AutoCloseable { callbackRef.set(null) }
            }
        }
        val settings = InMemorySettingsRepository(
            AppSettings(
                deviceName = "Retry-A",
                identityKeyAlias = "a",
                trustedNetworks = listOf(
                    TrustedWifi(wifi1.key, wifi1.displayName),
                    TrustedWifi(wifi2.key, wifi2.displayName)
                )
            )
        )
        val failOnce = AtomicBoolean(true)
        val openCount = AtomicInteger(0)
        val releaseCount = AtomicInteger(0)
        val binder = object : LanMulticastBinder {
            override fun openSocket(options: TrustedLanOptions): OpenedDiscoverySocket {
                if (failOnce.getAndSet(false)) {
                    throw IllegalStateException("模拟多播初始化失败")
                }
                openCount.incrementAndGet()
                val sock = DatagramSocket(null).apply {
                    reuseAddress = true
                    bind(InetSocketAddress(InetAddress.getLoopbackAddress(), 0))
                }
                return OpenedDiscoverySocket(sock)
            }

            override fun release() {
                releaseCount.incrementAndGet()
            }
        }

        val lan = TrustedLanTransport(
            settings, key, wifiProvider, File(tempRoot, "stage"),
            { FileInboxExporter(File(tempRoot, "inbox")) },
            binder,
            TrustedLanOptions(pickFreePort(), bindLoopbackOnly = true, skipWifiTrustCheck = false, useLoopbackDiscovery = false, networkChangeDebounceMs = 40L)
        )
        try {
            try {
                lan.start()
                fail("Expected first start() failure")
            } catch (_: TransportException) {
                assertEquals(ConnectionState.Error, lan.state.value.connectionState)
            }

            lan.start()
            assertEquals(ConnectionState.WaitingForPeer, lan.state.value.connectionState)
            assertEquals(1, openCount.get())

            repeat(5) {
                currentWifi.set(if (it % 2 == 0) wifi2 else wifi1)
                callbackRef.get()?.invoke()
            }
            delay(200)
            currentWifi.set(wifi2)
            callbackRef.get()?.invoke()
            delay(200)
            assertTrue(openCount.get() >= 2)

            lan.stop()
            assertEquals(openCount.get(), releaseCount.get())
        } finally {
            lan.stop()
            lan.shutdown()
            tempRoot.deleteRecursively()
        }
    }

    @Test
    fun exportFailureEmitsCompletedFalseRestoresConnectedAndPrepareFailureLeavesNoPart(): Unit = runBlocking {
        val tempRoot = Files.createTempDirectory("ft-lan-exp-").toFile()
        val inboxA = File(tempRoot, "inboxA").apply { mkdirs() }
        val inboxB = File(tempRoot, "inboxB").apply { mkdirs() }
        val stageA = File(tempRoot, "stageA").apply { mkdirs() }
        val stageB = File(tempRoot, "stageB").apply { mkdirs() }
        val srcDir = File(tempRoot, "src").apply { mkdirs() }

        val portA = pickFreePort()
        val portB = pickFreePort()
        val keyA = TestIdentityKeyProvider().also { it.ensureKey("a") }
        val keyB = TestIdentityKeyProvider().also { it.ensureKey("b") }
        val settingsA = InMemorySettingsRepository(AppSettings(deviceName = "A", identityKeyAlias = "a"))
        val settingsB = InMemorySettingsRepository(AppSettings(deviceName = "B", identityKeyAlias = "b"))
        val shouldFailExport = AtomicBoolean(true)
        val exporterB = object : InboxExporter {
            private val delegate = FileInboxExporter(inboxB)
            override fun export(stagingRoot: File, topLevel: List<String>, entries: List<ManifestEntry>): List<FinalizedItem> {
                if (shouldFailExport.getAndSet(false)) {
                    throw IOException("模拟 SAF 导出异常")
                }
                return delegate.export(stagingRoot, topLevel, entries)
            }
        }

        val lanA = TrustedLanTransport(
            settingsA, keyA, null, stageA, { FileInboxExporter(inboxA) }, null,
            TrustedLanOptions(portA, bindLoopbackOnly = true, skipWifiTrustCheck = true, useLoopbackDiscovery = true, loopbackDiscoveryPorts = listOf(portB))
        )
        val lanB = TrustedLanTransport(
            settingsB, keyB, null, stageB, { exporterB }, null,
            TrustedLanOptions(portB, bindLoopbackOnly = true, skipWifiTrustCheck = true, useLoopbackDiscovery = true, loopbackDiscoveryPorts = listOf(portA))
        )

        try {
            lanA.start()
            lanB.start()
            val reqA = withTimeout(10_000) { lanA.state.first { it.pendingPairConfirmation != null }.pendingPairConfirmation!! }
            val reqB = withTimeout(10_000) { lanB.state.first { it.pendingPairConfirmation != null }.pendingPairConfirmation!! }
            lanA.respondToPairConfirmation(reqA.requestId, true)
            lanB.respondToPairConfirmation(reqB.requestId, true)
            withTimeout(10_000) { lanA.state.first { it.connectionState == ConnectionState.Connected } }
            withTimeout(10_000) { lanB.state.first { it.connectionState == ConnectionState.Connected } }

            val recvEvents = Channel<com.tttlab.filetransfer.core.transport.TransferCompletedEvent>(Channel.UNLIMITED)
            val collector = async {
                lanB.events.collect { ev ->
                    if (ev is TransportEvent.TransferCompleted && ev.event.direction.name == "Receive") {
                        recvEvents.trySend(ev.event)
                    }
                }
            }
            delay(50)

            val sampleFile = File(srcDir, "demo.txt").apply { writeText("payload") }
            val validPlan = SourcePlanner.buildFilesFromLocal(listOf(sampleFile))
            try {
                lanA.sendFiles(validPlan)
                fail("Expected send failure when receiver export throws")
            } catch (_: TransportException) {
            }

            val failedEvent = withTimeout(5_000) { recvEvents.receive() }
            assertFalse(failedEvent.succeeded)
            assertEquals(ConnectionState.Connected, lanB.state.value.connectionState)
            assertFalse(lanB.state.value.isTransferring)

            val oversizedName = "d".repeat(256)
            val badManifest = TransferManifest(
                version = 1,
                topLevel = listOf("parent"),
                entries = listOf("parent", "parent/$oversizedName").map {
                    ManifestEntry(it, "directory", 0L, 0, 0, "2026-01-01T00:00:00Z")
                },
                totalBytes = 0L,
                totalChunks = 0
            )
            SourcePlanner.validateManifest(badManifest, maxTransferBytes = null)
            val badPlan = TransferPlan(badManifest, emptyList())
            try {
                lanA.sendFiles(badPlan)
                fail("Expected offer rejection when prepareDirectories fails")
            } catch (_: TransportException) {
            }
            delay(100)
            val leftovers = stageB.listFiles()?.filter { it.name.endsWith(".part") }.orEmpty()
            assertTrue("Expected zero .part residue, found ${leftovers.map { it.name }}", leftovers.isEmpty())

            lanA.sendFiles(validPlan)
            val okEvent = withTimeout(5_000) { recvEvents.receive() }
            assertTrue(okEvent.succeeded)
            assertEquals(ConnectionState.Connected, lanB.state.value.connectionState)
            assertFalse(lanB.state.value.isTransferring)
            collector.cancel()

            val sendEvents = Channel<TransportEvent>(Channel.UNLIMITED)
            val sendCollector = async {
                lanA.events.collect { ev ->
                    if (ev is TransportEvent.TransferStarted || ev is TransportEvent.TransferCompleted) {
                        sendEvents.trySend(ev)
                    }
                }
            }
            delay(50)
            val taggedPlan = SourcePlanner.buildFilesFromLocal(listOf(sampleFile), sourceItemIds = setOf("p-1"))
            lanA.sendFiles(taggedPlan)
            delay(50)
            val startedEv = withTimeout(5_000) { sendEvents.receive() } as TransportEvent.TransferStarted
            val completedEv = withTimeout(5_000) { sendEvents.receive() } as TransportEvent.TransferCompleted
            sendCollector.cancel()
            assertEquals(setOf("p-1"), startedEv.sourceItemIds)
            assertTrue(completedEv.event.succeeded)

            val initialQueue = listOf(
                com.tttlab.filetransfer.ui.UiFileItem("p-new", "new-during-scan.txt", 5L, com.tttlab.filetransfer.core.transport.TransferItemStatus.Pending, "content://doc/new", isPendingSource = true),
                com.tttlab.filetransfer.ui.UiFileItem("p-1", "demo.txt", 7L, com.tttlab.filetransfer.core.transport.TransferItemStatus.Pending, "content://doc/1", isPendingSource = true)
            )
            val (afterStart, savedBatch) = com.tttlab.filetransfer.ui.TransferQueueReducer.onSendStarted(
                initialQueue,
                startedEv.transferId,
                startedEv.items,
                startedEv.sourceItemIds
            )
            val afterDone = com.tttlab.filetransfer.ui.TransferQueueReducer.onSendCompleted(
                afterStart,
                completedEv.event.transferId,
                completedEv.event.succeeded,
                savedBatch
            )
            assertTrue(afterDone.any { it.id == "p-new" && it.isPendingSource })
            assertFalse(afterDone.any { it.id == "p-1" })
        } finally {
            lanA.stop()
            lanB.stop()
            lanA.shutdown()
            lanB.shutdown()
            tempRoot.deleteRecursively()
        }
    }
}
