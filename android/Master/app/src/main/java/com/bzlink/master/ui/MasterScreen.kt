package com.bzlink.master.ui

import android.view.KeyEvent as AndroidKeyEvent
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.KeyboardReturn
import androidx.compose.material.icons.filled.Keyboard
import androidx.compose.material.icons.filled.LinkOff
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.platform.LocalSoftwareKeyboardController
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.bzlink.master.BuildConfig
import com.bzlink.master.protocol.MouseButtonKind

private val Bg = Color(0xFF1E1F22)
private val Panel = Color(0xFF111214)
private val Accent = Color(0xFF4EA1FF)
private val Fg = Color(0xFFE8E8E8)
private val Muted = Color(0xFF9AA0A6)

/** Past vertical mid so the code field clears a top punch-hole / front camera. */
private val CodeBandOffsetY = 56.dp

@Composable
fun MasterApp(viewModel: SessionViewModel) {
    MaterialTheme(colorScheme = darkColorScheme(primary = Accent, background = Bg, surface = Panel)) {
        val state by viewModel.ui.collectAsState()
        MasterScreen(
            state = state,
            onCodeChanged = viewModel::onCodeChanged,
            onConnect = viewModel::connect,
            onDisconnect = viewModel::disconnect,
            onToggleKeyboard = viewModel::toggleKeyboard,
            onMove = viewModel::sendMouseMove,
            onButton = { x, y, down, button -> viewModel.sendMouseButton(x, y, down, button) },
            onWheel = viewModel::sendMouseWheel,
            onAndroidKey = viewModel::sendAndroidKey,
        )
    }
}

@Composable
fun MasterScreen(
    state: SessionUiState,
    onCodeChanged: (String) -> Unit,
    onConnect: () -> Unit,
    onDisconnect: () -> Unit,
    onToggleKeyboard: () -> Unit,
    onMove: (Int, Int) -> Unit,
    onButton: (Int, Int, Boolean, MouseButtonKind) -> Unit,
    onWheel: (Int, Int, Int) -> Unit,
    onAndroidKey: (Int, Boolean) -> Boolean,
) {
    val keyboard = LocalSoftwareKeyboardController.current
    val keyFocus = remember { FocusRequester() }

    LaunchedEffect(state.showKeyboard, state.connected) {
        if (state.connected && state.showKeyboard) {
            keyFocus.requestFocus()
            keyboard?.show()
        } else {
            keyboard?.hide()
        }
    }

    Column(
        modifier = Modifier
            .fillMaxSize()
            .background(Bg)
            .padding(12.dp),
    ) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Text(
                text = "BZ Link",
                color = Fg,
                fontSize = 22.sp,
                fontWeight = FontWeight.SemiBold,
            )
            Spacer(Modifier.weight(1f))
            if (state.connected) {
                IconButton(onClick = onToggleKeyboard) {
                    Icon(Icons.Default.Keyboard, contentDescription = "Keyboard", tint = Fg)
                }
                OutlinedButton(onClick = onDisconnect) {
                    Icon(Icons.Default.LinkOff, contentDescription = null, tint = Fg)
                    Spacer(Modifier.width(6.dp))
                    Text("Disconnect", color = Fg)
                }
            }
        }

        Text(
            text = state.status,
            color = Muted,
            fontSize = 12.sp,
            modifier = Modifier.padding(top = 8.dp, bottom = 8.dp),
        )

        Box(
            modifier = Modifier
                .weight(1f)
                .fillMaxWidth()
                .background(Panel)
                .then(
                    if (state.connected && state.showKeyboard) {
                        Modifier
                            .focusRequester(keyFocus)
                            .onPreviewKeyEvent { event ->
                                val native = event.nativeKeyEvent
                                when (native.action) {
                                    AndroidKeyEvent.ACTION_DOWN ->
                                        if (!native.isPrintingKey && native.repeatCount == 0) {
                                            onAndroidKey(native.keyCode, true)
                                        } else if (native.isPrintingKey && native.repeatCount == 0) {
                                            onAndroidKey(native.keyCode, true)
                                        } else {
                                            false
                                        }
                                    AndroidKeyEvent.ACTION_UP ->
                                        onAndroidKey(native.keyCode, false)
                                    else -> false
                                }
                            }
                    } else {
                        Modifier
                    },
                ),
        ) {
            if (state.connected) {
                RemoteDesktopView(
                    bitmap = state.frame,
                    screenWidth = state.screenWidth,
                    screenHeight = state.screenHeight,
                    onMove = onMove,
                    onButton = onButton,
                    onWheel = onWheel,
                    modifier = Modifier.fillMaxSize(),
                )
                if (state.showKeyboard) {
                    BasicTextField(
                        value = "",
                        onValueChange = { text ->
                            text.forEach { ch ->
                                val code = charToAndroidKeyCode(ch)
                                if (code != null) {
                                    onAndroidKey(code, true)
                                    onAndroidKey(code, false)
                                }
                            }
                        },
                        modifier = Modifier
                            .height(1.dp)
                            .width(1.dp)
                            .focusRequester(keyFocus),
                        keyboardOptions = KeyboardOptions(imeAction = ImeAction.Default),
                    )
                }
            } else {
                // Hint above the mid band.
                Text(
                    text = "Enter Client 4-digit code",
                    color = Muted,
                    fontSize = 13.sp,
                    modifier = Modifier
                        .align(Alignment.Center)
                        .offset(y = CodeBandOffsetY - 48.dp),
                )

                // Code field: horizontally centered, slightly past vertical middle (below notch).
                BasicTextField(
                    value = state.code,
                    onValueChange = onCodeChanged,
                    singleLine = true,
                    textStyle = TextStyle(
                        color = Fg,
                        fontSize = 22.sp,
                        fontFamily = FontFamily.Monospace,
                        textAlign = TextAlign.Center,
                    ),
                    cursorBrush = SolidColor(Accent),
                    keyboardOptions = KeyboardOptions(
                        keyboardType = KeyboardType.NumberPassword,
                        imeAction = ImeAction.Go,
                    ),
                    keyboardActions = KeyboardActions(onGo = { onConnect() }),
                    modifier = Modifier
                        .align(Alignment.Center)
                        .offset(y = CodeBandOffsetY)
                        .width(120.dp)
                        .background(Bg, RoundedCornerShape(8.dp))
                        .padding(horizontal = 12.dp, vertical = 12.dp),
                    decorationBox = { inner ->
                        Box(contentAlignment = Alignment.Center) {
                            if (state.code.isEmpty()) {
                                Text("Code", color = Muted, fontSize = 16.sp)
                            }
                            inner()
                        }
                    },
                )

                // Square Enter / return button pinned to the far right on the same band.
                Button(
                    onClick = onConnect,
                    enabled = !state.connecting && state.code.length == 4,
                    colors = ButtonDefaults.buttonColors(containerColor = Accent),
                    shape = RoundedCornerShape(10.dp),
                    contentPadding = PaddingValues(0.dp),
                    modifier = Modifier
                        .align(Alignment.CenterEnd)
                        .offset(y = CodeBandOffsetY)
                        .padding(end = 12.dp)
                        .size(52.dp),
                ) {
                    if (state.connecting) {
                        Text("…", color = Fg, fontSize = 18.sp)
                    } else {
                        Icon(
                            imageVector = Icons.AutoMirrored.Filled.KeyboardReturn,
                            contentDescription = "Connect",
                            tint = Fg,
                            modifier = Modifier.size(26.dp),
                        )
                    }
                }

                Text(
                    text = "Broker: wss://bz-link.fly.dev/ws",
                    color = Muted.copy(alpha = 0.7f),
                    fontSize = 11.sp,
                    modifier = Modifier
                        .align(Alignment.BottomCenter)
                        .padding(bottom = 28.dp),
                )
            }

            Text(
                text = "v${BuildConfig.VERSION_NAME}",
                color = Muted.copy(alpha = 0.55f),
                fontSize = 10.sp,
                modifier = Modifier
                    .align(Alignment.BottomEnd)
                    .padding(8.dp),
            )
        }
    }
}

private fun charToAndroidKeyCode(ch: Char): Int? {
    val c = ch.uppercaseChar()
    return when (c) {
        in 'A'..'Z' -> AndroidKeyEvent.KEYCODE_A + (c - 'A')
        in '0'..'9' -> AndroidKeyEvent.KEYCODE_0 + (c - '0')
        ' ' -> AndroidKeyEvent.KEYCODE_SPACE
        '\n' -> AndroidKeyEvent.KEYCODE_ENTER
        else -> null
    }
}
