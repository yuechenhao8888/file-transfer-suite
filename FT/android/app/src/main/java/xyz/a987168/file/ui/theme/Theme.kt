package xyz.a987168.file.ui.theme

import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.graphics.Color

private val DarkColors = darkColorScheme(
    primary = BrandCyan,
    secondary = BrandBlue,
    background = DarkBackground,
    surface = Color(0xFF18232D),
    onPrimary = Color(0xFF062D4D)
)

private val LightColors = lightColorScheme(
    primary = BrandBlue,
    secondary = BrandBlueDark,
    background = AppBackground,
    surface = Color.White,
    onPrimary = Color.White,
    outline = Color(0xFFD7E0E7)
)

@Composable
fun FileTransferTheme(darkTheme: Boolean = isSystemInDarkTheme(), content: @Composable () -> Unit) {
    MaterialTheme(colorScheme = if (darkTheme) DarkColors else LightColors, typography = Typography, content = content)
}
