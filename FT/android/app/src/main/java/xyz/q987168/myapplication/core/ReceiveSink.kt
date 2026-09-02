package xyz.q987168.myapplication.core

import android.content.Context
import android.net.Uri
import android.webkit.MimeTypeMap
import androidx.documentfile.provider.DocumentFile
import java.io.OutputStream

class ReceiveSink(context: Context, treeUri: Uri, manifest: LanManifest) {
    private val resolver = context.contentResolver
    private val root = DocumentFile.fromTreeUri(context, treeUri) ?: throw LanException("接收目录不可用。")
    private val createdTop = mutableListOf<DocumentFile>()
    private val documents = mutableMapOf<String, DocumentFile>()
    val paths = mutableListOf<String>()

    init {
        manifest.topLevel.forEach { top ->
            val entry = manifest.entries.first { it.path == top }
            val name = available(top)
            val document = if (entry.type == "directory") root.createDirectory(name) else root.createFile(mime(name), name)
            if (document == null) throw LanException("无法创建接收文件。")
            createdTop += document
            documents[top] = document
            paths += name
        }
        manifest.entries.filter { it.type == "directory" && '/' in it.path }.sortedBy { it.path.count { value -> value == '/' } }.forEach { entry ->
            val parent = documents[entry.path.substringBeforeLast('/')] ?: throw LanException("接收目录结构无效。")
            documents[entry.path] = parent.createDirectory(entry.path.substringAfterLast('/')) ?: throw LanException("无法创建接收目录。")
        }
    }

    fun open(entry: LanEntry): OutputStream {
        val document = documents[entry.path] ?: run {
            val parentPath = entry.path.substringBeforeLast('/', "")
            val parent = if (parentPath.isEmpty()) root else documents[parentPath] ?: throw LanException("接收目录结构无效。")
            val name = entry.path.substringAfterLast('/')
            parent.createFile(mime(name), name)?.also { documents[entry.path] = it } ?: throw LanException("无法创建接收文件。")
        }
        return resolver.openOutputStream(document.uri, "wt") ?: throw LanException("无法写入接收文件。")
    }

    fun deleteCreated() { createdTop.forEach { runCatching { it.delete() } } }
    private fun available(name: String): String { if (root.findFile(name) == null) return name; val base = name.substringBeforeLast('.', name); val extension = if ('.' in name) ".${name.substringAfterLast('.')}" else ""; var index = 1; while (root.findFile("$base ($index)$extension") != null) index++; return "$base ($index)$extension" }
    private fun mime(name: String) = MimeTypeMap.getSingleton().getMimeTypeFromExtension(name.substringAfterLast('.', "").lowercase()) ?: "application/octet-stream"
}
