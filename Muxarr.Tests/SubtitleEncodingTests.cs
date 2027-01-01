using System.Text;
using Muxarr.Core.Language;
using Muxarr.Core.Utilities;

namespace Muxarr.Tests;

/// <summary>A wrong guess mixes up the letters without any error, so the refusals matter as much as the hits.</summary>
[TestClass]
public class SubtitleEncodingTests
{
    private const string Spanish = "¿Qué pasó aquí, señor? Mañana será otro día. ¡Niño, ven! ¿Dónde está mi corazón?";
    private const string French = "Où êtes-vous allé hier soir ? C'était très étrange, ça va être dur. Un œuf, mon garçon.";
    private const string Russian = "Где ты был вчера? Не знаю, это было странно. Помоги мне, пожалуйста. Жизнь прекрасна.";
    private const string Polish = "Gdzie byłeś wczoraj? Proszę, pomóż mi. Życie jest piękne. Muszę już iść, późno.";
    private const string Japanese = "昨日はどこにいたの？わからない、変だった。助けてください。ok、もう行かなきゃ。";

    static SubtitleEncodingTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [TestMethod]
    [DataRow(Spanish, 1252, "es", "CP1252")]
    [DataRow(French, 1252, "fr", "CP1252")]
    [DataRow(Russian, 1251, "ru", "CP1251")]
    [DataRow(Polish, 1250, "pl", "CP1250")]
    [DataRow("As ações são boas. Põe aqui.", 1252, "pt-BR", "CP1252")]
    [DataRow("Ça va\u00a0? Non\u00a0!", 1252, "fr", "CP1252", DisplayName = "French spacing")]
    [DataRow(Japanese, 932, "ja", "CP932")]
    [DataRow("I don’t know… “Really?”", 1252, "en", "CP1252")]
    [DataRow("“Apa kabar?” Baik…", 1252, "id", "CP1252")]
    [DataRow("Он живёт в\u00a0Москве. Мы были в\u00a0доме. Это было странно, не\u00a0знаю.", 1251, "ru", "CP1251", DisplayName = "Russian with nbsp")]
    [DataRow(Spanish, 65001, "es", null)]
    [DataRow(Russian, 1200, "ru", null, DisplayName = "UTF-16 with its mark")]
    public void Read_KnownEncoding(string text, int codePage, string language, string? charset)
    {
        var encoding = Encoding.GetEncoding(codePage);
        var read = SubtitleEncoding.Read([.. encoding.GetPreamble(), .. encoding.GetBytes(text)], IsoLanguage.Find(language));

        Assert.AreEqual(text, read.Text?.TrimStart('\uFEFF'));
        Assert.AreEqual(charset, read.Charset);
    }

    [TestMethod]
    [DataRow(Spanish, 850, "es", DisplayName = "DOS Spanish")]
    [DataRow("Sí. Aquí.", 850, "es", DisplayName = "DOS Spanish with only í")]
    [DataRow("Está más allá.", 850, "es", DisplayName = "DOS Spanish with only á")]
    [DataRow("Una città.", 850, "it", DisplayName = "DOS Italian with only à")]
    [DataRow(Spanish, 10000, "es", DisplayName = "Mac Spanish")]
    [DataRow(French, 28605, "fr", DisplayName = "ISO-8859-15 French")]
    [DataRow(Russian, 20866, "ru", DisplayName = "KOI8-R Russian")]
    [DataRow(Russian, 1251, "en", DisplayName = "Russian named English")]
    [DataRow(Polish, 1250, "es", DisplayName = "Polish named Spanish")]
    [DataRow(Spanish, 1252, "pl", DisplayName = "Spanish named Polish")]
    [DataRow(Spanish, 1252, "??", DisplayName = "No language")]
    public void Read_UncertainEncoding_IsRefused(string text, int codePage, string language)
    {
        var read = SubtitleEncoding.Read(Encoding.GetEncoding(codePage).GetBytes(text), IsoLanguage.Find(language));

        Assert.IsNull(read.Text);
        Assert.IsNull(read.Charset);
    }

    // Read as Western every ’ would turn into â€™.
    [TestMethod]
    public void Read_DamagedUtf8_IsRefused()
    {
        var damaged = Encoding.UTF8.GetBytes("I don’t know. It’s late, isn’t it?\n").Append((byte)0xE9).ToArray();
        var marked = Encoding.UTF8.GetPreamble().Concat(Encoding.Latin1.GetBytes("¿Qué pasó?")).ToArray();

        // The first byte of the last ’ is gone.
        var torn = Encoding.UTF8.GetBytes("I don’t know. It’s late, isn’t it?\n").ToList();
        torn.RemoveAt(torn.LastIndexOf(0xE2));

        Assert.IsNull(SubtitleEncoding.Read(torn.ToArray(), IsoLanguage.Find("en")).Text);
        Assert.IsNull(SubtitleEncoding.Read(damaged, IsoLanguage.Find("en")).Text);
        Assert.IsNull(SubtitleEncoding.Read(marked, IsoLanguage.Find("es")).Text);
    }
}
