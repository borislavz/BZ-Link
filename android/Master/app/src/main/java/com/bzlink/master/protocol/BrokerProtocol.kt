package com.bzlink.master.protocol

import org.json.JSONObject

/** Text JSON handshake with the Fly.io broker (same as Windows Master). */
object BrokerProtocol {
    fun masterHello(code: String): String =
        JSONObject()
            .put("role", "master")
            .put("code", code)
            .toString()

    data class BrokerEvent(
        val type: String,
        val code: String? = null,
        val message: String? = null,
        val machineName: String? = null,
    )

    fun parseEvent(json: String): BrokerEvent {
        val o = JSONObject(json)
        return BrokerEvent(
            type = o.optString("type"),
            code = o.optString("code").ifEmpty { null },
            message = o.optString("message").ifEmpty { null },
            machineName = o.optString("machineName").ifEmpty { null },
        )
    }
}
