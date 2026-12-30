package com.clipsync.app.protocol

import com.clipsync.app.crypto.SyncCrypto
import java.security.SecureRandom

object EventIdGenerator {
    private val rng = SecureRandom()

    fun next(nowMs: Long = System.currentTimeMillis()): String {
        val rand = ByteArray(4)
        rng.nextBytes(rand)
        return "%012x-%s".format(nowMs, SyncCrypto.toHexLower(rand))
    }
}

class DeduplicationCache(private val capacity: Int = 256) {
    private val gate = Any()
    private val set = LinkedHashSet<String>()

    fun tryMarkSeen(eventId: String): Boolean {
        if (eventId.isEmpty()) return false
        synchronized(gate) {
            if (!set.add(eventId)) return false
            while (set.size > capacity) {
                val first = set.iterator().next()
                set.remove(first)
            }
            return true
        }
    }

    fun remove(eventId: String): Boolean {
        if (eventId.isEmpty()) return false
        synchronized(gate) { return set.remove(eventId) }
    }

    fun hasSeen(eventId: String): Boolean {
        if (eventId.isEmpty()) return false
        synchronized(gate) { return set.contains(eventId) }
    }
}

class LoopGuard(private val windowMs: Long = 6_000L) {
    private data class AppliedEntry(val eventId: String, val sha256Hex: String, val appliedAtMs: Long)

    private val gate = Any()
    private val entries = mutableListOf<AppliedEntry>()

    fun recordRemoteApply(eventId: String, sha256Hex: String, nowMs: Long = System.currentTimeMillis()) {
        synchronized(gate) {
            pruneLocked(nowMs)
            entries.add(AppliedEntry(eventId, sha256Hex, nowMs))
        }
    }

    fun shouldSuppress(originEventId: String?, sha256Hex: String?, nowMs: Long = System.currentTimeMillis()): Boolean {
        synchronized(gate) {
            pruneLocked(nowMs)
            return entries.any { e ->
                (!originEventId.isNullOrEmpty() && e.eventId == originEventId) ||
                    (!sha256Hex.isNullOrEmpty() && e.sha256Hex.equals(sha256Hex, ignoreCase = true))
            }
        }
    }

    private fun pruneLocked(nowMs: Long) {
        entries.removeAll { nowMs - it.appliedAtMs > windowMs }
    }
}
