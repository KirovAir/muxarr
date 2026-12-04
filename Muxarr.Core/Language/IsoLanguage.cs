using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Muxarr.Core.Extensions;

namespace Muxarr.Core.Language;

public class IsoLanguage(
    string name,
    string displayName,
    string twoLetterCode,
    IReadOnlyList<string> threeLetterCodes,
    string? nativeName = null,
    string? ietfTag = null,
    string? baseName = null)
{
    public string TwoLetterCode { get; } = twoLetterCode;
    public string Name { get; } = name;
    public string DisplayName { get; } = displayName;
    public string NativeName { get; } = nativeName ?? name;
    public IReadOnlyList<string> ThreeLetterCodes { get; } = threeLetterCodes;

    [JsonIgnore]
    public string? ThreeLetterCode => ThreeLetterCodes.Count > 0 ? ThreeLetterCodes[0] : null;

    /// <summary>
    /// Canonical BCP 47 tag for regional/script variants ("fr-CA", "es-419", "zh-Hant").
    /// Null for plain ISO 639 languages.
    /// </summary>
    public string? IetfTag { get; } = ietfTag;

    /// <summary>
    /// Name of the base language a variant belongs to ("French" for "French (Canada)").
    /// Null for languages that are their own base.
    /// </summary>
    public string? BaseName { get; } = baseName;

    [JsonIgnore]
    public bool IsVariant => BaseName != null;

    /// <summary>
    /// The base language of a variant, or the language itself. Resolved by name so
    /// deserialized instances (profile JSON) share the canonical list entries.
    /// </summary>
    [JsonIgnore]
    public IsoLanguage Base => BaseName == null ? this : Find(BaseName);

    /// <summary>
    /// The code written to files: the BCP 47 tag for variants, the ISO 639-2 code
    /// otherwise. Never a scene alias like "pob" — those are read-only.
    /// </summary>
    [JsonIgnore]
    public string? WriteCode => IetfTag ?? ThreeLetterCode;

    /// <summary>
    /// Whether this language, as a profile entry, keeps a track tagged <paramref name="other"/>.
    /// A base covers its variants, a variant covers tracks of its base that name no region of
    /// their own, and two variants never cover each other.
    /// </summary>
    public bool Includes(IsoLanguage other)
    {
        return Equals(other) || Equals(other.Base) || Base.Equals(other);
    }

    private static List<IsoLanguage>? _isoLanguages;

    // Case matters to a lookup ("ga" and "Ga"), so the caches keep it.
    private static readonly ConcurrentDictionary<string, IsoLanguage> LookupCache = new(StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, IsoLanguage> FuzzyCache = new(StringComparer.Ordinal);

    public static List<IsoLanguage> Languages => _isoLanguages ??= LoadIsoList();

    /// <summary>
    /// Loads from iso_639-2.json (all ISO 639-2 codes, ~486 entries) supplemented by
    /// iso_custom.json for regional variants and ISO 639-3 codes common in media files.
    ///
    /// Data sources and how to update:
    ///   iso_639-2.json — generated from github.com/wooorm/iso-639-2 (MIT license),
    ///     enriched with native names from github.com/haliaeetus/iso-639 (MIT license).
    ///     Covers all ISO 639-2 bibliographic and terminological codes.
    ///     To regenerate: run IsoLanguageTests.GenerateIso639Data (manual test)
    ///   iso_custom.json — manually maintained regional variants (pt-br, fr-ca, zh-tw, etc.)
    ///     and ISO 639-3 codes that appear in media but aren't in 639-2 (cmn, yue, etc.)
    ///     An entry with the same name as a 639-2 one replaces it (nob under Norwegian).
    /// </summary>
    private static List<IsoLanguage> LoadIsoList()
    {
        var list = new List<IsoLanguage>();
        var assembly = typeof(IsoLanguage).Assembly;

        // Load comprehensive ISO 639-2 data
        using (var stream = assembly.GetManifestResourceStream("Muxarr.Core.Language.iso_639-2.json")
                            ?? throw new InvalidOperationException("Missing iso_639-2.json resource!"))
        {
            var entries = JsonSerializer.Deserialize<List<Iso639SourceEntry>>(stream)
                          ?? throw new InvalidOperationException("Failed to parse iso_639-2.json!");

            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.Name))
                {
                    continue;
                }

                var name = FirstSegment(entry.Name);
                var twoLetterCode = entry.TwoLetterCode ?? "";

                // Bibliographic code first (MKV standard), then terminological
                var threeLetterCodes = new List<string>();
                if (!string.IsNullOrWhiteSpace(entry.ThreeLetterCodeB))
                {
                    threeLetterCodes.Add(entry.ThreeLetterCodeB);
                }

                if (!string.IsNullOrWhiteSpace(entry.ThreeLetterCodeT) &&
                    !threeLetterCodes.Contains(entry.ThreeLetterCodeT))
                {
                    threeLetterCodes.Add(entry.ThreeLetterCodeT);
                }

                list.Add(new IsoLanguage(name, name, twoLetterCode, threeLetterCodes, entry.NativeName));
            }
        }

        // Load custom/supplemental entries (regional variants, ISO 639-3 codes)
        using (var stream = assembly.GetManifestResourceStream("Muxarr.Core.Language.iso_custom.json")
                            ?? throw new InvalidOperationException("Missing iso_custom.json resource!"))
        {
            var entries = JsonSerializer.Deserialize<List<CustomIsoEntry>>(stream)
                          ?? throw new InvalidOperationException("Failed to parse iso_custom.json!");

            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.Name))
                {
                    continue;
                }

                var threeLetterCodes = entry.ThreeLetterCodes ?? [];
                var twoLetterCode = entry.TwoLetterCode ??
                                    (threeLetterCodes.Count > 0 ? threeLetterCodes[0] : "");

                var language = new IsoLanguage(entry.Name, entry.DisplayName ?? entry.Name, twoLetterCode,
                    threeLetterCodes, entry.NativeName, entry.Ietf, entry.Base);

                // Same name as an ISO 639-2 entry replaces it, so nob can join the Norwegian family.
                var existing = list.FindIndex(l => l.Name == entry.Name);
                if (existing >= 0)
                {
                    list[existing] = language;
                }
                else
                {
                    list.Add(language);
                }
            }
        }

        return list;
    }

    /// <summary>
    /// Takes the first segment before a semicolon: "Filipino; Pilipino" → "Filipino"
    /// Only splits on semicolons (alternate names), not commas, which are part of
    /// names like "Dutch, Middle (ca.1050-1350)" in the ISO 639-2 dataset.
    /// </summary>
    private static string FirstSegment(string name)
    {
        var idx = name.IndexOf(';');
        return idx > 0 ? name[..idx].Trim() : name.Trim();
    }


    public static IEnumerable<IsoLanguage> Search(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return [];
        }

        return Languages
            .Select(lang => (Language: lang, Score: ScoreMatch(lang, input)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Language.DisplayName, StringComparer.InvariantCultureIgnoreCase)
            .Select(x => x.Language);
    }

    /// <summary>
    /// Relevance score for a language against a search input.
    /// Higher = more relevant. Exact matches beat prefixes beat substrings.
    /// Languages with an ISO 639-1 two-letter code get a small bonus as they're generally more mainstream.
    /// </summary>
    private static int ScoreMatch(IsoLanguage lang, string input)
    {
        const StringComparison ic = StringComparison.InvariantCultureIgnoreCase;
        int score;

        // Exact matches
        if (lang.Name.Equals(input, ic) || lang.DisplayName.Equals(input, ic))
        {
            score = 1000;
        }
        else if (lang.NativeName.Equals(input, ic))
        {
            score = 950;
        }
        else if (lang.TwoLetterCode.Equals(input, ic))
        {
            score = 900;
        }
        else if (lang.ThreeLetterCodes.Any(c => c.Equals(input, ic)))
        {
            score = 850;
        }
        else if (input.Equals(lang.IetfTag, ic))
        {
            score = 840;
        }
        // Prefix matches
        else if (lang.Name.StartsWith(input, ic) || lang.DisplayName.StartsWith(input, ic))
        {
            score = 500;
        }
        else if (lang.NativeName.StartsWith(input, ic))
        {
            score = 450;
        }
        // Substring matches
        else if (lang.Name.Contains(input, ic) || lang.DisplayName.Contains(input, ic))
        {
            score = 200;
        }
        else if (lang.NativeName.Contains(input, ic))
        {
            score = 150;
        }
        else if (lang.ThreeLetterCodes.Any(c => c.Contains(input, ic)))
        {
            score = 100;
        }
        else if (lang.TwoLetterCode.Contains(input, ic))
        {
            score = 50;
        }
        else
        {
            return 0;
        }

        // Mainstream bonus: languages with an ISO 639-1 two-letter code are more common
        if (!string.IsNullOrEmpty(lang.TwoLetterCode) && lang.TwoLetterCode.Length == 2)
        {
            score += 25;
        }

        return score;
    }

    public static IsoLanguage Find(string? language, bool fuzzySearch = false)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return Unknown;
        }

        var cache = fuzzySearch ? FuzzyCache : LookupCache;
        if (cache.TryGetValue(language, out var cached))
        {
            return cached;
        }

        var result = FindCore(language, fuzzySearch);
        cache.TryAdd(language, result);
        return result;
    }

    private static IsoLanguage FindCore(string language, bool fuzzySearch)
    {
        if (ExactMatch(language) is { } exact)
        {
            return exact;
        }

        // BCP 47 fallback: strip subtags until something matches, so an unlisted
        // regional tag still resolves to its base ("pl-PL" → Polish). Only for a
        // code-sized primary subtag - hyphenated words ("Latin-Spanish") are not tags.
        if (language.IndexOf('-') is > 0 and <= 3 && !language.Contains(' '))
        {
            var idx = language.LastIndexOf('-');
            while (idx > 0)
            {
                if (ExactMatch(language[..idx]) is { } baseMatch)
                {
                    return baseMatch;
                }

                idx = language.LastIndexOf('-', idx - 1);
            }
        }

        if (fuzzySearch)
        {
            // Prefer names that start with the input over substring matches
            IsoLanguage? containsMatch = null;
            foreach (var isoLanguage in Languages)
            {
                if (isoLanguage.Name.StartsWith(language, StringComparison.InvariantCultureIgnoreCase))
                {
                    return isoLanguage;
                }

                containsMatch ??= isoLanguage.Name.Contains(language, StringComparison.InvariantCultureIgnoreCase)
                    ? isoLanguage
                    : null;
            }

            if (containsMatch != null)
            {
                return containsMatch;
            }
        }

        return Unknown;
    }

    private static IsoLanguage? ExactMatch(string language)
    {
        // "ga" is the code for Irish and "Ga" is a language of its own, so the case as written goes first.
        return ExactMatch(language, StringComparison.Ordinal)
               ?? ExactMatch(language, StringComparison.InvariantCultureIgnoreCase);
    }

    private static IsoLanguage? ExactMatch(string language, StringComparison comparison)
    {
        foreach (var isoLanguage in Languages)
        {
            if (language.Equals(isoLanguage.DisplayName, comparison)
                || language.Equals(isoLanguage.Name, comparison)
                || language.Equals(isoLanguage.NativeName, comparison)
                || isoLanguage.ThreeLetterCodes.ContainsInList(language, comparison)
                || language.Equals(isoLanguage.TwoLetterCode, comparison)
                || language.Equals(isoLanguage.IetfTag, comparison))
            {
                return isoLanguage;
            }
        }

        return null;
    }

    public const string UnknownName = "Unknown";
    public const string UndeterminedName = "Undetermined";
    public const string OriginalLanguageName = "Original Language";

    public static IsoLanguage Unknown => new(UnknownName, UnknownName, "??", ["???"]);

    /// <summary>
    /// Sentinel value representing the file's original language (resolved dynamically from Sonarr/Radarr).
    /// Used in AllowedLanguages to indicate that the original language should always be kept.
    /// </summary>
    public static IsoLanguage OriginalLanguage =>
        new(OriginalLanguageName, OriginalLanguageName, "orig", ["orig"], "Original");

    // Equality members
    public bool Equals(IsoLanguage? other)
    {
        if (ReferenceEquals(null, other))
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return string.Equals(TwoLetterCode, other.TwoLetterCode, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase) &&
               ThreeLetterCodes.SequenceEqual(other.ThreeLetterCodes, StringComparer.OrdinalIgnoreCase);
    }

    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(null, obj))
        {
            return false;
        }

        if (ReferenceEquals(this, obj))
        {
            return true;
        }

        if (obj.GetType() != GetType())
        {
            return false;
        }

        return Equals((IsoLanguage)obj);
    }

    public override int GetHashCode()
    {
        var hashCode = new HashCode();
        hashCode.Add(TwoLetterCode.ToUpperInvariant());
        hashCode.Add(Name.ToUpperInvariant());
        foreach (var code in ThreeLetterCodes)
        {
            hashCode.Add(code.ToUpperInvariant());
        }

        return hashCode.ToHashCode();
    }

    public static bool operator ==(IsoLanguage? left, IsoLanguage? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (ReferenceEquals(left, null))
        {
            return false;
        }

        return left.Equals(right);
    }

    public static bool operator !=(IsoLanguage? left, IsoLanguage? right)
    {
        return !(left == right);
    }

    // JSON deserialization models

    private class Iso639SourceEntry
    {
        [JsonPropertyName("iso6391")]
        public string? TwoLetterCode { get; set; }

        [JsonPropertyName("iso6392B")]
        public string? ThreeLetterCodeB { get; set; }

        [JsonPropertyName("iso6392T")]
        public string? ThreeLetterCodeT { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("nativeName")]
        public string? NativeName { get; set; }
    }

    private class CustomIsoEntry
    {
        [JsonPropertyName("twoLetterCode")]
        public string? TwoLetterCode { get; set; }

        [JsonPropertyName("threeLetterCodes")]
        public List<string>? ThreeLetterCodes { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("displayName")]
        public string? DisplayName { get; set; }

        [JsonPropertyName("nativeName")]
        public string? NativeName { get; set; }

        [JsonPropertyName("ietf")]
        public string? Ietf { get; set; }

        [JsonPropertyName("base")]
        public string? Base { get; set; }
    }
}
