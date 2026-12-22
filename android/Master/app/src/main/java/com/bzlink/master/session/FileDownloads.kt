package com.bzlink.master.session

import android.content.ContentValues
import android.content.Context
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import com.bzlink.master.protocol.FileOfferMessage
import java.io.File
import java.io.FileOutputStream
import java.io.OutputStream

internal object FileDownloads {
    data class Sink(
        val displayPath: String,
        val output: OutputStream,
        val finish: (Boolean) -> Unit,
    )

    fun openSink(context: Context, fileName: String): Sink {
        val safe = FileOfferMessage.sanitizeFileName(fileName)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, safe)
                put(MediaStore.Downloads.MIME_TYPE, "application/octet-stream")
                put(MediaStore.Downloads.IS_PENDING, 1)
            }
            val resolver = context.contentResolver
            val uri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
                ?: throw IllegalStateException("Could not create Downloads entry.")
            val out = resolver.openOutputStream(uri)
                ?: throw IllegalStateException("Could not open Downloads stream.")
            return Sink(
                displayPath = "Downloads/$safe",
                output = out,
                finish = { ok ->
                    try {
                        try {
                            out.flush()
                            out.close()
                        } catch (_: Throwable) {
                        }
                        if (ok) {
                            values.clear()
                            values.put(MediaStore.Downloads.IS_PENDING, 0)
                            resolver.update(uri, values, null, null)
                        } else {
                            resolver.delete(uri, null, null)
                        }
                    } catch (_: Throwable) {
                    }
                },
            )
        }

        val dir = context.getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS)
            ?: context.filesDir
        dir.mkdirs()
        val dest = uniqueFile(dir, safe)
        val out = FileOutputStream(dest)
        return Sink(
            displayPath = dest.absolutePath,
            output = out,
            finish = { ok ->
                try {
                    out.close()
                } catch (_: Throwable) {
                }
                if (!ok) {
                    try {
                        dest.delete()
                    } catch (_: Throwable) {
                    }
                }
            },
        )
    }

    fun uniqueFile(dir: File, fileName: String): File {
        val safe = FileOfferMessage.sanitizeFileName(fileName)
        var dest = File(dir, safe)
        if (!dest.exists()) return dest
        val stem = safe.substringBeforeLast('.', safe)
        val ext = if (safe.contains('.')) ".${safe.substringAfterLast('.')}" else ""
        for (i in 2 until 10_000) {
            dest = File(dir, "$stem ($i)$ext")
            if (!dest.exists()) return dest
        }
        return File(dir, "$stem-${System.currentTimeMillis()}$ext")
    }

    fun displayName(context: Context, uri: Uri): String {
        context.contentResolver.query(uri, null, null, null, null)?.use { cursor ->
            val idx = cursor.getColumnIndex(android.provider.OpenableColumns.DISPLAY_NAME)
            if (idx >= 0 && cursor.moveToFirst()) {
                val name = cursor.getString(idx)
                if (!name.isNullOrBlank()) return name
            }
        }
        return uri.lastPathSegment?.substringAfterLast('/') ?: "file"
    }
}
