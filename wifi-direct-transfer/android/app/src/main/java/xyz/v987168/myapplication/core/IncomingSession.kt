package xyz.v987168.myapplication.core

import android.content.Context
import android.net.Uri
import android.webkit.MimeTypeMap
import androidx.documentfile.provider.DocumentFile
import java.io.File
import java.io.RandomAccessFile
import java.util.zip.CRC32

class IncomingSession(private val context: Context, private val inboxUri: Uri, val offer: TransferOffer) {
    private val stage = File(context.getExternalFilesDir("incoming") ?: context.filesDir, offer.transferId)
    private val completed = BooleanArray(offer.manifest.totalChunks)
    private val checksums = offer.manifest.entries.filter { it.type == "file" }.associate { it.path to CRC32() }.toMutableMap()
    private val verified = hashSetOf<String>()
    private var nextChunk = 0
    private var completedBytes = 0L
    private var integrityFailed = false

    init {
        SourcePlanner.validate(offer.manifest)
        stage.deleteRecursively()
        if (!stage.mkdirs()) throw DirectException("无法建立接收临时目录。")
        offer.manifest.entries.forEach { entry ->
            val target = safeFile(entry.path)
            if (entry.type == "directory") {
                if (!target.mkdirs() && !target.isDirectory) throw DirectException("无法建立接收临时目录。")
            } else {
                target.parentFile?.mkdirs()
                RandomAccessFile(target, "rw").use { it.setLength(entry.size) }
            }
        }
    }

    @Synchronized
    fun writeChunk(index: Int, data: ByteArray): TransferProgress {
        if (index != nextChunk || index !in completed.indices || completed[index]) throw DirectException("文件分块顺序无效。")
        val entry = offer.manifest.entries.firstOrNull { it.type == "file" && index >= it.firstChunk && index < it.firstChunk + it.chunkCount } ?: throw DirectException("文件分块无效。")
        val part = index - entry.firstChunk
        val expected = minOf(SourcePlanner.CHUNK_SIZE.toLong(), entry.size - part.toLong() * SourcePlanner.CHUNK_SIZE).toInt()
        if (data.size != expected) throw DirectException("文件分块长度无效。")
        RandomAccessFile(safeFile(entry.path), "rw").use { file -> file.seek(part.toLong() * SourcePlanner.CHUNK_SIZE); file.write(data) }
        checksums.getValue(entry.path).update(data)
        completed[index] = true
        nextChunk++
        completedBytes += data.size
        return TransferProgress("正在接收", completedBytes, offer.manifest.totalBytes, nextChunk, offer.manifest.totalChunks)
    }

    @Synchronized
    fun fileComplete(value: FileComplete) {
        val entry = offer.manifest.entries.firstOrNull { it.type == "file" && it.path == value.path } ?: throw DirectException("文件完成消息无效。")
        if ((entry.firstChunk until entry.firstChunk + entry.chunkCount).any { !completed[it] } || !verified.add(entry.path)) throw DirectException("文件分块尚未完成。")
        if (checksums.getValue(entry.path).value != value.crc32) integrityFailed = true
    }

    @Synchronized
    fun complete(): TransferResult {
        val files = offer.manifest.entries.count { it.type == "file" }
        if (integrityFailed || completed.count { it } != offer.manifest.totalChunks || verified.size != files) throw DirectException("文件 CRC32 完整性校验失败。")
        val inbox = DocumentFile.fromTreeUri(context, inboxUri) ?: throw DirectException("接收目录不可用。")
        val createdTop = mutableListOf<DocumentFile>()
        val documents = mutableMapOf<String, DocumentFile>()
        val results = mutableListOf<String>()
        try {
            offer.manifest.topLevel.forEach { top ->
                val entry = offer.manifest.entries.first { it.path == top }
                val name = available(inbox, top)
                val document = if (entry.type == "directory") inbox.createDirectory(name) else inbox.createFile(mime(name), name)
                if (document == null) throw DirectException("无法创建接收项目。")
                createdTop += document
                documents[top] = document
                results += name
            }
            offer.manifest.entries.filter { it.type == "directory" && '/' in it.path }.sortedBy { it.path.count { value -> value == '/' } }.forEach { entry ->
                val parent = documents[entry.path.substringBeforeLast('/')] ?: throw DirectException("接收目录结构无效。")
                documents[entry.path] = parent.createDirectory(entry.path.substringAfterLast('/')) ?: throw DirectException("无法创建接收目录。")
            }
            offer.manifest.entries.filter { it.type == "file" }.forEach { entry ->
                val document = documents[entry.path] ?: run {
                    val parentPath = entry.path.substringBeforeLast('/', "")
                    val parent = if (parentPath.isEmpty()) inbox else documents[parentPath] ?: throw DirectException("接收目录结构无效。")
                    parent.createFile(mime(entry.path), entry.path.substringAfterLast('/'))?.also { documents[entry.path] = it } ?: throw DirectException("无法创建接收文件。")
                }
                context.contentResolver.openOutputStream(document.uri, "wt").use { output ->
                    if (output == null) throw DirectException("无法写入接收文件。")
                    safeFile(entry.path).inputStream().use { it.copyTo(output, 1024 * 1024) }
                }
            }
            stage.deleteRecursively()
            return TransferResult(results)
        } catch (exception: Exception) {
            createdTop.forEach { runCatching { it.delete() } }
            throw exception
        }
    }

    fun cancel() { stage.deleteRecursively() }

    private fun safeFile(path: String): File {
        val target = File(stage, path).canonicalFile
        if (target != stage.canonicalFile && !target.path.startsWith(stage.canonicalPath + File.separator)) throw DirectException("文件路径越界。")
        return target
    }

    private fun available(root: DocumentFile, name: String): String {
        if (root.findFile(name) == null) return name
        val base = name.substringBeforeLast('.', name)
        val extension = if ('.' in name) ".${name.substringAfterLast('.')}" else ""
        var index = 1
        while (root.findFile("$base ($index)$extension") != null) index++
        return "$base ($index)$extension"
    }

    private fun mime(name: String) = MimeTypeMap.getSingleton().getMimeTypeFromExtension(name.substringAfterLast('.', "").lowercase()) ?: "application/octet-stream"
}
