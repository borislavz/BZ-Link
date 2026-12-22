package com.bzlink.master.session

import android.graphics.Bitmap
import android.util.Log
import com.bzlink.master.codec.FrameDecoder
import com.bzlink.master.codec.FrameDecoderRouter
import com.bzlink.master.protocol.ClipboardMessage
import com.bzlink.master.protocol.FrameMessage
import com.bzlink.master.protocol.FramedMessage
import com.bzlink.master.protocol.HelloAckMessage
import com.bzlink.master.protocol.HelloMessage
import com.bzlink.master.protocol.KeyEventMessage
import com.bzlink.master.protocol.MessageType
import com.bzlink.master.protocol.MouseButtonKind
import com.bzlink.master.protocol.MouseButtonMessage
import com.bzlink.master.protocol.MouseMoveMessage
import com.bzlink.master.protocol.MouseWheelMessage
import com.bzlink.master.protocol.ProtocolConstants
import com.bzlink.master.protocol.ScreenCodec
import com.bzlink.master.protocol.SetCodecMessage
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.InputStream
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Remote session matching Windows BzLink.Master.RemoteSession:
 * direct TCP only (LAN / Tailscale).
 */
class RemoteSession(
    private val decoder: FrameDecoder = FrameDecoderRouter(),
    preferredCodec: ScreenCodec = ScreenCodec.Jpeg,
) {
    @Volatile
    var preferredCodec: ScreenCodec = preferredCodec
        private set
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val sendMutex = Mutex()

    private var tcpSocket: Socket? = null
    private var tcpInput: InputStream? = null
    private var tcpOutput: OutputStream? = null
    private val sessionActive = AtomicBoolean(false)
    private var receiveJob: Job? = null

    private val _status = MutableStateFlow("Idle")
    val status: StateFlow<String> = _status.asStateFlow()

    private val _connected = MutableStateFlow(false)
    val connected: StateFlow<Boolean> = _connected.asStateFlow()

    private val _frame = MutableSharedFlow<Bitmap>(extraBufferCapacity = 1)
    val frames: SharedFlow<Bitmap> = _frame.asSharedFlow()

    private val _clipboard = MutableSharedFlow<String>(extraBufferCapacity = 1)
    val clipboard: SharedFlow<String> = _clipboard.asSharedFlow()

    var machineName: String = ""
        private set
    var screenWidth: Int = 0
        private set
    var screenHeight: Int = 0
        private set

    /**
     * Direct TCP connect to Client (LAN IP, Tailscale IP, or MagicDNS hostname).
     * Client must be listening on [port] (default 19500).
     * [hostRaw] may be a full paste such as `100.x.y.z:19500 (Tailscale)`.
     */
    suspend fun connectDirect(
        hostRaw: String,
        port: Int = ProtocolConstants.SESSION_PORT,
        portRaw: String? = null,
    ) {
        disconnect()
        val endpoint = DirectEndpoint.parse(hostRaw, portRaw ?: port.toString(), port)
        val host = endpoint.host
        val connectPort = endpoint.port

        _status.value = "Connecting to $host:$connectPort…"
        sessionActive.set(false)

        try {
            // Entire TCP connect + handshake must stay off the main thread
            // (viewModelScope defaults to Main; NetworkOnMainThreadException.message is often null → UI showed "null").
            withContext(Dispatchers.IO) {
                val address = java.net.InetAddress.getByName(host)
                val sock = Socket()
                sock.tcpNoDelay = true
                sock.connect(InetSocketAddress(address, connectPort), 15_000)
                sock.soTimeout = 0
                tcpSocket = sock
                tcpInput = BufferedInputStream(sock.getInputStream())
                tcpOutput = BufferedOutputStream(sock.getOutputStream())
            }

            completeHandshakeTcp()
            _connected.value = true
            receiveJob = scope.launch { receiveLoopTcp() }
        } catch (t: Throwable) {
            cleanupTransport()
            _connected.value = false
            _status.value = "Connect failed: ${ConnectionErrors.format(t)}"
            throw t
        }
    }

    private suspend fun completeHandshakeTcp() {
        val input = tcpInput ?: throw IllegalStateException("Not connected.")
        val frame = withContext(Dispatchers.IO) { FramedMessage.read(input) }
            ?: throw IllegalStateException("Client closed before Hello.")
        val (type, payload) = frame
        if (type != MessageType.Hello) {
            throw IllegalStateException("Client did not send Hello.")
        }
        applyHello(payload)
        val ack = HelloAckMessage(true, preferredCodec, "ok")
        sendRaw(MessageType.HelloAck, ack.encode())
        sessionActive.set(true)
        _status.value = "Remote: $machineName"
    }

    private fun applyHello(payload: ByteArray) {
        val hello = HelloMessage.decode(payload)
        machineName = hello.machineName
        screenWidth = hello.screenWidth
        screenHeight = hello.screenHeight
    }

    private suspend fun receiveLoopTcp() {
        val input = tcpInput ?: return
        try {
            while (scope.isActive) {
                val frame = withContext(Dispatchers.IO) { FramedMessage.read(input) } ?: break
                val (type, payload) = frame
                when (type) {
                    MessageType.Frame -> {
                        val msg = FrameMessage.decode(payload)
                        val bitmap = withContext(Dispatchers.Default) {
                            decoder.decode(msg)
                        }
                        if (bitmap != null) {
                            _frame.emit(bitmap)
                        }
                    }
                    MessageType.Clipboard -> {
                        _clipboard.emit(ClipboardMessage.decode(payload).text)
                    }
                    MessageType.Disconnect -> break
                    else -> Unit
                }
            }
        } catch (t: Throwable) {
            Log.w(TAG, "TCP session receive ended", t)
            _status.value = "Session error: ${ConnectionErrors.format(t)}"
        } finally {
            sessionActive.set(false)
            _connected.value = false
            _status.value = "Disconnected"
            cleanupTransport()
        }
    }

    suspend fun sendMouseMove(x: Int, y: Int) =
        sendRaw(MessageType.MouseMove, MouseMoveMessage(x, y).encode())

    suspend fun sendMouseButton(x: Int, y: Int, button: MouseButtonKind, isDown: Boolean) =
        sendRaw(MessageType.MouseButton, MouseButtonMessage(x, y, button, isDown).encode())

    suspend fun sendMouseWheel(x: Int, y: Int, delta: Int) =
        sendRaw(MessageType.MouseWheel, MouseWheelMessage(x, y, delta).encode())

    suspend fun sendKey(virtualKey: UShort, isDown: Boolean) =
        sendRaw(MessageType.KeyEvent, KeyEventMessage(virtualKey, isDown).encode())

    suspend fun sendClipboard(text: String) =
        sendRaw(MessageType.Clipboard, ClipboardMessage(text).encode())

    suspend fun requestClipboard() =
        sendRaw(MessageType.ClipboardRequest, ByteArray(0))

    suspend fun sendSetCodec(codec: ScreenCodec) {
        preferredCodec = codec
        sendRaw(MessageType.SetCodec, SetCodecMessage(codec).encode())
        if (sessionActive.get() && machineName.isNotEmpty()) {
            _status.value = "Remote: $machineName"
        }
    }

    suspend fun disconnect() {
        try {
            if (_connected.value || sessionActive.get()) {
                sendRaw(MessageType.Disconnect, ByteArray(0))
            }
        } catch (_: Throwable) {
            // best effort
        }
        receiveJob?.cancel()
        receiveJob = null
        cleanupTransport()
        sessionActive.set(false)
        _connected.value = false
        _status.value = "Disconnected"
    }

    private suspend fun sendRaw(type: MessageType, payload: ByteArray) {
        if (!sessionActive.get() && type != MessageType.HelloAck && type != MessageType.Disconnect) {
            if (type == MessageType.Clipboard || type == MessageType.ClipboardRequest) {
                throw IllegalStateException("Session not active.")
            }
        }
        val out = tcpOutput ?: throw IllegalStateException("Not connected.")
        sendMutex.withLock {
            withContext(Dispatchers.IO) {
                FramedMessage.write(out, type, payload)
            }
        }
    }

    private fun cleanupTransport() {
        try {
            tcpSocket?.close()
        } catch (_: Throwable) {
        }
        tcpSocket = null
        tcpInput = null
        tcpOutput = null
    }

    fun close() {
        scope.launch {
            disconnect()
            decoder.release()
            scope.cancel()
        }
    }

    companion object {
        private const val TAG = "BzLinkRemoteSession"
    }
}
