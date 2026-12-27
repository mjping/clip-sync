package com.clipsync.app.protocol

import java.net.URI
import java.net.URLDecoder
import java.net.URLEncoder
import java.nio.charset.StandardCharsets

data class PairingInfo(
    val syncKey: String,
    val relayUrl: String?,
    val relayToken: String?,
    val lanEndpoint: String?,
    val roomName: String? = null,
    val roomVisible: Boolean? = null
)

object PairingUri {
    fun encode(
        syncKey: String,
        relayUrl: String? = null,
        relayToken: String? = null,
        lanEndpoint: String? = null,
        roomName: String? = null,
        roomVisible: Boolean? = null
    ): String {
        val sb = StringBuilder("clipsync://pair?v=1&k=").append(enc(syncKey.trim()))
        if (!relayUrl.isNullOrBlank()) sb.append("&r=").append(enc(relayUrl.trim()))
        if (!relayToken.isNullOrBlank()) sb.append("&rt=").append(enc(relayToken.trim()))
        if (!lanEndpoint.isNullOrBlank()) sb.append("&lan=").append(enc(lanEndpoint.trim()))
        if (!roomName.isNullOrBlank()) sb.append("&rn=").append(enc(roomName.trim()))
        if (roomVisible != null) sb.append("&rv=").append(if (roomVisible) "1" else "0")
        return sb.toString()
    }

    fun parse(raw: String): Result<PairingInfo> {
        return try {
            val uri = URI(raw.trim())
            if (!"clipsync".equals(uri.scheme, ignoreCase = true) || !"pair".equals(uri.host, ignoreCase = true)) {
                return Result.failure(IllegalArgumentException("不是 ClipSync 配对二维码"))
            }
            val params = mutableMapOf<String, String>()
            val rawQuery = uri.rawQuery ?: ""
            for (part in rawQuery.split('&')) {
                val idx = part.indexOf('=')
                if (idx <= 0) continue
                val k = dec(part.substring(0, idx)).lowercase()
                val v = dec(part.substring(idx + 1))
                params[k] = v
            }
            val syncKey = params["k"]?.trim()
            if (syncKey.isNullOrEmpty()) {
                return Result.failure(IllegalArgumentException("二维码缺少配对口令"))
            }
            val roomVisible = when (params["rv"]?.trim()?.lowercase()) {
                "1", "true" -> true
                "0", "false" -> false
                else -> null
            }
            Result.success(
                PairingInfo(
                    syncKey = syncKey,
                    relayUrl = params["r"]?.trim()?.takeIf { it.isNotEmpty() },
                    relayToken = params["rt"]?.trim()?.takeIf { it.isNotEmpty() },
                    lanEndpoint = params["lan"]?.trim()?.takeIf { it.isNotEmpty() },
                    roomName = params["rn"]?.trim()?.takeIf { it.isNotEmpty() },
                    roomVisible = roomVisible
                )
            )
        } catch (e: Exception) {
            Result.failure(IllegalArgumentException("无效的配对二维码: ${e.message}"))
        }
    }

    private fun enc(s: String): String = URLEncoder.encode(s, StandardCharsets.UTF_8.name()).replace("+", "%20")
    private fun dec(s: String): String = URLDecoder.decode(s, StandardCharsets.UTF_8.name())
}
