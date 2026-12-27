using System.Security.Cryptography;

namespace ClipSync.Protocol.Wire;

/// <summary>
/// 随机中文房间名生成器与名称规整工具。
/// </summary>
public static class RoomNameGenerator
{
    public const int MaxLength = 24;

    private static readonly string[] Prefixes =
    [
        "薄荷", "清风", "星云", "翡翠", "松影", "晨露", "青岚", "流云",
        "竹韵", "微光", "晴空", "墨香", "暖阳", "静谧", "银杏", "琉璃"
    ];

    private static readonly string[] Suffixes =
    [
        "小屋", "工坊", "书房", "驿站", "客厅", "桌面", "茶室", "画室",
        "空间", "云台", "阁楼", "港湾", "花园", "灯塔", "拾光", "盒子"
    ];

    public static string Generate()
    {
        var p = Prefixes[RandomNumberGenerator.GetInt32(Prefixes.Length)];
        var s = Suffixes[RandomNumberGenerator.GetInt32(Suffixes.Length)];
        return p + s;
    }

    public static string Normalize(string? raw, string? fallback = null)
    {
        var trimmed = (raw ?? string.Empty)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        if (string.IsNullOrEmpty(trimmed))
            trimmed = string.IsNullOrWhiteSpace(fallback) ? Generate() : fallback.Trim();

        return trimmed.Length > MaxLength ? trimmed[..MaxLength] : trimmed;
    }
}
