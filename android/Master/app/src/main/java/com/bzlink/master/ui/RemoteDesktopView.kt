package com.bzlink.master.ui

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Matrix
import android.graphics.Paint
import android.graphics.Path
import android.graphics.PointF
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.view.Choreographer
import android.view.GestureDetector
import android.view.MotionEvent
import android.view.ScaleGestureDetector
import android.view.View
import android.view.ViewConfiguration
import android.widget.FrameLayout
import android.widget.ImageView
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.viewinterop.AndroidView
import com.bzlink.master.protocol.MouseButtonKind
import kotlin.math.abs
import kotlin.math.hypot
import kotlin.math.max
import kotlin.math.min

/**
 * Full-screen remote desktop surface.
 *
 * Gesture split:
 * - 1 finger tap = left click
 * - 1 finger long-press (~450ms) = right click
 * - 1 finger drag past slop = left-button press-drag-release
 * - While zoomed: finger near viewport edge auto-pans toward off-screen content
 * - 2 fingers: pinch zoom / pan when zoomed; wheel at fit scale
 * - Double-tap: reset zoom
 *
 * A local cursor overlay tracks the mapped pointer so clicks are visible.
 */
@Composable
fun RemoteDesktopView(
    bitmap: Bitmap?,
    mapToRemote: (viewX: Float, viewY: Float, viewW: Float, viewH: Float) -> Pair<Int, Int>?,
    onMove: (x: Int, y: Int) -> Unit,
    onButton: (x: Int, y: Int, down: Boolean, button: MouseButtonKind) -> Unit,
    onWheel: (x: Int, y: Int, delta: Int) -> Unit,
    modifier: Modifier = Modifier,
) {
    val callbacks = remember(mapToRemote, onMove, onButton, onWheel) {
        ZoomCallbacks(mapToRemote, onMove, onButton, onWheel)
    }

    AndroidView(
        modifier = modifier.fillMaxSize(),
        factory = { context ->
            ZoomableRemoteSurface(context).also { it.callbacks = callbacks }
        },
        update = { view ->
            view.callbacks = callbacks
            view.setBitmap(bitmap)
        },
    )
}

private class ZoomCallbacks(
    val mapToRemote: (viewX: Float, viewY: Float, viewW: Float, viewH: Float) -> Pair<Int, Int>?,
    val onMove: (x: Int, y: Int) -> Unit,
    val onButton: (x: Int, y: Int, down: Boolean, button: MouseButtonKind) -> Unit,
    val onWheel: (x: Int, y: Int, delta: Int) -> Unit,
)

private enum class FingerMode {
    Idle,
    Pending,
    DraggingLeft,
    DidRightClick,
    Cancelled,
}

@SuppressLint("ClickableViewAccessibility")
private class ZoomableRemoteSurface(context: Context) : FrameLayout(context) {
    var callbacks: ZoomCallbacks? = null

    private val imageView = ImageView(context).apply {
        scaleType = ImageView.ScaleType.MATRIX
        layoutParams = LayoutParams(LayoutParams.MATCH_PARENT, LayoutParams.MATCH_PARENT)
    }

    private val cursorView = CursorOverlay(context).apply {
        layoutParams = LayoutParams(LayoutParams.MATCH_PARENT, LayoutParams.MATCH_PARENT)
        visibility = View.GONE
        isClickable = false
        isFocusable = false
    }

    private var bitmap: Bitmap? = null
    private var scale = 1f
    private var translateX = 0f
    private var translateY = 0f

    private var fingerMode = FingerMode.Idle
    private var downX = 0f
    private var downY = 0f
    private var lastFingerX = 0f
    private var lastFingerY = 0f
    private var lastRemote: Pair<Int, Int>? = null
    private var lastCentroid: PointF? = null
    private var lastScrollY = 0f
    private var multiTouch = false
    private var lastFocusX = 0f
    private var lastFocusY = 0f
    private var suppressNextUpClick = false
    private var edgePanRunning = false
    private var lastEdgePanFrameNs = 0L

    private val density = resources.displayMetrics.density
    private val edgeMarginPx = EDGE_MARGIN_DP * density
    private val edgeMaxSpeedPxPerSec = EDGE_MAX_SPEED_DP_PER_SEC * density
    private val touchSlop = ViewConfiguration.get(context).scaledTouchSlop.toFloat()
    private val handler = Handler(Looper.getMainLooper())
    private val longPressRunnable = Runnable { onLongPressFired() }
    private val edgePanCallback = Choreographer.FrameCallback { frameTimeNs ->
        onEdgePanFrame(frameTimeNs)
    }

    private val drawMatrix = Matrix()
    private val baseMatrix = Matrix()

    private val scaleDetector = ScaleGestureDetector(
        context,
        object : ScaleGestureDetector.SimpleOnScaleGestureListener() {
            override fun onScaleBegin(detector: ScaleGestureDetector): Boolean {
                cancelFingerForMultiTouch()
                multiTouch = true
                lastFocusX = detector.focusX
                lastFocusY = detector.focusY
                lastCentroid = PointF(detector.focusX, detector.focusY)
                return true
            }

            override fun onScale(detector: ScaleGestureDetector): Boolean {
                val focusX = detector.focusX
                val focusY = detector.focusY
                val factor = detector.scaleFactor
                val newScale = (scale * factor).coerceIn(MIN_SCALE, MAX_SCALE)

                translateX = focusX - (focusX - translateX) * (newScale / scale)
                translateY = focusY - (focusY - translateY) * (newScale / scale)
                scale = newScale
                translateX += focusX - lastFocusX
                translateY += focusY - lastFocusY
                lastFocusX = focusX
                lastFocusY = focusY

                if (scale <= 1.01f) {
                    scale = 1f
                    translateX = 0f
                    translateY = 0f
                }
                clampTranslation()
                applyTransform()
                lastCentroid = PointF(focusX, focusY)
                return true
            }

            override fun onScaleEnd(detector: ScaleGestureDetector) {
                lastFocusX = detector.focusX
                lastFocusY = detector.focusY
                lastCentroid = PointF(detector.focusX, detector.focusY)
            }
        },
    )

    private val gestureDetector = GestureDetector(
        context,
        object : GestureDetector.SimpleOnGestureListener() {
            override fun onDoubleTap(e: MotionEvent): Boolean {
                scale = 1f
                translateX = 0f
                translateY = 0f
                applyTransform()
                // Swallow the second tap's click: pending state may already have fired a click
                // on the first UP; mark so a trailing UP from the double-tap sequence is quiet.
                suppressNextUpClick = true
                cancelLongPressTimer()
                if (fingerMode == FingerMode.Pending) {
                    fingerMode = FingerMode.Cancelled
                }
                return true
            }
        },
    )

    init {
        addView(imageView)
        addView(cursorView)
        setOnTouchListener { _, event -> handleTouch(event) }
    }

    fun setBitmap(bmp: Bitmap?) {
        if (bmp === bitmap) return
        bitmap = bmp
        if (bmp == null || bmp.isRecycled) {
            imageView.setImageBitmap(null)
            return
        }
        imageView.setImageBitmap(bmp)
        if (width > 0 && height > 0) {
            rebuildBaseMatrix()
            applyTransform()
        } else {
            post {
                rebuildBaseMatrix()
                applyTransform()
            }
        }
    }

    override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
        super.onSizeChanged(w, h, oldw, oldh)
        rebuildBaseMatrix()
        clampTranslation()
        applyTransform()
    }

    private fun rebuildBaseMatrix() {
        val bmp = bitmap ?: return
        val vw = width.toFloat()
        val vh = height.toFloat()
        if (vw <= 0f || vh <= 0f || bmp.width <= 0 || bmp.height <= 0) return

        val fit = min(vw / bmp.width, vh / bmp.height)
        val drawW = bmp.width * fit
        val drawH = bmp.height * fit
        val dx = (vw - drawW) / 2f
        val dy = (vh - drawH) / 2f
        baseMatrix.reset()
        baseMatrix.setScale(fit, fit)
        baseMatrix.postTranslate(dx, dy)
    }

    private fun applyTransform() {
        drawMatrix.set(baseMatrix)
        val cx = width / 2f
        val cy = height / 2f
        drawMatrix.postScale(scale, scale, cx, cy)
        drawMatrix.postTranslate(translateX, translateY)
        imageView.imageMatrix = drawMatrix
    }

    private fun clampTranslation() {
        if (scale <= 1f) {
            translateX = 0f
            translateY = 0f
            return
        }
        val bmp = bitmap ?: return
        val vw = width.toFloat()
        val vh = height.toFloat()
        if (vw <= 0f || vh <= 0f) return

        val fit = min(vw / bmp.width, vh / bmp.height)
        val drawW = bmp.width * fit * scale
        val drawH = bmp.height * fit * scale
        val maxX = max(0f, (drawW - vw) / 2f)
        val maxY = max(0f, (drawH - vh) / 2f)
        translateX = translateX.coerceIn(-maxX, maxX)
        translateY = translateY.coerceIn(-maxY, maxY)
    }

    /** Undo zoom/pan so [mapToRemote] sees fit-letterboxed view coordinates. */
    private fun toContent(x: Float, y: Float): PointF {
        val cx = width / 2f
        val cy = height / 2f
        val sx = (x - translateX - cx) / scale + cx
        val sy = (y - translateY - cy) / scale + cy
        return PointF(sx, sy)
    }

    private fun handleTouch(event: MotionEvent): Boolean {
        gestureDetector.onTouchEvent(event)
        scaleDetector.onTouchEvent(event)

        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                multiTouch = false
                lastCentroid = null
                suppressNextUpClick = false
                fingerMode = FingerMode.Pending
                downX = event.x
                downY = event.y
                lastFingerX = event.x
                lastFingerY = event.y
                lastScrollY = event.y
                updatePointer(event.x, event.y, moveRemote = true)
                scheduleLongPress()
                startEdgePanLoop()
            }
            MotionEvent.ACTION_POINTER_DOWN -> {
                cancelFingerForMultiTouch()
                multiTouch = true
                stopEdgePanLoop()
                if (event.pointerCount >= 2) {
                    lastCentroid = centroid(event)
                    lastScrollY = lastCentroid!!.y
                }
            }
            MotionEvent.ACTION_MOVE -> {
                if (event.pointerCount >= 2 || scaleDetector.isInProgress) {
                    cancelFingerForMultiTouch()
                    multiTouch = true
                    stopEdgePanLoop()
                    val c = centroid(event)
                    val prev = lastCentroid
                    if (prev != null && !scaleDetector.isInProgress) {
                        if (scale > 1f) {
                            translateX += c.x - prev.x
                            translateY += c.y - prev.y
                            clampTranslation()
                            applyTransform()
                        } else {
                            val dy = c.y - lastScrollY
                            if (abs(dy) > 24f) {
                                val content = toContent(c.x, c.y)
                                val remote = mapPoint(content.x, content.y) ?: lastRemote
                                if (remote != null) {
                                    callbacks?.onWheel(
                                        remote.first,
                                        remote.second,
                                        if (dy > 0) 120 else -120,
                                    )
                                }
                                lastScrollY = c.y
                            }
                        }
                    }
                    lastCentroid = c
                } else if (!multiTouch) {
                    lastFingerX = event.x
                    lastFingerY = event.y
                    when (fingerMode) {
                        FingerMode.Pending -> {
                            updatePointer(event.x, event.y, moveRemote = true)
                            val dist = hypot(event.x - downX, event.y - downY)
                            if (dist > touchSlop) {
                                cancelLongPressTimer()
                                beginLeftDrag(event.x, event.y)
                            }
                            startEdgePanLoop()
                        }
                        FingerMode.DraggingLeft, FingerMode.DidRightClick -> {
                            updatePointer(event.x, event.y, moveRemote = true)
                            startEdgePanLoop()
                        }
                        else -> stopEdgePanLoop()
                    }
                }
            }
            MotionEvent.ACTION_POINTER_UP -> {
                lastCentroid = if (event.pointerCount > 2) {
                    val skip = event.actionIndex
                    var sx = 0f
                    var sy = 0f
                    var n = 0
                    for (i in 0 until event.pointerCount) {
                        if (i == skip) continue
                        sx += event.getX(i)
                        sy += event.getY(i)
                        n++
                    }
                    if (n > 0) PointF(sx / n, sy / n) else null
                } else {
                    null
                }
            }
            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                cancelLongPressTimer()
                stopEdgePanLoop()
                when (fingerMode) {
                    FingerMode.Pending -> {
                        if (!suppressNextUpClick && event.actionMasked == MotionEvent.ACTION_UP) {
                            fireLeftClick(event.x, event.y)
                        }
                    }
                    FingerMode.DraggingLeft -> {
                        endLeftDrag(event.x, event.y)
                    }
                    else -> Unit
                }
                fingerMode = FingerMode.Idle
                multiTouch = false
                lastCentroid = null
                suppressNextUpClick = false
                // Keep cursor visible briefly so the user sees where the click landed.
                handler.postDelayed({ hideCursorIfIdle() }, CURSOR_HIDE_DELAY_MS)
            }
        }
        return true
    }

    private fun startEdgePanLoop() {
        if (scale <= 1f || multiTouch) {
            stopEdgePanLoop()
            return
        }
        if (fingerMode != FingerMode.Pending &&
            fingerMode != FingerMode.DraggingLeft &&
            fingerMode != FingerMode.DidRightClick
        ) {
            stopEdgePanLoop()
            return
        }
        if (edgePanRunning) return
        edgePanRunning = true
        lastEdgePanFrameNs = 0L
        Choreographer.getInstance().postFrameCallback(edgePanCallback)
    }

    private fun stopEdgePanLoop() {
        if (!edgePanRunning) return
        edgePanRunning = false
        lastEdgePanFrameNs = 0L
        Choreographer.getInstance().removeFrameCallback(edgePanCallback)
    }

    private fun onEdgePanFrame(frameTimeNs: Long) {
        if (!edgePanRunning) return
        if (scale <= 1f || multiTouch ||
            fingerMode == FingerMode.Idle ||
            fingerMode == FingerMode.Cancelled
        ) {
            stopEdgePanLoop()
            return
        }

        val prevNs = lastEdgePanFrameNs
        lastEdgePanFrameNs = frameTimeNs
        if (prevNs != 0L) {
            val dtSec = ((frameTimeNs - prevNs).coerceAtMost(50_000_000L)).toFloat() / 1_000_000_000f
            val pushX = edgePush(lastFingerX, width.toFloat(), edgeMarginPx)
            val pushY = edgePush(lastFingerY, height.toFloat(), edgeMarginPx)
            if (pushX != 0f || pushY != 0f) {
                // Finger at right/bottom edge → reveal content in that direction (pan opposite).
                translateX -= pushX * edgeMaxSpeedPxPerSec * dtSec
                translateY -= pushY * edgeMaxSpeedPxPerSec * dtSec
                clampTranslation()
                applyTransform()
                // Finger stays put; remapped remote point moves with the panned content.
                updatePointer(lastFingerX, lastFingerY, moveRemote = true)
            }
        }

        if (edgePanRunning) {
            Choreographer.getInstance().postFrameCallback(edgePanCallback)
        }
    }

    /** -1..0 near left/top, 0..+1 near right/bottom, 0 otherwise. */
    private fun edgePush(pos: Float, size: Float, margin: Float): Float {
        if (size <= margin * 2f || margin <= 0f) return 0f
        return when {
            pos < margin -> -((margin - pos) / margin).coerceIn(0f, 1f)
            pos > size - margin -> ((pos - (size - margin)) / margin).coerceIn(0f, 1f)
            else -> 0f
        }
    }

    private fun scheduleLongPress() {
        cancelLongPressTimer()
        handler.postDelayed(longPressRunnable, LONG_PRESS_MS)
    }

    private fun cancelLongPressTimer() {
        handler.removeCallbacks(longPressRunnable)
    }

    private fun onLongPressFired() {
        if (fingerMode != FingerMode.Pending || multiTouch) return
        fingerMode = FingerMode.DidRightClick
        val remote = lastRemote ?: return
        callbacks?.onMove(remote.first, remote.second)
        callbacks?.onButton(remote.first, remote.second, true, MouseButtonKind.Right)
        callbacks?.onButton(remote.first, remote.second, false, MouseButtonKind.Right)
        performHapticFeedback(android.view.HapticFeedbackConstants.LONG_PRESS)
        cursorView.flashRightClick()
    }

    private fun beginLeftDrag(x: Float, y: Float) {
        fingerMode = FingerMode.DraggingLeft
        val remote = updatePointer(x, y, moveRemote = true) ?: return
        callbacks?.onButton(remote.first, remote.second, true, MouseButtonKind.Left)
    }

    private fun endLeftDrag(x: Float, y: Float) {
        val remote = updatePointer(x, y, moveRemote = true) ?: lastRemote ?: return
        callbacks?.onButton(remote.first, remote.second, false, MouseButtonKind.Left)
    }

    private fun fireLeftClick(x: Float, y: Float) {
        val remote = updatePointer(x, y, moveRemote = true) ?: return
        callbacks?.onButton(remote.first, remote.second, true, MouseButtonKind.Left)
        callbacks?.onButton(remote.first, remote.second, false, MouseButtonKind.Left)
    }

    private fun cancelFingerForMultiTouch() {
        cancelLongPressTimer()
        stopEdgePanLoop()
        when (fingerMode) {
            FingerMode.DraggingLeft -> {
                lastRemote?.let {
                    callbacks?.onButton(it.first, it.second, false, MouseButtonKind.Left)
                }
            }
            else -> Unit
        }
        fingerMode = FingerMode.Cancelled
        hideCursor()
    }

    private fun updatePointer(x: Float, y: Float, moveRemote: Boolean): Pair<Int, Int>? {
        lastFingerX = x
        lastFingerY = y
        cursorView.showAt(x, y)
        val content = toContent(x, y)
        val remote = mapPoint(content.x, content.y)
        if (remote != null) {
            lastRemote = remote
            if (moveRemote) {
                callbacks?.onMove(remote.first, remote.second)
            }
        }
        return remote
    }

    private fun hideCursor() {
        cursorView.visibility = View.GONE
    }

    private fun hideCursorIfIdle() {
        if (fingerMode == FingerMode.Idle) {
            hideCursor()
        }
    }

    private fun centroid(event: MotionEvent): PointF {
        var sx = 0f
        var sy = 0f
        val n = event.pointerCount
        for (i in 0 until n) {
            sx += event.getX(i)
            sy += event.getY(i)
        }
        return PointF(sx / n, sy / n)
    }

    private fun mapPoint(x: Float, y: Float): Pair<Int, Int>? {
        val cb = callbacks ?: return null
        return cb.mapToRemote(x, y, width.toFloat(), height.toFloat())
    }

    companion object {
        private const val MIN_SCALE = 1f
        private const val MAX_SCALE = 5f
        private const val LONG_PRESS_MS = 450L
        private const val CURSOR_HIDE_DELAY_MS = 900L
        private const val EDGE_MARGIN_DP = 56f
        private const val EDGE_MAX_SPEED_DP_PER_SEC = 900f
    }
}

/** Small arrow pointer; tip is the click point. */
private class CursorOverlay(context: Context) : View(context) {
    private var tipX = 0f
    private var tipY = 0f
    private var rightFlashUntil = 0L

    private val fillPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.FILL
        color = 0xFFFFFFFF.toInt()
    }
    private val strokePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = 2f * resources.displayMetrics.density
        color = 0xFF111111.toInt()
    }
    private val flashPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = 2.5f * resources.displayMetrics.density
        color = 0xFFFF8A65.toInt()
    }
    private val path = Path()
    private val density = resources.displayMetrics.density

    fun showAt(x: Float, y: Float) {
        tipX = x
        tipY = y
        visibility = VISIBLE
        invalidate()
    }

    fun flashRightClick() {
        rightFlashUntil = SystemClock.uptimeMillis() + 220L
        invalidate()
        postDelayed({ invalidate() }, 230L)
    }

    override fun onDraw(canvas: Canvas) {
        if (visibility != VISIBLE) return
        // Classic arrow ~18dp tall; tip at (tipX, tipY).
        val s = 18f * density
        path.reset()
        path.moveTo(tipX, tipY)
        path.lineTo(tipX + s * 0.28f, tipY + s * 0.78f)
        path.lineTo(tipX + s * 0.42f, tipY + s * 0.58f)
        path.lineTo(tipX + s * 0.72f, tipY + s * 0.92f)
        path.lineTo(tipX + s * 0.82f, tipY + s * 0.78f)
        path.lineTo(tipX + s * 0.52f, tipY + s * 0.48f)
        path.lineTo(tipX + s * 0.72f, tipY + s * 0.42f)
        path.close()
        canvas.drawPath(path, fillPaint)
        canvas.drawPath(path, strokePaint)
        if (SystemClock.uptimeMillis() < rightFlashUntil) {
            canvas.drawCircle(tipX, tipY, 10f * density, flashPaint)
        }
    }
}
