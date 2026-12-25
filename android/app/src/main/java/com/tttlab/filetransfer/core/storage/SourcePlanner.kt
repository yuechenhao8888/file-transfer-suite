package com.tttlab.filetransfer.core.storage

import android.content.Context
import android.net.Uri
import android.provider.DocumentsContract
import androidx.documentfile.provider.DocumentFile
import com.tttlab.filetransfer.core.transport.TransferMode
import com.google.gson.GsonBuilder
import java.io.File
import java.io.IOException
import java.io.InputStream
import java.nio.ByteBuffer
import java.nio.charset.CodingErrorAction
import java.nio.charset.StandardCharsets
import java.nio.file.Files
import java.time.Instant

data class ManifestEntry(
    val path: String,
    val type: String,
    val size: Long,
    val firstChunk: Int,
    val chunkCount: Int,
    val lastModified: String
)

data class TransferManifest(
    val version: Int,
    val topLevel: List<String>,
    val entries: List<ManifestEntry>,
    val totalBytes: Long,
    val totalChunks: Int
)

class PlannedFile(
    val entry: ManifestEntry,
    val openStream: () -> InputStream
)

class TransferPlan(
    val manifest: TransferManifest,
    val files: List<PlannedFile>,
    val messageBytes: ByteArray? = null,
    val sourceItemIds: Set<String>? = null
)

// Plans SAF or local file/folder/text transfers with 8 MiB chunking and strict path safety.
object SourcePlanner {
    const val CHUNK_SIZE = 8 * 1024 * 1024
    const val MAX_TRANSFER_BYTES = 20L * 1024 * 1024 * 1024
    const val MAX_MESSAGE_BYTES = 2 * 1024 * 1024
    const val MAX_MANIFEST_BYTES = 16 * 1024 * 1024 - 28
    private val gson = GsonBuilder().disableHtmlEscaping().create()
    private val invalidNameChars = charArrayOf('<', '>', ':', '"', '|', '?', '*', '\\', '/', '\u0000')

    fun maxTransferBytesFor(mode: TransferMode): Long? =
        if (mode == TransferMode.Server) MAX_TRANSFER_BYTES else null

    fun buildFilesFromUris(
        context: Context,
        selected: List<Uri>,
        maxTransferBytes: Long? = MAX_TRANSFER_BYTES,
        sourceItemIds: Set<String>? = null
    ): TransferPlan {
        if (selected.isEmpty()) throw IllegalArgumentException("请先选择文件或文件夹。")
        val entries = LinkedHashMap<String, ManifestEntry>()
        val openers = LinkedHashMap<String, () -> InputStream>()
        val topLevel = mutableListOf<String>()
        val resolver = context.contentResolver
        selected.distinct().forEach { uri ->
            val doc = if (DocumentsContract.isTreeUri(uri)) {
                DocumentFile.fromTreeUri(context, uri)
            } else {
                DocumentFile.fromSingleUri(context, uri)
            } ?: throw IllegalStateException("无法读取所选项目。")
            val name = normalizeSegment(doc.name ?: throw IllegalStateException("所选项目没有名称。"))
            if (topLevel.any { it.equals(name, ignoreCase = true) }) {
                throw IllegalArgumentException("所选项目存在同名顶层路径。")
            }
            topLevel += name
            walkDocument(doc, name, entries, openers) { targetUri ->
                resolver.openInputStream(targetUri) ?: throw IOException("无法打开所选文件。")
            }
        }
        return finalizePlan(topLevel, entries, openers, maxTransferBytes, sourceItemIds)
    }

    fun buildFilesFromLocal(
        selected: List<File>,
        maxTransferBytes: Long? = MAX_TRANSFER_BYTES,
        sourceItemIds: Set<String>? = null
    ): TransferPlan {
        if (selected.isEmpty()) throw IllegalArgumentException("请先选择文件或文件夹。")
        val entries = LinkedHashMap<String, ManifestEntry>()
        val openers = LinkedHashMap<String, () -> InputStream>()
        val topLevel = mutableListOf<String>()
        selected.map { it.absoluteFile }.distinctBy { it.path }.forEach { file ->
            ensureRegularFile(file)
            if (!file.exists()) throw IOException("找不到所选项目：${file.name}")
            val name = normalizeSegment(file.name)
            if (topLevel.any { it.equals(name, ignoreCase = true) }) {
                throw IllegalArgumentException("所选项目存在同名顶层路径。")
            }
            topLevel += name
            walkLocal(file, name, entries, openers)
        }
        return finalizePlan(topLevel, entries, openers, maxTransferBytes, sourceItemIds)
    }

    fun buildText(text: String): TransferPlan {
        if (text.isBlank()) throw IllegalArgumentException("请输入要发送的文字。")
        val bytes = encodeStrictUtf8(text)
        val manifest = TransferManifest(
            version = 2,
            topLevel = emptyList(),
            entries = emptyList(),
            totalBytes = bytes.size.toLong(),
            totalChunks = 1
        )
        return TransferPlan(manifest, emptyList(), bytes)
    }

    fun encodeStrictUtf8(text: String): ByteArray {
        val encoder = StandardCharsets.UTF_8.newEncoder()
            .onMalformedInput(CodingErrorAction.REPORT)
            .onUnmappableCharacter(CodingErrorAction.REPORT)
        val buffer = try {
            encoder.encode(java.nio.CharBuffer.wrap(text))
        } catch (exception: Exception) {
            throw IllegalArgumentException("文字消息包含无效字符。", exception)
        }
        val bytes = ByteArray(buffer.remaining())
        buffer.get(bytes)
        if (bytes.isEmpty() || bytes.size > MAX_MESSAGE_BYTES) {
            throw IllegalArgumentException("文字消息长度不能超过 2 MiB。")
        }
        return bytes
    }

    fun decodeStrictUtf8(bytes: ByteArray): String {
        if (bytes.isEmpty() || bytes.size > MAX_MESSAGE_BYTES) {
            throw IllegalArgumentException("文字消息长度无效（上限 2 MiB）。")
        }
        val decoder = StandardCharsets.UTF_8.newDecoder()
            .onMalformedInput(CodingErrorAction.REPORT)
            .onUnmappableCharacter(CodingErrorAction.REPORT)
        return try {
            decoder.decode(ByteBuffer.wrap(bytes)).toString()
        } catch (exception: Exception) {
            throw IllegalArgumentException("文字消息编码无效。", exception)
        }
    }

    fun validateManifest(manifest: TransferManifest, maxTransferBytes: Long? = MAX_TRANSFER_BYTES) {
        if (manifest.version == 2) {
            if (manifest.topLevel.isNotEmpty() ||
                manifest.entries.isNotEmpty() ||
                manifest.totalChunks != 1 ||
                manifest.totalBytes !in 1..MAX_MESSAGE_BYTES.toLong()
            ) {
                throw IllegalArgumentException("文字消息清单无效。")
            }
            return
        }
        if (manifest.version != 1 || manifest.topLevel.isEmpty()) {
            throw IllegalArgumentException("文件清单无效。")
        }
        val seenPaths = HashSet<String>()
        var bytes = 0L
        var chunks = 0
        for (entry in manifest.entries) {
            val normalized = normalizeRelativePath(entry.path)
            if (normalized != entry.path ||
                !seenPaths.add(normalized.lowercase()) ||
                entry.type !in setOf("file", "directory") ||
                entry.size < 0 ||
                entry.firstChunk < 0 ||
                entry.chunkCount < 0
            ) {
                throw IllegalArgumentException("文件清单条目无效。")
            }
            if (entry.type == "directory") {
                if (entry.size != 0L || entry.chunkCount != 0) {
                    throw IllegalArgumentException("目录清单条目无效。")
                }
            } else {
                val expectedChunks = if (entry.size == 0L) 0 else Math.toIntExact((entry.size + CHUNK_SIZE - 1) / CHUNK_SIZE)
                if (entry.firstChunk != chunks || entry.chunkCount != expectedChunks) {
                    throw IllegalArgumentException("文件分块索引无效。")
                }
                bytes = Math.addExact(bytes, entry.size)
                chunks = Math.addExact(chunks, entry.chunkCount)
            }
        }
        if (bytes != manifest.totalBytes ||
            chunks != manifest.totalChunks ||
            (maxTransferBytes != null && manifest.totalBytes > maxTransferBytes) ||
            manifest.topLevel.distinctBy { it.lowercase() }.size != manifest.topLevel.size ||
            manifest.topLevel.any { normalizeRelativePath(it) != it || '/' in it || it.lowercase() !in seenPaths }
        ) {
            throw IllegalArgumentException("文件清单汇总信息无效。")
        }
    }

    fun normalizeRelativePath(path: String): String {
        val value = path.replace('\\', '/')
        if (value.isBlank() || value.startsWith('/') || value.endsWith('/') || isAbsoluteLike(value)) {
            throw IllegalArgumentException("文件路径无效：$path")
        }
        val parts = value.split('/')
        return parts.joinToString("/") { normalizeSegment(it) }
    }

    fun readExactChunks(
        stream: InputStream,
        expectedSize: Long,
        onChunk: (indexOffset: Int, data: ByteArray) -> Unit
    ) {
        var remaining = expectedSize
        var offsetIndex = 0
        while (remaining > 0) {
            val expectedLen = minOf(CHUNK_SIZE.toLong(), remaining).toInt()
            val buf = ByteArray(expectedLen)
            var readTotal = 0
            while (readTotal < expectedLen) {
                val n = stream.read(buf, readTotal, expectedLen - readTotal)
                if (n < 0) throw IOException("发送过程中源文件提前结束。")
                readTotal += n
            }
            onChunk(offsetIndex++, buf)
            remaining -= expectedLen
        }
        if (stream.read() != -1) {
            throw IOException("发送过程中源文件发生了变化，传输已中止。")
        }
    }

    private fun finalizePlan(
        topLevel: List<String>,
        entries: Map<String, ManifestEntry>,
        openers: Map<String, () -> InputStream>,
        maxTransferBytes: Long?,
        sourceItemIds: Set<String>? = null
    ): TransferPlan {
        val orderedKeys = entries.keys.sorted()
        var totalBytes = 0L
        var chunkIndex = 0
        val finalEntries = ArrayList<ManifestEntry>(orderedKeys.size)
        val files = ArrayList<PlannedFile>()
        for (key in orderedKeys) {
            val raw = entries.getValue(key)
            if (raw.type == "directory") {
                finalEntries += raw.copy(firstChunk = chunkIndex, chunkCount = 0)
            } else {
                totalBytes = Math.addExact(totalBytes, raw.size)
                if (maxTransferBytes != null && totalBytes > maxTransferBytes) {
                    throw IllegalArgumentException("单次传输任务不能超过 20 GiB。")
                }
                val count = if (raw.size == 0L) 0 else Math.toIntExact((raw.size + CHUNK_SIZE - 1) / CHUNK_SIZE)
                val entry = raw.copy(firstChunk = chunkIndex, chunkCount = count)
                finalEntries += entry
                files += PlannedFile(entry, openers.getValue(key))
                chunkIndex = Math.addExact(chunkIndex, count)
            }
        }
        val manifest = TransferManifest(1, topLevel, finalEntries, totalBytes, chunkIndex)
        val encoded = gson.toJson(manifest).toByteArray(StandardCharsets.UTF_8)
        if (encoded.size > MAX_MANIFEST_BYTES) {
            throw IllegalArgumentException("文件清单过大。")
        }
        return TransferPlan(manifest, files, sourceItemIds = sourceItemIds)
    }

    private fun walkDocument(
        doc: DocumentFile,
        path: String,
        entries: MutableMap<String, ManifestEntry>,
        openers: MutableMap<String, () -> InputStream>,
        openUri: (Uri) -> InputStream
    ) {
        val normalized = normalizeRelativePath(path)
        if (entries.keys.any { it.equals(normalized, ignoreCase = true) }) {
            throw IllegalArgumentException("所选项目产生了重复路径：$normalized")
        }
        val modified = Instant.ofEpochMilli(doc.lastModified().coerceAtLeast(0L)).toString()
        if (doc.isDirectory) {
            entries[normalized] = ManifestEntry(normalized, "directory", 0L, 0, 0, modified)
            doc.listFiles().sortedBy { it.name.orEmpty() }.forEach { child ->
                val childName = normalizeSegment(child.name ?: throw IllegalStateException("文件没有名称。"))
                walkDocument(child, "$normalized/$childName", entries, openers, openUri)
            }
        } else {
            if (!doc.isFile || !doc.canRead()) throw IOException("无法读取所选文件：$normalized")
            val uri = doc.uri
            entries[normalized] = ManifestEntry(normalized, "file", doc.length().coerceAtLeast(0L), 0, 0, modified)
            openers[normalized] = { openUri(uri) }
        }
    }

    private fun walkLocal(
        file: File,
        path: String,
        entries: MutableMap<String, ManifestEntry>,
        openers: MutableMap<String, () -> InputStream>
    ) {
        ensureRegularFile(file)
        val normalized = normalizeRelativePath(path)
        if (entries.keys.any { it.equals(normalized, ignoreCase = true) }) {
            throw IllegalArgumentException("所选项目产生了重复路径：$normalized")
        }
        val modified = Instant.ofEpochMilli(file.lastModified().coerceAtLeast(0L)).toString()
        if (file.isDirectory) {
            entries[normalized] = ManifestEntry(normalized, "directory", 0L, 0, 0, modified)
            file.listFiles()?.sortedBy { it.name }?.forEach { child ->
                walkLocal(child, "$normalized/${normalizeSegment(child.name)}", entries, openers)
            }
        } else if (file.isFile) {
            entries[normalized] = ManifestEntry(normalized, "file", file.length(), 0, 0, modified)
            openers[normalized] = { file.inputStream() }
        }
    }

    private fun ensureRegularFile(file: File) {
        if (Files.isSymbolicLink(file.toPath())) {
            throw IllegalArgumentException("不允许传输符号链接：${file.name}")
        }
    }

    private fun normalizeSegment(segment: String): String {
        if (segment.isEmpty() || segment == "." || segment == ".." || segment.any { it in invalidNameChars || it.isISOControl() }) {
            throw IllegalArgumentException("文件名称无效：$segment")
        }
        return segment
    }

    private fun isAbsoluteLike(path: String): Boolean =
        path.length >= 2 && path[0].isLetter() && path[1] == ':'
}
