package com.bzlink.master.session

import android.graphics.Bitmap
import android.util.Log
import com.bzlink.master.codec.FrameDecoder
import com.bzlink.master.codec.FrameDecoderRouter
import com.bzlink.master.protocol.BrokerProtocol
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
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.channels.Channel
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
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Broker WebSocket remote session matching Windows BzLink.Master.RemoteSession
 * ConnectWithCodeAsync + framed binary protocol.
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
    private val client = OkHttpClient.Builder()
        .pingInterval(20, TimeUnit.SECONDS)
        .readTimeout(0, TimeUnit.MILLISECONDS)
        .build()

    private var webSocket: WebSocket? = null
    private val paired = AtomicBoolean(false)
    private val sessionActive = AtomicBoolean(false)
    private var receiveJob: Job? = null

    private val inbound = Channel<WsEvent>(Channel.UNLIMITED)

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

    suspend fun connectWithCode(brokerWsUrl: String, codeRaw: String) {
        disconnect()
        val code = codeRaw.trim()
        require(code.length == 4 && code.all { it.isDigit() }) {
            "Enter a 4-digit pairing code."
        }

        _status.value = "Connecting to broker…"
        paired.set(false)
        sessionActive.set(false)

        val opened = CompletableDeferred<Unit>()
        val failure = CompletableDeferred<Throwable>()

        val listener = object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                opened.complete(Unit)
            }

            override fun onMessage(webSocket: WebSocket, text: String) {
                inbound.trySend(WsEvent.Text(text))
            }

            override fun onMessage(webSocket: WebSocket, bytes: ByteString) {
                inbound.trySend(WsEvent.Binary(bytes.toByteArray()))
            }

            override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
                inbound.trySend(WsEvent.Closed)
                webSocket.close(1000, null)
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                inbound.trySend(WsEvent.Closed)
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                if (!opened.isCompleted) opened.completeExceptionally(t)
                if (!failure.isCompleted) failure.complete(t)
                inbound.trySend(WsEvent.Failed(t))
            }
        }

        val request = Request.Builder().url(brokerWsUrl).build()
        val ws = client.newWebSocket(request, listener)
        webSocket = ws

        try {
            opened.await()
            ws.send(BrokerProtocol.masterHello(code))

            // Wait for paired (or error) text event — same as Windows Master.
            while (true) {
                when (val ev = inbound.receive()) {
                    is WsEvent.Text -> {
                        val brokerEvent = BrokerProtocol.parseEvent(ev.text)
                        when (brokerEvent.type) {
                            "error" -> throw IllegalStateException(
                                brokerEvent.message ?: "Pairing failed.",
                            )
                            "paired" -> {
                                _status.value =
                                    "Paired with ${brokerEvent.machineName ?: "Client"} via broker."
                                paired.set(true)
                            }
                            else -> continue
                        }
                        break
                    }
                    is WsEvent.Closed -> throw IllegalStateException("Broker closed before pairing.")
                    is WsEvent.Failed -> throw ev.error
                    is WsEvent.Binary -> continue // ignore until paired
                }
            }

            completeHandshake()
            _connected.value = true
            receiveJob = scope.launch { receiveLoop() }
        } catch (t: Throwable) {
            cleanupSocket()
            _connected.value = false
            _status.value = "Pairing failed: ${t.message}"
            throw t
        }
    }

    private suspend fun completeHandshake() {
        while (true) {
            when (val ev = inbound.receive()) {
                is WsEvent.Binary -> {
                    val (type, payload) = FramedMessage.decode(ev.data)
                    if (type != MessageType.Hello) {
                        throw IllegalStateException("Client did not send Hello.")
                    }
                    val hello = HelloMessage.decode(payload)
                    machineName = hello.machineName
                    screenWidth = hello.screenWidth
                    screenHeight = hello.screenHeight

                    val ack = HelloAckMessage(true, preferredCodec, "ok")
                    sendRaw(MessageType.HelloAck, ack.encode())
                    sessionActive.set(true)
                    _status.value =
                        "Connected to $machineName (${screenWidth}x$screenHeight), codec $preferredCodec"
                    return
                }
                is WsEvent.Text -> continue
                is WsEvent.Closed -> throw IllegalStateException("Closed during handshake.")
                is WsEvent.Failed -> throw ev.error
            }
        }
    }

    private suspend fun receiveLoop() {
        try {
            while (scope.isActive) {
                when (val ev = inbound.receive()) {
                    is WsEvent.Binary -> {
                        val (type, payload) = FramedMessage.decode(ev.data)
                        when (type) {
                            MessageType.Frame -> {
                                val frame = FrameMessage.decode(payload)
                                val bitmap = withContext(Dispatchers.Default) {
                                    decoder.decode(frame)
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
                    is WsEvent.Closed, is WsEvent.Failed -> break
                    is WsEvent.Text -> Unit
                }
            }
        } catch (t: Throwable) {
            Log.w(TAG, "Session receive ended", t)
            _status.value = "Session error: ${t.message}"
        } finally {
            sessionActive.set(false)
            _connected.value = false
            _status.value = "Disconnected"
            cleanupSocket()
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
            _status.value =
                "Connected to $machineName (${screenWidth}x$screenHeight), codec $preferredCodec"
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
        cleanupSocket()
        sessionActive.set(false)
        paired.set(false)
        _connected.value = false
        _status.value = "Disconnected"
    }

    private suspend fun sendRaw(type: MessageType, payload: ByteArray) {
        val ws = webSocket ?: throw IllegalStateException("Not connected.")
        if (!sessionActive.get() && type != MessageType.HelloAck && type != MessageType.Disconnect) {
            // Allow HelloAck during handshake; require active session for input/clipboard.
            if (type == MessageType.Clipboard || type == MessageType.ClipboardRequest) {
                throw IllegalStateException("Session not active.")
            }
        }
        val frame = FramedMessage.encode(type, payload)
        sendMutex.withLock {
            val ok = ws.send(ByteString.of(*frame))
            if (!ok) throw IllegalStateException("WebSocket send failed (buffer full or closed).")
        }
    }

    private fun cleanupSocket() {
        try {
            webSocket?.close(1000, "bye")
        } catch (_: Throwable) {
        }
        webSocket = null
        while (inbound.tryReceive().isSuccess) {
            // drain
        }
    }

    fun close() {
        scope.launch {
            disconnect()
            decoder.release()
            scope.cancel()
        }
        client.dispatcher.executorService.shutdown()
    }

    private sealed interface WsEvent {
        data class Text(val text: String) : WsEvent
        data class Binary(val data: ByteArray) : WsEvent
        data object Closed : WsEvent
        data class Failed(val error: Throwable) : WsEvent
    }

    companion object {
        private const val TAG = "BzLinkRemoteSession"
        val DefaultBrokerUrl: String = ProtocolConstants.DEFAULT_BROKER_WS
    }
}
