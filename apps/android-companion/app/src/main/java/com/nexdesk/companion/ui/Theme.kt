package com.nexdesk.companion.ui

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextFieldDefaults
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextFieldColors
import androidx.compose.material3.Typography
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp

object NexColors {
    val BgCanvas = Color(0xFF080B10)
    val BgSurface = Color(0xFF0F1520)
    val BgElevated = Color(0xFF151E2C)
    val BgInput = Color(0xFF0A1018)
    val Border = Color(0xFF213044)
    val BorderStrong = Color(0xFF2E435E)

    val Cyan = Color(0xFF34E8C6)
    val CyanDim = Color(0xFF10312E)
    val CyanBorder = Color(0xFF1E5C54)

    val Blue = Color(0xFF4EA1FF)
    val BlueDim = Color(0xFF132944)
    val BlueBorder = Color(0xFF224B7A)

    val Amber = Color(0xFFF5B947)
    val AmberDim = Color(0xFF34270F)
    val AmberBorder = Color(0xFF664B1A)

    val Danger = Color(0xFFF25C69)
    val DangerDim = Color(0xFF37171E)
    val DangerBorder = Color(0xFF6A2734)

    val TextPrimary = Color(0xFFEDF3FA)
    val TextSecondary = Color(0xFF94A3B8)
    val TextMuted = Color(0xFF64748B)
}

private val NexDarkColorScheme = darkColorScheme(
    primary = NexColors.Cyan,
    onPrimary = Color(0xFF041411),
    primaryContainer = NexColors.CyanDim,
    onPrimaryContainer = NexColors.Cyan,
    secondary = NexColors.Blue,
    onSecondary = Color(0xFF061529),
    secondaryContainer = NexColors.BlueDim,
    onSecondaryContainer = NexColors.Blue,
    tertiary = NexColors.Amber,
    onTertiary = Color(0xFF1F1605),
    background = NexColors.BgCanvas,
    onBackground = NexColors.TextPrimary,
    surface = NexColors.BgSurface,
    onSurface = NexColors.TextPrimary,
    surfaceVariant = NexColors.BgElevated,
    onSurfaceVariant = NexColors.TextSecondary,
    outline = NexColors.Border,
    outlineVariant = NexColors.BorderStrong,
    error = NexColors.Danger,
    onError = Color(0xFF24070A),
    errorContainer = NexColors.DangerDim,
    onErrorContainer = NexColors.Danger,
)

private val NexTypography = Typography(
    titleLarge = TextStyle(
        fontSize = 20.sp,
        fontWeight = FontWeight.SemiBold,
        letterSpacing = (-0.3).sp,
        color = NexColors.TextPrimary,
    ),
    titleMedium = TextStyle(
        fontSize = 15.sp,
        fontWeight = FontWeight.SemiBold,
        color = NexColors.TextPrimary,
    ),
    titleSmall = TextStyle(
        fontSize = 13.sp,
        fontWeight = FontWeight.Medium,
        color = NexColors.TextPrimary,
    ),
    bodyMedium = TextStyle(
        fontSize = 14.sp,
        lineHeight = 20.sp,
        color = NexColors.TextPrimary,
    ),
    bodySmall = TextStyle(
        fontSize = 12.sp,
        lineHeight = 17.sp,
        color = NexColors.TextSecondary,
    ),
    labelMedium = TextStyle(
        fontSize = 12.sp,
        fontWeight = FontWeight.Medium,
        color = NexColors.TextSecondary,
    ),
    labelSmall = TextStyle(
        fontSize = 11.sp,
        fontWeight = FontWeight.Medium,
        fontFamily = FontFamily.Monospace,
        color = NexColors.TextSecondary,
    ),
)

@Composable
fun NexDeskTheme(content: @Composable () -> Unit) {
    MaterialTheme(
        colorScheme = NexDarkColorScheme,
        typography = NexTypography,
        content = content,
    )
}

@Composable
fun nexTextFieldColors(): TextFieldColors = OutlinedTextFieldDefaults.colors(
    focusedBorderColor = NexColors.Cyan,
    unfocusedBorderColor = NexColors.Border,
    focusedContainerColor = NexColors.BgInput,
    unfocusedContainerColor = NexColors.BgInput,
    cursorColor = NexColors.Cyan,
    focusedTextColor = NexColors.TextPrimary,
    unfocusedTextColor = NexColors.TextPrimary,
    focusedLabelColor = NexColors.Cyan,
    unfocusedLabelColor = NexColors.TextSecondary,
    focusedPlaceholderColor = NexColors.TextMuted,
    unfocusedPlaceholderColor = NexColors.TextMuted,
)

@Composable
fun NexCard(
    modifier: Modifier = Modifier,
    containerColor: Color = NexColors.BgSurface,
    borderColor: Color = NexColors.Border,
    contentPadding: Dp = 14.dp,
    content: @Composable ColumnScope.() -> Unit,
) {
    Surface(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(14.dp),
        color = containerColor,
        border = BorderStroke(1.dp, borderColor),
    ) {
        Column(
            modifier = Modifier.padding(contentPadding),
            verticalArrangement = Arrangement.spacedBy(10.dp),
            content = content,
        )
    }
}

@Composable
fun NexStatusPill(
    label: String,
    accent: Color,
    background: Color,
    border: Color = accent.copy(alpha = 0.35f),
    showDot: Boolean = false,
) {
    Row(
        modifier = Modifier
            .clip(RoundedCornerShape(999.dp))
            .background(background)
            .border(1.dp, border, RoundedCornerShape(999.dp))
            .padding(horizontal = 9.dp, vertical = 4.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        if (showDot) {
            Box(
                modifier = Modifier
                    .size(6.dp)
                    .clip(CircleShape)
                    .background(accent),
            )
            Spacer(modifier = Modifier.width(6.dp))
        }
        Text(
            text = label,
            color = accent,
            fontSize = 11.sp,
            fontWeight = FontWeight.Medium,
            fontFamily = FontFamily.Monospace,
        )
    }
}

@Composable
fun NexSectionHeader(
    title: String,
    trailing: String? = null,
) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .padding(top = 4.dp),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Text(
            text = title,
            style = MaterialTheme.typography.titleSmall,
            color = NexColors.TextSecondary,
        )
        if (!trailing.isNullOrBlank()) {
            Text(
                text = trailing,
                style = MaterialTheme.typography.labelSmall,
                color = NexColors.TextMuted,
            )
        }
    }
}
