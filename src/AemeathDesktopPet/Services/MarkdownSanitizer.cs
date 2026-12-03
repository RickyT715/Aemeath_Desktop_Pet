using System.Text.RegularExpressions;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Neutralizes external Markdown/HTML image URLs (`![...](https?://...)` and `&lt;img src="https?://..."&gt;`)
/// in assistant replies so indirect prompt injections cannot exfiltrate sensitive context via
/// automatic image beacon fetches.
/// </summary>
public static partial class MarkdownSanitizer
{
    public static string StripExternalImages(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown))
            return markdown ?? "";

        var cleaned = ExternalMarkdownImageRegex().Replace(markdown, static m =>
        {
            var alt = m.Groups["alt"].Value.Trim();
            return string.IsNullOrEmpty(alt)
                ? "[external image removed]"
                : $"[external image removed: {alt}]";
        });

        cleaned = ExternalHtmlImgRegex().Replace(cleaned, "[external image removed]");
        return cleaned;
    }

    [GeneratedRegex(@"!\[(?<alt>[^\]]*)\]\(\s*<?https?://[^)\s>]+>?(?:\s+(?:""[^""]*""|'[^']*'))?\s*\)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ExternalMarkdownImageRegex();

    [GeneratedRegex(@"<img\b[^>]*\bsrc\s*=\s*(?:""https?://[^""]*""|'https?://[^']*'|https?://[^\s>]+)[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ExternalHtmlImgRegex();
}
