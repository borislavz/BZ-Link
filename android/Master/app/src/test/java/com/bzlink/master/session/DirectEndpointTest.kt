package com.bzlink.master.session

import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test

class DirectEndpointTest {
    @Test
    fun parsesPlainIpAndPortField() {
        val e = DirectEndpoint.parse("100.75.27.93", "19500")
        assertEquals("100.75.27.93", e.host)
        assertEquals(19500, e.port)
    }

    @Test
    fun parsesClientUiPasteWithTailscaleLabel() {
        // Pre-fix Client display format users copy into Host.
        val e = DirectEndpoint.parse("100.64.1.2:19500 (Tailscale)", "19500")
        assertEquals("100.64.1.2", e.host)
        assertEquals(19500, e.port)
    }

    @Test
    fun parsesHostColonPortOverridingPortField() {
        val e = DirectEndpoint.parse("desktop.ts.net:19501", "19500")
        assertEquals("desktop.ts.net", e.host)
        assertEquals(19501, e.port)
    }

    @Test
    fun stripsSchemes() {
        val e = DirectEndpoint.parse("tcp://100.64.1.2:19500", null)
        assertEquals("100.64.1.2", e.host)
        assertEquals(19500, e.port)
    }

    @Test
    fun rejectsEmpty() {
        assertThrows(IllegalArgumentException::class.java) {
            DirectEndpoint.parse("   ", "19500")
        }
    }
}
