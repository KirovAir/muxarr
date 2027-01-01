using System.Globalization;
using System.Text;
using Muxarr.Core.Language;
using UtfUnknown;

namespace Muxarr.Core.Utilities;

// Older subtitle files do not say how their text is encoded, and a wrong guess gives unreadable text without an error.
// The language in the file name tells which encoding to expect; the text has to confirm it.
public static class SubtitleEncoding
{
    private const int Western = 1252;

    // The ones the detector tells apart. Baltic, Thai and Vietnamese it does not.
    private static readonly int[] EastAsian = [932, 936, 949, 950];
    private static readonly int[] Detectable = [..EastAsian, 1250, 1251, 1253, 1254, 1255, 1256];

    private const string WesternLetters = "ÀÁÂÄÅÆÇÈÉÊËÌÍÎÏÑÒÓÔÖØÙÚÛÜàáâäåæçèéêëìíîïñòóôöøùúûüßÿŒœ";

    // These do sit between two letters in normal text, other punctuation in the middle of a word is a misread letter.
    private const string BetweenLetters = "’´·…—–\u00a0\u00ad";
    private const string WesternPunctuation = BetweenLetters + "¿¡«»“”‘„ºª°£€§²³®©™";

    static SubtitleEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    /// <summary>
    /// The text, or null when its encoding is uncertain. Charset is the name mkvmerge needs,
    /// null for a file it reads correctly by itself.
    /// </summary>
    public static (string? Text, string? Charset) Read(byte[] bytes, IsoLanguage language)
    {
        if (Unicode(bytes) is { } text)
        {
            return (text, null);
        }

        if (IsDamagedUnicode(bytes))
        {
            return (null, null);
        }

        var codePage = CodePageFor(language);
        if (codePage == null || Decode(bytes, codePage.Value) is not { } decoded || !LooksRight(bytes, decoded, codePage.Value, language))
        {
            return (null, null);
        }

        return (decoded, $"CP{codePage}");
    }

    private static string? Unicode(byte[] bytes)
    {
        Encoding encoding = bytes switch
        {
            [0xFF, 0xFE, ..] => new UnicodeEncoding(false, true, true),
            [0xFE, 0xFF, ..] => new UnicodeEncoding(true, true, true),
            _ => new UTF8Encoding(false, true)
        };

        try
        {
            return encoding.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    // A byte order mark, or mostly valid UTF-8. Older encodings turn nearly every special character into U+FFFD.
    private static bool IsDamagedUnicode(byte[] bytes)
    {
        if (bytes is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..] or [0xEF, 0xBB, 0xBF, ..])
        {
            return true;
        }

        var text = Encoding.UTF8.GetString(bytes);
        return text.Count(c => c == '\uFFFD') * 2 < text.Count(c => c > 127);
    }

    private static int? CodePageFor(IsoLanguage language)
    {
        var tag = language.IetfTag ?? language.TwoLetterCode;
        if (language == IsoLanguage.Unknown || string.IsNullOrEmpty(tag))
        {
            return null;
        }

        try
        {
            var codePage = CultureInfo.GetCultureInfo(tag).TextInfo.ANSICodePage;
            return codePage == Western || Detectable.Contains(codePage) ? codePage : null;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    private static string? Decode(byte[] bytes, int codePage)
    {
        try
        {
            return Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static bool LooksRight(byte[] bytes, string text, int codePage, IsoLanguage language)
    {
        if (text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) || (!EastAsian.Contains(codePage) && HasMisreadLetters(text, codePage == Western)))
        {
            return false;
        }

        // The detector mixes up the Western languages, but there a misread shows in the characters themselves.
        if (codePage == Western)
        {
            // Hungarian and Romanian read as Western have these letters too.
            var letters = language.Base.TwoLetterCode is "pt" or "gl" ? WesternLetters + "ÃãÕõ" : WesternLetters;
            // "città" in a DOS encoding reads as "citt…", so punctuation alone proves nothing. Some languages have no more than that.
            // "â€™" is a ’ from a damaged UTF-8 file.
            return !text.Contains("â€") && text.All(c => c <= 127 || letters.Contains(c) || WesternPunctuation.Contains(c))
                   && (language.Base.TwoLetterCode is "en" or "id" or "ms" || text.Any(letters.Contains));
        }

        var detected = CharsetDetector.DetectFromBytes(bytes).Detected;
        // EUC-KR is the smaller half of 949, ISO-8859-9 that of 1254.
        var detectedPage = detected?.Encoding?.CodePage switch
        {
            51949 => 949,
            28599 => 1254,
            { } page => page,
            null => 0
        };
        return detectedPage != 0 && detected!.Confidence >= 0.5f && Decode(bytes, detectedPage) == text;
    }

    // "coraz‚n", "gŒr" or "aqu¡.": what does not belong there in a word. A long file may hold a few typos.
    private static bool HasMisreadLetters(string text, bool western)
    {
        var misread = 0;
        for (var i = 1; i < text.Length - 1; i++)
        {
            var (before, c, after) = (text[i - 1], text[i], text[i + 1]);
            if (c <= 127 || !char.IsLetter(before))
            {
                continue;
            }

            if ((western && (c is '¡' or '¿' or '£'
                             || (c == '\u00a0' && (char.IsLetter(after) || after is ' ' or '.' or ',' or '\r' or '\n'))))
                || (char.IsLower(before) && (char.IsUpper(c) || (char.IsLetter(after) && !char.IsLetter(c) && !BetweenLetters.Contains(c)))))
            {
                misread++;
            }
        }

        return misread * 100 > text.Count(c => c > 127);
    }
}
