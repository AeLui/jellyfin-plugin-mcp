using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Mcp.Mcp;
using MediaBrowser.Model.Globalization;

namespace Jellyfin.Plugin.Mcp.Tools.Library;

/// <summary>
/// Turns language arguments into the codes Jellyfin stores for audio and subtitle streams.
/// </summary>
internal static class LanguageCodes
{
    // Jellyfin's language filters (v12.4) match streams without a language for this code.
    private const string Undefined = "und";

    /// <summary>
    /// Resolves ISO 639 codes and English language names to every code a media file may carry for them.
    /// </summary>
    /// <param name="localization">The localization manager.</param>
    /// <param name="argumentName">The tool argument, for the error message.</param>
    /// <param name="values">The languages supplied by the caller.</param>
    /// <returns>The distinct codes, in lower case; empty when no language was supplied.</returns>
    /// <exception cref="ToolException">A language is blank or unknown.</exception>
    public static IReadOnlyList<string> Resolve(ILocalizationManager localization, string argumentName, IReadOnlyList<string> values)
        => values.SelectMany(v => Codes(localization, argumentName, v.Trim())).Distinct(StringComparer.Ordinal).ToList();

    private static IEnumerable<string> Codes(ILocalizationManager localization, string argumentName, string value)
    {
        if (string.Equals(value, Undefined, StringComparison.OrdinalIgnoreCase))
        {
            return [Undefined];
        }

        var culture = value.Length == 0 ? null : localization.FindLanguageInfo(value) ?? FindByCommonName(localization, value);
        return culture is null
            ? throw new ToolException($"Invalid argument '{argumentName}': unknown language")
            : culture.ThreeLetterISOLanguageNames
                .Concat(RegionalCodes(localization, culture.TwoLetterISOLanguageName))
                .Prepend(culture.TwoLetterISOLanguageName)
                .Where(c => !string.IsNullOrEmpty(c))
                .Select(c => c.ToLowerInvariant());
    }

    // External files such as Movie.pt-BR.srt are stored with the regional code (v12.4 ExternalPathParser), not with "por".
    private static IEnumerable<string> RegionalCodes(ILocalizationManager localization, string? twoLetterCode)
        => string.IsNullOrEmpty(twoLetterCode)
            ? []
            : localization.GetCultures()
                .Select(c => c.TwoLetterISOLanguageName)
                .Where(c => c is not null && c.StartsWith(twoLetterCode + "-", StringComparison.OrdinalIgnoreCase));

    // FindLanguageInfo (v12.4) only knows whole display names: "Spanish; Castilian", "Greek, Modern (1453-)".
    // Languages with a two-letter code go first, so that "Dutch" is not "Dutch, Middle (ca.1050-1350)".
    private static CultureDto? FindByCommonName(ILocalizationManager localization, string value)
        => localization.GetCultures()
            .OrderBy(c => string.IsNullOrEmpty(c.TwoLetterISOLanguageName))
            .FirstOrDefault(c => c.DisplayName.Split(';').Any(n => string.Equals(CommonName(n), value, StringComparison.OrdinalIgnoreCase)));

    private static string CommonName(string name) => name.Split(',', '(')[0].Trim();
}
