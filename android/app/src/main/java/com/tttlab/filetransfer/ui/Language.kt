package com.tttlab.filetransfer.ui

import android.content.res.Configuration
import android.view.ContextThemeWrapper
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.remember
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalLayoutDirection
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.LayoutDirection
import com.tttlab.filetransfer.R
import com.tttlab.filetransfer.core.Notice
import com.tttlab.filetransfer.core.NoticeCode
import com.tttlab.filetransfer.ui.theme.FileTransferTheme
import java.util.Locale

@Composable
fun AppLanguage(chinese: Boolean, content: @Composable () -> Unit) {
    val context = LocalContext.current
    val current = LocalConfiguration.current
    val configuration = remember(current, chinese) {
        Configuration(current).apply {
            setLocale(if (chinese) Locale.SIMPLIFIED_CHINESE else Locale.ENGLISH)
        }
    }
    val localized = remember(context, configuration) {
        ContextThemeWrapper(context, 0).apply { applyOverrideConfiguration(configuration) }
    }
    CompositionLocalProvider(
        LocalContext provides localized,
        LocalConfiguration provides configuration,
        LocalLayoutDirection provides LayoutDirection.Ltr
    ) {
        FileTransferTheme(content)
    }
}

@Composable
fun Notice.resolve(): String {
    val id = when (code) {
        NoticeCode.DETAIL -> return diagnostic(value.orEmpty())
        NoticeCode.INBOX_SET -> R.string.inbox_set
        NoticeCode.INBOX_SAVED -> R.string.inbox_saved
        NoticeCode.SAVED -> R.string.saved
        NoticeCode.SUBMITTING -> R.string.submitting
        NoticeCode.WAITING_APPROVAL -> R.string.waiting_approval
        NoticeCode.AUTHORIZED -> R.string.authorized
        NoticeCode.SERVER_AUTHORIZED -> R.string.server_authorized
        NoticeCode.AUTH_FAILED -> R.string.auth_failed
        NoticeCode.CANCELLED -> R.string.cancelled
        NoticeCode.AUTH_CLEARED -> R.string.auth_cleared
        NoticeCode.NO_CURRENT_WIFI -> R.string.no_current_wifi
        NoticeCode.TRUSTED_NETWORK -> R.string.trusted_network
        NoticeCode.CHOOSE_INBOX_FIRST -> R.string.choose_inbox_first
        NoticeCode.CANNOT_START -> R.string.cannot_start
        NoticeCode.DISCONNECTED -> R.string.disconnected
        NoticeCode.ADD_FIRST -> R.string.add_first
        NoticeCode.SEND_FAILED -> R.string.send_failed
        NoticeCode.TEXT_SENT -> R.string.text_sent
        NoticeCode.TEXT_FAILED -> R.string.text_failed
        NoticeCode.WAITING -> R.string.waiting
        NoticeCode.STARTUP_FAILED -> R.string.startup_failed
        NoticeCode.SENDING -> R.string.sending
        NoticeCode.SENT -> R.string.sent
        NoticeCode.SEND_CANCELLED -> R.string.send_cancelled
        NoticeCode.RECEIVE_CANCELLED -> R.string.receive_cancelled
        NoticeCode.RETRYING -> R.string.retrying
        NoticeCode.CONNECTING_NOW -> R.string.connecting_now
        NoticeCode.RECEIVE_INTERRUPTED -> R.string.receive_interrupted
        NoticeCode.CONFIRM_PEER -> R.string.confirm_peer
        NoticeCode.CONNECTED_TO -> R.string.connected_to
        NoticeCode.RECEIVING -> R.string.receiving
        NoticeCode.VERIFICATION_FAILED -> R.string.verification_failed
        NoticeCode.RECEIVED -> R.string.received
        NoticeCode.SAVE_FAILED -> R.string.save_failed
        NoticeCode.NO_WIFI -> R.string.no_wifi
        NoticeCode.UNTRUSTED_WIFI -> R.string.untrusted_wifi
        NoticeCode.LAN_FAILED -> R.string.lan_failed
        NoticeCode.PEER_LEFT -> R.string.peer_left
        NoticeCode.CONNECTION_LOST -> R.string.connection_lost
        NoticeCode.STARTING_CONNECTION -> R.string.starting_connection
        NoticeCode.SERVER_MISSING -> R.string.server_missing
        NoticeCode.UNAUTHORIZED -> R.string.unauthorized
        NoticeCode.CONNECTION_FAILED -> R.string.connection_failed
        NoticeCode.TRANSFER_FAILED -> R.string.transfer_failed
        NoticeCode.SENDING_TEXT -> R.string.sending_text
        NoticeCode.PREPARING -> R.string.preparing
        NoticeCode.AWAIT_CONFIRMATION -> R.string.await_confirmation
        NoticeCode.AWAIT_VERIFICATION -> R.string.await_verification
        NoticeCode.TEXT_DELIVERED -> R.string.text_delivered
        NoticeCode.INTERRUPTED -> R.string.interrupted
        NoticeCode.RECEIVE_FAILED -> R.string.receive_failed
        NoticeCode.RECEIVED_TEXT -> R.string.received_text
        NoticeCode.LOST -> R.string.lost
        NoticeCode.APPROVED -> R.string.approved
        NoticeCode.PENDING_APPROVAL -> R.string.pending_approval
        NoticeCode.SERVER_FULL -> R.string.server_full
        NoticeCode.TOO_LARGE -> R.string.too_large
        NoticeCode.STORAGE_FULL -> R.string.storage_full
        NoticeCode.EXPIRED -> R.string.expired
        NoticeCode.DELETED -> R.string.deleted
        NoticeCode.NOT_FOUND -> R.string.not_found
        NoticeCode.REPLACED -> R.string.replaced
        NoticeCode.NO_PAYLOAD -> R.string.no_payload
        NoticeCode.NO_COMMIT -> R.string.no_commit
        NoticeCode.DENIED -> R.string.denied
        NoticeCode.RATE_LIMIT -> R.string.rate_limit
        NoticeCode.SERVER_ERROR -> R.string.server_error
        NoticeCode.ENROLLMENT_CLOSED -> R.string.enrollment_closed
        NoticeCode.ROOT_MISSING -> R.string.root_missing
        NoticeCode.DIRECT_UNSUPPORTED -> R.string.direct_unsupported
        NoticeCode.DIRECT_BUSY -> R.string.direct_busy
        NoticeCode.DIRECT_UNAVAILABLE -> R.string.direct_unavailable
        NoticeCode.DIRECT_CREATE_FAILED -> R.string.direct_create_failed
        NoticeCode.SCAN_PERMISSIONS -> R.string.scan_permissions
        NoticeCode.DIRECT_INIT -> R.string.direct_init
        NoticeCode.ENABLE_WIFI -> R.string.enable_wifi
        NoticeCode.BAD_DIRECT_TYPE -> R.string.bad_direct_type
        NoticeCode.LARGE_MANIFEST -> R.string.large_manifest
        NoticeCode.LARGE_MESSAGE -> R.string.large_message
        NoticeCode.DIRECT_CHUNK -> R.string.direct_chunk
        NoticeCode.DIRECT_FRAME -> R.string.direct_frame
        NoticeCode.DIRECT_INVALID -> R.string.direct_invalid
        NoticeCode.DIRECT_CONTROL -> R.string.direct_control
        NoticeCode.DIRECT_START -> R.string.direct_start
        NoticeCode.NO_PEER -> R.string.no_peer
        NoticeCode.TEXT_REJECTED -> R.string.text_rejected
        NoticeCode.BUSY -> R.string.busy
        NoticeCode.REJECTED -> R.string.rejected
        NoticeCode.FILE_INTEGRITY -> R.string.file_integrity
        NoticeCode.NO_RESPONSE -> R.string.no_response
        NoticeCode.DECLINED -> R.string.declined
        NoticeCode.HOST_IDENTITY -> R.string.host_identity
        NoticeCode.BAD_REPLY -> R.string.bad_reply
        NoticeCode.LAN_TYPE -> R.string.lan_type
        NoticeCode.LAN_CHUNK -> R.string.lan_chunk
        NoticeCode.LAN_FRAME -> R.string.lan_frame
        NoticeCode.LAN_INVALID -> R.string.lan_invalid
        NoticeCode.LAN_CONTROL -> R.string.lan_control
        NoticeCode.REJECTED_REASON -> R.string.rejected_reason
        NoticeCode.PEER_INTEGRITY -> R.string.peer_integrity
        NoticeCode.LAN_DISCOVERY -> R.string.lan_discovery
        NoticeCode.NEEDS_AUTHORIZATION -> R.string.needs_authorization
        NoticeCode.EVENT_CONNECTION -> R.string.event_connection
        NoticeCode.EVENTS_CLOSED -> R.string.events_closed
        NoticeCode.EVENTS_TIMEOUT -> R.string.events_timeout
        NoticeCode.EMPTY_RESPONSE -> R.string.empty_response
        NoticeCode.SERVER_DISCONNECTED -> R.string.server_disconnected
        NoticeCode.SERVER_UNREACHABLE -> R.string.server_unreachable
        NoticeCode.RESPONSE_INVALID -> R.string.response_invalid
        NoticeCode.REQUEST_INVALID -> R.string.request_invalid
        NoticeCode.CERTIFICATE_INCOMPLETE -> R.string.certificate_incomplete
        NoticeCode.KEY_MISSING -> R.string.key_missing
        NoticeCode.CERTIFICATE_SIGNATURE -> R.string.certificate_signature
        NoticeCode.REQUEST_EXPIRED -> R.string.request_expired
        NoticeCode.CONFIGURE_SERVER -> R.string.configure_server
        NoticeCode.NO_SERVER -> R.string.no_server
        NoticeCode.SIZE_LIMIT -> R.string.size_limit
        NoticeCode.HANDSHAKE_MISMATCH -> R.string.handshake_mismatch
        NoticeCode.TEXT_INTEGRITY -> R.string.text_integrity
        NoticeCode.PEER_SENDING -> R.string.peer_sending
        NoticeCode.HANDSHAKE_TIMEOUT -> R.string.handshake_timeout
    }
    return if (value == null) stringResource(id) else stringResource(id, value)
}

@Composable
private fun diagnostic(detail: String): String {
    val id = when (detail) {
        "Nonce 长度无效。" -> R.string.invalid_nonce
        "会话签名参数无效。" -> R.string.invalid_session
        "设备证书无效。" -> R.string.invalid_certificate
        "设备证书版本不受支持。" -> R.string.certificate_version
        "设备证书与公钥不匹配。" -> R.string.certificate_mismatch
        "对端设备证书验证失败。" -> R.string.peer_certificate
        "传输握手无效。" -> R.string.invalid_handshake
        "传输握手签名无效。" -> R.string.invalid_handshake_signature
        "加密数据无效。" -> R.string.invalid_encrypted
        "加密数据校验失败。" -> R.string.bad_encrypted
        "文件分块长度无效。" -> R.string.invalid_chunk_length
        "文件分块校验失败。" -> R.string.bad_chunk
        "局域网认证随机数无效。" -> R.string.lan_nonce
        "数据格式无效。" -> R.string.invalid_format
        "签名格式无效。" -> R.string.invalid_signature
        "公钥格式无效。" -> R.string.invalid_public_key
        "标识符无效。" -> R.string.invalid_id
        "分块参数无效。" -> R.string.invalid_chunk
        "本机身份密钥不存在。" -> R.string.missing_identity
        "本机身份私钥不可用。" -> R.string.private_key
        "设备名称必须为 1 到 100 个可见字符。" -> R.string.invalid_name
        "服务器地址格式无效。" -> R.string.invalid_server
        "服务器地址必须是有效的 HTTPS 地址（不含查询参数或锚点）。" -> R.string.bad_https
        "服务器证书指纹必须是有效的 Base64。" -> R.string.bad_base64
        "服务器证书指纹解码后必须为 32 字节。" -> R.string.bad_pin_size
        "请先选择文件或文件夹。" -> R.string.select_first
        "无法读取所选项目。" -> R.string.read_selected
        "所选项目没有名称。" -> R.string.missing_name
        "所选项目存在同名顶层路径。" -> R.string.duplicate_name
        "无法打开所选文件。" -> R.string.open_failed
        "请输入要发送的文字。" -> R.string.empty_text_input
        "文字消息包含无效字符。" -> R.string.bad_characters
        "文字消息长度不能超过 2 MiB。" -> R.string.text_limit
        "文字消息长度无效（上限 2 MiB）。" -> R.string.text_length
        "文字消息编码无效。" -> R.string.text_encoding
        "文字消息清单无效。" -> R.string.bad_text_manifest
        "文件清单无效。" -> R.string.bad_manifest
        "文件清单条目无效。" -> R.string.bad_file_entry
        "目录清单条目无效。" -> R.string.bad_folder_entry
        "文件分块索引无效。" -> R.string.bad_chunk_index
        "文件清单汇总信息无效。" -> R.string.bad_totals
        "发送过程中源文件提前结束。" -> R.string.source_ended
        "发送过程中源文件发生了变化，传输已中止。" -> R.string.source_changed
        "单次传输任务不能超过 20 GiB。" -> R.string.size_limit
        "文件清单过大。" -> R.string.manifest_large
        "文件没有名称。" -> R.string.empty_file_name
        "收件目录不可用，请重新选择。" -> R.string.inbox_unavailable
        "无法创建收件目录。" -> R.string.create_inbox
        "无法初始化接收暂存目录。" -> R.string.init_staging
        "传输编号无效。" -> R.string.invalid_transfer
        "无法创建接收暂存目录。" -> R.string.create_staging
        "文件首块顺序无效。" -> R.string.bad_order
        "当前 Wi-Fi 网络不可用。" -> R.string.wifi_unavailable
        "当前未连接 Wi-Fi。" -> R.string.wifi_disconnected
        "无法读取当前 Wi-Fi 网卡。" -> R.string.read_wifi
        "无法打开当前 Wi-Fi 网卡。" -> R.string.open_wifi
        "已停止" -> R.string.stopped
        "空消息" -> R.string.empty_message
        "服务器未提供证书。" -> R.string.no_certificate
        "服务器证书指纹不匹配。" -> R.string.wrong_fingerprint
        "不接受客户端证书。" -> R.string.no_client_cert
        "请先设置收件目录。" -> R.string.set_inbox
        else -> null
    }
    if (id != null) return stringResource(id)
    val prefix = detail.substringBefore('：')
    val value = detail.substringAfter('：', "")
    if (value.isEmpty()) return detail
    return when (prefix) {
        "找不到所选项目" -> stringResource(R.string.missing_item, value)
        "文件路径无效" -> stringResource(R.string.invalid_path, value)
        "所选项目产生了重复路径" -> stringResource(R.string.duplicate_path, value)
        "无法读取所选文件" -> stringResource(R.string.cannot_read_file, value)
        "不允许传输符号链接" -> stringResource(R.string.symlink, value)
        "文件名称无效" -> stringResource(R.string.invalid_filename, value)
        "接收内容不完整" -> stringResource(R.string.incomplete_file, value)
        "无法在收件目录创建项目" -> stringResource(R.string.create_item, value)
        "目录结构无效" -> stringResource(R.string.invalid_folder, value)
        "无法创建目录" -> stringResource(R.string.create_folder, value)
        "无法创建文件" -> stringResource(R.string.create_file, value)
        "暂存文件缺失" -> stringResource(R.string.missing_temporary, value)
        "无法写入目标文件" -> stringResource(R.string.cannot_write, value)
        "无法创建暂存子目录" -> stringResource(R.string.create_subfolder, value)
        "检测到非法越界路径" -> stringResource(R.string.outside_path, value)
        else -> detail
    }
}
