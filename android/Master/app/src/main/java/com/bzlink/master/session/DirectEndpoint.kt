package com.bzlink.master.session

import com.bzlink.master.protocol.ProtocolConstants

/**
 * Parses LAN / Tailscale host input for Connect direct.
 *
 * Accepts paste from Client UI such as `100.64.1.2:19500 (Tailscale)`,
 * optional schemes (`tcp://`, `ws://`, …), `host:port`, and `[ipv6]:port`.
 */
data class DirectEndpoint(val host: String, val port: Int) {
    companion object {
        private val SCHEME = Regex("""^(?:tcp|ws|wss|http|https)://""", RegexOption.IGNORE_CASE)
        private val TRAILING_LABEL = Regex("""\s*\([^)]*\)\s*$""")
        private val IPV4 = Regex("""^(\d{1,3}(?:\.\d{1,3}){3})$""")

        /**
         * @param hostRaw Host field (may include port / labels / scheme)
         * @param portRaw Separate port field; used when [hostRaw] has no port
         * @param defaultPort Fallback when neither field supplies a port
         */
        fun parse(
            hostRaw: String,
            portRaw: String? = null,
            defaultPort: Int = ProtocolConstants.SESSION_PORT,
        ): DirectEndpoint {
            var s = hostRaw.trim()
            require(s.isNotEmpty()) { "Enter a host or Tailscale IP." }

            s = SCHEME.replace(s, "")
            // Drop path/query if someone pasted a URL-like string.
            val slash = s.indexOf('/')
            if (slash >= 0) s = s.substring(0, slash)
            s = TRAILING_LABEL.replace(s, "").trim()
            // Tolerate "host port" (space) paste.
            s = s.replace(',', ' ').trim()

            var host: String
            var portFromHost: Int? = null

            if (s.startsWith("[")) {
                // [ipv6] or [ipv6]:port
                val close = s.indexOf(']')
                require(close > 1) { "Invalid IPv6 host." }
                host = s.substring(1, close)
                val rest = s.substring(close + 1).trim()
                if (rest.startsWith(":")) {
                    portFromHost = rest.substring(1).trim().toIntOrNull()
                        ?: throw IllegalArgumentException("Invalid port.")
                } else if (rest.isNotEmpty()) {
                    throw IllegalArgumentException("Unexpected text after IPv6 host.")
                }
            } else {
                val colon = s.lastIndexOf(':')
                if (colon > 0) {
                    val maybeHost = s.substring(0, colon).trim()
                    val maybePort = s.substring(colon + 1).trim()
                    // IPv4:port or hostname:port — not bare IPv6 (multiple colons).
                    val extraColon = maybeHost.contains(':')
                    if (!extraColon && maybePort.isNotEmpty() && maybePort.all { it.isDigit() }) {
                        host = maybeHost
                        portFromHost = maybePort.toIntOrNull()
                            ?: throw IllegalArgumentException("Invalid port.")
                    } else {
                        // Likely bare IPv6 without brackets — use as host.
                        host = s
                    }
                } else {
                    // "100.64.1.2 19500" or just host
                    val parts = s.split(Regex("""\s+"""))
                    if (parts.size >= 2 && parts[0].matches(IPV4) && parts[1].all { it.isDigit() }) {
                        host = parts[0]
                        portFromHost = parts[1].toIntOrNull()
                            ?: throw IllegalArgumentException("Invalid port.")
                    } else {
                        host = s
                    }
                }
            }

            host = host.trim().trimEnd('.')
            require(host.isNotEmpty()) { "Enter a host or Tailscale IP." }

            val portText = portRaw?.trim().orEmpty()
            val port = portFromHost
                ?: portText.toIntOrNull()
                ?: defaultPort
            require(port in 1..65535) { "Invalid port." }

            return DirectEndpoint(host, port)
        }
    }
}
