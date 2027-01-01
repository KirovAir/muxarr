using System.Reflection;
using Muxarr.Core.Models;
using Muxarr.Core.Utilities;
using Muxarr.Data.Entities;
using Muxarr.Data.Extensions;
using static Muxarr.Tests.TestData;

namespace Muxarr.Tests;

[TestClass]
public class ConversionPlanExtensionsTests
{
    // If you add a nullable field to TrackPlan and forget to wire it into
    // Delta, this fails with the property name attached.
    [TestMethod]
    public void Delta_EveryNullableField_PropagatesChange()
    {
        var source = Audio(1, "English", "Aac", 2,
            trackName: "English", languageCode: "eng");
        var snapshot = MakeFile(null, source).Snapshot;

        foreach (var field in DiffableFields)
        {
            var plan = new ConversionPlan { Tracks = [source.ToTargetTrack(false)] };
            field.SetValue(plan.Tracks[0], Distinct(field.PropertyType, field.GetValue(plan.Tracks[0])));

            var delta = ConversionPlanExtensions.Delta(snapshot, plan).Tracks[0];

            Assert.IsNotNull(field.GetValue(delta),
                $"Delta missed change on TrackPlan.{field.Name}");
        }
    }

    [TestMethod]
    public void Delta_MatchingFields_AreAllNull()
    {
        var source = Audio(1, "English", trackName: "English", languageCode: "eng");
        var snapshot = MakeFile(null, source).Snapshot;
        var plan = new ConversionPlan { Tracks = [source.ToTargetTrack(false)] };

        var delta = ConversionPlanExtensions.Delta(snapshot, plan).Tracks[0];

        foreach (var field in DiffableFields)
        {
            Assert.IsNull(field.GetValue(delta),
                $"TrackPlan.{field.Name} should be null when source and desired match");
        }
    }

    // The scanner reads "Forced" off the name. Rename the track and the file has to say it itself.
    [TestMethod]
    public void Delta_FlagOnlyInTheName_IsWrittenWhenTheNameDropsIt()
    {
        var source = Sub(1, "English", forced: true, trackName: "English Forced");
        var snapshot = MakeFile(null, source).Snapshot;

        var renamed = new ConversionPlan { Tracks = [source.ToTargetTrack(false)] };
        renamed.Tracks[0].Name = "English";
        var untouched = new ConversionPlan { Tracks = [source.ToTargetTrack(false)] };

        Assert.AreEqual(true, ConversionPlanExtensions.Delta(snapshot, renamed).Tracks[0].IsForced);
        Assert.IsNull(ConversionPlanExtensions.Delta(snapshot, untouched).Tracks[0].IsForced);
    }

    // HasMetadataChanges (private; reached via CheckHasNonStandardMetadata) must
    // flag every nullable TrackPlan field. Coverage mirrors the Delta test.
    [TestMethod]
    public void CheckHasNonStandardMetadata_EveryNullableField_IsFlagged()
    {
        var source = Audio(1, "English", trackName: "English", languageCode: "eng");
        var file = MakeFile(null, source);
        var profile = MakeProfile();

        foreach (var field in DiffableFields)
        {
            var plan = new ConversionPlan { Tracks = [source.ToTargetTrack(false)] };
            field.SetValue(plan.Tracks[0], Distinct(field.PropertyType, field.GetValue(plan.Tracks[0])));

            Assert.IsTrue(file.CheckHasNonStandardMetadata(profile, plan),
                $"HasMetadataChanges missed change on TrackPlan.{field.Name}");
        }
    }

    private static IEnumerable<PropertyInfo> DiffableFields => typeof(TrackPlan)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.CanWrite && p.Name is not (nameof(TrackPlan.SourcePath) or nameof(TrackPlan.SourceCharset))
                    && (Nullable.GetUnderlyingType(p.PropertyType) is not null || p.PropertyType == typeof(string)));

    private static object Distinct(Type type, object? current)
    {
        var u = Nullable.GetUnderlyingType(type) ?? type;
        if (u == typeof(bool))
        {
            return !(bool?)(current ?? false)!;
        }

        if (u == typeof(string))
        {
            return (string?)current == "__x" ? "__y" : "__x";
        }

        throw new NotSupportedException(u.Name);
    }

    // Plans queued before trim became a bool are still sitting in the database
    // with a TrimToVideoLengthMs number on them. They have to keep loading.
    [TestMethod]
    public void StoredPlan_WithTheOldTrimField_StillDeserializes()
    {
        const string stored = """
                              {"Tracks":[{"Index":0,"Type":"Video"}],"Title":"","HasChapters":null,
                               "TrimToVideoLengthMs":3497411}
                              """;

        var plan = JsonHelper.Deserialize<ConversionPlan>(stored);

        Assert.IsNotNull(plan);
        Assert.AreEqual(1, plan.Tracks.Count);
        Assert.AreEqual("", plan.Title);
        Assert.IsFalse(plan.TrimToVideoLength, "a dropped field must not resurrect as a trim request");
    }
}
