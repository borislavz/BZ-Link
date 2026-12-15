package com.bzlink.master.ui

import android.graphics.Bitmap
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.bzlink.master.input.WindowsVkMapper
import com.bzlink.master.protocol.MouseButtonKind
import com.bzlink.master.session.RemoteSession
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch

data class SessionUiState(
    val code: String = "",
    val status: String = "",
    val connected: Boolean = false,
    val connecting: Boolean = false,
    val frame: Bitmap? = null,
    val screenWidth: Int = 0,
    val screenHeight: Int = 0,
    val showKeyboard: Boolean = false,
)

class SessionViewModel(
    private val brokerUrl: String = RemoteSession.DefaultBrokerUrl,
) : ViewModel() {
    private var session: RemoteSession? = null

    private val _ui = MutableStateFlow(SessionUiState(status = "Enter the 4-digit Client code."))
    val ui: StateFlow<SessionUiState> = _ui.asStateFlow()

    fun onCodeChanged(value: String) {
        val filtered = value.filter { it.isDigit() }.take(4)
        _ui.value = _ui.value.copy(code = filtered)
    }

    fun connect() {
        val code = _ui.value.code
        if (_ui.value.connecting || _ui.value.connected) return
        viewModelScope.launch {
            _ui.value = _ui.value.copy(connecting = true, status = "Connecting to broker…")
            val s = RemoteSession()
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
                    status = "Pairing failed: ${t.message}",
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

    fun mapToRemote(viewX: Float, viewY: Float, viewW: Float, viewH: Float): Pair<Int, Int>? {
        val s = session ?: return null
        val state = _ui.value
        val frame = state.frame ?: return null
        if (!state.connected || viewW <= 0f || viewH <= 0f) return null
        val srcW = frame.width.toFloat()
        val srcH = frame.height.toFloat()
        if (srcW <= 0f || srcH <= 0f) return null

        val scale = minOf(viewW / srcW, viewH / srcH)
        val drawW = srcW * scale
        val drawH = srcH * scale
        val offsetX = (viewW - drawW) / 2f
        val offsetY = (viewH - drawH) / 2f
        val localX = (viewX - offsetX) / scale
        val localY = (viewY - offsetY) / scale
        if (localX < 0f || localY < 0f || localX > srcW || localY > srcH) return null

        var x = (localX / srcW * s.screenWidth).toInt()
        var y = (localY / srcH * s.screenHeight).toInt()
        x = x.coerceIn(0, (s.screenWidth - 1).coerceAtLeast(0))
        y = y.coerceIn(0, (s.screenHeight - 1).coerceAtLeast(0))
        return x to y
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
    }

    override fun onCleared() {
        session?.close()
        session = null
        super.onCleared()
    }
}
