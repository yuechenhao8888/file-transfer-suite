package com.tttlab.filetransfer

import com.tttlab.filetransfer.core.platform.DirectNetworkLink
import com.tttlab.filetransfer.core.platform.WifiDirectPlatform
import com.tttlab.filetransfer.core.storage.AppSettings
import com.tttlab.filetransfer.core.storage.FileInboxExporter
import com.tttlab.filetransfer.core.storage.InMemorySettingsRepository
import com.tttlab.filetransfer.core.transport.ConnectionState
import com.tttlab.filetransfer.core.transport.TransportException
import com.tttlab.filetransfer.core.transport.direct.DirectFrameType
import com.tttlab.filetransfer.core.transport.direct.DirectPairAuthentication
import com.tttlab.filetransfer.core.transport.direct.DirectPairHello
import com.tttlab.filetransfer.core.transport.direct.DirectProtocol
import com.tttlab.filetransfer.core.transport.direct.DirectWifiProfile
import com.tttlab.filetransfer.core.transport.direct.WifiDirectTransport
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.File
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.nio.file.Files
import java.util.concurrent.atomic.AtomicInteger

private class FakeWifiDirectPlatform(
    private val readyError: Exception? = null,
    private val onCreateGroup: suspend (Int) -> Unit = { _ -> }
) : WifiDirectPlatform {
    val ensureReadyCalls = AtomicInteger(0)
    val createGroupCalls = AtomicInteger(0)
    val releaseCalls = AtomicInteger(0)
    val closeCalls = AtomicInteger(0)

    override fun ensureReady() {
        ensureReadyCalls.incrementAndGet()
        if (readyError != null) throw readyError
    }

    override suspend fun tryJoin(localToken: String): DirectNetworkLink? = null

    override suspend fun createGroup(profile: DirectWifiProfile) {
        val attempt = createGroupCalls.incrementAndGet()
        onCreateGroup(attempt)
    }

    override fun openSocket(network: android.net.Network?, address: InetAddress, port: Int, connectTimeoutMs: Int): Socket =
        Socket(address, port)

    override suspend fun release() {
        releaseCalls.incrementAndGet()
    }

    override suspend fun close() {
        closeCalls.incrementAndGet()
    }
}

class WifiDirectTransportTest {
    private fun pickFreePort(): Int = ServerSocket(0).use { it.localPort }

    @Test
    fun lazyInitDoesNotTouchPlatformOnConstructAndFailsOnlyInStart(): Unit = runBlocking {
        val root = Files.createTempDirectory("ft-direct-lazy-").toFile()
        val factoryCalls = AtomicInteger(0)
        val settings = InMemorySettingsRepository(AppSettings(deviceName = "Direct-A"))
        val transport = WifiDirectTransport(
            settingsRepository = settings,
            stagingBaseDir = File(root, "stage"),
            exporterProvider = { FileInboxExporter(File(root, "inbox")) },
            wifiFactory = {
                factoryCalls.incrementAndGet()
                FakeWifiDirectPlatform(readyError = TransportException("本机不支持 Wi-Fi Direct。"))
            },
            listenPort = pickFreePort()
        )
        try {
            assertEquals(0, factoryCalls.get())
            try {
                transport.start()
                fail("Expected start() to throw when P2P is unavailable")
            } catch (_: TransportException) {
                assertEquals(1, factoryCalls.get())
                assertEquals(ConnectionState.Error, transport.state.value.connectionState)
            }
        } finally {
            transport.destroy()
            root.deleteRecursively()
        }
    }

    @Test
    fun discoveryLoopContinuesAfterTimeoutAndPairRejectionUntilStop(): Unit = runBlocking {
        val root = Files.createTempDirectory("ft-direct-loop-").toFile()
        val settings = InMemorySettingsRepository(AppSettings(deviceName = "Direct-Host"))
        val port = pickFreePort()
        val secondAttemptReached = CompletableDeferred<Unit>()
        val thirdAttemptReached = CompletableDeferred<Unit>()
        val platform = FakeWifiDirectPlatform(
            onCreateGroup = { attempt ->
                when (attempt) {
                    1 -> throw kotlinx.coroutines.withTimeoutOrNull(1L) {
                        delay(100)
                    }.let { CancellationException("SINGLE_TIMEOUT") }
                    2 -> secondAttemptReached.complete(Unit)
                    3 -> thirdAttemptReached.complete(Unit)
                }
            }
        )
        val transport = WifiDirectTransport(
            settingsRepository = settings,
            stagingBaseDir = File(root, "stage"),
            exporterProvider = { FileInboxExporter(File(root, "inbox")) },
            wifiFactory = { platform },
            listenPort = port,
            hostDiscoveryTimeoutRangeMs = 5_000L..5_000L,
            pairConfirmTimeoutMs = 5_000L,
            retryDelayRangeMs = 10L..10L
        )
        try {
            transport.start()
            withTimeout(5_000) { secondAttemptReached.await() }

            val myToken = DirectPairAuthentication.deviceToken(settings.load().directDeviceId)
            val peerId = "11223344556677889900aabbccddeeff"
            val peerToken = DirectPairAuthentication.deviceToken(peerId)
            val hello = DirectPairHello(
                version = 1,
                deviceId = peerId,
                deviceName = "Peer-Test",
                deviceToken = peerToken,
                expectedPeerToken = myToken,
                linkId = "",
                authenticationTag = DirectPairAuthentication.tag("hello", peerId, "Peer-Test", peerToken, myToken)
            )
            Socket("127.0.0.1", port).use { sock ->
                val out = DataOutputStream(sock.getOutputStream())
                val inp = DataInputStream(sock.getInputStream())
                DirectProtocol.writeJson(out, DirectFrameType.PairHello, hello)
                val frame = DirectProtocol.readFrame(inp)
                assertEquals(DirectFrameType.PairWelcome, frame.type)
            }

            val pairReq = withTimeout(5_000) {
                transport.state.first { it.pendingPairConfirmation != null }.pendingPairConfirmation!!
            }
            transport.respondToPairConfirmation(pairReq.requestId, false)
            withTimeout(5_000) { thirdAttemptReached.await() }
            assertTrue(platform.createGroupCalls.get() >= 3)

            transport.stop()
            val afterStop = platform.createGroupCalls.get()
            delay(150)
            assertEquals(afterStop, platform.createGroupCalls.get())
        } finally {
            transport.destroy()
            root.deleteRecursively()
        }
    }

    @Test
    fun stopClosesBlockingSocketsPromptly(): Unit = runBlocking {
        val root = Files.createTempDirectory("ft-direct-stop-").toFile()
        val settings = InMemorySettingsRepository(AppSettings(deviceName = "Direct-Stop"))
        val port = pickFreePort()
        val platform = FakeWifiDirectPlatform()
        val transport = WifiDirectTransport(
            settingsRepository = settings,
            stagingBaseDir = File(root, "stage"),
            exporterProvider = { FileInboxExporter(File(root, "inbox")) },
            wifiFactory = { platform },
            listenPort = port,
            hostDiscoveryTimeoutRangeMs = 30_000L..30_000L,
            retryDelayRangeMs = 20L..20L
        )
        var heldSocket: Socket? = null
        try {
            transport.start()
            withTimeout(3_000) { transport.state.first { it.connectionState == ConnectionState.WaitingForPeer } }
            heldSocket = Socket("127.0.0.1", port)
            delay(50)
            val startMs = System.currentTimeMillis()
            withTimeout(3_000) { transport.stop() }
            val elapsedMs = System.currentTimeMillis() - startMs
            assertTrue("Expected prompt stop, took ${elapsedMs}ms", elapsedMs < 2_500L)
            assertEquals(ConnectionState.Disconnected, transport.state.value.connectionState)
        } finally {
            runCatching { heldSocket?.close() }
            transport.destroy()
            root.deleteRecursively()
        }
    }
}
