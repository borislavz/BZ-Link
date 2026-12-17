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
 * Full-screen remote desktop with a **virtual cursor**.
 *
 * - Finger drag moves the cursor **relatively** (finger delta → cursor delta).
 *   The cursor never jumps to under the finger.
 * - Tap anywhere = left click at the virtual cursor.
 * - Long-press = right click at the virtual cursor.
 * - Free drag never holds a mouse button (no accidental text selection).
 * - Pinch zoom / two-finger pan / edge auto-pan while zoomed; double-tap resets zoom.
 * - **Select mode:** finger drag draws a rectangle; on release the host gets a
 *   left-drag select (absolute coords) via [onSelectComplete].
 */
@Composable
fun RemoteDesktopView(
    bitmap: Bitmap?,
    screenWidth: Int,
    screenHeight: Int,
    onMove: (x: Int, y: Int) -> Unit,
    onButton: (x: Int, y: Int, down: Boolean, button: MouseButtonKind) -> Unit,
    onWheel: (x: Int, y: Int, delta: Int) -> Unit,
    selectMode: Boolean = false,
    onSelectComplete: ((x1: Int, y1: Int, x2: Int, y2: Int) -> Unit)? = null,
    modifier: Modifier = Modifier,
) {
    val callbacks = remember(onMove, onButton, onWheel, onSelectComplete) {
        ZoomCallbacks(onMove, onButton, onWheel, onSelectComplete)
    }

    AndroidView(
        modifier = modifier.fillMaxSize(),
        factory = { context ->
            ZoomableRemoteSurface(context).also { it.callbacks = callbacks }
        },
        update = { view ->
            view.callbacks = callbacks
            view.selectMode = selectMode
            view.setScreenSize(screenWidth, screenHeight)
            view.setBitmap(bitmap)
        },
    )
}

private class ZoomCallbacks(
    val onMove: (x: Int, y: Int) -> Unit,
    val onButton: (x: Int, y: Int, down: Boolean, button: MouseButtonKind) -> Unit,
    val onWheel: (x: Int, y: Int, delta: Int) -> Unit,
    val onSelectComplete: ((x1: Int, y1: Int, x2: Int, y2: Int) -> Unit)?,
)

private enum class FingerMode {
    Idle,
    Pending,
    Moving,
    Cancelled,
}

@SuppressLint("ClickableViewAccessibility")
private class ZoomableRemoteSurface(context: Context) : FrameLayout(context) {
    var callbacks: ZoomCallbacks? = null
    var selectMode: Boolean = false
        set(value) {
            if (field == value) return
            field = value
            if (!value) {
                clearSelectionRect()
            }
        }

    private val imageView = ImageView(context).apply {
        scaleType = ImageView.ScaleType.MATRIX
        layoutParams = LayoutParams(LayoutParams.MATCH_PARENT, LayoutParams.MATCH_PARENT)
        isClickable = false
        isFocusable = false
    }

    private val cursorView = CursorOverlay(context).apply {
        layoutParams = LayoutParams(LayoutParams.MATCH_PARENT, LayoutParams.MATCH_PARENT)
        visibility = View.VISIBLE
        isClickable = false
        isFocusable = false
    }

    private val selectionView = SelectionOverlay(context).apply {
        layoutParams = LayoutParams(LayoutParams.MATCH_PARENT, LayoutParams.MATCH_PARENT)
        visibility = View.GONE
        isClickable = false
        isFocusable = false
    }

    private var bitmap: Bitmap? = null
    private var screenW = 0
    private var screenH = 0
    private var fitScale = 1f

    private var scale = 1f
    private var translateX = 0f
    private var translateY = 0f

    /** Virtual cursor in remote desktop coordinates. */
    private var cursorRemoteX = 0f
    private var cursorRemoteY = 0f
    private var cursorInitialized = false

    private var fingerMode = FingerMode.Idle
    private var downX = 0f
    private var downY = 0f
    private var lastFingerX = 0f
    private var lastFingerY = 0f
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

    /** Select-mode drag corners in view pixels (null when idle). */
    private var selectStartViewX = 0f
    private var selectStartViewY = 0f
    private var selectDragging = false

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
    private val mapPts = FloatArray(2)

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
                refreshCursorDraw()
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
                refreshCursorDraw()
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
        addView(selectionView)
        setOnTouchListener { _, event -> handleTouch(event) }
    }

    fun setScreenSize(w: Int, h: Int) {
        if (w <= 0 || h <= 0) return
        if (screenW == w && screenH == h) return
        screenW = w
        screenH = h
        if (!cursorInitialized) {
            cursorRemoteX = (w - 1) / 2f
            cursorRemoteY = (h - 1) / 2f
            cursorInitialized = true
            publishCursorMove()
            refreshCursorDraw()
        } else {
            cursorRemoteX = cursorRemoteX.coerceIn(0f, (w - 1).toFloat())
            cursorRemoteY = cursorRemoteY.coerceIn(0f, (h - 1).toFloat())
            refreshCursorDraw()
        }
    }

    fun setBitmap(bmp: Bitmap?) {
        if (bmp === bitmap) {
            applyTransform()
            refreshCursorDraw()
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
        if (!cursorInitialized && screenW > 0 && screenH > 0) {
            cursorRemoteX = (screenW - 1) / 2f
            cursorRemoteY = (screenH - 1) / 2f
            cursorInitialized = true
            publishCursorMove()
        }
        applyTransform()
        refreshCursorDraw()
    }

    override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
        super.onSizeChanged(w, h, oldw, oldh)
        rebuildBaseMatrix()
        clampTranslation()
        applyTransform()
        refreshCursorDraw()
    }

    private fun rebuildBaseMatrix() {
        val bmp = bitmap ?: return
        val vw = width.toFloat()
        val vh = height.toFloat()
        if (vw <= 0f || vh <= 0f || bmp.width <= 0 || bmp.height <= 0) return

        fitScale = min(vw / bmp.width.toFloat(), vh / bmp.height.toFloat())
        val drawW = bmp.width * fitScale
        val drawH = bmp.height * fitScale
        val dx = (vw - drawW) / 2f
        val dy = (vh - drawH) / 2f
        baseMatrix.reset()
        baseMatrix.setScale(fitScale, fitScale)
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

        val m = Matrix(baseMatrix)
        m.postScale(scale, scale, vw / 2f, vh / 2f)
        val pts = floatArrayOf(0f, 0f, bmp.width.toFloat(), bmp.height.toFloat())
        m.mapPoints(pts)
        val left = min(pts[0], pts[2])
        val right = max(pts[0], pts[2])
        val top = min(pts[1], pts[3])
        val bottom = max(pts[1], pts[3])
        val minTx = vw - right
        val maxTx = -left
        val minTy = vh - bottom
        val maxTy = -top
        translateX = if (maxTx >= minTx) translateX.coerceIn(minTx, maxTx) else 0f
        translateY = if (maxTy >= minTy) translateY.coerceIn(minTy, maxTy) else 0f
    }

    private fun remoteToView(rx: Float, ry: Float): PointF {
        val bmp = bitmap
        if (bmp == null || screenW <= 0 || screenH <= 0) {
            return PointF(width / 2f, height / 2f)
        }
        mapPts[0] = rx / screenW * bmp.width
        mapPts[1] = ry / screenH * bmp.height
        drawMatrix.mapPoints(mapPts)
        return PointF(mapPts[0], mapPts[1])
    }

    private fun refreshCursorDraw() {
        if (!cursorInitialized) return
        val p = remoteToView(cursorRemoteX, cursorRemoteY)
        cursorView.showAt(p.x, p.y)
    }

    private fun publishCursorMove() {
        if (!cursorInitialized || screenW <= 0 || screenH <= 0) return
        val x = cursorRemoteX.toInt().coerceIn(0, screenW - 1)
        val y = cursorRemoteY.toInt().coerceIn(0, screenH - 1)
        callbacks?.onMove(x, y)
    }

    private fun cursorRemoteInts(): Pair<Int, Int> {
        val x = cursorRemoteX.toInt().coerceIn(0, (screenW - 1).coerceAtLeast(0))
        val y = cursorRemoteY.toInt().coerceIn(0, (screenH - 1).coerceAtLeast(0))
        return x to y
    }

    /**
     * Convert finger movement in view pixels into remote-coordinate delta.
     * Zoomed-in → finer cursor motion (divided by user zoom × fit).
     */
    private fun applyRelativeFingerDelta(dxView: Float, dyView: Float) {
        if (screenW <= 0 || screenH <= 0 || bitmap == null) return
        val bmp = bitmap!!
        val viewToBitmap = fitScale * scale
        if (viewToBitmap <= 0f) return
        val dxBmp = dxView / viewToBitmap
        val dyBmp = dyView / viewToBitmap
        val dxRemote = dxBmp / bmp.width * screenW
        val dyRemote = dyBmp / bmp.height * screenH
        cursorRemoteX = (cursorRemoteX + dxRemote).coerceIn(0f, (screenW - 1).toFloat())
        cursorRemoteY = (cursorRemoteY + dyRemote).coerceIn(0f, (screenH - 1).toFloat())
        publishCursorMove()
        refreshCursorDraw()
    }

    private fun handleTouch(event: MotionEvent): Boolean {
        if (selectMode) {
            return handleSelectTouch(event)
        }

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
                            translateX += c.x - prev.x
                            translateY += c.y - prev.y
                            clampTranslation()
                            applyTransform()
                            refreshCursorDraw()
                        } else if (!scaleDetector.isInProgress) {
                            val dy = c.y - lastScrollY
                            if (abs(dy) > 24f) {
                                val (rx, ry) = cursorRemoteInts()
                                callbacks?.onWheel(rx, ry, if (dy > 0) 120 else -120)
                                lastScrollY = c.y
                            }
                        }
                    }
                    lastCentroid = c
                } else if (!multiTouch) {
                    val dx = event.x - lastFingerX
                    val dy = event.y - lastFingerY
                    lastFingerX = event.x
                    lastFingerY = event.y
                    when (fingerMode) {
                        FingerMode.Pending -> {
                            val dist = hypot(event.x - downX, event.y - downY)
                            if (dist > tapSlop) {
                                cancelLongPressTimer()
                                fingerMode = FingerMode.Moving
                                applyRelativeFingerDelta(dx, dy)
                            }
                            startEdgePanLoop()
                        }
                        FingerMode.Moving -> {
                            applyRelativeFingerDelta(dx, dy)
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
                            fireLeftClick()
                        }
                    }
                    FingerMode.Moving -> {
                        // Relative move only — no click / no button.
                    }
                    else -> Unit
                }
                fingerMode = FingerMode.Idle
                multiTouch = false
                lastCentroid = null
                suppressNextUpClick = false
            }
        }
        return true
    }

    /** Absolute drag: draw a rectangle, then report remote corners on finger up. */
    private fun handleSelectTouch(event: MotionEvent): Boolean {
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                selectDragging = true
                selectStartViewX = event.x
                selectStartViewY = event.y
                selectionView.showRect(event.x, event.y, event.x, event.y)
                cancelLongPressTimer()
                stopEdgePanLoop()
            }
            MotionEvent.ACTION_MOVE -> {
                if (selectDragging) {
                    selectionView.showRect(selectStartViewX, selectStartViewY, event.x, event.y)
                }
            }
            MotionEvent.ACTION_UP -> {
                if (selectDragging) {
                    selectionView.showRect(selectStartViewX, selectStartViewY, event.x, event.y)
                    val start = viewToRemote(selectStartViewX, selectStartViewY)
                    val end = viewToRemote(event.x, event.y)
                    selectDragging = false
                    if (start != null && end != null) {
                        val dist = hypot(event.x - selectStartViewX, event.y - selectStartViewY)
                        if (dist > tapSlop) {
                            callbacks?.onSelectComplete?.invoke(start.first, start.second, end.first, end.second)
                        } else {
                            // Tiny tap: still click at that point then Ctrl+C via completeSelectDrag
                            // with identical corners (click, not drag).
                            callbacks?.onSelectComplete?.invoke(start.first, start.second, start.first, start.second)
                        }
                    }
                    // Keep the rect briefly so the user sees what was sent.
                    handler.postDelayed({ clearSelectionRect() }, 350L)
                }
            }
            MotionEvent.ACTION_CANCEL -> {
                selectDragging = false
                clearSelectionRect()
            }
            MotionEvent.ACTION_POINTER_DOWN -> {
                // Ignore multi-touch while selecting.
            }
        }
        return true
    }

    private fun clearSelectionRect() {
        selectDragging = false
        selectionView.clear()
    }

    private fun viewToRemote(vx: Float, vy: Float): Pair<Int, Int>? {
        val bmp = bitmap
        if (bmp == null || screenW <= 0 || screenH <= 0) return null
        val inv = Matrix()
        if (!drawMatrix.invert(inv)) return null
        mapPts[0] = vx
        mapPts[1] = vy
        inv.mapPoints(mapPts)
        if (bmp.width <= 0 || bmp.height <= 0) return null
        val rx = (mapPts[0] / bmp.width * screenW).toInt().coerceIn(0, screenW - 1)
        val ry = (mapPts[1] / bmp.height * screenH).toInt().coerceIn(0, screenH - 1)
        return rx to ry
    }

    private fun startEdgePanLoop() {
        if (scale <= 1f || multiTouch) {
            stopEdgePanLoop()
            return
        }
        if (fingerMode != FingerMode.Pending && fingerMode != FingerMode.Moving) {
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
            // Auto-pan when the *virtual cursor* sits near the viewport edge.
            val p = remoteToView(cursorRemoteX, cursorRemoteY)
            val pushX = edgePush(p.x, width.toFloat(), edgeMarginPx)
            val pushY = edgePush(p.y, height.toFloat(), edgeMarginPx)
            if (pushX != 0f || pushY != 0f) {
                translateX -= pushX * edgeMaxSpeedPxPerSec * dtSec
                translateY -= pushY * edgeMaxSpeedPxPerSec * dtSec
                clampTranslation()
                applyTransform()
                refreshCursorDraw()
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
        fingerMode = FingerMode.Cancelled // swallow the upcoming UP as a tap
        fireRightClick()
        performHapticFeedback(android.view.HapticFeedbackConstants.LONG_PRESS)
    }

    private fun fireLeftClick() {
        val (x, y) = cursorRemoteInts()
        callbacks?.onMove(x, y)
        callbacks?.onButton(x, y, true, MouseButtonKind.Left)
        callbacks?.onButton(x, y, false, MouseButtonKind.Left)
    }

    private fun fireRightClick() {
        val (x, y) = cursorRemoteInts()
        callbacks?.onMove(x, y)
        callbacks?.onButton(x, y, true, MouseButtonKind.Right)
        callbacks?.onButton(x, y, false, MouseButtonKind.Right)
        cursorView.flashRightClick()
    }

    private fun cancelFingerForMultiTouch() {
        cancelLongPressTimer()
        stopEdgePanLoop()
        fingerMode = FingerMode.Cancelled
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

    companion object {
        private const val MIN_SCALE = 1f
        private const val MAX_SCALE = 5f
        private const val LONG_PRESS_MS = 450L
        private const val EDGE_MARGIN_DP = 72f
        private const val EDGE_MAX_SPEED_DP_PER_SEC = 1200f
    }
}

/** Translucent rectangle while Select mode is dragging. */
private class SelectionOverlay(context: Context) : View(context) {
    private var left = 0f
    private var top = 0f
    private var right = 0f
    private var bottom = 0f
    private var active = false

    private val fillPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.FILL
        color = 0x554EA1FF
    }
    private val strokePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = 2f * resources.displayMetrics.density
        color = 0xFF4EA1FF.toInt()
    }

    fun showRect(x1: Float, y1: Float, x2: Float, y2: Float) {
        left = min(x1, x2)
        top = min(y1, y2)
        right = max(x1, x2)
        bottom = max(y1, y2)
        active = true
        visibility = VISIBLE
        invalidate()
    }

    fun clear() {
        active = false
        visibility = GONE
        invalidate()
    }

    override fun onDraw(canvas: Canvas) {
        if (!active) return
        canvas.drawRect(left, top, right, bottom, fillPaint)
        canvas.drawRect(left, top, right, bottom, strokePaint)
    }
}

/** Small arrow pointer; tip is the virtual cursor position. */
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
