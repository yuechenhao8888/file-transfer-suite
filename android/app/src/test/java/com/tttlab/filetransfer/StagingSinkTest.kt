package com.tttlab.filetransfer

import com.tttlab.filetransfer.core.storage.FileInboxExporter
import com.tttlab.filetransfer.core.storage.ManifestEntry
import com.tttlab.filetransfer.core.storage.StagingSink
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.nio.file.Files

class StagingSinkTest {
    @Test
    fun finalizeRenameAndZeroResidueOnAbortAndCleanup() {
        val root = Files.createTempDirectory("ft-stage-test-").toFile()
        val stageBase = File(root, "staging").apply { mkdirs() }
        val inbox = File(root, "inbox").apply { mkdirs() }
        val exporter = FileInboxExporter(inbox)
        try {
            val entry = ManifestEntry("demo.txt", "file", 5L, 0, 1, "2026-01-01T00:00:00Z")
            val sink1 = StagingSink(stageBase, "tx1")
            sink1.writeFileChunk(entry, "hello".toByteArray(), true, true)
            val res1 = sink1.finalizeToInbox(listOf("demo.txt"), listOf(entry), exporter)
            assertEquals(1, res1.size)
            assertFalse(sink1.stagingRoot.exists())
            assertArrayEquals("hello".toByteArray(), File(inbox, "demo.txt").readBytes())

            val sink2 = StagingSink(stageBase, "tx2")
            sink2.writeFileChunk(entry, "world".toByteArray(), true, true)
            sink2.finalizeToInbox(listOf("demo.txt"), listOf(entry), exporter)
            assertArrayEquals("hello".toByteArray(), File(inbox, "demo.txt").readBytes())
            assertArrayEquals("world".toByteArray(), File(inbox, "demo (1).txt").readBytes())

            val sinkAbort = StagingSink(stageBase, "tx3")
            sinkAbort.writeFileChunk(entry, "part".toByteArray(), true, false)
            sinkAbort.abort()
            sinkAbort.close()
            assertFalse(sinkAbort.stagingRoot.exists())
            assertEquals(2, inbox.listFiles()?.size ?: 0)

            val staleDir = File(stageBase, ".ft-staging-old.part").apply { mkdirs() }
            File(staleDir, "leftover.bin").writeBytes(byteArrayOf(1, 2, 3))
            val strayPart = File(stageBase, "aborted.part").apply { writeBytes(byteArrayOf(4, 5)) }
            val keepFile = File(stageBase, "keep-me.txt").apply { writeBytes("ok".toByteArray()) }
            val keepDir = File(stageBase, "normal-dir").apply { mkdirs() }
            File(keepDir, "child.txt").writeBytes("ok".toByteArray())

            StagingSink.cleanupStale(stageBase)
            assertFalse(staleDir.exists())
            assertFalse(strayPart.exists())
            assertTrue(keepFile.isFile)
            assertTrue(keepDir.isDirectory)
            assertTrue(File(keepDir, "child.txt").isFile)
        } finally {
            root.deleteRecursively()
        }
    }
}
