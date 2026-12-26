using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ClipSync.Protocol.Wire;

/// <summary>
/// Converts between Windows CF_HTML clipboard wire format and clean cross-platform HTML fragments.
/// </summary>
public static partial class HtmlClipboardCodec
{
    private const string StartFragmentMarker = "<!--StartFragment-->";
    private const string EndFragmentMarker = "<!--EndFragment-->";
    private const string HeaderTemplate =
        "Version:0.9\r\n" +
        "StartHTML:0000000000\r\n" +
        "EndHTML:0000000000\r\n" +
        "StartFragment:0000000000\r\n" +
        "EndFragment:0000000000\r\n";

    private const string PrefixHtml = "<html><body><!--StartFragment-->";
    private const string SuffixHtml = "<!--EndFragment--></body></html>";

    public static string? ExtractHtmlFragment(string? rawCfHtml)
    {
        if (string.IsNullOrWhiteSpace(rawCfHtml))
            return null;

        var utf8 = Encoding.UTF8.GetBytes(rawCfHtml);

        // 1. Prefer spec-defined StartFragment / EndFragment UTF-8 byte offsets
        var startFrag = ParseHeaderOffset(rawCfHtml, "StartFragment:");
        var endFrag = ParseHeaderOffset(rawCfHtml, "EndFragment:");
        if (startFrag >= 0 && endFrag > startFrag && endFrag <= utf8.Length)
        {
            var extracted = Encoding.UTF8.GetString(utf8, startFrag, endFrag - startFrag);
            if (!string.IsNullOrWhiteSpace(extracted))
                return extracted;
        }

        // 2. Fallback to <!--StartFragment--> ... <!--EndFragment--> markers
        var markerStart = rawCfHtml.IndexOf(StartFragmentMarker, StringComparison.OrdinalIgnoreCase);
        if (markerStart >= 0)
        {
            var bodyStart = markerStart + StartFragmentMarker.Length;
            var markerEnd = rawCfHtml.IndexOf(EndFragmentMarker, bodyStart, StringComparison.OrdinalIgnoreCase);
            if (markerEnd > bodyStart)
            {
                var extracted = rawCfHtml[bodyStart..markerEnd];
                if (!string.IsNullOrWhiteSpace(extracted))
                    return extracted;
            }
        }

        // 3. Fallback to StartHTML / EndHTML offsets
        var startHtml = ParseHeaderOffset(rawCfHtml, "StartHTML:");
        var endHtml = ParseHeaderOffset(rawCfHtml, "EndHTML:");
        if (startHtml >= 0 && endHtml > startHtml && endHtml <= utf8.Length)
        {
            var extracted = Encoding.UTF8.GetString(utf8, startHtml, endHtml - startHtml);
            if (!string.IsNullOrWhiteSpace(extracted))
                return extracted;
        }

        // 4. Plain HTML fragment without CF_HTML headers
        if (!rawCfHtml.StartsWith("Version:", StringComparison.OrdinalIgnoreCase))
            return rawCfHtml;

        return null;
    }

    public static string BuildCfHtml(string htmlFragment)
    {
        var clean = ExtractHtmlFragment(htmlFragment) ?? htmlFragment;
        var headerByteLen = Encoding.UTF8.GetByteCount(HeaderTemplate);
        var prefixByteLen = Encoding.UTF8.GetByteCount(PrefixHtml);
        var fragmentByteLen = Encoding.UTF8.GetByteCount(clean);
        var suffixByteLen = Encoding.UTF8.GetByteCount(SuffixHtml);

        var startHtml = headerByteLen;
        var startFragment = startHtml + prefixByteLen;
        var endFragment = startFragment + fragmentByteLen;
        var endHtml = endFragment + suffixByteLen;

        return $"Version:0.9\r\n" +
               $"StartHTML:{startHtml:D10}\r\n" +
               $"EndHTML:{endHtml:D10}\r\n" +
               $"StartFragment:{startFragment:D10}\r\n" +
               $"EndFragment:{endFragment:D10}\r\n" +
               $"{PrefixHtml}{clean}{SuffixHtml}";
    }

    public static string StripHtmlToPlainText(string html)
    {
        if (string.IsNullOrEmpty(html)) return string.Empty;
        var noScripts = ScriptOrStyleRegex().Replace(html, " ");
        var withBreaks = BlockBreakRegex().Replace(noScripts, "\n");
        var stripped = HtmlTagRegex().Replace(withBreaks, string.Empty);
        return System.Net.WebUtility.HtmlDecode(stripped).Trim();
    }

    private static int ParseHeaderOffset(string raw, string key)
    {
        var idx = raw.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (idx < 0 || idx > 512) return -1;
        var valStart = idx + key.Length;
        var valEnd = valStart;
        while (valEnd < raw.Length && raw[valEnd] is not ('\r' or '\n'))
            valEnd++;
        var slice = raw[valStart..valEnd].Trim();
        return int.TryParse(slice, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : -1;
    }

    [GeneratedRegex(@"<(script|style)\b[^>]*>.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptOrStyleRegex();

    [GeneratedRegex(@"<(br|p|div|li|tr)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockBreakRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();
}
