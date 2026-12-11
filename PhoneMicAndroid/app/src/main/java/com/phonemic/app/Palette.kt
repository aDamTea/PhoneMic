// PhoneMic for Android - colour themes: preset palettes and a Material 3 scheme built from one hue.

package com.phonemic.app

import androidx.compose.material3.ColorScheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.ui.graphics.Color
import androidx.core.graphics.ColorUtils

/** A preset colour: the [name] shown in settings and the [hue] (0 to 360 degrees) the scheme is built from. */
data class PaletteOption(val name: String, val hue: Float)

/** Preset Material palettes; index 0 in settings means "wallpaper colours" (Material You). */
val palettes = listOf(
    PaletteOption("Purple", 270f),
    PaletteOption("Blue", 220f),
    PaletteOption("Teal", 178f),
    PaletteOption("Green", 135f),
    PaletteOption("Orange", 28f),
    PaletteOption("Pink", 330f),
    PaletteOption("Red", 4f)
)

/** A colour from hue (any number of degrees, wrapped to 0..360), saturation and lightness (0..1). */
private fun hsl(hue: Float, saturation: Float, lightness: Float): Color =
    Color(ColorUtils.HSLToColor(floatArrayOf(((hue % 360f) + 360f) % 360f, saturation, lightness)))

/** The colour of a palette's round sample in settings. */
fun swatchColor(hue: Float): Color = hsl(hue, 0.55f, 0.55f)

/** Index of "your own colour" in the palette setting. */
val customPaletteIndex get() = palettes.size + 1

/**
 * Builds a tonal Material 3 colour scheme around one hue.
 * [vivid] scales the accent colours, [tint] scales how much colour backgrounds and text carry,
 * [black] makes the dark theme's backgrounds pure black.
 */
fun seedColorScheme(hue: Float, dark: Boolean, vivid: Float = 1f, tint: Float = 1f, black: Boolean = false): ColorScheme {
    // Tertiary colours sit 60 degrees round the colour wheel from the main hue.
    val t = hue + 60f
    fun a(s: Float, l: Float, h: Float = hue) = hsl(h, (s * vivid).coerceIn(0f, 1f), l)   // accents
    fun n(s: Float, l: Float) = hsl(hue, (s * tint).coerceIn(0f, 1f), l)                   // neutrals
    return if (!dark) {
        lightColorScheme(
            primary = a(0.48f, 0.42f),
            onPrimary = Color.White,
            primaryContainer = a(0.80f, 0.90f),
            onPrimaryContainer = a(0.65f, 0.16f),
            inversePrimary = a(0.75f, 0.80f),
            secondary = a(0.18f, 0.40f),
            onSecondary = Color.White,
            secondaryContainer = a(0.40f, 0.89f),
            onSecondaryContainer = a(0.35f, 0.16f),
            tertiary = a(0.35f, 0.40f, t),
            onTertiary = Color.White,
            tertiaryContainer = a(0.70f, 0.90f, t),
            onTertiaryContainer = a(0.60f, 0.15f, t),
            background = n(0.45f, 0.98f),
            onBackground = n(0.15f, 0.11f),
            surface = n(0.45f, 0.98f),
            onSurface = n(0.15f, 0.11f),
            surfaceVariant = n(0.25f, 0.90f),
            onSurfaceVariant = n(0.10f, 0.30f),
            surfaceTint = a(0.48f, 0.42f),
            inverseSurface = n(0.10f, 0.19f),
            inverseOnSurface = n(0.20f, 0.95f),
            outline = n(0.08f, 0.48f),
            outlineVariant = n(0.18f, 0.80f),
            surfaceBright = n(0.45f, 0.98f),
            surfaceDim = n(0.20f, 0.87f),
            surfaceContainerLowest = Color.White,
            surfaceContainerLow = n(0.40f, 0.965f),
            surfaceContainer = n(0.35f, 0.945f),
            surfaceContainerHigh = n(0.30f, 0.925f),
            surfaceContainerHighest = n(0.28f, 0.90f)
        )
    } else {
        darkColorScheme(
            primary = a(0.75f, 0.80f),
            onPrimary = a(0.60f, 0.19f),
            primaryContainer = a(0.48f, 0.30f),
            onPrimaryContainer = a(0.80f, 0.90f),
            inversePrimary = a(0.48f, 0.42f),
            secondary = a(0.25f, 0.78f),
            onSecondary = a(0.25f, 0.18f),
            secondaryContainer = a(0.22f, 0.27f),
            onSecondaryContainer = a(0.40f, 0.90f),
            tertiary = a(0.55f, 0.80f, t),
            onTertiary = a(0.45f, 0.18f, t),
            tertiaryContainer = a(0.35f, 0.28f, t),
            onTertiaryContainer = a(0.70f, 0.90f, t),
            background = n(0.14f, if (black) 0f else 0.07f),
            onBackground = n(0.18f, 0.90f),
            surface = n(0.14f, if (black) 0f else 0.07f),
            onSurface = n(0.18f, 0.90f),
            surfaceVariant = n(0.10f, 0.28f),
            onSurfaceVariant = n(0.10f, 0.78f),
            surfaceTint = a(0.75f, 0.80f),
            inverseSurface = n(0.18f, 0.90f),
            inverseOnSurface = n(0.10f, 0.19f),
            outline = n(0.07f, 0.58f),
            outlineVariant = n(0.08f, 0.30f),
            surfaceBright = n(0.10f, 0.22f),
            surfaceDim = n(0.14f, if (black) 0f else 0.07f),
            surfaceContainerLowest = n(0.14f, if (black) 0f else 0.05f),
            surfaceContainerLow = n(0.13f, if (black) 0.05f else 0.10f),
            surfaceContainer = n(0.13f, if (black) 0.07f else 0.12f),
            surfaceContainerHigh = n(0.12f, if (black) 0.11f else 0.16f),
            surfaceContainerHighest = n(0.12f, if (black) 0.15f else 0.20f)
        )
    }
}
