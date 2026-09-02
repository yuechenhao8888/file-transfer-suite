package xyz.q987168.myapplication.core

import android.content.Context
import android.os.Build
import com.google.gson.Gson
import java.util.UUID

class SettingsStore(context: Context) {
    private val preferences = context.getSharedPreferences("trusted-lan-transfer", Context.MODE_PRIVATE)
    private val gson = Gson()

    fun load(): LanSettings {
        val fallback = LanSettings(Build.MODEL.trim().ifEmpty { "Android" }, UUID.randomUUID().toString().replace("-", ""))
        val json = preferences.getString("settings", null) ?: return fallback
        return try {
            val value = gson.fromJson(json, LanSettings::class.java)
            if (value.deviceId.length != 32 || value.deviceName.isBlank()) fallback else value
        } catch (_: Exception) { fallback }
    }

    fun save(settings: LanSettings): LanSettings {
        val name = settings.deviceName.trim()
        if (name.isEmpty() || name.length > 100 || name.any(Char::isISOControl)) throw LanException("设备名称无效。")
        val value = settings.copy(deviceName = name, trustedNetworks = settings.trustedNetworks.distinctBy { it.key })
        preferences.edit().putString("settings", gson.toJson(value)).apply()
        return value
    }
}
