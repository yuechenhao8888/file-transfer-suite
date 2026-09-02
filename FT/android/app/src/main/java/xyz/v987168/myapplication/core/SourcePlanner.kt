package xyz.v987168.myapplication.core

import android.content.Context
import android.net.Uri
import androidx.documentfile.provider.DocumentFile
import java.time.Instant

object SourcePlanner {
    const val CHUNK_SIZE = 8 * 1024 * 1024
    const val MAX_MESSAGE_BYTES = 64 * 1024

    fun build(context: Context, selected: List<Uri>): SendPlan {
        if (selected.isEmpty()) throw DirectException("请先选择文件或文件夹。")
        val entries = linkedMapOf<String, DirectEntry>()
        val files = mutableListOf<Pair<String, DocumentFile>>()
        val top = mutableListOf<String>()
        selected.forEach { uri ->
            val document = if (android.provider.DocumentsContract.isTreeUri(uri)) DocumentFile.fromTreeUri(context, uri) else DocumentFile.fromSingleUri(context, uri)
            if (document == null) throw DirectException("无法读取所选项目。")
            val name = segment(document.name ?: throw DirectException("所选项目没有名称。"))
            if (top.any { it.equals(name, true) }) throw DirectException("所选项目存在同名顶层路径。")
            top += name
            walk(document, name, entries, files)
        }
        var total = 0L
        var chunk = 0
        val planned = mutableListOf<PlannedFile>()
        val finalEntries = entries.map { (path, original) ->
            if (original.type == "directory") original.copy(firstChunk = chunk)
            else {
                total = Math.addExact(total, original.size)
                val count = if (original.size == 0L) 0 else Math.toIntExact((original.size + CHUNK_SIZE - 1L) / CHUNK_SIZE)
                val entry = original.copy(firstChunk = chunk, chunkCount = count)
                planned += PlannedFile(entry, files.first { it.first == path }.second.uri)
                chunk = Math.addExact(chunk, count)
                entry
            }
        }
        return SendPlan(DirectManifest(1, top, finalEntries, total, chunk), planned)
    }

    fun validate(manifest: DirectManifest) {
        if (manifest.version != 1 || manifest.topLevel.isEmpty() || manifest.totalBytes < 0 || manifest.totalChunks < 0) throw DirectException("文件清单无效。")
        val paths = hashSetOf<String>()
        var bytes = 0L
        var chunks = 0
        manifest.entries.forEach { entry ->
            if (path(entry.path) != entry.path || !paths.add(entry.path.lowercase()) || entry.type !in setOf("file", "directory") || entry.size < 0 || entry.firstChunk < 0 || entry.chunkCount < 0) throw DirectException("文件清单无效。")
            if (entry.type == "directory") {
                if (entry.size != 0L || entry.chunkCount != 0) throw DirectException("文件清单无效。")
            } else {
                if (entry.firstChunk != chunks) throw DirectException("文件清单无效。")
                bytes = Math.addExact(bytes, entry.size)
                val expected = if (entry.size == 0L) 0 else Math.toIntExact((entry.size + CHUNK_SIZE - 1L) / CHUNK_SIZE)
                if (entry.chunkCount != expected) throw DirectException("文件清单无效。")
                chunks = Math.addExact(chunks, entry.chunkCount)
            }
        }
        if (bytes != manifest.totalBytes || chunks != manifest.totalChunks || manifest.topLevel.distinctBy(String::lowercase).size != manifest.topLevel.size || manifest.topLevel.any { path(it) != it || '/' in it || it.lowercase() !in paths }) throw DirectException("文件清单无效。")
    }

    private fun walk(document: DocumentFile, relative: String, entries: MutableMap<String, DirectEntry>, files: MutableList<Pair<String, DocumentFile>>) {
        val normalized = path(relative)
        if (entries.keys.any { it.equals(normalized, true) }) throw DirectException("所选项目产生了重复路径。")
        val modified = Instant.ofEpochMilli(document.lastModified().coerceAtLeast(0)).toString()
        if (document.isDirectory) {
            entries[normalized] = DirectEntry(normalized, "directory", 0, 0, 0, modified)
            document.listFiles().sortedBy { it.name }.forEach { child -> walk(child, "$normalized/${segment(child.name ?: throw DirectException("文件没有名称。"))}", entries, files) }
        } else {
            if (!document.isFile || !document.canRead()) throw DirectException("无法读取所选文件。")
            entries[normalized] = DirectEntry(normalized, "file", document.length(), 0, 0, modified)
            files += normalized to document
        }
    }

    private fun segment(value: String): String = value.trim().takeIf { it.isNotEmpty() && it !in setOf(".", "..") && '/' !in it && '\\' !in it && '\u0000' !in it } ?: throw DirectException("文件名称无效。")
    private fun path(value: String): String = value.replace('\\', '/').split('/').joinToString("/") { segment(it) }
}
