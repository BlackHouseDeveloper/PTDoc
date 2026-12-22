using System.Text.Json;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.Pdf;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Outcomes;
using PTDoc.Infrastructure.Pdf;
using PTDoc.Infrastructure.ReferenceData;
using PTDoc.UI.Services;
using Xunit;

namespace PTDoc.Tests.Notes.Workspace;

[Trait("Category", "CoreCi")]
public sealed class GradedObservationTests
{
    [Theory]
    [InlineData(BodyPart.Knee, 2)]
    [InlineData(BodyPart.Cervical, 1)]
    public void RomSelection_SeedsIdentityAndSideOnceButNeverDegreesOrReference(BodyPart part, int count)
    {
        var rom = ObjectiveMetricDimensions.CreateRomRows(part, new("synthetic:flexion", "Flexion", "0-135 degrees", "degrees", "rom.md", "v1"));
        foreach (var row in rom) { row.Value = "110"; row.PreviousValue = "90"; }
        var seeds = GradedObservations.SeedMmt(rom, []);
        Assert.Equal(count, seeds.Count);
        Assert.All(seeds, s => { Assert.Empty(s.Value); Assert.Null(s.NormValue); Assert.Null(s.PreviousValue); Assert.Null(s.MotionMode); Assert.Equal("grade", s.Unit); Assert.Equal("synthetic:flexion", s.MovementId); Assert.Equal(MetricType.MMT, s.MetricType); });
        seeds[0].Value = GradedObservations.Grades(MetricType.MMT)[3];
        Assert.Empty(GradedObservations.SeedMmt(rom, seeds));
        Assert.Empty(GradedObservations.SeedMmt([], seeds));
        Assert.Equal(GradedObservations.Grades(MetricType.MMT)[3], seeds[0].Value);
    }

    [Theory]
    [InlineData(BodyPart.Knee, null)]
    [InlineData(BodyPart.Cervical, "Right")]
    public void AmbiguousHistoricalRomSideRemainsUnchangedAndDoesNotSeedInvalidStrength(BodyPart region, string? side)
    {
        var row = new ObjectiveMetricInputV2 { MetricType = MetricType.ROM, BodyPart = region, MovementId = "old:flexion", Side = side, Value = "recorded" };
        Assert.Empty(GradedObservations.SeedMmt([row], []));
        Assert.Equal(side, row.Side);
        Assert.Equal("recorded", row.Value);
    }

    [Fact]
    public void KindAndVersionValidation_RejectsCrossGradesDegreeUnitsAndLostSemantics()
    {
        var mmt = GradedObservations.New(BodyPart.Knee, MetricType.MMT, "knee:flexion", "Flexion", "Left");
        mmt.Value = GradedObservations.Grades(MetricType.JointMobility)[3];
        Assert.NotEmpty(ObjectiveMetricDimensions.Validate([mmt]));
        mmt.Value = GradedObservations.Grades(MetricType.MMT)[3]; Assert.Empty(ObjectiveMetricDimensions.Validate([mmt]));
        mmt.Unit = "degrees"; Assert.NotEmpty(ObjectiveMetricDimensions.Validate([mmt])); mmt.Unit = "grade";
        var payload = new NoteWorkspaceV2Payload { Objective = new() { MeasurementSchemaVersion = 2, Metrics = [mmt] } };
        var json = JsonSerializer.Serialize(payload); Assert.Empty(ObjectiveMetricDimensions.ValidateJsonRevision(null, json));
        payload.Objective.MeasurementSchemaVersion = 1;
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(json, JsonSerializer.Serialize(payload)));
        var joint = GradedObservations.New(BodyPart.Cervical, MetricType.JointMobility, "joint:1", "Accessory", "Left");
        Assert.NotEmpty(ObjectiveMetricDimensions.Validate([joint])); joint.Side = null; joint.Value = GradedObservations.Grades(MetricType.JointMobility)[3]; Assert.Empty(ObjectiveMetricDimensions.Validate([joint]));
        joint.Value = GradedObservations.Grades(MetricType.MMT)[3]; Assert.NotEmpty(ObjectiveMetricDimensions.Validate([joint]));
    }

    [Fact]
    public void OnlyExactSavedCopiesOfUnclassifiedMmtCanRoundTrip()
    {
        var historical = new ObjectiveMetricInputV2
        {
            Name = "Original label",
            MetricType = MetricType.MMT,
            Value = "old scale",
            Unit = "original unit",
            PreviousValue = "previous",
            IsWithinNormalLimits = true,
            ReferenceVersion = "archived"
        };
        var payload = new NoteWorkspaceV2Payload { Objective = new() { MeasurementSchemaVersion = 2, Metrics = [historical, historical] } };
        var stored = JsonSerializer.Serialize(payload);
        Assert.Empty(ObjectiveMetricDimensions.ValidateJsonRevision(stored, stored));
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(null, stored));
        payload.Objective.Metrics.RemoveAt(0);
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(stored, JsonSerializer.Serialize(payload)));
        payload.Objective.Metrics.Add(historical);
        historical.ReferenceVersion = "changed";
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(stored, JsonSerializer.Serialize(payload)));
        historical.ReferenceVersion = "archived";
        payload.Objective.Metrics.Add(historical);
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(stored, JsonSerializer.Serialize(payload)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public void IdentifiedLegacyMmtStaysUnclassifiedThroughEditsAndPromotionAndCannotBeForged(int? version)
    {
        var old = GradedObservations.New(BodyPart.Knee, MetricType.MMT, "knee:flexion", "Flexion", "Left");
        old.Value = GradedObservations.Grades(MetricType.JointMobility)[2];
        old.PreviousValue = "original free text";
        var payload = new NoteWorkspaceV2Payload { Objective = new() { MeasurementSchemaVersion = version, Metrics = [old] } };
        var saved = JsonSerializer.Serialize(payload);
        Assert.Empty(ObjectiveMetricDimensions.ValidateJsonRevision(saved, saved));
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(null, saved));
        var mapper = new NoteWorkspacePayloadMapper(new IntakeReferenceDataCatalogService(), new OutcomeMeasureRegistry());
        var ui = mapper.MapToUiPayload(payload);
        Assert.True(Assert.Single(ui.Objective.Metrics).IsLegacyMmt);
        Assert.True(ui.Objective.Metrics[0].IsHistorical);
        var echo = mapper.MapToV2Payload(ui, NoteType.Evaluation);
        Assert.Equal(1, echo.Objective.MeasurementSchemaVersion);
        Assert.Empty(ObjectiveMetricDimensions.ValidateJsonRevision(saved, JsonSerializer.Serialize(echo)));

        ui.Objective.Metrics.Add(new() { BodyPart = "Cervical", MetricType = MetricType.JointMobility, MovementId = "joint:1", Unit = "grade" });
        var upgraded = mapper.MapToV2Payload(ui, NoteType.Evaluation);
        Assert.Equal(2, upgraded.Objective.MeasurementSchemaVersion);
        var promoted = JsonSerializer.Serialize(upgraded);
        Assert.Empty(ObjectiveMetricDimensions.ValidateJsonRevision(saved, promoted));
        Assert.Empty(ObjectiveMetricDimensions.RecordedStrengthGrades(promoted));
        Assert.Empty(ObjectiveMetricDimensions.ValidateJsonRevision(promoted, promoted));
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(null, promoted));
        var legacy = Assert.Single(upgraded.Objective.Metrics, m => m.MetricType == MetricType.MMT);
        Assert.True(GradedObservations.IsUnclassified(legacy));
        Assert.False(GradedObservations.IsStructured(legacy));
        Assert.Equal((old.MovementId, old.Value, old.PreviousValue), (legacy.MovementId, legacy.Value, legacy.PreviousValue));
        var export = new ClinicalDocumentHierarchyBuilder(new IntakeReferenceDataCatalogService()).Build(
            new NoteExportDto { NoteType = NoteType.Daily, ContentJson = promoted });
        var text = JsonSerializer.Serialize(export);
        Assert.Contains("Historical, unclassified: Flexion", text);
        Assert.Contains("original free text", text);
        Assert.DoesNotContain("Manual Muscle Testing Table", text);
        legacy.Value = GradedObservations.Grades(MetricType.MMT)[2];
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(promoted, JsonSerializer.Serialize(upgraded)));
        legacy.IsLegacyMmt = false;
        legacy.PreviousValue = null;
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(promoted, JsonSerializer.Serialize(upgraded)));
    }

    [Fact]
    public void MixedStorageMatchesSpecificCopiesBeforeOlderRowsWithMissingLabels()
    {
        var objective = new WorkspaceObjectiveV2
        {
            Metrics =
            [
                new() { MetricType = MetricType.Other, Name = "First", Value = "same" },
                new() { MetricType = MetricType.Other, Name = "Second", Value = "same" }
            ]
        };
        ObjectiveMetricInputV2[] typed =
        [
            new() { MetricType = MetricType.Other, Value = "same" },
            new() { MetricType = MetricType.Other, Name = "First", Value = "same" },
            new() { MetricType = MetricType.MMT, MovementId = "knee:flexion", Value = "unknown" }
        ];
        var merged = ObjectiveMetricDimensions.SavedMeasurements(objective, typed);
        Assert.Equal(new[] { "First", "Second", "" }, merged.Select(m => m.Name));
        Assert.True(merged[2].IsLegacyMmt);
        objective.MeasurementSchemaVersion = 2;
        Assert.Equal(2, ObjectiveMetricDimensions.SavedMeasurements(objective, typed).Count);
    }

    [Fact]
    public void UnmarkedOtherRequiresOneSavedCopyPerIncomingObservation()
    {
        var archived = new ObjectiveMetricInputV2 { MetricType = MetricType.Other, Name = "Original", Value = "same" };
        var payload = new NoteWorkspaceV2Payload { Objective = new() { Metrics = [archived] } };
        var one = JsonSerializer.Serialize(payload);
        payload.Objective.Metrics.Add(archived);
        var two = JsonSerializer.Serialize(payload);
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(null, one));
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(one, two));
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(two, one));
        Assert.Empty(ObjectiveMetricDimensions.ValidateJsonRevision(two, two));
        payload.Objective.Metrics[1] = new() { MetricType = MetricType.Other, IsAuthoredOther = true, Name = "Original", Value = "same" };
        Assert.Empty(ObjectiveMetricDimensions.ValidateJsonRevision(one, JsonSerializer.Serialize(payload)));
    }

    [Fact]
    public void AnAuthoredOtherMarkerCannotReclassifyAnExistingHistoricalRow()
    {
        var row = new ObjectiveMetricInputV2 { MetricType = MetricType.Other, Value = "archived" };
        var payload = new NoteWorkspaceV2Payload { Objective = new() { MeasurementSchemaVersion = 2, Metrics = [row] } };
        var original = JsonSerializer.Serialize(payload);
        row.IsAuthoredOther = true;
        var authored = JsonSerializer.Serialize(payload);
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(original, authored));
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(authored, original));
        payload.Objective.Metrics.Clear();
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(original, JsonSerializer.Serialize(payload)));
    }

    [Fact]
    public void JointPromotionAllowsAFilledComparisonButCannotEraseStoredValuesOrProvenance()
    {
        var grades = GradedObservations.Grades(MetricType.JointMobility);
        var joint = GradedObservations.New(BodyPart.Knee, MetricType.JointMobility, "joint:1", "Patella", "Right");
        joint.Value = grades[2];
        joint.ReferenceVersion = "original";
        var stored = JsonSerializer.Deserialize<ObjectiveMetricInputV2>(JsonSerializer.Serialize(joint))!;
        var payload = new NoteWorkspaceV2Payload { Objective = new() { MeasurementSchemaVersion = 2, Metrics = [joint] } };
        IReadOnlyList<string> Validate() => ObjectiveMetricDimensions.ValidateJsonRevision("{}", JsonSerializer.Serialize(payload), [stored]);

        joint.PreviousValue = grades[3];
        Assert.Empty(Validate());
        stored.PreviousValue = joint.PreviousValue;
        joint.PreviousValue = null;
        Assert.NotEmpty(Validate());
        joint.PreviousValue = stored.PreviousValue;
        joint.Value = "";
        Assert.NotEmpty(Validate());
        joint.Value = stored.Value;
        joint.ReferenceVersion = null;
        Assert.NotEmpty(Validate());
    }

    [Fact]
    public void OtherCannotReuseGradedIdentityByChangingTheLabelOrUnit()
    {
        var grade = GradedObservations.New(BodyPart.Knee, MetricType.MMT, "knee:flexion", "Flexion", "Left");
        grade.Value = GradedObservations.Grades(MetricType.MMT)[3];
        var payload = new NoteWorkspaceV2Payload { Objective = new() { MeasurementSchemaVersion = 2, Metrics = [grade] } };
        var saved = JsonSerializer.Serialize(payload);
        var other = new ObjectiveMetricInputV2
        {
            MetricType = MetricType.Other,
            IsAuthoredOther = true,
            BodyPart = BodyPart.Knee,
            MovementId = " KNEE:FLEXION ",
            Side = "left",
            Name = "Different label",
            Value = "12"
        };
        payload.Objective.Metrics = [other];
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(saved, JsonSerializer.Serialize(payload)));
        other.Side = "Right";
        Assert.Empty(ObjectiveMetricDimensions.ValidateJsonRevision(saved, JsonSerializer.Serialize(payload)));
        other.Side = "Left";
        other.BodyPart = BodyPart.Hip;
        Assert.Empty(ObjectiveMetricDimensions.ValidateJsonRevision(saved, JsonSerializer.Serialize(payload)));

        // An already saved, independent observation can still round-trip unchanged.
        other.BodyPart = BodyPart.Knee;
        payload.Objective.Metrics.Add(grade);
        var existing = JsonSerializer.Serialize(payload);
        Assert.Empty(ObjectiveMetricDimensions.ValidateJsonRevision(existing, existing));
    }

    [Fact]
    public void RemovingTheLastStructuredRowRequiresAVersionTwoWriter()
    {
        var joint = GradedObservations.New(BodyPart.Cervical, MetricType.JointMobility, "joint:1", "Accessory", null);
        var payload = new NoteWorkspaceV2Payload { Objective = new() { MeasurementSchemaVersion = 2, Metrics = [joint] } };
        var stored = JsonSerializer.Serialize(payload);
        joint.MetricType = MetricType.Other;
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(stored, JsonSerializer.Serialize(payload)));
        payload.Objective.Metrics.Clear();
        Assert.Empty(ObjectiveMetricDimensions.ValidateJsonRevision(stored, JsonSerializer.Serialize(payload)));
        payload.Objective.MeasurementSchemaVersion = 1;
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(stored, JsonSerializer.Serialize(payload)));
    }

    [Theory]
    [InlineData(NoteType.Daily)]
    [InlineData(NoteType.Evaluation)]
    [InlineData(NoteType.ProgressNote)]
    [InlineData(NoteType.Discharge)]
    public void MapperAndExport_RetainSeparateKindsSidesAndLegacyValues(NoteType noteType)
    {
        var mmt = GradedObservations.New(BodyPart.Knee, MetricType.MMT, "knee:flexion", "Flexion", "Left"); mmt.Value = GradedObservations.Grades(MetricType.MMT)[9];
        var joint = GradedObservations.New(BodyPart.Knee, MetricType.JointMobility, "joint:1", "Accessory", "Right"); joint.Value = GradedObservations.Grades(MetricType.JointMobility)[2];
        mmt.IsWithinNormalLimits = true;
        mmt.PreviousValue = GradedObservations.Grades(MetricType.MMT)[6];
        var legacy = new ObjectiveMetricInputV2 { MetricType = MetricType.Other, Name = "Historical combined", Value = "old ambiguous grade" };
        var authored = new ObjectiveMetricInputV2 { MetricType = MetricType.Other, IsAuthoredOther = true, Name = "Timed task", Value = "20" };
        var direct = GradedObservations.New(BodyPart.Knee, MetricType.MMT, "knee:extension", null, "Left");
        direct.Value = mmt.Value;
        var payload = new NoteWorkspaceV2Payload { Objective = new() { MeasurementSchemaVersion = 2, Metrics = [mmt, joint, legacy, authored, direct] } };
        var mapper = new NoteWorkspacePayloadMapper(new IntakeReferenceDataCatalogService(), new OutcomeMeasureRegistry());
        var back = mapper.MapToV2Payload(mapper.MapToUiPayload(payload), NoteType.Evaluation);
        Assert.Equal(2, back.Objective.MeasurementSchemaVersion); Assert.Equal(5, back.Objective.Metrics.Count);
        Assert.True(back.Objective.Metrics[3].IsAuthoredOther);
        Assert.Equal(mmt.Value, back.Objective.Metrics[0].Value); Assert.Equal(joint.Value, back.Objective.Metrics[1].Value);
        Assert.Equal(MetricType.JointMobility, back.Objective.Metrics[1].MetricType); Assert.Equal("Right", back.Objective.Metrics[1].Side); Assert.Equal("old ambiguous grade", back.Objective.Metrics[2].Value);
        var export = new ClinicalDocumentHierarchyBuilder(new IntakeReferenceDataCatalogService()).Build(new NoteExportDto { NoteType = noteType, ContentJson = JsonSerializer.Serialize(back) });
        var text = JsonSerializer.Serialize(export, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        foreach (var value in new[] { "Manual Muscle Testing Table", "Joint Mobility Table", "Flexion", "Accessory", "Left", "Right", mmt.Value, joint.Value, mmt.PreviousValue!, mmt.ReferenceDocumentPath!, mmt.ReferenceVersion!,
            "knee:extension", "Within Normal Limits", "Needs Review", "Historical, unclassified: Historical combined", "Other measurement: Timed task", "old ambiguous grade" }) Assert.Contains(value, text);
    }
}
