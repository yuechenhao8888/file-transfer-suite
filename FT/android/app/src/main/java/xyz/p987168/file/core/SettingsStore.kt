package xyz.p987168.file.core

import android.content.Context
import android.os.Build
import com.google.gson.Gson

class SettingsStore(context: Context) {
    private val preferences = context.getSharedPreferences("server-transfer", Context.MODE_PRIVATE)
    private val gson = Gson()

    fun load(): ClientSettings {
        val json = preferences.getString("settings", null) ?: return ClientSettings(deviceName = Build.MODEL.trim().ifEmpty { "Android" })
        return try { gson.fromJson(json, ClientSettings::class.java) } catch (_: Exception) { ClientSettings(deviceName = Build.MODEL.trim().ifEmpty { "Android" }) }
    }

    fun save(settings: ClientSettings) {
        require(settings.serverUrl.startsWith("https://") && !settings.serverUrl.contains('?') && !settings.serverUrl.contains('#'))
        require(settings.deviceName.trim().isNotEmpty() && settings.deviceName.length <= 100 && settings.deviceName.none(Char::isISOControl))
        require(runCatching { android.util.Base64.decode(settings.serverSpkiSha256, android.util.Base64.DEFAULT).size == 32 }.getOrDefault(false))
        preferences.edit().putString("settings", gson.toJson(settings.copy(serverUrl = settings.serverUrl.trimEnd('/'), deviceName = settings.deviceName.trim()))).apply()
    }
}
