package com.bzlink.master.ui

import android.graphics.Bitmap
import android.view.MotionEvent
import androidx.compose.foundation.Image
import androidx.compose.foundation.gestures.detectTransformGestures
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.ExperimentalComposeUiApi
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.input.pointer.pointerInteropFilter
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.unit.IntSize
import kotlin.math.abs

/**
 * Full-screen remote desktop surface: pinch-zoom / pan, tap = click, drag = mouse drag,
 * two-finger vertical scroll ≈ mouse wheel.
 */
@OptIn(ExperimentalComposeUiApi::class)
@Composable
fun RemoteDesktopView(
    bitmap: Bitmap?,
    mapToRemote: (viewX: Float, viewY: Float, viewW: Float, viewH: Float) -> Pair<Int, Int>?,
    onMove: (x: Int, y: Int) -> Unit,
    onButton: (x: Int, y: Int, down: Boolean) -> Unit,
    onWheel: (x: Int, y: Int, delta: Int) -> Unit,
    modifier: Modifier = Modifier,
) {
    var scale by remember { mutableFloatStateOf(1f) }
    var offset by remember { mutableStateOf(Offset.Zero) }
    var viewSize by remember { mutableStateOf(IntSize.Zero) }

    var pointerDown by remember { mutableStateOf(false) }
    var downPos by remember { mutableStateOf(Offset.Zero) }
    var lastRemote by remember { mutableStateOf<Pair<Int, Int>?>(null) }
    var activePointers by remember { mutableIntStateOf(0) }
    var lastScrollY by remember { mutableFloatStateOf(0f) }

    Box(
        modifier = modifier
            .fillMaxSize()
            .onSizeChanged { viewSize = it }
            .pointerInput(Unit) {
                detectTransformGestures { _, pan, zoom, _ ->
                    if (activePointers >= 2) {
                        scale = (scale * zoom).coerceIn(1f, 5f)
                        offset += pan
                        if (scale <= 1.01f) {
                            scale = 1f
                            offset = Offset.Zero
                        }
                    }
                }
            }
            .pointerInteropFilter { event ->
                activePointers = event.pointerCount
                val w = viewSize.width.toFloat()
                val h = viewSize.height.toFloat()
                fun toContent(x: Float, y: Float): Offset {
                    val cx = w / 2f
                    val cy = h / 2f
                    val sx = (x - cx - offset.x) / scale + cx
                    val sy = (y - cy - offset.y) / scale + cy
                    return Offset(sx, sy)
                }

                when (event.actionMasked) {
                    MotionEvent.ACTION_DOWN -> {
                        pointerDown = true
                        downPos = Offset(event.x, event.y)
                        lastScrollY = event.y
                        val content = toContent(event.x, event.y)
                        val remote = mapToRemote(content.x, content.y, w, h)
                        lastRemote = remote
                        if (remote != null) {
                            onMove(remote.first, remote.second)
                            onButton(remote.first, remote.second, true)
                        }
                        true
                    }
                    MotionEvent.ACTION_MOVE -> {
                        if (event.pointerCount >= 2) {
                            val y = event.getY(0)
                            val dy = y - lastScrollY
                            if (abs(dy) > 24f) {
                                val content = toContent(event.x, event.y)
                                val remote = mapToRemote(content.x, content.y, w, h) ?: lastRemote
                                if (remote != null) {
                                    val delta = if (dy > 0) 120 else -120
                                    onWheel(remote.first, remote.second, delta)
                                }
                                lastScrollY = y
                            }
                            true
                        } else if (pointerDown) {
                            val content = toContent(event.x, event.y)
                            val remote = mapToRemote(content.x, content.y, w, h)
                            if (remote != null) {
                                onMove(remote.first, remote.second)
                                lastRemote = remote
                            }
                            true
                        } else {
                            false
                        }
                    }
                    MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                        if (pointerDown) {
                            val content = toContent(event.x, event.y)
                            val remote = mapToRemote(content.x, content.y, w, h) ?: lastRemote
                            if (remote != null) {
                                onButton(remote.first, remote.second, false)
                            }
                        }
                        pointerDown = false
                        true
                    }
                    MotionEvent.ACTION_POINTER_DOWN -> {
                        if (pointerDown) {
                            lastRemote?.let { onButton(it.first, it.second, false) }
                            pointerDown = false
                        }
                        lastScrollY = event.y
                        true
                    }
                    else -> false
                }
            },
        contentAlignment = Alignment.Center,
    ) {
        if (bitmap != null && !bitmap.isRecycled) {
            Image(
                bitmap = bitmap.asImageBitmap(),
                contentDescription = "Remote desktop",
                contentScale = ContentScale.Fit,
                modifier = Modifier
                    .fillMaxSize()
                    .graphicsLayer {
                        scaleX = scale
                        scaleY = scale
                        translationX = offset.x
                        translationY = offset.y
                    },
            )
        }
    }
}
