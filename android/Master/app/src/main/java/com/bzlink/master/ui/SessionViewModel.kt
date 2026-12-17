package com.bzlink.master.ui

import android.app.Application
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.graphics.Bitmap
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.bzlink.master.input.WindowsVkMapper
import com.bzlink.master.protocol.MouseButtonKind
import com.bzlink.master.protocol.ProtocolConstants
import com.bzlink.master.protocol.ScreenCodec
import com.bzlink.master.session.ConnectionErrors
import com.bzlink.master.session.DirectEndpoint
import com.bzlink.master.session.RemoteSession
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch

data class SessionUiState(
    val code: String = "",
    val host: String = "",
    val port: String = ProtocolConstants.SESSION_PORT.toString(),
    val status: String = "",
    val connected: Boolean = false,
    val connecting: Boolean = false,
    val frame: Bitmap? = null,
    val screenWidth: Int = 0,
    val screenHeight: Int = 0,
    val showKeyboard: Boolean = false,
    val selectedCodec: ScreenCodec = ScreenCodec.Jpeg,
)

class SessionViewModel(app: Application) : AndroidViewModel(app) {
    // Keep a single Application ctor so ViewModelProvider can reflectively
    // instantiate this AndroidViewModel (extra default params break launch).
    private val brokerUrl: String = RemoteSession.DefaultBrokerUrl
    private var session: RemoteSession? = null

    private val _ui = MutableStateFlow(
        SessionUiState(status = "Enter a 4-digit code, or Tailscale/LAN host + Connect direct."),
    )
    val ui: StateFlow<SessionUiState> = _ui.asStateFlow()

    fun onCodeChanged(value: String) {
        val filtered = value.filter { it.isDigit() }.take(4)
        _ui.value = _ui.value.copy(code = filtered)
    }

    fun onHostChanged(value: String) {
        _ui.value = _ui.value.copy(host = value.trim())
    }

    fun onPortChanged(value: String) {
        val filtered = value.filter { it.isDigit() }.take(5)
        _ui.value = _ui.value.copy(port = filtered)
    }

    fun onCodecSelected(codec: ScreenCodec) {
        _ui.value = _ui.value.copy(selectedCodec = codec)
        val s = session
        if (s != null && _ui.value.connected) {
            viewModelScope.launch {
                try {
                    s.sendSetCodec(codec)
                } catch (t: Throwable) {
                    _ui.value = _ui.value.copy(
                        status = "Codec switch failed: ${ConnectionErrors.format(t)}",
                    )
                }
            }
        }
    }

    fun connect() {
        val code = _ui.value.code
        if (_ui.value.connecting || _ui.value.connected) return
        viewModelScope.launch {
            _ui.value = _ui.value.copy(connecting = true, status = "Connecting to broker…")
            val s = RemoteSession(preferredCodec = _ui.value.selectedCodec)
            session = s
            collectSession(s)
            try {
                s.connectWithCode(brokerUrl, code)
                _ui.value = _ui.value.copy(
                    connecting = false,
                    connected = true,
                    screenWidth = s.screenWidth,
                    screenHeight = s.screenHeight,
                    status = s.status.value,
                )
            } catch (t: Throwable) {
                session = null
                _ui.value = _ui.value.copy(
                    connecting = false,
                    connected = false,
                    frame = null,
                    status = "Pairing failed: ${ConnectionErrors.format(t)}",
                )
            }
        }
    }

    fun connectDirect() {
        if (_ui.value.connecting || _ui.value.connected) return
        val hostRaw = _ui.value.host.trim()
        val portText = _ui.value.port.trim()
        if (hostRaw.isEmpty()) {
            _ui.value = _ui.value.copy(status = "Enter Tailscale IP, MagicDNS name, or LAN host.")
            return
        }
        val endpoint = try {
            DirectEndpoint.parse(hostRaw, portText)
        } catch (t: Throwable) {
            _ui.value = _ui.value.copy(
                status = ConnectionErrors.format(t, fallback = "Invalid host / port."),
            )
            return
        }
        // Normalize UI so a paste like "100.x:19500 (Tailscale)" becomes host + port fields.
        _ui.value = _ui.value.copy(host = endpoint.host, port = endpoint.port.toString())
        viewModelScope.launch {
            _ui.value = _ui.value.copy(
                connecting = true,
                status = "Connecting to ${endpoint.host}:${endpoint.port}…",
            )
            val s = RemoteSession(preferredCodec = _ui.value.selectedCodec)
            session = s
            collectSession(s)
            try {
                s.connectDirect(endpoint.host, endpoint.port)
                _ui.value = _ui.value.copy(
                    connecting = false,
                    connected = true,
                    screenWidth = s.screenWidth,
                    screenHeight = s.screenHeight,
                    status = s.status.value,
                )
            } catch (t: Throwable) {
                session = null
                _ui.value = _ui.value.copy(
                    connecting = false,
                    connected = false,
                    frame = null,
                    status = "Connect failed: ${ConnectionErrors.format(t)}",
                )
            }
        }
    }

    fun disconnect() {
        viewModelScope.launch {
            session?.disconnect()
            session = null
            _ui.value = _ui.value.copy(
                connected = false,
                connecting = false,
                frame = null,
                showKeyboard = false,
                status = "Disconnected",
            )
        }
    }

    fun toggleKeyboard() {
        _ui.value = _ui.value.copy(showKeyboard = !_ui.value.showKeyboard)
    }

    /** Push Android clipboard text to the Windows Client (Copy icon). */
    fun sendClipboardToRemote() {
        if (!_ui.value.connected || session == null) {
            _ui.value = _ui.value.copy(status = "Connect first, then tap Copy to send clipboard.")
            return
        }
        viewModelScope.launch {
            val text = readLocalClipboard()
            if (text.isEmpty()) {
                _ui.value = _ui.value.copy(
                    status = "Android clipboard is empty — copy text here first, then tap Copy.",
                )
                return@launch
            }
            try {
                session?.sendClipboard(text)
                _ui.value = _ui.value.copy(
                    status = "Sent ${text.length} chars to Client clipboard.",
                )
            } catch (t: Throwable) {
                _ui.value = _ui.value.copy(
                    status = "Clipboard send failed: ${ConnectionErrors.format(t)}",
                )
            }
        }
    }

    /** Request Windows Client clipboard and apply it locally (Paste icon). */
    fun requestClipboardFromRemote() {
        if (!_ui.value.connected || session == null) {
            _ui.value = _ui.value.copy(status = "Connect first, then tap Paste to fetch Client clipboard.")
            return
        }
        viewModelScope.launch {
            try {
                session?.requestClipboard()
                _ui.value = _ui.value.copy(status = "Requested Client clipboard…")
            } catch (t: Throwable) {
                _ui.value = _ui.value.copy(
                    status = "Clipboard request failed: ${ConnectionErrors.format(t)}",
                )
            }
        }
    }

    fun sendMouseMove(x: Int, y: Int) {
        viewModelScope.launch { session?.sendMouseMove(x, y) }
    }

    fun sendMouseButton(x: Int, y: Int, down: Boolean, button: MouseButtonKind = MouseButtonKind.Left) {
        viewModelScope.launch { session?.sendMouseButton(x, y, button, down) }
    }

    fun sendMouseWheel(x: Int, y: Int, delta: Int) {
        viewModelScope.launch { session?.sendMouseWheel(x, y, delta) }
    }

    fun sendAndroidKey(keyCode: Int, down: Boolean): Boolean {
        val vk = WindowsVkMapper.fromAndroidKeyCode(keyCode) ?: return false
        viewModelScope.launch { session?.sendKey(vk, down) }
        return true
    }

    private fun collectSession(s: RemoteSession) {
        viewModelScope.launch {
            s.status.collect { status ->
                _ui.value = _ui.value.copy(status = status)
            }
        }
        viewModelScope.launch {
            s.connected.collect { connected ->
                if (!connected && !_ui.value.connecting) {
                    _ui.value = _ui.value.copy(connected = false)
                }
            }
        }
        viewModelScope.launch {
            s.frames.collect { bitmap ->
                val prev = _ui.value.frame
                _ui.value = _ui.value.copy(frame = bitmap)
                if (prev != null && prev !== bitmap && !prev.isRecycled) {
                    prev.recycle()
                }
            }
        }
        viewModelScope.launch {
            s.clipboard.collect { text ->
                writeLocalClipboard(text)
                _ui.value = _ui.value.copy(
                    status = if (text.isEmpty()) {
                        "Client clipboard was empty."
                    } else {
                        "Pasted ${text.length} chars from Client into Android clipboard."
                    },
                )
            }
        }
    }

    private fun clipboardManager(): ClipboardManager =
        getApplication<Application>().getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager

    private fun readLocalClipboard(): String {
        return try {
            val clip = clipboardManager().primaryClip ?: return ""
            if (clip.itemCount <= 0) return ""
            clip.getItemAt(0).coerceToText(getApplication()).toString()
        } catch (_: Throwable) {
            ""
        }
    }

    private fun writeLocalClipboard(text: String) {
        try {
            clipboardManager().setPrimaryClip(ClipData.newPlainText("BZ Link", text))
        } catch (_: Throwable) {
            // ignore
        }
    }

    override fun onCleared() {
        session?.close()
        session = null
        super.onCleared()
    }
}
