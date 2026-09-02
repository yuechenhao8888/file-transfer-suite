package xyz.v987168.myapplication.core

import android.content.Context
import android.os.Build
import com.google.gson.Gson
import java.util.UUID

class SettingsStore(context: Context) {
    private val preferences = context.getSharedPreferences("wifi-direct-transfer", Context.MODE_PRIVATE)
    private val gson = Gson()

    fun load(): DirectSettings {
        val fallback = DirectSettings(Build.MODEL.trim().ifEmpty { "Android" }, UUID.randomUUID().toString().replace("-", ""))
        return try {
            val json = preferences.getString("settings", null) ?: return fallback
            gson.fromJson(json, DirectSettings::class.java).takeIf { it.deviceId.length == 32 && it.deviceId.all(Char::isLetterOrDigit) && it.deviceName.isNotBlank() } ?: fallback
        } catch (_: Exception) { fallback }
    }

    fun save(settings: DirectSettings): DirectSettings {
        val name = settings.deviceName.trim()
        if (name.isEmpty() || name.length > 100 || name.any(Char::isISOControl)) throw DirectException("设备名称无效。")
        val value = settings.copy(deviceName = name, knownDevices = settings.knownDevices.distinctBy { it.deviceId })
        preferences.edit().putString("settings", gson.toJson(value)).apply()
        return value
    }
}
