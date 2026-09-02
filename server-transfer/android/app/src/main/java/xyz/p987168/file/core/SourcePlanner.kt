package xyz.p987168.file.core

import android.content.Context
import android.net.Uri
import androidx.documentfile.provider.DocumentFile
import java.time.Instant

object SourcePlanner {
    const val CHUNK_SIZE = 8 * 1024 * 1024
    const val MAX_MESSAGE_BYTES = 64 * 1024
    const val MAX_TRANSFER_BYTES = 20L * 1024 * 1024 * 1024

    fun build(context: Context, selected: List<Uri>): SendPlan {
        val resolver = context.contentResolver
        if (selected.isEmpty()) throw ClientException("请先选择文件或文件夹。")
        val entries = linkedMapOf<String, ManifestEntry>()
        val files = mutableListOf<Pair<String, DocumentFile>>()
        val top = mutableListOf<String>()
        selected.forEach { uri ->
            val document = if (android.provider.DocumentsContract.isTreeUri(uri)) DocumentFile.fromTreeUri(context, uri) else DocumentFile.fromSingleUri(context, uri)
            if (document == null) throw ClientException("无法读取所选项目。")
            val name = normalizeSegment(document.name ?: throw ClientException("所选项目没有名称。"))
            if (top.any { it.equals(name, true) }) throw ClientException("所选项目存在同名顶层路径。")
            top += name
            walk(document, name, entries, files)
        }
        var total = 0L; var chunk = 0
        val planned = mutableListOf<PlannedFile>()
        val finalEntries = entries.map { (path, original) ->
            if (original.type == "directory") original.copy(firstChunk = chunk)
            else {
                total = Math.addExact(total, original.size)
                if (total > MAX_TRANSFER_BYTES) throw ClientException("任务超过20GB")
                val count = if (original.size == 0L) 0 else ((original.size + CHUNK_SIZE - 1) / CHUNK_SIZE).toInt()
                val entry = original.copy(firstChunk = chunk, chunkCount = count)
                val source = files.first { it.first == path }.second
                planned += PlannedFile(entry, source.uri)
                chunk += count
                entry
            }
        }
        return SendPlan(ManifestDocument(1, top, finalEntries), planned, total, chunk)
    }

    fun message(text: String): SendPlan {
        if (text.isBlank()) throw ClientException("请输入要发送的文字。")
        val bytes = text.toByteArray(Charsets.UTF_8)
        if (bytes.size > MAX_MESSAGE_BYTES) throw ClientException("文字消息不能超过64 KiB。")
        return SendPlan(ManifestDocument(2, emptyList(), emptyList()), emptyList(), bytes.size.toLong(), 1, bytes)
    }

    fun validate(manifest: ManifestDocument, totalBytes: Long, totalChunks: Int) {
        if (manifest.version == 2) {
            if (manifest.topLevel.isNotEmpty() || manifest.entries.isNotEmpty() || totalChunks != 1 || totalBytes !in 1..MAX_MESSAGE_BYTES.toLong()) throw ClientException("文字消息无效。")
            return
        }
        if (manifest.version != 1 || manifest.topLevel.isEmpty()) throw ClientException("文件清单无效。")
        val paths = hashSetOf<String>(); var bytes = 0L; var chunks = 0
        manifest.entries.forEach { entry ->
            if (normalizePath(entry.path) != entry.path || !paths.add(entry.path.lowercase()) || entry.type !in setOf("file", "directory") || entry.size < 0 || entry.firstChunk < 0 || entry.chunkCount < 0) throw ClientException("文件清单无效。")
            if (entry.type == "directory") { if (entry.size != 0L || entry.chunkCount != 0) throw ClientException("文件清单无效。") }
            else {
                if (entry.firstChunk != chunks) throw ClientException("文件清单无效。")
                bytes = Math.addExact(bytes, entry.size)
                val expected = if (entry.size == 0L) 0 else ((entry.size + CHUNK_SIZE - 1) / CHUNK_SIZE).toInt()
                if (entry.chunkCount != expected) throw ClientException("文件清单无效。")
                chunks += entry.chunkCount
            }
        }
        if (bytes != totalBytes || chunks != totalChunks || manifest.topLevel.distinctBy(String::lowercase).size != manifest.topLevel.size || manifest.topLevel.any { normalizePath(it) != it || '/' in it || it.lowercase() !in paths }) throw ClientException("文件清单无效。")
    }

    private fun walk(document: DocumentFile, path: String, entries: MutableMap<String, ManifestEntry>, files: MutableList<Pair<String, DocumentFile>>) {
        val normalized = normalizePath(path)
        if (entries.keys.any { it.equals(normalized, true) }) throw ClientException("所选项目产生了重复路径。")
        val modified = Instant.ofEpochMilli(document.lastModified().coerceAtLeast(0)).toString()
        if (document.isDirectory) {
            entries[normalized] = ManifestEntry(normalized, "directory", 0, 0, 0, modified)
            document.listFiles().sortedBy { it.name }.forEach { child -> walk(child, "$normalized/${normalizeSegment(child.name ?: throw ClientException("文件没有名称。"))}", entries, files) }
        } else {
            if (!document.isFile || !document.canRead()) throw ClientException("无法读取所选文件。")
            entries[normalized] = ManifestEntry(normalized, "file", document.length(), 0, 0, modified)
            files += normalized to document
        }
    }

    private fun normalizeSegment(value: String): String = value.trim().takeIf { it.isNotEmpty() && it !in setOf(".", "..") && '/' !in it && '\\' !in it && '\u0000' !in it } ?: throw ClientException("文件名称无效。")
    private fun normalizePath(value: String): String = value.replace('\\', '/').split('/').joinToString("/") { normalizeSegment(it) }
}
