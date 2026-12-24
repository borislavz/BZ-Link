package com.bzlink.master.session

import android.graphics.Bitmap
import android.util.Log
import com.bzlink.master.codec.FrameDecoder
import com.bzlink.master.codec.FrameDecoderRouter
import android.content.Context
import android.net.Uri
import com.bzlink.master.protocol.AdaptStatusMessage
import com.bzlink.master.protocol.ClipboardMessage
import com.bzlink.master.protocol.FileAckMessage
import com.bzlink.master.protocol.FileAckStatus
import com.bzlink.master.protocol.FileChunkMessage
import com.bzlink.master.protocol.FileOfferMessage
import com.bzlink.master.protocol.FileTransferConstants
import com.bzlink.master.protocol.FileTransferDirection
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
import com.bzlink.master.protocol.NetworkStatsMessage
import com.bzlink.master.protocol.ProtocolConstants
import com.bzlink.master.protocol.QualityProfile
import com.bzlink.master.protocol.ScreenCodec
import com.bzlink.master.protocol.SetCodecMessage
import com.bzlink.master.protocol.StreamQuality
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.ensureActive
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
import kotlin.coroutines.coroutineContext
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.InputStream
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.random.Random

/**
 * Remote session matching Windows BzLink.Master.RemoteSession:
 * direct TCP only (LAN / Tailscale).
 *
 * Android decode is JPEG-only today, so quality presets still map encode budgets
 * but force [ScreenCodec.Jpeg] toward the Client.
 */
class RemoteSession(
    private val decoder: FrameDecoder = FrameDecoderRouter(),
    preferredQuality: StreamQuality = StreamQuality.Better,
) {
    @Volatile
    var preferredQuality: StreamQuality = StreamQuality.normalize(preferredQuality)
        private set

    @Volatile
    var activeCodec: ScreenCodec = ScreenCodec.Jpeg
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

    private val fileMutex = Mutex()
    private var fileAckWaiter: CompletableDeferred<FileAckMessage>? = null
    private var downloadDoneWaiter: CompletableDeferred<String>? = null
    private var incomingDownload: IncomingDownload? = null
    @Volatile
    private var activeUploadTransferId: UInt = 0u

    private var framesInWindow = 0
    private var bytesInWindow = 0L
    private var droppedInWindow = 0
    private var statsWindowStartMs = 0L
    private var currentFps = 0.0
    private var currentMbps = 0.0
    @Volatile
    private var adaptStatus: AdaptStatusMessage? = null

    var machineName: String = ""
        private set
    var screenWidth: Int = 0
        private set
    var screenHeight: Int = 0
        private set

    private fun androidProfile(): QualityProfile =
        QualityProfile.forQuality(preferredQuality, ScreenCodec.Jpeg)

    private fun buildConnectionStatus(): String {
        val fpsPart = if (currentFps > 0) String.format("%.1f FPS", currentFps) else "… FPS"
        val speedPart = if (currentMbps > 0) String.format("%.1f Mbps", currentMbps) else "… Mbps"
        val qualityPart = adaptStatus?.formatBrief() ?: "${preferredQuality.displayName} ceil"
        return "Connected to $machineName (${screenWidth}x$screenHeight), codec $activeCodec, $qualityPart, $fpsPart, $speedPart"
    }

    private fun publishConnectionStatus() {
        if (sessionActive.get() && machineName.isNotEmpty()) {
            _status.value = buildConnectionStatus()
        }
    }

    private fun noteIncomingBytes(byteCount: Int) {
        if (byteCount <= 0) return
        val now = System.nanoTime() / 1_000_000L
        if (statsWindowStartMs == 0L) statsWindowStartMs = now
        bytesInWindow += byteCount
        val elapsedSec = (now - statsWindowStartMs) / 1000.0
        if (elapsedSec < 1.0) return
        currentMbps = bytesInWindow * 8.0 / elapsedSec / 1_000_000.0
        currentFps = framesInWindow / elapsedSec
        val dropped = droppedInWindow.coerceIn(0, 0xFFFF)
        framesInWindow = 0
        bytesInWindow = 0
        droppedInWindow = 0
        statsWindowStartMs = now
        publishConnectionStatus()
        scope.launch { sendNetworkStats(currentMbps.toFloat(), dropped) }
    }

    private fun notePaintedFrame() {
        val now = System.nanoTime() / 1_000_000L
        if (statsWindowStartMs == 0L) statsWindowStartMs = now
        framesInWindow++
        val elapsedSec = (now - statsWindowStartMs) / 1000.0
        if (elapsedSec < 1.0) return
        currentFps = framesInWindow / elapsedSec
        currentMbps = bytesInWindow * 8.0 / elapsedSec / 1_000_000.0
        val dropped = droppedInWindow.coerceIn(0, 0xFFFF)
        framesInWindow = 0
        bytesInWindow = 0
        droppedInWindow = 0
        statsWindowStartMs = now
        publishConnectionStatus()
        scope.launch { sendNetworkStats(currentMbps.toFloat(), dropped) }
    }

    private suspend fun sendNetworkStats(mbps: Float, droppedFrames: Int) {
        try {
            sendRaw(MessageType.NetworkStats, NetworkStatsMessage(mbps, droppedFrames).encode())
        } catch (_: Throwable) {
            // Session may be tearing down.
        }
    }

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
        val profile = androidProfile()
        activeCodec = profile.codec
        val ack = HelloAckMessage(true, profile.codec, "ok", profile.quality)
        sendRaw(MessageType.HelloAck, ack.encode())
        sessionActive.set(true)
        framesInWindow = 0
        bytesInWindow = 0
        droppedInWindow = 0
        statsWindowStartMs = 0L
        currentFps = 0.0
        currentMbps = 0.0
        adaptStatus = null
        publishConnectionStatus()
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
                        noteIncomingBytes(payload.size)
                        val msg = FrameMessage.decode(payload)
                        activeCodec = msg.codec
                        val bitmap = withContext(Dispatchers.Default) {
                            decoder.decode(msg)
                        }
                        if (bitmap != null) {
                            _frame.emit(bitmap)
                            notePaintedFrame()
                        }
                    }
                    MessageType.AdaptStatus -> {
                        val status = AdaptStatusMessage.decode(payload)
                        adaptStatus = status
                        activeCodec = status.codec
                        publishConnectionStatus()
                    }
                    MessageType.Clipboard -> {
                        _clipboard.emit(ClipboardMessage.decode(payload).text)
                    }
                    MessageType.FileAck -> {
                        val ack = FileAckMessage.decode(payload)
                        fileAckWaiter?.complete(ack)
                    }
                    MessageType.FileOffer -> handleDownloadOffer(payload)
                    MessageType.FileChunk -> handleDownloadChunk(payload)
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

    suspend fun uploadFile(context: Context, uri: Uri) {
        fileMutex.withLock {
            val name = FileDownloads.displayName(context, uri)
            val size = withContext(Dispatchers.IO) {
                context.contentResolver.openAssetFileDescriptor(uri, "r")?.use { it.length }
                    ?.takeIf { it >= 0 }
                    ?: context.contentResolver.openInputStream(uri)?.use { input ->
                        var total = 0L
                        val buf = ByteArray(64 * 1024)
                        while (true) {
                            val n = input.read(buf)
                            if (n <= 0) break
                            total += n
                        }
                        total
                    }
                    ?: throw IllegalStateException("Could not read selected file.")
            }
            val transferId = Random.nextInt(1, Int.MAX_VALUE).toUInt()
            activeUploadTransferId = transferId
            try {
                val totalChunks = if (size == 0L) {
                    1u
                } else {
                    ((size + FileTransferConstants.CHUNK_BYTES - 1) / FileTransferConstants.CHUNK_BYTES).toUInt()
                }
                val offer = FileOfferMessage(
                    transferId,
                    FileTransferDirection.MasterToClient,
                    size,
                    totalChunks,
                    name,
                )
                val accepted = sendAndWaitAck(MessageType.FileOffer, offer.encode())
                if (accepted.status != FileAckStatus.Accepted) {
                    throw IllegalStateException(
                        accepted.message.ifBlank { "Upload rejected." },
                    )
                }
                _status.value = "Uploading $name…"
                withContext(Dispatchers.IO) {
                    context.contentResolver.openInputStream(uri)?.use { input ->
                        val buffer = ByteArray(FileTransferConstants.CHUNK_BYTES)
                        var index = 0u
                        if (size == 0L) {
                            sendRaw(
                                MessageType.FileChunk,
                                FileChunkMessage(transferId, 0u, ByteArray(0)).encode(),
                            )
                        } else {
                            while (true) {
                                coroutineContext.ensureActive()
                                val read = input.read(buffer)
                                if (read <= 0) break
                                val data = if (read == buffer.size) buffer.copyOf() else buffer.copyOf(read)
                                sendRaw(
                                    MessageType.FileChunk,
                                    FileChunkMessage(transferId, index, data).encode(),
                                )
                                index++
                                val pct = if (totalChunks == 0u) 0 else ((index * 100u) / totalChunks).toInt()
                                _status.value = "Uploading $name… $pct%"
                                if (index >= totalChunks) break
                            }
                        }
                    } ?: throw IllegalStateException("Could not open selected file.")
                }
                val complete = waitAck()
                if (complete.status != FileAckStatus.Complete) {
                    throw IllegalStateException(complete.message.ifBlank { "Upload failed." })
                }
                _status.value = if (complete.message.isNotBlank()) {
                    "Uploaded to Client Desktop: ${complete.message}"
                } else {
                    "Uploaded $name to Client Desktop."
                }
            } catch (t: CancellationException) {
                try {
                    sendRaw(
                        MessageType.FileAck,
                        FileAckMessage(transferId, FileAckStatus.Cancelled, "Cancelled by Master.").encode(),
                    )
                } catch (_: Throwable) {
                }
                throw t
            } finally {
                activeUploadTransferId = 0u
            }
        }
    }

    /** Proof/automation: upload a filesystem path (bypasses SAF picker). */
    suspend fun uploadFilePath(path: String) {
        fileMutex.withLock {
            val file = java.io.File(path)
            if (!file.isFile) throw IllegalStateException("Proof upload file not found: $path")
            val name = file.name
            val size = file.length()
            val transferId = Random.nextInt(1, Int.MAX_VALUE).toUInt()
            activeUploadTransferId = transferId
            try {
                val totalChunks = if (size == 0L) {
                    1u
                } else {
                    ((size + FileTransferConstants.CHUNK_BYTES - 1) / FileTransferConstants.CHUNK_BYTES).toUInt()
                }
                val offer = FileOfferMessage(
                    transferId,
                    FileTransferDirection.MasterToClient,
                    size,
                    totalChunks,
                    name,
                )
                val accepted = sendAndWaitAck(MessageType.FileOffer, offer.encode())
                if (accepted.status != FileAckStatus.Accepted) {
                    throw IllegalStateException(accepted.message.ifBlank { "Upload rejected." })
                }
                _status.value = "Uploading $name…"
                withContext(Dispatchers.IO) {
                    file.inputStream().use { input ->
                        val buffer = ByteArray(FileTransferConstants.CHUNK_BYTES)
                        var index = 0u
                        if (size == 0L) {
                            sendRaw(
                                MessageType.FileChunk,
                                FileChunkMessage(transferId, 0u, ByteArray(0)).encode(),
                            )
                        } else {
                            while (true) {
                                coroutineContext.ensureActive()
                                val read = input.read(buffer)
                                if (read <= 0) break
                                val data = if (read == buffer.size) buffer.copyOf() else buffer.copyOf(read)
                                sendRaw(
                                    MessageType.FileChunk,
                                    FileChunkMessage(transferId, index, data).encode(),
                                )
                                index++
                                val pct = if (totalChunks == 0u) 0 else ((index * 100u) / totalChunks).toInt()
                                val status = "Uploading $name… $pct%"
                                _status.value = status
                                android.util.Log.i("BzLinkProof", "STATUS:$status")
                                // Linger early so proof screenshots can catch a mid-transfer percent.
                                kotlinx.coroutines.delay(if (pct in 1..40) 400 else 60)
                                if (index >= totalChunks) break
                            }
                        }
                    }
                }
                val complete = waitAck()
                if (complete.status != FileAckStatus.Complete) {
                    throw IllegalStateException(complete.message.ifBlank { "Upload failed." })
                }
                _status.value = if (complete.message.isNotBlank()) {
                    "Uploaded to Client Desktop: ${complete.message}"
                } else {
                    "Uploaded $name to Client Desktop."
                }
            } catch (t: CancellationException) {
                try {
                    sendRaw(
                        MessageType.FileAck,
                        FileAckMessage(transferId, FileAckStatus.Cancelled, "Cancelled by Master.").encode(),
                    )
                } catch (_: Throwable) {
                }
                throw t
            } finally {
                activeUploadTransferId = 0u
            }
        }
    }

    /** Abort in-flight upload waiters / incoming download from the UI CANCEL control. */
    fun cancelFileTransfer() {
        abortIncomingDownload("Cancelled by Master.")
        val uploadId = activeUploadTransferId
        if (uploadId != 0u) {
            scope.launch {
                try {
                    sendRaw(
                        MessageType.FileAck,
                        FileAckMessage(uploadId, FileAckStatus.Cancelled, "Cancelled by Master.").encode(),
                    )
                } catch (_: Throwable) {
                }
            }
        }
        fileAckWaiter?.cancel()
        downloadDoneWaiter?.cancel()
    }

    private fun abortIncomingDownload(reason: String) {
        val download = incomingDownload ?: return
        val id = download.transferId
        download.close(false)
        incomingDownload = null
        scope.launch {
            try {
                sendRaw(
                    MessageType.FileAck,
                    FileAckMessage(id, FileAckStatus.Cancelled, reason).encode(),
                )
            } catch (_: Throwable) {
            }
        }
    }

    suspend fun requestDownload(context: Context) {
        fileMutex.withLock {
            _status.value = "Waiting for Client to pick a file…"
            val ackWaiter = CompletableDeferred<FileAckMessage>()
            val doneWaiter = CompletableDeferred<String>()
            fileAckWaiter = ackWaiter
            downloadDoneWaiter = doneWaiter
            downloadContext = context.applicationContext
            try {
                sendRaw(MessageType.FilePickRequest, ByteArray(0))
                val first = kotlinx.coroutines.selects.select<Any> {
                    ackWaiter.onAwait { it }
                    doneWaiter.onAwait { it }
                }
                if (first is FileAckMessage) {
                    when (first.status) {
                        FileAckStatus.Cancelled -> _status.value = "Download cancelled."
                        FileAckStatus.Error ->
                            _status.value = "Download failed: ${first.message}"
                        else -> Unit
                    }
                }
            } catch (t: CancellationException) {
                abortIncomingDownload("Cancelled by Master.")
                _status.value = "Download cancelled."
                throw t
            } finally {
                fileAckWaiter = null
                downloadDoneWaiter = null
                downloadContext = null
            }
        }
    }

    private var downloadContext: Context? = null

    private suspend fun handleDownloadOffer(payload: ByteArray) {
        try {
            val offer = FileOfferMessage.decode(payload)
            if (offer.direction != FileTransferDirection.ClientToMaster) {
                sendRaw(
                    MessageType.FileAck,
                    FileAckMessage(offer.transferId, FileAckStatus.Error, "Unexpected download direction.").encode(),
                )
                return
            }
            val ctx = downloadContext
                ?: throw IllegalStateException("No download context.")
            incomingDownload?.close(false)
            incomingDownload = IncomingDownload(ctx, offer)
            _status.value = "Downloading ${offer.fileName} (${offer.fileSize} bytes)…"
            sendRaw(MessageType.FileAck, FileAckMessage(offer.transferId, FileAckStatus.Accepted, "ok").encode())
        } catch (t: Throwable) {
            incomingDownload?.close(false)
            incomingDownload = null
            _status.value = "Download offer failed: ${ConnectionErrors.format(t)}"
            fileAckWaiter?.complete(
                FileAckMessage(0u, FileAckStatus.Error, ConnectionErrors.format(t)),
            )
        }
    }

    private suspend fun handleDownloadChunk(payload: ByteArray) {
        val download = incomingDownload ?: return
        try {
            val chunk = FileChunkMessage.decode(payload)
            download.write(chunk)
            if (download.nextChunkIndex < download.totalChunks) {
                val pct = if (download.totalChunks == 0u) {
                    0
                } else {
                    ((download.nextChunkIndex * 100u) / download.totalChunks).toInt()
                }
                _status.value = "Downloading ${download.fileName}… $pct%"
                return
            }
            val dest = download.finish()
            incomingDownload = null
            sendRaw(
                MessageType.FileAck,
                FileAckMessage(chunk.transferId, FileAckStatus.Complete, dest).encode(),
            )
            _status.value = "Downloaded to $dest"
            downloadDoneWaiter?.complete(dest)
        } catch (t: Throwable) {
            val id = download.transferId
            download.close(false)
            incomingDownload = null
            sendRaw(
                MessageType.FileAck,
                FileAckMessage(id, FileAckStatus.Error, ConnectionErrors.format(t)).encode(),
            )
            _status.value = "Download failed: ${ConnectionErrors.format(t)}"
            fileAckWaiter?.complete(
                FileAckMessage(id, FileAckStatus.Error, ConnectionErrors.format(t)),
            )
        }
    }

    private suspend fun sendAndWaitAck(type: MessageType, payload: ByteArray): FileAckMessage {
        val waiter = CompletableDeferred<FileAckMessage>()
        fileAckWaiter = waiter
        try {
            sendRaw(type, payload)
            return waiter.await()
        } finally {
            fileAckWaiter = null
        }
    }

    private suspend fun waitAck(): FileAckMessage {
        val waiter = CompletableDeferred<FileAckMessage>()
        fileAckWaiter = waiter
        try {
            return waiter.await()
        } finally {
            fileAckWaiter = null
        }
    }

    private class IncomingDownload(
        context: Context,
        offer: FileOfferMessage,
    ) {
        val transferId = offer.transferId
        val fileName = offer.fileName
        val fileSize = offer.fileSize
        val totalChunks = offer.totalChunks
        var nextChunkIndex = 0u
            private set
        private var received = 0L
        private val sink = FileDownloads.openSink(context, offer.fileName)

        fun write(chunk: FileChunkMessage) {
            require(chunk.transferId == transferId) { "Transfer id mismatch." }
            require(chunk.chunkIndex == nextChunkIndex) {
                "Expected chunk $nextChunkIndex, got ${chunk.chunkIndex}."
            }
            sink.output.write(chunk.data)
            received += chunk.data.size
            nextChunkIndex++
        }

        fun finish(): String {
            require(nextChunkIndex == totalChunks) {
                "Missing chunks: got $nextChunkIndex of $totalChunks."
            }
            require(fileSize < 0 || received == fileSize) {
                "Size mismatch: got $received, expected $fileSize."
            }
            sink.output.flush()
            sink.finish(true)
            return sink.displayPath
        }

        fun close(ok: Boolean) {
            try {
                sink.output.close()
            } catch (_: Throwable) {
            }
            sink.finish(ok)
        }
    }

    suspend fun sendSetQuality(quality: StreamQuality) {
        preferredQuality = StreamQuality.normalize(quality)
        val profile = androidProfile()
        activeCodec = profile.codec
        sendRaw(MessageType.SetCodec, SetCodecMessage(profile.codec, profile.quality).encode())
        publishConnectionStatus()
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
