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
 * Gestures:
 * - Tap = left click
 * - Long-press then release (no move) = right click
 * - Long-press then move = left-button drag (intentional)
 * - Free finger move = MouseMove only (no buttons) — does not select text
 * - Pinch zoom; two-finger pan when zoomed; edge auto-pan when zoomed
 * - Double-tap = reset zoom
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
    /** Finger down, little/no move yet — may become tap, right-click, or drag. */
    Pending,
    /** Free cursor reposition — MouseMove only, never holds a button. */
    Moving,
    /** Long-press armed: release soon = right click; move = left drag. */
    DragArmed,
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
        isClickable = false
        isFocusable = false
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
    private var lastBitmapW = 0
    private var lastBitmapH = 0

    private val density = resources.displayMetrics.density
    private val edgeMarginPx = EDGE_MARGIN_DP * density
    private val edgeMaxSpeedPxPerSec = EDGE_MAX_SPEED_DP_PER_SEC * density
    private val tapSlop = ViewConfiguration.get(context).scaledTouchSlop.toFloat()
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
                stopEdgePanLoop()
                lastFocusX = detector.focusX
                lastFocusY = detector.focusY
                lastCentroid = PointF(detector.focusX, detector.focusY)
                return true
            }

            override fun onScale(detector: ScaleGestureDetector): Boolean {
                val focusX = detector.focusX
                val focusY = detector.focusY
                val newScale = (scale * detector.scaleFactor).coerceIn(MIN_SCALE, MAX_SCALE)

                // Zoom about pinch focus (pan while pinching comes from centroid tracking).
                if (scale > 0f) {
                    translateX = focusX - (focusX - translateX) * (newScale / scale)
                    translateY = focusY - (focusY - translateY) * (newScale / scale)
                }
                scale = newScale
                if (scale <= 1.01f) {
                    scale = 1f
                    translateX = 0f
                    translateY = 0f
                }
                clampTranslation()
                applyTransform()
                lastFocusX = focusX
                lastFocusY = focusY
                lastCentroid = PointF(focusX, focusY)
                return true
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
                suppressNextUpClick = true
                cancelLongPressTimer()
                stopEdgePanLoop()
                if (fingerMode == FingerMode.Pending || fingerMode == FingerMode.Moving) {
                    fingerMode = FingerMode.Cancelled
                }
                return true
            }
        },
    )

    init {
        addView(imageView)
        addView(cursorView)
        // Listen on the view itself so we always get stream events.
        setOnTouchListener { _, event -> handleTouch(event) }
    }

    fun setBitmap(bmp: Bitmap?) {
        if (bmp === bitmap) {
            // Same instance — still ensure matrix is applied (ImageView can drop it).
            applyTransform()
            return
        }
        val sizeChanged = bmp == null ||
            bmp.width != lastBitmapW ||
            bmp.height != lastBitmapH
        bitmap = bmp
        if (bmp == null || bmp.isRecycled) {
            imageView.setImageBitmap(null)
            lastBitmapW = 0
            lastBitmapH = 0
            return
        }
        lastBitmapW = bmp.width
        lastBitmapH = bmp.height
        imageView.setImageBitmap(bmp)
        if (sizeChanged || width > 0) {
            rebuildBaseMatrix()
        }
        applyTransform()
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

        val fit = min(vw / bmp.width.toFloat(), vh / bmp.height.toFloat())
        val drawW = bmp.width * fit
        val drawH = bmp.height * fit
        val dx = (vw - drawW) / 2f
        val dy = (vh - drawH) / 2f
        baseMatrix.reset()
        baseMatrix.setScale(fit, fit)
        baseMatrix.postTranslate(dx, dy)
    }

    private fun applyTransform() {
        if (width <= 0 || height <= 0) return
        drawMatrix.set(baseMatrix)
        val cx = width / 2f
        val cy = height / 2f
        drawMatrix.postScale(scale, scale, cx, cy)
        drawMatrix.postTranslate(translateX, translateY)
        imageView.imageMatrix = drawMatrix
        imageView.invalidate()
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

        // Measure overflow from the fitted bitmap corners after user scale (before pan).
        val m = Matrix(baseMatrix)
        m.postScale(scale, scale, vw / 2f, vh / 2f)
        val pts = floatArrayOf(0f, 0f, bmp.width.toFloat(), bmp.height.toFloat())
        m.mapPoints(pts)
        val left = min(pts[0], pts[2])
        val right = max(pts[0], pts[2])
        val top = min(pts[1], pts[3])
        val bottom = max(pts[1], pts[3])

        // translate shifts the mapped rect; keep content able to cover the viewport when larger.
        val minTx = vw - right // usually negative
        val maxTx = -left // usually positive
        val minTy = vh - bottom
        val maxTy = -top
        translateX = if (maxTx >= minTx) translateX.coerceIn(minTx, maxTx) else 0f
        translateY = if (maxTy >= minTy) translateY.coerceIn(minTy, maxTy) else 0f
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
                if (event.pointerCount >= 2) {
                    cancelFingerForMultiTouch()
                    multiTouch = true
                    stopEdgePanLoop()
                    val c = centroid(event)
                    val prev = lastCentroid
                    if (prev != null) {
                        if (scale > 1f) {
                            // Always pan with two-finger centroid while zoomed (pinch uses onScale).
                            translateX += c.x - prev.x
                            translateY += c.y - prev.y
                            clampTranslation()
                            applyTransform()
                        } else if (!scaleDetector.isInProgress) {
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
                            if (dist > tapSlop) {
                                // Free cursor move — do NOT press left button (avoids text selection).
                                cancelLongPressTimer()
                                fingerMode = FingerMode.Moving
                            }
                            panIfNearEdge(event.x, event.y)
                            startEdgePanLoop()
                        }
                        FingerMode.Moving, FingerMode.DidRightClick -> {
                            updatePointer(event.x, event.y, moveRemote = true)
                            panIfNearEdge(event.x, event.y)
                            startEdgePanLoop()
                        }
                        FingerMode.DragArmed -> {
                            // Long-press then move → intentional left drag.
                            beginLeftDrag(event.x, event.y)
                            panIfNearEdge(event.x, event.y)
                            startEdgePanLoop()
                        }
                        FingerMode.DraggingLeft -> {
                            updatePointer(event.x, event.y, moveRemote = true)
                            panIfNearEdge(event.x, event.y)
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
                    FingerMode.Moving -> {
                        // Free reposition — no click on lift.
                    }
                    FingerMode.DragArmed -> {
                        // Long-press then release without moving = right click.
                        if (event.actionMasked == MotionEvent.ACTION_UP) {
                            fireRightClick(event.x, event.y)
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
                handler.postDelayed({ hideCursorIfIdle() }, CURSOR_HIDE_DELAY_MS)
            }
        }
        return true
    }

    /** Immediate edge pan on move (more reliable than waiting for the next vsync alone). */
    private fun panIfNearEdge(fingerX: Float, fingerY: Float) {
        if (scale <= 1f || multiTouch) return
        val pushX = edgePush(fingerX, width.toFloat(), edgeMarginPx)
        val pushY = edgePush(fingerY, height.toFloat(), edgeMarginPx)
        if (pushX == 0f && pushY == 0f) return
        // One frame-ish step so dragging along the edge feels continuous.
        val step = edgeMaxSpeedPxPerSec / 60f
        translateX -= pushX * step
        translateY -= pushY * step
        clampTranslation()
        applyTransform()
        updatePointer(fingerX, fingerY, moveRemote = true)
    }

    private fun startEdgePanLoop() {
        if (scale <= 1f || multiTouch) {
            stopEdgePanLoop()
            return
        }
        if (fingerMode != FingerMode.Pending &&
            fingerMode != FingerMode.Moving &&
            fingerMode != FingerMode.DragArmed &&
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
            val dtSec = ((frameTimeNs - prevNs).coerceIn(1_000_000L, 50_000_000L)).toFloat() /
                1_000_000_000f
            val pushX = edgePush(lastFingerX, width.toFloat(), edgeMarginPx)
            val pushY = edgePush(lastFingerY, height.toFloat(), edgeMarginPx)
            if (pushX != 0f || pushY != 0f) {
                translateX -= pushX * edgeMaxSpeedPxPerSec * dtSec
                translateY -= pushY * edgeMaxSpeedPxPerSec * dtSec
                clampTranslation()
                applyTransform()
                updatePointer(lastFingerX, lastFingerY, moveRemote = true)
            }
        }

        if (edgePanRunning) {
            Choreographer.getInstance().postFrameCallback(edgePanCallback)
        }
    }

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
        // Arm: release without move = right click; move = left drag.
        fingerMode = FingerMode.DragArmed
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

    private fun fireRightClick(x: Float, y: Float) {
        val remote = updatePointer(x, y, moveRemote = true) ?: lastRemote ?: return
        callbacks?.onButton(remote.first, remote.second, true, MouseButtonKind.Right)
        callbacks?.onButton(remote.first, remote.second, false, MouseButtonKind.Right)
        cursorView.flashRightClick()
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
        private const val EDGE_MARGIN_DP = 72f
        private const val EDGE_MAX_SPEED_DP_PER_SEC = 1200f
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
