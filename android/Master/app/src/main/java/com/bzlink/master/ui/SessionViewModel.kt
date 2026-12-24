package com.bzlink.master.ui

import android.app.Application
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.graphics.Bitmap
import android.net.Uri
import android.util.Log
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.bzlink.master.input.WindowsVkMapper
import com.bzlink.master.protocol.MouseButtonKind
import com.bzlink.master.protocol.ProtocolConstants
import com.bzlink.master.protocol.StreamQuality
import com.bzlink.master.session.ConnectionErrors
import com.bzlink.master.session.DirectEndpoint
import com.bzlink.master.session.RemoteSession
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch

enum class ActiveTransfer {
    None,
    Upload,
    Download,
}

data class SessionUiState(
    /** Default Tailscale CGNAT prefix; user completes octets or clears for LAN. */
    val host: String = "100.",
    val port: String = ProtocolConstants.SESSION_PORT.toString(),
    val status: String = "",
    val connected: Boolean = false,
    val connecting: Boolean = false,
    val frame: Bitmap? = null,
    val screenWidth: Int = 0,
    val screenHeight: Int = 0,
    val showKeyboard: Boolean = false,
    val selectMode: Boolean = false,
    val selectedQuality: StreamQuality = StreamQuality.Better,
    val activeTransfer: ActiveTransfer = ActiveTransfer.None,
)

class SessionViewModel(app: Application) : AndroidViewModel(app) {
    // Keep a single Application ctor so ViewModelProvider can reflectively
    // instantiate this AndroidViewModel (extra default params break launch).
    private var session: RemoteSession? = null
    private var transferJob: Job? = null

    private val _ui = MutableStateFlow(
        SessionUiState(
            host = "100.",
            status = "Enter Tailscale/LAN host + Connect.",
        ),
    )
    val ui: StateFlow<SessionUiState> = _ui.asStateFlow()

    fun onHostChanged(value: String) {
        _ui.value = _ui.value.copy(host = value.trim())
    }

    fun onPortChanged(value: String) {
        val filtered = value.filter { it.isDigit() }.take(5)
        _ui.value = _ui.value.copy(port = filtered)
    }

    fun onQualitySelected(quality: StreamQuality) {
        _ui.value = _ui.value.copy(selectedQuality = quality)
        val s = session
        if (s != null && _ui.value.connected) {
            viewModelScope.launch {
                try {
                    s.sendSetQuality(quality)
                } catch (t: Throwable) {
                    _ui.value = _ui.value.copy(
                        status = "Quality switch failed: ${ConnectionErrors.format(t)}",
                    )
                }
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
            val s = RemoteSession(preferredQuality = _ui.value.selectedQuality)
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
                selectMode = false,
                status = "Disconnected",
            )
        }
    }

    fun toggleKeyboard() {
        _ui.value = _ui.value.copy(showKeyboard = !_ui.value.showKeyboard)
    }

    fun toggleSelectMode() {
        if (!_ui.value.connected) return
        val next = !_ui.value.selectMode
        _ui.value = _ui.value.copy(
            selectMode = next,
            status = if (next) {
                "Select mode on — drag over remote text, then release."
            } else {
                "Select mode off."
            },
        )
    }

    /**
     * Copy: Ctrl+C on Client (picks up an existing remote selection), then pull
     * Client clipboard → Android. Works without Select mode when text was
     * already selected on the PC.
     */
    fun syncClipboardFromRemote() {
        if (!_ui.value.connected || session == null) {
            _ui.value = _ui.value.copy(status = "Connect first, then tap Copy to pull Client clipboard.")
            return
        }
        viewModelScope.launch {
            try {
                Log.i(TAG, "Copy: inject Ctrl+C then ClipboardRequest")
                _ui.value = _ui.value.copy(status = "Copying from Client (Ctrl+C)…")
                injectCtrlC()
                delay(100)
                session?.requestClipboard()
                _ui.value = _ui.value.copy(status = "Requested Client clipboard…")
            } catch (t: Throwable) {
                _ui.value = _ui.value.copy(
                    status = "Clipboard sync failed: ${ConnectionErrors.format(t)}",
                )
            }
        }
    }

    /**
     * After a Select-mode drag: left-drag select on Client, Ctrl+C, then pull
     * clipboard to Android.
     */
    fun completeSelectDrag(x1: Int, y1: Int, x2: Int, y2: Int) {
        if (!_ui.value.connected || session == null) return
        viewModelScope.launch {
            try {
                Log.i(TAG, "Select: left-drag ($x1,$y1)->($x2,$y2) then Ctrl+C + ClipboardRequest")
                _ui.value = _ui.value.copy(status = "Selecting on Client…")
                injectLeftDragSelect(x1, y1, x2, y2)
                delay(40)
                injectCtrlC()
                delay(100)
                session?.requestClipboard()
                _ui.value = _ui.value.copy(status = "Select done — syncing clipboard…")
            } catch (t: Throwable) {
                _ui.value = _ui.value.copy(
                    status = "Select/copy failed: ${ConnectionErrors.format(t)}",
                )
            }
        }
    }

    /** Paste: push Android clipboard text to the Windows Client. */
    fun sendClipboardToRemote() {
        if (!_ui.value.connected || session == null) {
            _ui.value = _ui.value.copy(status = "Connect first, then tap Paste to send clipboard.")
            return
        }
        viewModelScope.launch {
            val text = readLocalClipboard()
            if (text.isEmpty()) {
                _ui.value = _ui.value.copy(
                    status = "Android clipboard is empty — copy text here first, then tap Paste.",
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

    /** Upload: send one local file to Client Desktop. While active, tap again to cancel. */
    fun uploadUri(uri: Uri) {
        if (_ui.value.activeTransfer == ActiveTransfer.Upload) {
            cancelTransfer()
            return
        }
        if (!_ui.value.connected || session == null) {
            _ui.value = _ui.value.copy(status = "Connect first, then tap Upload.")
            return
        }
        if (_ui.value.activeTransfer != ActiveTransfer.None) return
        transferJob = viewModelScope.launch {
            _ui.value = _ui.value.copy(activeTransfer = ActiveTransfer.Upload)
            try {
                session?.uploadFile(getApplication(), uri)
            } catch (t: CancellationException) {
                _ui.value = _ui.value.copy(status = "Upload cancelled.")
                throw t
            } catch (t: Throwable) {
                _ui.value = _ui.value.copy(
                    status = "Upload failed: ${ConnectionErrors.format(t)}",
                )
            } finally {
                _ui.value = _ui.value.copy(activeTransfer = ActiveTransfer.None)
                transferJob = null
            }
        }
    }

    fun cancelTransfer() {
        session?.cancelFileTransfer()
        transferJob?.cancel()
    }

    /**
     * Proof/automation: connect then upload a local proof file (no SAF picker).
     * Invoked from MainActivity intent extras `proof_host` (+ optional `proof_upload`).
     * When [uploadPath] is blank or `"auto"`, writes a multi-MB file under app filesDir.
     */
    fun runProofConnectAndUpload(host: String, port: String, uploadPath: String) {
        val endpoint = try {
            DirectEndpoint.parse(host.trim(), port.trim())
        } catch (t: Throwable) {
            _ui.value = _ui.value.copy(
                status = ConnectionErrors.format(t, fallback = "Invalid proof host / port."),
            )
            return
        }
        _ui.value = _ui.value.copy(host = endpoint.host, port = endpoint.port.toString())
        viewModelScope.launch {
            // Proof runs may re-deliver intent while still connected — reset first.
            try {
                session?.disconnect()
            } catch (_: Throwable) {
            }
            session = null
            _ui.value = _ui.value.copy(
                connected = false,
                connecting = true,
                frame = null,
                status = "Connecting to ${endpoint.host}:${endpoint.port}…",
            )
            val s = RemoteSession(preferredQuality = _ui.value.selectedQuality)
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
                val path = ensureProofUploadFile(uploadPath)
                _ui.value = _ui.value.copy(activeTransfer = ActiveTransfer.Upload)
                try {
                    s.uploadFilePath(path)
                } finally {
                    _ui.value = _ui.value.copy(activeTransfer = ActiveTransfer.None)
                }
            } catch (t: CancellationException) {
                _ui.value = _ui.value.copy(
                    activeTransfer = ActiveTransfer.None,
                    status = "Upload cancelled.",
                )
                throw t
            } catch (t: Throwable) {
                _ui.value = _ui.value.copy(activeTransfer = ActiveTransfer.None)
                if (!_ui.value.connected) {
                    session = null
                    _ui.value = _ui.value.copy(
                        connecting = false,
                        connected = false,
                        frame = null,
                        status = "Connect failed: ${ConnectionErrors.format(t)}",
                    )
                } else {
                    _ui.value = _ui.value.copy(
                        status = "Upload failed: ${ConnectionErrors.format(t)}",
                    )
                }
            }
        }
    }

    private fun ensureProofUploadFile(uploadPath: String): String {
        val trimmed = uploadPath.trim()
        if (trimmed.isNotEmpty() && trimmed != "auto") {
            val existing = java.io.File(trimmed)
            if (existing.isFile) return existing.absolutePath
        }
        val file = java.io.File(getApplication<Application>().filesDir, "android-upload-big.bin")
        val want = 12L * 1024L * 1024L
        if (!file.isFile || file.length() < want) {
            file.outputStream().use { out ->
                val buf = ByteArray(1024 * 1024)
                var left = want
                while (left > 0) {
                    val n = minOf(buf.size.toLong(), left).toInt()
                    out.write(buf, 0, n)
                    left -= n
                }
            }
        }
        return file.absolutePath
    }

    /** Download: Client picks a file; save under Master Downloads. While active, tap again to cancel. */
    fun requestDownload() {
        if (_ui.value.activeTransfer == ActiveTransfer.Download) {
            cancelTransfer()
            return
        }
        if (!_ui.value.connected || session == null) {
            _ui.value = _ui.value.copy(status = "Connect first, then tap Download.")
            return
        }
        if (_ui.value.activeTransfer != ActiveTransfer.None) return
        transferJob = viewModelScope.launch {
            _ui.value = _ui.value.copy(activeTransfer = ActiveTransfer.Download)
            try {
                session?.requestDownload(getApplication())
            } catch (t: CancellationException) {
                _ui.value = _ui.value.copy(status = "Download cancelled.")
                throw t
            } catch (t: Throwable) {
                _ui.value = _ui.value.copy(
                    status = "Download failed: ${ConnectionErrors.format(t)}",
                )
            } finally {
                _ui.value = _ui.value.copy(activeTransfer = ActiveTransfer.None)
                transferJob = null
            }
        }
    }

    private suspend fun injectCtrlC() {
        val s = session ?: return
        // VK_CONTROL = 0x11, VK_C = 0x43
        val vkCtrl = 0x11.toUShort()
        val vkC = 0x43.toUShort()
        s.sendKey(vkCtrl, true)
        delay(25)
        s.sendKey(vkC, true)
        delay(25)
        s.sendKey(vkC, false)
        delay(25)
        s.sendKey(vkCtrl, false)
    }

    private suspend fun injectLeftDragSelect(x1: Int, y1: Int, x2: Int, y2: Int) {
        val s = session ?: return
        val sw = _ui.value.screenWidth.coerceAtLeast(1)
        val sh = _ui.value.screenHeight.coerceAtLeast(1)
        fun clampX(v: Int) = v.coerceIn(0, sw - 1)
        fun clampY(v: Int) = v.coerceIn(0, sh - 1)
        val ax = clampX(x1)
        val ay = clampY(y1)
        val bx = clampX(x2)
        val by = clampY(y2)
        s.sendMouseMove(ax, ay)
        delay(30)
        s.sendMouseButton(ax, ay, MouseButtonKind.Left, true)
        delay(30)
        val steps = 10
        for (i in 1..steps) {
            val x = ax + (bx - ax) * i / steps
            val y = ay + (by - ay) * i / steps
            s.sendMouseMove(x, y)
            delay(16)
        }
        s.sendMouseButton(bx, by, MouseButtonKind.Left, false)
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
                Log.i(TAG, "Clipboard from Client: ${text.length} chars")
                _ui.value = _ui.value.copy(
                    status = if (text.isEmpty()) {
                        "Client clipboard was empty."
                    } else {
                        "Copied ${text.length} chars from Client to Android clipboard."
                    },
                )
            }
        }
    }

    companion object {
        private const val TAG = "BzLinkSelect"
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
