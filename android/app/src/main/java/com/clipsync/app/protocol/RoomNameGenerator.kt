package com.clipsync.app.protocol

import java.security.SecureRandom

/**
 * 随机中文房间名生成器与名称规整工具（与 Windows 端词库保持一致）。
 */
object RoomNameGenerator {
    const val MAX_LENGTH = 24

    private val random = SecureRandom()

    private val prefixes = arrayOf(
        "薄荷", "清风", "星云", "翡翠", "松影", "晨露", "青岚", "流云",
        "竹韵", "微光", "晴空", "墨香", "暖阳", "静谧", "银杏", "琉璃"
    )

    private val suffixes = arrayOf(
        "小屋", "工坊", "书房", "驿站", "客厅", "桌面", "茶室", "画室",
        "空间", "云台", "阁楼", "港湾", "花园", "灯塔", "拾光", "盒子"
    )

    fun generate(): String {
        val p = prefixes[random.nextInt(prefixes.size)]
        val s = suffixes[random.nextInt(suffixes.size)]
        return p + s
    }

    fun normalize(raw: String?, fallback: String? = null): String {
        val trimmed = (raw ?: "")
            .replace('\r', ' ')
            .replace('\n', ' ')
            .trim()
        val chosen = when {
            trimmed.isNotEmpty() -> trimmed
            !fallback.isNullOrBlank() -> fallback.trim()
            else -> generate()
        }
        return if (chosen.length > MAX_LENGTH) chosen.substring(0, MAX_LENGTH) else chosen
    }
}
