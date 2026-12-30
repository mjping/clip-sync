package com.clipsync.app.protocol

/**
 * Normalizes user-friendly relay inputs (bare domain, IP:port, http/https, or full ws/wss URLs)
 * into canonical WebSocket endpoint URLs ending with /ws when no explicit path is specified.
 */
object RelayUrlNormalizer {
    const val DEFAULT_PATH = "/ws"

    fun normalizeOrEmpty(raw: String?): String =
        normalize(raw).getOrDefault("")

    fun normalize(raw: String?): Result<String> {
        val trimmed = raw?.trim().orEmpty()
        if (trimmed.isEmpty()) {
            return Result.failure(IllegalArgumentException("请填写中转域名或 IP:端口"))
        }
        if (trimmed.any { it.isWhitespace() }) {
            return Result.failure(IllegalArgumentException("中转地址不能包含空格"))
        }

        var explicitScheme: String? = null
        val rest: String
        val schemeIdx = trimmed.indexOf("://")
        if (schemeIdx >= 0) {
            explicitScheme = when (trimmed.substring(0, schemeIdx).lowercase()) {
                "ws", "http" -> "ws"
                "wss", "https" -> "wss"
                else -> return Result.failure(
                    IllegalArgumentException("仅支持填写域名、IP:端口，或 ws://、wss://、http://、https:// 地址")
                )
            }
            rest = trimmed.substring(schemeIdx + 3)
        } else {
            rest = trimmed
        }

        val withoutHash = rest.substringBefore('#')
        val pathStart = withoutHash.indexOfFirst { it == '/' || it == '?' }
        val authority = if (pathStart >= 0) withoutHash.substring(0, pathStart) else withoutHash
        val pathAndQuery = if (pathStart >= 0) withoutHash.substring(pathStart) else ""

        if (authority.isEmpty() || authority.contains('@')) {
            return Result.failure(IllegalArgumentException("中转地址格式不正确，请填写域名或 IP:端口"))
        }

        val parsed = parseAuthority(authority).getOrElse { return Result.failure(it) }

        val scheme = explicitScheme ?: if (parsed.isIpOrLocalhost) {
            if (parsed.port == 443) "wss" else "ws"
        } else {
            if (parsed.port == 80) "ws" else "wss"
        }

        val includePort = parsed.port != null &&
            !((scheme == "ws" && parsed.port == 80) || (scheme == "wss" && parsed.port == 443))
        val formattedAuthority = if (includePort) "${parsed.host}:${parsed.port}" else parsed.host

        val qIdx = pathAndQuery.indexOf('?')
        val rawPath = if (qIdx >= 0) pathAndQuery.substring(0, qIdx) else pathAndQuery
        val query = if (qIdx >= 0) pathAndQuery.substring(qIdx) else ""

        val path = when {
            rawPath.isEmpty() || rawPath == "/" -> DEFAULT_PATH
            rawPath.startsWith("/") -> rawPath
            else -> "/$rawPath"
        }

        return Result.success("$scheme://$formattedAuthority$path$query")
    }

    /**
     * 校验并将局域网电脑直连地址（`IP:端口`、`[IPv6]:端口`、`主机名:端口` 或 `ws://`/`wss://` URL）
     * 规范化为可安全传给 OkHttp 的 WebSocket URL。
     */
    fun normalizeLanWsUrl(raw: String?): Result<String> {
        val trimmed = raw?.trim().orEmpty()
        if (trimmed.isEmpty()) {
            return Result.failure(IllegalArgumentException("局域网地址不能为空"))
        }
        if (trimmed.any { it.isWhitespace() || it.isISOControl() }) {
            return Result.failure(IllegalArgumentException("局域网地址不能包含空格或控制字符"))
        }

        val schemeIdx = trimmed.indexOf("://")
        val explicitScheme: String?
        val rest: String
        if (schemeIdx >= 0) {
            explicitScheme = when (trimmed.substring(0, schemeIdx).lowercase()) {
                "ws" -> "ws"
                "wss" -> "wss"
                else -> return Result.failure(
                    IllegalArgumentException("局域网地址请填写 IP:端口（如 192.168.1.10:19527）或 ws:// 地址")
                )
            }
            rest = trimmed.substring(schemeIdx + 3)
        } else {
            explicitScheme = null
            rest = trimmed
        }

        val withoutHash = rest.substringBefore('#')
        val pathStart = withoutHash.indexOfFirst { it == '/' || it == '?' }
        val authority = if (pathStart >= 0) withoutHash.substring(0, pathStart) else withoutHash
        val pathAndQuery = if (pathStart >= 0) withoutHash.substring(pathStart) else ""

        if (authority.isEmpty() || authority.contains('@')) {
            return Result.failure(IllegalArgumentException("局域网地址格式不正确，请填写 IP:端口（如 192.168.1.10:19527）"))
        }

        val parsed = parseAuthority(authority).getOrElse { return Result.failure(it) }
        if (explicitScheme == null && parsed.port == null) {
            return Result.failure(IllegalArgumentException("局域网地址请包含端口号（如 192.168.1.10:19527）"))
        }

        val scheme = explicitScheme ?: "ws"
        val includePort = parsed.port != null &&
            !((scheme == "ws" && parsed.port == 80) || (scheme == "wss" && parsed.port == 443))
        val formattedAuthority = if (includePort) "${parsed.host}:${parsed.port}" else parsed.host

        val qIdx = pathAndQuery.indexOf('?')
        val rawPath = if (qIdx >= 0) pathAndQuery.substring(0, qIdx) else pathAndQuery
        val query = if (qIdx >= 0) pathAndQuery.substring(qIdx) else ""

        val path = when {
            rawPath.isEmpty() || rawPath == "/" -> DEFAULT_PATH
            rawPath.startsWith("/") -> rawPath
            else -> "/$rawPath"
        }

        return Result.success("$scheme://$formattedAuthority$path$query")
    }

    private data class ParsedAuthority(
        val host: String,
        val port: Int?,
        val isIpOrLocalhost: Boolean
    )

    private fun parseAuthority(authority: String): Result<ParsedAuthority> {
        if (authority.startsWith("[")) {
            val closeIdx = authority.indexOf(']')
            if (closeIdx <= 1) {
                return Result.failure(IllegalArgumentException("IPv6 地址格式不正确，示例：[::1]:19528"))
            }
            val ipv6Inner = authority.substring(1, closeIdx)
            if (!isValidIpv6Literal(ipv6Inner)) {
                return Result.failure(IllegalArgumentException("IPv6 地址格式不正确"))
            }
            val tail = authority.substring(closeIdx + 1)
            val rawPort = if (tail.isNotEmpty()) {
                if (!tail.startsWith(":") || tail.length == 1) {
                    return Result.failure(IllegalArgumentException("端口格式不正确"))
                }
                tail.substring(1)
            } else {
                null
            }
            val port = parseOptionalPort(rawPort).getOrElse { return Result.failure(it) }
            return Result.success(ParsedAuthority("[${ipv6Inner.lowercase()}]", port, isIpOrLocalhost = true))
        }

        val firstColon = authority.indexOf(':')
        val lastColon = authority.lastIndexOf(':')
        if (firstColon != lastColon) {
            if (isValidIpv6Literal(authority)) {
                return Result.success(ParsedAuthority("[${authority.lowercase()}]", null, isIpOrLocalhost = true))
            }
            return Result.failure(IllegalArgumentException("中转地址格式不正确，IPv6 带端口请用方括号如 [::1]:19528"))
        }

        val rawHost: String
        val rawPort: String?
        if (firstColon >= 0) {
            rawHost = authority.substring(0, firstColon)
            rawPort = authority.substring(firstColon + 1)
            if (rawPort.isEmpty()) {
                return Result.failure(IllegalArgumentException("端口号不能为空"))
            }
        } else {
            rawHost = authority
            rawPort = null
        }

        val port = parseOptionalPort(rawPort).getOrElse { return Result.failure(it) }
        if (rawHost.isEmpty()) {
            return Result.failure(IllegalArgumentException("请填写中转域名或 IP"))
        }

        if (isNumericDotSequence(rawHost)) {
            if (!isValidStrictIpv4(rawHost)) {
                return Result.failure(IllegalArgumentException("IPv4 地址格式不正确"))
            }
            return Result.success(ParsedAuthority(rawHost, port, isIpOrLocalhost = true))
        }

        val lowerHost = rawHost.lowercase()
        if (!isValidHostname(lowerHost)) {
            return Result.failure(IllegalArgumentException("域名格式不正确，请检查是否包含非法字符"))
        }

        val isLocal = lowerHost == "localhost" || lowerHost.endsWith(".local")
        return Result.success(ParsedAuthority(lowerHost, port, isIpOrLocalhost = isLocal))
    }

    private fun parseOptionalPort(rawPort: String?): Result<Int?> {
        if (rawPort == null) return Result.success(null)
        if (rawPort.any { it !in '0'..'9' }) {
            return Result.failure(IllegalArgumentException("端口必须为 1~65535 的数字"))
        }
        val p = rawPort.toIntOrNull()
            ?: return Result.failure(IllegalArgumentException("端口需在 1~65535 之间"))
        if (p !in 1..65535) {
            return Result.failure(IllegalArgumentException("端口需在 1~65535 之间"))
        }
        return Result.success(p)
    }

    private fun isNumericDotSequence(s: String): Boolean {
        var hasDigit = false
        for (ch in s) {
            when {
                ch in '0'..'9' -> hasDigit = true
                ch == '.' -> Unit
                else -> return false
            }
        }
        return hasDigit
    }

    private fun isValidStrictIpv4(s: String): Boolean {
        val parts = s.split('.')
        if (parts.size != 4) return false
        return parts.all { part ->
            part.length in 1..3 && part.all { it in '0'..'9' } && (part.toIntOrNull() ?: -1) in 0..255
        }
    }

    private fun isValidIpv6Literal(s: String): Boolean {
        if (s.isEmpty() || !s.contains(':')) return false
        if (s.any { it !in '0'..'9' && it !in 'a'..'f' && it !in 'A'..'F' && it != ':' && it != '.' }) return false
        if (s.contains(":::")) return false
        if ((s.startsWith(':') && !s.startsWith("::")) || (s.endsWith(':') && !s.endsWith("::"))) return false

        val halves = s.split("::")
        if (halves.size > 2) return false

        val leftParts = if (halves[0].isEmpty()) emptyList() else halves[0].split(':')
        val rightParts = if (halves.size == 2 && halves[1].isNotEmpty()) halves[1].split(':') else emptyList()
        if (leftParts.any { it.isEmpty() } || rightParts.any { it.isEmpty() }) return false

        val allParts = leftParts + rightParts
        var groupCount = 0
        for ((index, part) in allParts.withIndex()) {
            if (part.contains('.')) {
                if (index != allParts.lastIndex || !isValidStrictIpv4(part)) return false
                groupCount += 2
            } else {
                if (part.length !in 1..4 || part.any { it !in '0'..'9' && it !in 'a'..'f' && it !in 'A'..'F' }) {
                    return false
                }
                groupCount += 1
            }
        }

        return if (halves.size == 1) groupCount == 8 else groupCount < 8
    }

    private fun isValidHostname(host: String): Boolean {
        if (host.isEmpty() || host.length > 253) return false
        if (host.startsWith('.') || host.endsWith('.')) return false
        return host.split('.').all { label ->
            label.length in 1..63 &&
                label.first() != '-' &&
                label.last() != '-' &&
                label.all { it in 'a'..'z' || it in '0'..'9' || it == '-' }
        }
    }
}
