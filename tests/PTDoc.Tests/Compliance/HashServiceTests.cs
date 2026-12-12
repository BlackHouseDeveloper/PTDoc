using PTDoc.Application.Compliance;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Compliance;
using Xunit;

namespace PTDoc.Tests.Compliance;

[Trait("Category", "Compliance")]
public sealed class HashServiceTests
{
    private readonly HashService _hashService = new();

    [Fact]
    public void GenerateHash_SameContentWithDifferentJsonFormatting_ReturnsSameHash()
    {
        var lastModifiedUtc = new DateTime(2026, 4, 3, 15, 0, 0, DateTimeKind.Utc);
        var dateOfService = new DateTime(2026, 4, 3, 9, 0, 0, DateTimeKind.Utc);

        var note1 = CreateNote(
            contentJson: "{ \"assessment\": \"Patient improving\", \"subjective\": \"Reports less pain\" }",
            cptCodesJson: "[{\"code\":\"97110\",\"units\":2},{\"units\":1,\"code\":\"97112\"}]",
            dateOfService: dateOfService,
            lastModifiedUtc: lastModifiedUtc);

        var note2 = CreateNote(
            contentJson: "{\"subjective\":\"Reports  less pain\",\"assessment\":\"Patient improving\"}",
            cptCodesJson: "[{\"code\":\"97112\",\"units\":1},{\"units\":2,\"code\":\"97110\"}]",
            dateOfService: dateOfService,
            lastModifiedUtc: lastModifiedUtc);

        var hash1 = _hashService.GenerateHash(note1);
        var hash2 = _hashService.GenerateHash(note2);

        Assert.Equal(hash1, hash2);
    }

    [Fact]
    public void GenerateHash_SameObjectiveMetricsInDifferentOrder_ReturnsSameHash()
    {
        var metricA = new ObjectiveMetric
        {
            BodyPart = BodyPart.Knee,
            MetricType = MetricType.ROM,
            Value = "110",
            Side = "Right",
            Unit = "degrees",
            IsWNL = false
        };

        var metricB = new ObjectiveMetric
        {
            BodyPart = BodyPart.Hip,
            MetricType = MetricType.MMT,
            Value = "4/5",
            Side = "Left",
            Unit = "grade",
            IsWNL = false
        };

        var note1 = CreateNote();
        note1.ObjectiveMetrics.Add(metricA);
        note1.ObjectiveMetrics.Add(metricB);

        var note2 = CreateNote();
        note2.ObjectiveMetrics.Add(metricB);
        note2.ObjectiveMetrics.Add(metricA);

        var hash1 = _hashService.GenerateHash(note1);
        var hash2 = _hashService.GenerateHash(note2);

        Assert.Equal(hash1, hash2);
    }

    [Fact]
    public void GenerateHash_ContentChange_ReturnsDifferentHash()
    {
        var note = CreateNote();
        var changedContent = CreateNote(contentJson: "{\"assessment\":\"changed\"}");

        var originalHash = _hashService.GenerateHash(note);

        Assert.NotEqual(originalHash, _hashService.GenerateHash(changedContent));
    }

    [Theory]
    [InlineData("pre-migration", "FE9C0304F189500DFC81B0D905ADB65CF0347F5C2A6D149578500B766A7A4830")]
    [InlineData("unclassified", "98F34FBA34370CF97A08BBA676F3E8ED7A84F709D653D3BC85423CF326FBFD92")]
    [InlineData("dimensioned", "412E6F3D7233A08497FA16C67F0169530E7465CCFE25FF244891630767F04CC6")]
    public void VerifyHash_HistoricalSignatureRequiresOriginalMeasurementEvidence(string fixture, string signedHash)
    {
        // Fixed SHA-256 fixtures from the original six-field projection.
        var note = CreateNote();
        var metric = new ObjectiveMetric { BodyPart = BodyPart.Knee, MetricType = MetricType.ROM, Value = "110", Side = "Right", Unit = "degrees" };
        if (fixture == "unclassified")
        {
            note.ContentJson = """{"objective":{"measurementSchemaVersion":null,"metrics":[{"bodyPart":0,"metricType":0,"value":"110","side":"Right","unit":"degrees","name":"Flexion"}]},"schemaVersion":2}""";
            metric.Name = "Flexion";
        }
        else if (fixture == "dimensioned")
        {
            note.ContentJson = """{"objective":{"measurementSchemaVersion":1,"metrics":[{"bodyPart":0,"metricType":0,"value":"110","side":"Right","unit":"degrees","name":"Flexion","movementId":"knee:flexion","motionMode":1}]},"schemaVersion":2}""";
            metric.Name = "Flexion";
            metric.MovementId = "knee:flexion";
            metric.MotionMode = RomMotionMode.Active;
        }
        note.ObjectiveMetrics.Add(metric);
        // The oldest fixture signs the six typed fields but has no JSON observation
        // that could corroborate the later columns, even when all seven are null.
        var expected = fixture == "pre-migration" ? HashVerificationStatus.HistoricalMetadataUnverified : HashVerificationStatus.Verified;
        Assert.Equal(expected, _hashService.VerifyHash(note, signedHash));
        metric.MotionMode = RomMotionMode.Passive;
        Assert.NotEqual(HashVerificationStatus.Verified, _hashService.VerifyHash(note, signedHash));
        if (fixture != "pre-migration")
        {
            metric.Name = metric.MovementId = null;
            metric.MotionMode = null;
            Assert.NotEqual(HashVerificationStatus.Verified, _hashService.VerifyHash(note, signedHash));
        }
    }

    [Fact]
    public void VerifyHash_LegacyDirectEditRequiresDistinctSignedEvidenceForEachPopulatedRow()
    {
        const string signedHash = "3C33C3497AE2E5530465511CFF56FD2E3A7346AEB1F02E5A1F6B5F80DCFC74F2";
        var note = CreateNote(contentJson: """{"schemaVersion":2,"objective":{"metrics":[{"bodyPart":0,"metricType":0,"value":"44","name":"Flexion","previousValue":"40"},{"bodyPart":0,"metricType":0,"value":"44","name":"Extension"}]}}""");
        var edited = new ObjectiveMetric { BodyPart = BodyPart.Knee, MetricType = MetricType.ROM, Value = "44", Name = "Flexion", PreviousValue = "40" };
        var untouched = new ObjectiveMetric { BodyPart = BodyPart.Knee, MetricType = MetricType.ROM, Value = "44" };
        note.ObjectiveMetrics.Add(edited);
        note.ObjectiveMetrics.Add(untouched);

        Assert.Equal(HashVerificationStatus.HistoricalMetadataUnverified, _hashService.VerifyHash(note, signedHash));
        untouched.Name = "Extension";
        Assert.Equal(HashVerificationStatus.Verified, _hashService.VerifyHash(note, signedHash));
        edited.PreviousValue = "41";
        Assert.NotEqual(HashVerificationStatus.Verified, _hashService.VerifyHash(note, signedHash));
        edited.PreviousValue = "40";
        untouched.Name = edited.Name;
        untouched.PreviousValue = edited.PreviousValue;
        Assert.NotEqual(HashVerificationStatus.Verified, _hashService.VerifyHash(note, signedHash));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VerifyHash_AbsentMarkerCannotAuthenticateErasedDirectEdit(bool keepSecondName)
    {
        const string signedHash = "3C33C3497AE2E5530465511CFF56FD2E3A7346AEB1F02E5A1F6B5F80DCFC74F2";
        var note = CreateNote(contentJson: """{"schemaVersion":2,"objective":{"metrics":[{"bodyPart":0,"metricType":0,"value":"44","name":"Flexion","previousValue":"40"},{"bodyPart":0,"metricType":0,"value":"44","name":"Extension"}]}}""");
        var first = new ObjectiveMetric { BodyPart = BodyPart.Knee, MetricType = MetricType.ROM, Value = "44", Name = "Flexion", PreviousValue = "40" };
        var second = new ObjectiveMetric { BodyPart = BodyPart.Knee, MetricType = MetricType.ROM, Value = "44", Name = "Extension" };
        note.ObjectiveMetrics.Add(first);
        note.ObjectiveMetrics.Add(second);
        Assert.Equal(HashVerificationStatus.Verified, _hashService.VerifyHash(note, signedHash));

        first.Name = first.PreviousValue = null;
        if (!keepSecondName) second.Name = null;
        Assert.Equal(HashVerificationStatus.HistoricalMetadataUnverified, _hashService.VerifyHash(note, signedHash));
        first.Value = "45";
        Assert.Equal(HashVerificationStatus.Altered, _hashService.VerifyHash(note, signedHash));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void VerifyHash_NullMarkerCannotAuthenticateErasedHistoricalMetadata(bool retainFirstRowMetadata)
    {
        const string signedHash = "6D11FB0D05C09A6C52378159F3BF207205A396D203A14F9797EF11EC11516290";
        var note = CreateNote(contentJson: """{"schemaVersion":2,"objective":{"measurementSchemaVersion":null,"metrics":[{"bodyPart":0,"metricType":0,"value":"44","name":"Flexion","previousValue":"40"},{"bodyPart":0,"metricType":0,"value":"44","name":"Extension"}]}}""");
        var first = new ObjectiveMetric { BodyPart = BodyPart.Knee, MetricType = MetricType.ROM, Value = "44", Name = "Flexion", PreviousValue = "40" };
        var second = new ObjectiveMetric { BodyPart = BodyPart.Knee, MetricType = MetricType.ROM, Value = "44", Name = "Extension" };
        note.ObjectiveMetrics.Add(first);
        note.ObjectiveMetrics.Add(second);
        Assert.Equal(HashVerificationStatus.Verified, _hashService.VerifyHash(note, signedHash));

        second.Name = null;
        if (!retainFirstRowMetadata)
        {
            first.Name = null;
            first.PreviousValue = null;
        }
        // These are also the observable states of a never-backfilled or partially backfilled note.
        Assert.Equal(HashVerificationStatus.HistoricalMetadataUnverified, _hashService.VerifyHash(note, signedHash));
    }

    [Fact]
    public void GenerateHash_MetadataOnlyChange_ReturnsSameHash()
    {
        // LastModifiedUtc is intentionally excluded from the canonical document
        // so that sync metadata updates do not invalidate a signed note's hash.
        var note = CreateNote();
        var changedTimestamp = CreateNote(lastModifiedUtc: note.LastModifiedUtc.AddMinutes(1));

        var originalHash = _hashService.GenerateHash(note);

        Assert.Equal(originalHash, _hashService.GenerateHash(changedTimestamp));
    }

    [Fact]
    public void GenerateHash_MalformedJson_FallsBackToNormalizedRawString()
    {
        var note1 = CreateNote(contentJson: " { not-json } ");
        var note2 = CreateNote(contentJson: "{    not-json    }");

        var hash1 = _hashService.GenerateHash(note1);
        var hash2 = _hashService.GenerateHash(note2);

        Assert.Equal(hash1, hash2);
    }

    private static ClinicalNote CreateNote(
        string contentJson = "{\"assessment\":\"stable\",\"subjective\":\"Reports less pain\"}",
        string cptCodesJson = "[{\"code\":\"97110\",\"units\":2}]",
        DateTime? dateOfService = null,
        DateTime? lastModifiedUtc = null)
    {
        return new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = Guid.Parse("00000000-0000-0000-0000-000000000111"),
            NoteType = NoteType.Daily,
            DateOfService = dateOfService ?? new DateTime(2026, 4, 3, 9, 0, 0, DateTimeKind.Utc),
            LastModifiedUtc = lastModifiedUtc ?? new DateTime(2026, 4, 3, 15, 0, 0, DateTimeKind.Utc),
            TherapistNpi = "1234567890",
            TotalTreatmentMinutes = 38,
            ContentJson = contentJson,
            CptCodesJson = cptCodesJson
        };
    }
}
