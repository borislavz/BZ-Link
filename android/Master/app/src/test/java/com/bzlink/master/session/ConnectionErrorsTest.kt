package com.bzlink.master.session

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.ConnectException
import java.net.SocketTimeoutException
import java.net.UnknownHostException

class ConnectionErrorsTest {
    @Test
    fun nullPointerWithoutMessage_isNotLiteralNull() {
        val text = ConnectionErrors.format(NullPointerException())
        assertFalse(text.equals("null", ignoreCase = true))
        assertFalse(text.contains(": null"))
        assertTrue(text.contains("null reference", ignoreCase = true))
    }

    @Test
    fun connectExceptionWithNullMessage_isHumanReadable() {
        val text = ConnectionErrors.format(ConnectException())
        assertFalse(text.contains("null", ignoreCase = true))
        assertTrue(text.contains("refused", ignoreCase = true) || text.contains("unreachable", ignoreCase = true))
    }

    @Test
    fun timeoutAndUnknownHost_includeUsefulWording() {
        val timeout = ConnectionErrors.format(SocketTimeoutException())
        val unknown = ConnectionErrors.format(UnknownHostException())
        assertTrue(timeout.contains("timed out", ignoreCase = true))
        assertTrue(unknown.contains("not found", ignoreCase = true))
        assertFalse(timeout.equals("null", ignoreCase = true))
        assertFalse(unknown.equals("null", ignoreCase = true))
    }

    @Test
    fun causeMessageIsUsedWhenTopIsBlank() {
        val wrapped = RuntimeException(null as String?, ConnectException("Connection refused"))
        val text = ConnectionErrors.format(wrapped)
        assertTrue(text.contains("Connection refused"))
        assertFalse(text.trim().equals("null", ignoreCase = true))
    }
}
