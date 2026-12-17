package com.bzlink.master.ui

import android.app.Activity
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
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ExitToApp
import androidx.compose.material.icons.automirrored.filled.KeyboardReturn
import androidx.compose.material.icons.filled.ContentCopy
import androidx.compose.material.icons.filled.ContentPaste
import androidx.compose.material.icons.filled.Keyboard
import androidx.compose.material.icons.filled.LinkOff
import androidx.compose.material.icons.filled.HighlightAlt
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.platform.LocalContext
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
import com.bzlink.master.protocol.ScreenCodec

private val Bg = Color(0xFF1E1F22)
private val Panel = Color(0xFF111214)
private val Accent = Color(0xFF4EA1FF)
private val Fg = Color(0xFFE8E8E8)
private val Muted = Color(0xFF9AA0A6)

@Composable
fun MasterApp(viewModel: SessionViewModel) {
    MaterialTheme(colorScheme = darkColorScheme(primary = Accent, background = Bg, surface = Panel)) {
        val state by viewModel.ui.collectAsState()
        MasterScreen(
            state = state,
            onCodeChanged = viewModel::onCodeChanged,
            onHostChanged = viewModel::onHostChanged,
            onPortChanged = viewModel::onPortChanged,
            onCodecSelected = viewModel::onCodecSelected,
            onConnect = viewModel::connect,
            onConnectDirect = viewModel::connectDirect,
            onDisconnect = viewModel::disconnect,
            onToggleKeyboard = viewModel::toggleKeyboard,
            onToggleSelectMode = viewModel::toggleSelectMode,
            onClipToRemote = viewModel::sendClipboardToRemote,
            onClipFromRemote = viewModel::syncClipboardFromRemote,
            onSelectComplete = viewModel::completeSelectDrag,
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
    onHostChanged: (String) -> Unit,
    onPortChanged: (String) -> Unit,
    onCodecSelected: (ScreenCodec) -> Unit,
    onConnect: () -> Unit,
    onConnectDirect: () -> Unit,
    onDisconnect: () -> Unit,
    onToggleKeyboard: () -> Unit,
    onToggleSelectMode: () -> Unit,
    onClipToRemote: () -> Unit,
    onClipFromRemote: () -> Unit,
    onSelectComplete: (Int, Int, Int, Int) -> Unit,
    onMove: (Int, Int) -> Unit,
    onButton: (Int, Int, Boolean, MouseButtonKind) -> Unit,
    onWheel: (Int, Int, Int) -> Unit,
    onAndroidKey: (Int, Boolean) -> Boolean,
) {
    val keyboard = LocalSoftwareKeyboardController.current
    val keyFocus = remember { FocusRequester() }
    val activity = LocalContext.current as? Activity
    var codecMenuOpen by remember { mutableStateOf(false) }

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
            .statusBarsPadding()
            .padding(horizontal = 12.dp, vertical = 8.dp),
    ) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(6.dp),
        ) {
            Text(
                text = "BZ Link",
                color = Fg,
                fontSize = 18.sp,
                fontWeight = FontWeight.SemiBold,
            )
            if (!state.connected) {
                Text(
                    text = "v${BuildConfig.VERSION_NAME}",
                    color = Muted,
                    fontSize = 12.sp,
                )
            }
            Spacer(Modifier.weight(1f))

            // Order: Code, Enter/connect, then codec selection.
            if (!state.connected) {
                BasicTextField(
                    value = state.code,
                    onValueChange = onCodeChanged,
                    singleLine = true,
                    textStyle = TextStyle(
                        color = Fg,
                        fontSize = 16.sp,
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
                        .width(88.dp)
                        .background(Panel, RoundedCornerShape(8.dp))
                        .padding(horizontal = 8.dp, vertical = 8.dp),
                    decorationBox = { inner ->
                        Box(contentAlignment = Alignment.Center) {
                            if (state.code.isEmpty()) {
                                Text("Code", color = Muted, fontSize = 13.sp)
                            }
                            inner()
                        }
                    },
                )
                Button(
                    onClick = onConnect,
                    enabled = !state.connecting && state.code.length == 4,
                    colors = ButtonDefaults.buttonColors(containerColor = Accent),
                    shape = RoundedCornerShape(10.dp),
                    contentPadding = PaddingValues(0.dp),
                    modifier = Modifier.size(44.dp),
                ) {
                    if (state.connecting) {
                        Text("…", color = Fg, fontSize = 16.sp)
                    } else {
                        Icon(
                            imageVector = Icons.AutoMirrored.Filled.KeyboardReturn,
                            contentDescription = "Connect",
                            tint = Fg,
                            modifier = Modifier.size(22.dp),
                        )
                    }
                }
            }

            Box {
                TextButton(
                    onClick = { codecMenuOpen = true },
                    enabled = !state.connecting,
                    contentPadding = PaddingValues(horizontal = 8.dp, vertical = 4.dp),
                ) {
                    Text(state.selectedCodec.name.uppercase(), color = Fg, fontSize = 12.sp)
                }
                DropdownMenu(
                    expanded = codecMenuOpen,
                    onDismissRequest = { codecMenuOpen = false },
                ) {
                    // Lowest → highest expected visual quality (JPEG separate; then VP8 < VP9 < AV1).
                    listOf(
                        ScreenCodec.Jpeg to "JPEG (lowest)",
                        ScreenCodec.Vp8 to "VP8",
                        ScreenCodec.Vp9 to "VP9",
                        ScreenCodec.Av1 to "AV1 (highest)",
                    ).forEach { (codec, label) ->
                        DropdownMenuItem(
                            text = { Text(label) },
                            onClick = {
                                codecMenuOpen = false
                                onCodecSelected(codec)
                            },
                        )
                    }
                }
            }

            if (state.connected) {
                // Select = drag-rectangle → Client left-drag + Ctrl+C + pull clipboard.
                // Copy = Ctrl+C (optional for existing selection) then Client → Android.
                // Paste = Android → Client.
                // Clear on-state: accent tint + filled chip behind the icon (no extra label —
                // the top bar is already dense with Copy/Paste/Keyboard/Exit).
                IconButton(
                    onClick = onToggleSelectMode,
                    modifier = if (state.selectMode) {
                        Modifier.background(Accent.copy(alpha = 0.28f), RoundedCornerShape(10.dp))
                    } else {
                        Modifier
                    },
                ) {
                    Icon(
                        Icons.Default.HighlightAlt,
                        contentDescription = if (state.selectMode) "Select mode on" else "Select mode off",
                        tint = if (state.selectMode) Accent else Fg,
                    )
                }
                IconButton(onClick = onClipFromRemote) {
                    Icon(
                        Icons.Default.ContentCopy,
                        contentDescription = "Copy: pull Client clipboard to Android",
                        tint = Fg,
                    )
                }
                IconButton(onClick = onClipToRemote) {
                    Icon(
                        Icons.Default.ContentPaste,
                        contentDescription = "Paste: send Android clipboard to Client",
                        tint = Fg,
                    )
                }
                IconButton(onClick = onToggleKeyboard) {
                    Icon(Icons.Default.Keyboard, contentDescription = "Keyboard", tint = Fg)
                }
            }

            Button(
                onClick = {
                    if (state.connected) onDisconnect()
                    activity?.finish()
                },
                colors = ButtonDefaults.buttonColors(containerColor = Panel),
                shape = RoundedCornerShape(10.dp),
                contentPadding = PaddingValues(0.dp),
                modifier = Modifier.size(44.dp),
            ) {
                Icon(
                    imageVector = Icons.AutoMirrored.Filled.ExitToApp,
                    contentDescription = "Exit",
                    tint = Fg,
                    modifier = Modifier.size(22.dp),
                )
            }
        }

        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(top = 8.dp, bottom = 8.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text(
                text = state.status,
                color = Muted,
                fontSize = 12.sp,
                modifier = Modifier.weight(1f),
                maxLines = 2,
            )
            if (state.connected) {
                Button(
                    onClick = onDisconnect,
                    colors = ButtonDefaults.buttonColors(containerColor = Panel),
                    shape = RoundedCornerShape(8.dp),
                    contentPadding = PaddingValues(0.dp),
                    modifier = Modifier.size(36.dp),
                ) {
                    Icon(
                        imageVector = Icons.Default.LinkOff,
                        contentDescription = "Disconnect",
                        tint = Fg,
                        modifier = Modifier.size(20.dp),
                    )
                }
            }
        }

        // Host/Port sit under the top bar so the soft keyboard does not cover them.
        if (!state.connected) {
            Text(
                "LAN / Tailscale (no code)",
                color = Fg,
                fontSize = 14.sp,
                fontWeight = FontWeight.SemiBold,
            )
            Spacer(modifier = Modifier.height(8.dp))
            Row(
                modifier = Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                BasicTextField(
                    value = state.host,
                    onValueChange = onHostChanged,
                    singleLine = true,
                    enabled = !state.connecting,
                    textStyle = TextStyle(color = Fg, fontSize = 14.sp),
                    cursorBrush = SolidColor(Accent),
                    keyboardOptions = KeyboardOptions(
                        keyboardType = KeyboardType.Uri,
                        imeAction = ImeAction.Next,
                    ),
                    modifier = Modifier
                        .weight(1f)
                        .background(Panel, RoundedCornerShape(8.dp))
                        .padding(horizontal = 12.dp, vertical = 12.dp),
                    decorationBox = { inner ->
                        Box {
                            if (state.host.isEmpty()) {
                                Text("100.x or host:19500", color = Muted, fontSize = 13.sp)
                            }
                            inner()
                        }
                    },
                )
                BasicTextField(
                    value = state.port,
                    onValueChange = onPortChanged,
                    singleLine = true,
                    enabled = !state.connecting,
                    textStyle = TextStyle(
                        color = Fg,
                        fontSize = 14.sp,
                        fontFamily = FontFamily.Monospace,
                        textAlign = TextAlign.Center,
                    ),
                    cursorBrush = SolidColor(Accent),
                    keyboardOptions = KeyboardOptions(
                        keyboardType = KeyboardType.Number,
                        imeAction = ImeAction.Go,
                    ),
                    keyboardActions = KeyboardActions(onGo = { onConnectDirect() }),
                    modifier = Modifier
                        .width(88.dp)
                        .background(Panel, RoundedCornerShape(8.dp))
                        .padding(horizontal = 8.dp, vertical = 12.dp),
                    decorationBox = { inner ->
                        Box(contentAlignment = Alignment.Center) {
                            if (state.port.isEmpty()) {
                                Text("Port", color = Muted, fontSize = 13.sp)
                            }
                            inner()
                        }
                    },
                )
            }
            Spacer(modifier = Modifier.height(10.dp))
            Button(
                onClick = onConnectDirect,
                enabled = !state.connecting && state.host.isNotBlank(),
                colors = ButtonDefaults.buttonColors(containerColor = Accent),
                shape = RoundedCornerShape(10.dp),
            ) {
                Text(
                    if (state.connecting) "Connecting…" else "Connect direct",
                    color = Fg,
                )
            }
            Spacer(modifier = Modifier.height(12.dp))
        }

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
                    selectMode = state.selectMode,
                    onSelectComplete = onSelectComplete,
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
                Column(
                    modifier = Modifier
                        .fillMaxSize()
                        .padding(16.dp),
                    verticalArrangement = Arrangement.Top,
                    horizontalAlignment = Alignment.Start,
                ) {
                    Text(
                        "Internet: enter the Client 4-digit code above, choose a codec, then tap Enter.",
                        color = Muted,
                        fontSize = 14.sp,
                    )
                    Spacer(modifier = Modifier.height(12.dp))
                    Text(
                        "Phone and Client PC must be on the same Tailscale account (or same LAN). Paste the Client Tailscale IP (100.x) or MagicDNS name — host:port paste is OK. Port defaults to 19500.",
                        color = Muted,
                        fontSize = 12.sp,
                    )
                    Spacer(modifier = Modifier.height(16.dp))
                    Text(
                        "Broker: wss://bz-link.fly.dev/ws",
                        color = Muted.copy(alpha = 0.7f),
                        fontSize = 12.sp,
                    )
                    Spacer(modifier = Modifier.height(8.dp))
                    Text(
                        "JPEG is recommended on Android (VP8/VP9/AV1 decode not shipped yet).",
                        color = Muted.copy(alpha = 0.7f),
                        fontSize = 11.sp,
                    )
                    Spacer(modifier = Modifier.height(8.dp))
                    Text(
                        "When connected: Select drag-copies remote text; Copy pulls PC clipboard here; Paste sends phone clipboard to PC.",
                        color = Muted.copy(alpha = 0.7f),
                        fontSize = 11.sp,
                    )
                }
            }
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
