package com.bzlink.master.session

import android.os.NetworkOnMainThreadException
import java.net.ConnectException
import java.net.NoRouteToHostException
import java.net.PortUnreachableException
import java.net.SocketException
import java.net.SocketTimeoutException
import java.net.UnknownHostException

/**
 * Turns throwables into status text that is never the literal string "null"
 * (common when [Throwable.getMessage] is null on Android network errors / NPE /
 * [NetworkOnMainThreadException]).
 */
object ConnectionErrors {
    fun format(t: Throwable, fallback: String = "Unexpected error"): String {
        val detail = firstUsefulMessage(t)
        return when (t) {
            is NetworkOnMainThreadException ->
                "Network call blocked on UI thread — try again (this is a bug if it persists)."
            is UnknownHostException ->
                "Host not found${detail?.let { ": $it" } ?: " — check Tailscale DNS / IP"}."
            is SocketTimeoutException ->
                "Connection timed out${detail?.let { ": $it" } ?: " — host unreachable or Client not listening"}."
            is NoRouteToHostException ->
                "No route to host${detail?.let { ": $it" } ?: ""} — is Tailscale connected?"
            is PortUnreachableException ->
                "Port unreachable${detail?.let { ": $it" } ?: ""}."
            is ConnectException ->
                "Connection refused or unreachable${detail?.let { ": $it" } ?: " — is Client running on port 19500?"}."
            is SocketException ->
                "Network error${detail?.let { ": $it" } ?: " (${t.javaClass.simpleName})"}."
            is NullPointerException ->
                "Internal error (null reference)${detail?.let { ": $it" } ?: ""}."
            else -> detail ?: "$fallback (${t.javaClass.simpleName})"
        }
    }

    private fun firstUsefulMessage(t: Throwable): String? {
        var cur: Throwable? = t
        while (cur != null) {
            val m = cur.message?.trim()
            if (!m.isNullOrEmpty() && !m.equals("null", ignoreCase = true)) {
                return m
            }
            cur = cur.cause
        }
        return null
    }
}
