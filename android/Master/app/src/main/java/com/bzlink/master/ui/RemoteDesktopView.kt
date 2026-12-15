package com.bzlink.master.ui

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Bitmap
import android.graphics.Matrix
import android.graphics.PointF
import android.view.GestureDetector
import android.view.MotionEvent
import android.view.ScaleGestureDetector
import android.widget.FrameLayout
import android.widget.ImageView
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.viewinterop.AndroidView
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min

/**
 * Full-screen remote desktop surface.
 *
 * Gesture split:
 * - 1 finger: remote mouse (tap = click, drag = move while held)
 * - 2 fingers: pinch zoom via [ScaleGestureDetector]; pan while scale > 1
 * - 2-finger vertical drag at scale == 1: mouse wheel (optional scroll)
 */
@Composable
fun RemoteDesktopView(
    bitmap: Bitmap?,
    mapToRemote: (viewX: Float, viewY: Float, viewW: Float, viewH: Float) -> Pair<Int, Int>?,
    onMove: (x: Int, y: Int) -> Unit,
    onButton: (x: Int, y: Int, down: Boolean) -> Unit,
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
    val onButton: (x: Int, y: Int, down: Boolean) -> Unit,
    val onWheel: (x: Int, y: Int, delta: Int) -> Unit,
)

@SuppressLint("ClickableViewAccessibility")
private class ZoomableRemoteSurface(context: Context) : FrameLayout(context) {
    var callbacks: ZoomCallbacks? = null

    private val imageView = ImageView(context).apply {
        scaleType = ImageView.ScaleType.MATRIX
        layoutParams = LayoutParams(LayoutParams.MATCH_PARENT, LayoutParams.MATCH_PARENT)
    }

    private var bitmap: Bitmap? = null
    private var scale = 1f
    private var translateX = 0f
    private var translateY = 0f

    private var mouseActive = false
    private var lastRemote: Pair<Int, Int>? = null
    private var lastCentroid: PointF? = null
    private var lastScrollY = 0f
    private var multiTouch = false
    private var lastFocusX = 0f
    private var lastFocusY = 0f

    private val drawMatrix = Matrix()
    private val baseMatrix = Matrix()

    private val scaleDetector = ScaleGestureDetector(
        context,
        object : ScaleGestureDetector.SimpleOnScaleGestureListener() {
            override fun onScaleBegin(detector: ScaleGestureDetector): Boolean {
                cancelMouse()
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

                // Zoom around the pinch focus, then pan by focus movement.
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

    // Double-tap resets zoom (nice UX; does not conflict with single-tap click timing much
    // because we still send mouse down/up on single taps via onTouch).
    private val gestureDetector = GestureDetector(
        context,
        object : GestureDetector.SimpleOnGestureListener() {
            override fun onDoubleTap(e: MotionEvent): Boolean {
                scale = 1f
                translateX = 0f
                translateY = 0f
                applyTransform()
                return true
            }
        },
    )

    init {
        addView(imageView)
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
        // Rebuild fit matrix after layout; if already laid out, apply now.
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
        // User zoom/pan is applied in view space around the view origin after the fit matrix.
        // Equivalent: scale about view center via translate → scale → translate, then add pan.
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
        // Max pan so content edges can reach view edges (or center if content smaller).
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
                mouseActive = true
                lastScrollY = event.y
                sendMouseDown(event.x, event.y)
            }
            MotionEvent.ACTION_POINTER_DOWN -> {
                cancelMouse()
                multiTouch = true
                if (event.pointerCount >= 2) {
                    lastCentroid = centroid(event)
                    lastScrollY = lastCentroid!!.y
                }
            }
            MotionEvent.ACTION_MOVE -> {
                if (event.pointerCount >= 2 || scaleDetector.isInProgress) {
                    cancelMouse()
                    multiTouch = true
                    val c = centroid(event)
                    val prev = lastCentroid
                    if (prev != null && !scaleDetector.isInProgress) {
                        if (scale > 1f) {
                            // Two-finger pan while zoomed (pinch owns motion while isInProgress).
                            translateX += c.x - prev.x
                            translateY += c.y - prev.y
                            clampTranslation()
                            applyTransform()
                        } else {
                            // At fit scale: vertical two-finger drag ≈ mouse wheel.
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
                } else if (mouseActive && !multiTouch) {
                    sendMouseMove(event.x, event.y)
                }
            }
            MotionEvent.ACTION_POINTER_UP -> {
                lastCentroid = if (event.pointerCount > 2) {
                    // Remaining fingers after one lifts — recompute excluding the lifting pointer.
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
                if (mouseActive) {
                    sendMouseUp(event.x, event.y)
                }
                mouseActive = false
                multiTouch = false
                lastCentroid = null
            }
        }
        return true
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

    private fun sendMouseDown(x: Float, y: Float) {
        val content = toContent(x, y)
        val remote = mapPoint(content.x, content.y) ?: return
        lastRemote = remote
        callbacks?.onMove(remote.first, remote.second)
        callbacks?.onButton(remote.first, remote.second, true)
    }

    private fun sendMouseMove(x: Float, y: Float) {
        val content = toContent(x, y)
        val remote = mapPoint(content.x, content.y) ?: return
        lastRemote = remote
        callbacks?.onMove(remote.first, remote.second)
    }

    private fun sendMouseUp(x: Float, y: Float) {
        val content = toContent(x, y)
        val remote = mapPoint(content.x, content.y) ?: lastRemote ?: return
        callbacks?.onButton(remote.first, remote.second, false)
    }

    private fun cancelMouse() {
        if (!mouseActive) return
        mouseActive = false
        lastRemote?.let { callbacks?.onButton(it.first, it.second, false) }
    }

    companion object {
        private const val MIN_SCALE = 1f
        private const val MAX_SCALE = 5f
    }
}
