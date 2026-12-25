package com.tttlab.filetransfer.core.storage

import android.content.Context
import android.net.Uri
import androidx.documentfile.provider.DocumentFile
import com.tttlab.filetransfer.core.transport.FinalizedItem
import java.io.Closeable
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.nio.file.Files
import java.nio.file.StandardCopyOption

interface InboxExporter {
    fun export(stagingRoot: File, topLevel: List<String>, entries: List<ManifestEntry>): List<FinalizedItem>
}

// Exports verified staged files into a user-selected SAF tree URI with non-overwriting rename.
class SafInboxExporter(
    private val context: Context,
    private val inboxTreeUri: Uri
) : InboxExporter {
    override fun export(stagingRoot: File, topLevel: List<String>, entries: List<ManifestEntry>): List<FinalizedItem> {
        val root = DocumentFile.fromTreeUri(context, inboxTreeUri)
            ?: throw IOException("收件目录不可用，请重新选择。")
        val createdTop = mutableListOf<DocumentFile>()
        val documents = HashMap<String, DocumentFile>()
        val results = mutableListOf<FinalizedItem>()
        try {
            for (name in topLevel) {
                val entry = entries.firstOrNull { it.path == name }
                    ?: throw IOException("接收内容不完整：$name")
                val finalName = availableDocumentName(root, name, entry.type == "directory")
                val doc = if (entry.type == "directory") {
                    root.createDirectory(finalName)
                } else {
                    root.createFile(SAFE_BINARY_MIME, finalName)
                } ?: throw IOException("无法在收件目录创建项目：$finalName")
                createdTop += doc
                documents[name] = doc
                results += FinalizedItem(name, doc.uri.toString(), entry.type == "directory")
            }

            entries.filter { it.type == "directory" && '/' in it.path }
                .sortedBy { it.path.count { c -> c == '/' } }
                .forEach { entry ->
                    val parent = documents[entry.path.substringBeforeLast('/')]
                        ?: throw IOException("目录结构无效：${entry.path}")
                    val childName = entry.path.substringAfterLast('/')
                    documents[entry.path] = parent.createDirectory(childName)
                        ?: throw IOException("无法创建目录：$childName")
                }

            val buffer = ByteArray(1024 * 1024)
            entries.filter { it.type == "file" }.forEach { entry ->
                val targetDoc = documents[entry.path] ?: run {
                    val parentPath = entry.path.substringBeforeLast('/', "")
                    val parent = if (parentPath.isEmpty()) root else documents[parentPath]
                        ?: throw IOException("目录结构无效：${entry.path}")
                    val fileName = entry.path.substringAfterLast('/')
                    parent.createFile(SAFE_BINARY_MIME, fileName)?.also { documents[entry.path] = it }
                        ?: throw IOException("无法创建文件：$fileName")
                }
                val source = StagingSink.safeFile(stagingRoot, entry.path)
                if (!source.isFile) throw IOException("暂存文件缺失：${entry.path}")
                context.contentResolver.openOutputStream(targetDoc.uri, "wt").use { output ->
                    if (output == null) throw IOException("无法写入目标文件：${entry.path}")
                    source.inputStream().use { input ->
                        var read: Int
                        while (input.read(buffer).also { read = it } >= 0) {
                            output.write(buffer, 0, read)
                        }
                        output.flush()
                    }
                }
            }
            return results
        } catch (exception: Exception) {
            createdTop.forEach { runCatching { it.delete() } }
            throw exception
        }
    }

    private fun availableDocumentName(root: DocumentFile, name: String, isDirectory: Boolean): String {
        if (root.findFile(name) == null) return name
        val (stem, ext) = splitName(name, isDirectory)
        var index = 1
        while (true) {
            val candidate = "$stem ($index)$ext"
            if (root.findFile(candidate) == null) return candidate
            index++
        }
    }

    private companion object {
        const val SAFE_BINARY_MIME = "application/octet-stream"
    }
}

class FileInboxExporter(private val inboxDir: File) : InboxExporter {
    override fun export(stagingRoot: File, topLevel: List<String>, entries: List<ManifestEntry>): List<FinalizedItem> {
        if (!inboxDir.exists() && !inboxDir.mkdirs()) {
            throw IOException("无法创建收件目录。")
        }
        val movedTop = mutableListOf<File>()
        val results = mutableListOf<FinalizedItem>()
        try {
            for (name in topLevel) {
                val source = StagingSink.safeFile(stagingRoot, name)
                val isDir = source.isDirectory
                if (!isDir && !source.isFile) {
                    throw IOException("接收内容不完整：$name")
                }
                val destination = availableFile(inboxDir, name, isDir)
                try {
                    Files.move(source.toPath(), destination.toPath(), StandardCopyOption.ATOMIC_MOVE)
                } catch (_: Exception) {
                    Files.move(source.toPath(), destination.toPath())
                }
                movedTop += destination
                results += FinalizedItem(name, destination.absolutePath, isDir)
            }
            return results
        } catch (exception: Exception) {
            movedTop.forEach { runCatching { it.deleteRecursively() } }
            throw exception
        }
    }

    companion object {
        fun availableFile(dir: File, name: String, isDirectory: Boolean): File {
            val direct = File(dir, name)
            if (!direct.exists()) return direct
            val (stem, ext) = splitName(name, isDirectory)
            var index = 1
            while (true) {
                val candidate = File(dir, "$stem ($index)$ext")
                if (!candidate.exists()) return candidate
                index++
            }
        }
    }
}

private fun splitName(name: String, isDirectory: Boolean): Pair<String, String> {
    if (isDirectory) return name to ""
    val dot = name.lastIndexOf('.')
    return if (dot <= 0) name to "" else name.substring(0, dot) to name.substring(dot)
}

// Isolates all incoming writes inside private .ft-staging-<id>.part storage until fully verified.
class StagingSink(stagingBaseDir: File, transferId: String) : Closeable {
    val stagingRoot: File
    private val openStreams = HashMap<String, FileOutputStream>()
    private var finalized = false
    private var closed = false

    init {
        if (!stagingBaseDir.exists() && !stagingBaseDir.mkdirs()) {
            throw IOException("无法初始化接收暂存目录。")
        }
        val safeId = transferId.filter { it.isLetterOrDigit() || it == '-' || it == '_' }
        if (safeId.isEmpty()) throw IllegalArgumentException("传输编号无效。")
        stagingRoot = File(stagingBaseDir, "$STAGING_PREFIX$safeId$STAGING_SUFFIX")
        if (stagingRoot.exists()) stagingRoot.deleteRecursively()
        if (!stagingRoot.mkdirs()) throw IOException("无法创建接收暂存目录。")
    }

    @Synchronized
    fun prepareDirectories(entries: List<ManifestEntry>) {
        entries.filter { it.type == "directory" }
            .sortedBy { it.path.count { c -> c == '/' } }
            .forEach { entry ->
                val dir = safeFile(stagingRoot, entry.path)
                if (!dir.exists() && !dir.mkdirs()) {
                    throw IOException("无法创建暂存子目录：${entry.path}")
                }
            }
    }

    @Synchronized
    fun writeFileChunk(entry: ManifestEntry, data: ByteArray, isFirstChunk: Boolean, isLastChunk: Boolean) {
        val target = safeFile(stagingRoot, entry.PathOrSelf())
        var stream = openStreams[entry.path]
        if (stream == null) {
            if (!isFirstChunk) throw IOException("文件首块顺序无效。")
            target.parentFile?.let { if (!it.exists()) it.mkdirs() }
            stream = FileOutputStream(target, false)
            openStreams[entry.path] = stream
        }
        stream.write(data)
        if (isLastChunk) {
            stream.flush()
            runCatching { stream.fd.sync() }
            stream.close()
            openStreams.remove(entry.path)
        }
    }

    @Synchronized
    fun createEmptyFile(entry: ManifestEntry) {
        val target = safeFile(stagingRoot, entry.path)
        target.parentFile?.let { if (!it.exists()) it.mkdirs() }
        FileOutputStream(target, false).use { it.flush() }
    }

    @Synchronized
    fun finalizeToInbox(topLevel: List<String>, entries: List<ManifestEntry>, exporter: InboxExporter): List<FinalizedItem> {
        closeAllStreams()
        for (name in topLevel) {
            val source = safeFile(stagingRoot, name)
            if (!source.exists()) throw IOException("接收内容不完整：$name")
        }
        val exported = exporter.export(stagingRoot, topLevel, entries)
        finalized = true
        runCatching { stagingRoot.deleteRecursively() }
        return exported
    }

    @Synchronized
    fun abort() {
        closeAllStreams()
        if (!finalized) {
            runCatching { stagingRoot.deleteRecursively() }
        }
    }

    override fun close() {
        if (closed) return
        closed = true
        abort()
    }

    private fun closeAllStreams() {
        openStreams.values.forEach { stream -> runCatching { stream.close() } }
        openStreams.clear()
    }

    private fun ManifestEntry.PathOrSelf(): String = path

    companion object {
        const val STAGING_PREFIX = ".ft-staging-"
        const val STAGING_SUFFIX = ".part"

        fun safeFile(root: File, relativePath: String): File {
            val normalized = SourcePlanner.normalizeRelativePath(relativePath)
            val canonicalRoot = root.canonicalFile
            val target = File(canonicalRoot, normalized).canonicalFile
            val rootPrefix = canonicalRoot.path + File.separator
            if (target != canonicalRoot && !target.path.startsWith(rootPrefix)) {
                throw SecurityException("检测到非法越界路径：$relativePath")
            }
            return target
        }

        fun cleanupStale(stagingBaseDir: File) {
            if (!stagingBaseDir.exists() || !stagingBaseDir.isDirectory) return
            stagingBaseDir.listFiles()?.forEach { child ->
                if (child.name.startsWith(STAGING_PREFIX) || child.name.endsWith(STAGING_SUFFIX)) {
                    runCatching { child.deleteRecursively() }
                }
            }
        }
    }
}
