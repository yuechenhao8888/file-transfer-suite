package com.tttlab.filetransfer.core.storage

import android.content.Context
import android.os.Build
import com.tttlab.filetransfer.core.identity.Base64Url
import com.google.gson.GsonBuilder
import java.net.URI
import java.util.UUID

interface SettingsRepository {
    fun load(): AppSettings
    fun save(settings: AppSettings)
    fun update(mutate: (AppSettings) -> AppSettings): AppSettings
}

class InMemorySettingsRepository(initial: AppSettings = AppSettings()) : SettingsRepository {
    private val lock = Any()
    private var current = SettingsValidator.normalize(initial)

    override fun load(): AppSettings = synchronized(lock) { current }

    override fun save(settings: AppSettings) {
        synchronized(lock) {
            current = SettingsValidator.normalize(settings)
        }
    }

    override fun update(mutate: (AppSettings) -> AppSettings): AppSettings = synchronized(lock) {
        val next = SettingsValidator.normalize(mutate(current))
        current = next
        next
    }
}

// Single SharedPreferences store holding unified app settings as one JSON record.
class SharedPreferencesSettingsStore(context: Context) : SettingsRepository {
    private val prefs = context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
    private val gson = GsonBuilder().disableHtmlEscaping().create()
    private val lock = Any()

    override fun load(): AppSettings = synchronized(lock) {
        val raw = prefs.getString(KEY_SETTINGS, null)
        val parsed = if (raw.isNullOrBlank()) {
            AppSettings(deviceName = defaultDeviceName())
        } else {
            runCatching { gson.fromJson(raw, AppSettings::class.java) }.getOrNull()
                ?: AppSettings(deviceName = defaultDeviceName())
        }
        val normalized = SettingsValidator.normalize(parsed, defaultDeviceName())
        if (normalized.directDeviceId != parsed.directDeviceId || raw.isNullOrBlank()) {
            prefs.edit().putString(KEY_SETTINGS, gson.toJson(normalized)).apply()
        }
        normalized
    }

    override fun save(settings: AppSettings) {
        synchronized(lock) {
            val normalized = SettingsValidator.normalize(settings, defaultDeviceName())
            prefs.edit().putString(KEY_SETTINGS, gson.toJson(normalized)).apply()
        }
    }

    override fun update(mutate: (AppSettings) -> AppSettings): AppSettings = synchronized(lock) {
        val next = SettingsValidator.normalize(mutate(load()), defaultDeviceName())
        prefs.edit().putString(KEY_SETTINGS, gson.toJson(next)).apply()
        next
    }

    private fun defaultDeviceName(): String {
        val model = Build.MODEL?.trim().orEmpty()
        return if (model.isNotEmpty()) model.take(64) else "Android"
    }

    companion object {
        private const val PREFS_NAME = "file_transfer_settings"
        private const val KEY_SETTINGS = "settings_v2"
    }
}

object SettingsValidator {
    fun normalize(settings: AppSettings, fallbackName: String = "Android"): AppSettings {
        val deviceName = settings.deviceName.trim().ifEmpty { fallbackName }.take(100)
        val directId = settings.directDeviceId.lowercase().takeIf { isHex32(it) }
            ?: UUID.randomUUID().toString().replace("-", "").lowercase()
        val server = settings.server.copy(
            serverUrl = settings.server.serverUrl.trim().trimEnd('/'),
            serverSpkiSha256 = settings.server.serverSpkiSha256.trim()
        )
        val networks = settings.trustedNetworks
            .filter { it.key.isNotBlank() }
            .distinctBy { it.key }
        val peers = settings.trustedLanPeers
            .filter { isHex32(it.deviceId) && it.publicKey.isNotBlank() }
            .groupBy { it.deviceId.lowercase() }
            .map { (_, list) -> list.maxBy { it.lastSeenEpochMs } }
        val directDevices = settings.directKnownDevices
            .filter { isHex32(it.deviceId) }
            .groupBy { it.deviceId.lowercase() }
            .map { (_, list) -> list.maxBy { it.lastSeenEpochMs } }
        return settings.copy(
            schemaVersion = AppSettings.CURRENT_SCHEMA_VERSION,
            deviceName = deviceName,
            directDeviceId = directId,
            server = server,
            trustedNetworks = networks,
            trustedLanPeers = peers,
            directKnownDevices = directDevices
        )
    }

    fun validateDeviceName(name: String): String {
        val trimmed = name.trim()
        if (trimmed.length !in 1..100 || trimmed.any { it.isISOControl() }) {
            throw IllegalArgumentException("设备名称必须为 1 到 100 个可见字符。")
        }
        return trimmed
    }

    fun validateServerEndpoint(serverUrl: String, serverSpkiSha256: String): Pair<String, ByteArray> {
        val trimmedUrl = serverUrl.trim()
        val uri = try {
            URI(trimmedUrl)
        } catch (exception: Exception) {
            throw IllegalArgumentException("服务器地址格式无效。", exception)
        }
        if (!"https".equals(uri.scheme, ignoreCase = true) ||
            uri.host.isNullOrBlank() ||
            uri.rawQuery != null ||
            uri.rawFragment != null
        ) {
            throw IllegalArgumentException("服务器地址必须是有效的 HTTPS 地址（不含查询参数或锚点）。")
        }
        val pin = try {
            Base64Url.decodeStandardBase64(serverSpkiSha256)
        } catch (exception: Exception) {
            throw IllegalArgumentException("服务器证书指纹必须是有效的 Base64。", exception)
        }
        if (pin.size != 32) {
            throw IllegalArgumentException("服务器证书指纹解码后必须为 32 字节。")
        }
        return trimmedUrl.trimEnd('/') to pin
    }

    private fun isHex32(value: String): Boolean =
        value.length == 32 && value.all { it in '0'..'9' || it in 'a'..'f' || it in 'A'..'F' }
}
