using Muxarr.Core.Language;
using Muxarr.Core.Utilities;
using Muxarr.Data.Entities;

namespace Muxarr.Tests;

[TestClass]
public class SubtitleSidecarTests
{
    private const string Video = "/lib/Movie (2024)/Movie.mkv";

    [TestMethod]
    [DataRow("Movie.en.srt", "English", false, false, 0)]
    [DataRow("Movie.eng.srt", "English", false, false, 0)]
    [DataRow("Movie.pt-BR.srt", "Portuguese (Brazil)", false, false, 0)]
    [DataRow("Movie.pob.ass", "Portuguese (Brazil)", false, false, 0)]
    [DataRow("Movie.en.hi.srt", "English", false, true, 0)]
    [DataRow("Movie.en.cc.srt", "English", false, true, 0)]
    [DataRow("Movie.en.sdh.srt", "English", false, true, 0)]
    [DataRow("Movie.en.forced.srt", "English", true, false, 0)]
    [DataRow("Movie.en.sdh.forced.srt", "English", true, true, 0)]
    [DataRow("Movie.en.forced.sdh.srt", "English", true, true, 0)]
    [DataRow("Movie.en.1.srt", "English", false, false, 1)]
    [DataRow("Movie.en.1.forced.srt", "English", true, false, 1)]
    [DataRow("Movie.1.en.srt", "English", false, false, 1)]
    [DataRow("Movie.2.en.forced.srt", "English", true, false, 2)]
    [DataRow("Movie.EN.Forced.SRT", "English", true, false, 0)]
    [DataRow("Movie.hi.srt", "Hindi", false, false, 0)]
    [DataRow("Movie.hi.hi.srt", "Hindi", false, true, 0)]
    [DataRow("Movie.en.sup", "English", false, false, 0)]
    [DataRow("Movie.nl.vtt", "Dutch", false, false, 0)]
    [DataRow("Movie.English.srt", "English", false, false, 0)]
    [DataRow("Movie.ga.srt", "Irish", false, false, 0)]
    public void Parses_The_Grammar(string name, string language, bool forced, bool sdh, int number)
    {
        var sidecar = SubtitleSidecars.Parse(Video, $"/lib/Movie (2024)/{name}");

        Assert.IsNotNull(sidecar, name);
        Assert.AreEqual(language, sidecar.Language.Name);
        Assert.AreEqual(forced, sidecar.Forced);
        Assert.AreEqual(sdh, sidecar.HearingImpaired);
        Assert.AreEqual(number, sidecar.Number);
    }

    // The names Bazarr writes for these, and Muxarr has to read its own name back as the same language.
    [TestMethod]
    [DataRow("Portuguese (Brazil)", "Movie.pt-BR.srt")]
    [DataRow("Chinese (Traditional)", "Movie.zh-TW.srt")]
    [DataRow("Spanish (Latin America)", "Movie.es-MX.srt")]
    [DataRow("French (Canada)", "Movie.fr-CA.srt")]
    [DataRow("English", "Movie.en.srt")]
    public void Keeping_The_Region_Gives_A_Name_That_Reads_Back(string language, string expected)
    {
        var name = SubtitleSidecars.FileNameFor(Video, IsoLanguage.Find(language), false, false, 0, "srt", keepRegion: true);

        Assert.AreEqual(expected, name);
        Assert.AreEqual(language, SubtitleSidecars.Parse(Video, $"/lib/Movie (2024)/{name}")?.Language.Name);
    }

    [TestMethod]
    [DataRow("Movie.srt")]
    [DataRow("Movie.und.srt")]
    [DataRow("Movie.xx.srt")]
    [DataRow("Movie (2).en.srt")]
    [DataRow("Movie.Part2.en.srt")]
    [DataRow("Movie.en.srt.bak")]
    [DataRow("Movie.nfo")]
    [DataRow("Movie.en.forced.forced.srt")]
    [DataRow("Movie.en.1.2.srt")]
    [DataRow("Movie.1.2.en.srt")]
    [DataRow("Movie.en.2024.srt")]
    [DataRow("Movie.2024.en.srt")]
    [DataRow("Movie.en.commentary.srt")]
    [DataRow("Movie.en-foo.srt")]
    [DataRow("Movie.en-US.srt")]
    [DataRow("Movie.en_US.srt")]
    [DataRow("Other.en.srt")]
    [DataRow("Movie.mkv")]
    public void Rejects_Everything_Else(string name)
    {
        Assert.IsNull(SubtitleSidecars.Parse(Video, $"/lib/Movie (2024)/{name}"), name);
    }

    [TestMethod]
    public void Must_Be_In_The_Same_Directory()
    {
        Assert.IsNull(SubtitleSidecars.Parse("/lib/Movie.mkv", "/other/Movie.en.srt"));
    }

    [TestMethod]
    public void Base_Must_Match_Whole_Name()
    {
        Assert.IsNull(SubtitleSidecars.Parse("/lib/Movie.mkv", "/lib/Movie.Part2.en.srt"));
        Assert.IsNotNull(SubtitleSidecars.Parse("/lib/Movie.Part2.mkv", "/lib/Movie.Part2.en.srt"));
        Assert.IsNotNull(SubtitleSidecars.Parse("/lib/Movie.2024.mkv", "/lib/Movie.2024.en.srt"));
    }

    [TestMethod]
    public void Find_Lists_Only_Sidecars_Of_That_Video()
    {
        var dir = Path.Combine(Path.GetTempPath(), "muxarr-sidecar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var name in new[]
                     {
                         "Movie.mkv", "Movie.en.srt", "Movie.nl.forced.srt", "Movie.en.1.srt", "Movie.srt",
                         "Movie.Part2.mkv", "Movie.Part2.en.srt", "._Movie.en.srt", "Movie.en.srt.bak"
                     })
            {
                File.WriteAllText(Path.Combine(dir, name), "");
            }

            var found = SubtitleSidecars.Find(Path.Combine(dir, "Movie.mkv")).Select(s => s.FileName).ToList();

            CollectionAssert.AreEqual(new[] { "Movie.en.1.srt", "Movie.en.srt", "Movie.nl.forced.srt" }, found);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    [DataRow("Movie.pt-BR.srt", "New.BR.pt.srt", "New.pt-BR.srt")]
    [DataRow("Movie.zh-TW.srt", "New.TW.zh.srt", "New.zh-TW.srt")]
    [DataRow("Movie.es-MX.srt", "New.MX.es.srt", "New.es-MX.srt")]
    [DataRow("Movie.pt-BR.forced.srt", "New.BR.pt.forced.srt", "New.pt-BR.forced.srt")]
    [DataRow("Movie.pt-BR.sdh.srt", "New.BR.pt.sdh.srt", "New.pt-BR.sdh.srt")]
    [DataRow("Movie.pt-BR.hi.srt", "New.hi.srt", "New.pt-BR.hi.srt")]
    [DataRow("Movie.pt-BR.srt", "New.srt", "New.pt-BR.srt")]
    [DataRow("Movie.pt-BR.forced.srt", "New.forced.srt", "New.pt-BR.forced.srt")]
    [DataRow("Movie.fr-CA.srt", "New.ca.srt", "New.fr-CA.srt")]
    [DataRow("Movie.pt-BR.srt", "New.2.pt.srt", "New.pt-BR.srt")]
    public void Restore_Regions_Gives_The_Region_Back(string before, string mangled, string restored)
    {
        InDirectory(dir =>
        {
            var recorded = Recorded(dir, before);
            File.WriteAllText(Path.Combine(dir, "New.mkv"), "");
            File.Move(Path.Combine(dir, before), Path.Combine(dir, mangled));

            var log = SubtitleFile.RestoreRegions(KeepRegion, recorded, Path.Combine(dir, "New.mkv"));

            Assert.IsTrue(File.Exists(Path.Combine(dir, restored)), restored);
            Assert.IsFalse(File.Exists(Path.Combine(dir, mangled)), mangled);
            Assert.AreEqual(1, log.Count);
            StringAssert.Contains(log[0], restored);
        });
    }

    [TestMethod]
    public void Restore_Regions_Never_Overwrites()
    {
        InDirectory(dir =>
        {
            var recorded = Recorded(dir, "Movie.pt-BR.srt");
            File.Move(Path.Combine(dir, "Movie.pt-BR.srt"), Path.Combine(dir, "New.BR.pt.srt"));
            File.WriteAllText(Path.Combine(dir, "New.pt-BR.srt"), "bazarr");

            var log = SubtitleFile.RestoreRegions(KeepRegion, recorded, Path.Combine(dir, "New.mkv"));

            Assert.AreEqual("bazarr", File.ReadAllText(Path.Combine(dir, "New.pt-BR.srt")));
            Assert.IsTrue(File.Exists(Path.Combine(dir, "New.BR.pt.srt")));
            StringAssert.Contains(log.Single(), "leaving both");
        });
    }

    // A Hindi file that was there before is not a lost pt-BR one.
    [TestMethod]
    public void Restore_Regions_Leaves_A_Recorded_Hindi_File()
    {
        InDirectory(dir =>
        {
            var recorded = Recorded(dir, "Movie.pt-BR.hi.srt", "Movie.hi.srt");
            File.Move(Path.Combine(dir, "Movie.hi.srt"), Path.Combine(dir, "New.hi.srt"));
            File.Delete(Path.Combine(dir, "Movie.pt-BR.hi.srt"));

            var log = SubtitleFile.RestoreRegions(KeepRegion, recorded, Path.Combine(dir, "New.mkv"));

            Assert.AreEqual(0, log.Count);
            Assert.IsTrue(File.Exists(Path.Combine(dir, "New.hi.srt")));
        });
    }

    // Two sidecars with the same size and time cannot be told apart.
    [TestMethod]
    public void Restore_Regions_Leaves_A_File_Two_Sidecars_Could_Be()
    {
        InDirectory(dir =>
        {
            var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.WriteAllText(Path.Combine(dir, "Movie.pt-BR.hi.srt"), "1\n00:00:01,000 --> 00:00:02,000\nHi\n");
            File.WriteAllText(Path.Combine(dir, "Movie.zh-TW.hi.srt"), "1\n00:00:01,000 --> 00:00:02,000\nHi\n");
            File.SetLastWriteTimeUtc(Path.Combine(dir, "Movie.pt-BR.hi.srt"), time);
            File.SetLastWriteTimeUtc(Path.Combine(dir, "Movie.zh-TW.hi.srt"), time);
            var recorded = Recorded(dir);
            File.Move(Path.Combine(dir, "Movie.pt-BR.hi.srt"), Path.Combine(dir, "New.hi.srt"));

            var log = SubtitleFile.RestoreRegions(KeepRegion, recorded, Path.Combine(dir, "New.mkv"));

            Assert.AreEqual(0, log.Count);
            Assert.IsTrue(File.Exists(Path.Combine(dir, "New.hi.srt")));
        });
    }

    // A bare subtitle the arr renamed along is not the regional one.
    [TestMethod]
    public void Restore_Regions_Leaves_Other_Files_Alone()
    {
        InDirectory(dir =>
        {
            var recorded = Recorded(dir, "Movie.pt-BR.srt");
            File.Move(Path.Combine(dir, "Movie.pt-BR.srt"), Path.Combine(dir, "New.pt-BR.srt"));
            File.WriteAllText(Path.Combine(dir, "New.srt"), "1\n00:00:01,000 --> 00:00:02,000\nOther\n");

            var log = SubtitleFile.RestoreRegions(KeepRegion, recorded, Path.Combine(dir, "New.mkv"));

            Assert.AreEqual(0, log.Count);
            Assert.IsTrue(File.Exists(Path.Combine(dir, "New.srt")));
            Assert.IsTrue(File.Exists(Path.Combine(dir, "New.pt-BR.srt")));
        });
    }

    // Off, the arr's names stay as upstream leaves them.
    [TestMethod]
    [DataRow(false)]
    [DataRow(null)]
    public void Restore_Regions_Only_With_Keep_Region_On(bool? keepRegion)
    {
        InDirectory(dir =>
        {
            var recorded = Recorded(dir, "Movie.pt-BR.srt");
            File.Move(Path.Combine(dir, "Movie.pt-BR.srt"), Path.Combine(dir, "New.BR.pt.srt"));
            var settings = keepRegion == null ? null : new TrackSettings { KeepRegionInSubtitleFileNames = false };

            var log = SubtitleFile.RestoreRegions(settings, recorded, Path.Combine(dir, "New.mkv"));

            Assert.AreEqual(0, log.Count);
            Assert.IsTrue(File.Exists(Path.Combine(dir, "New.BR.pt.srt")));
            Assert.IsFalse(File.Exists(Path.Combine(dir, "New.pt-BR.srt")));
        });
    }

    private static readonly TrackSettings KeepRegion = new() { KeepRegionInSubtitleFileNames = true };

    private static List<SubtitleFile> Recorded(string dir, params string[] names)
    {
        File.WriteAllText(Path.Combine(dir, "Movie.mkv"), "");
        foreach (var name in names)
        {
            File.WriteAllText(Path.Combine(dir, name), "1\n00:00:01,000 --> 00:00:02,000\nHi\n");
        }

        return SubtitleFile.Find(Path.Combine(dir, "Movie.mkv"));
    }

    private static void InDirectory(Action<string> test)
    {
        var dir = Path.Combine(Path.GetTempPath(), "muxarr-sidecar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            test(dir);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
