using System.Text.Json;
using PTDoc.Application.Intake;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.Services;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Services;

namespace PTDoc.Tests.Intake;

[Trait("Category", "CoreCi")]
public sealed class IntakeVisitQuestionnaireTests
{
    [Fact]
    public void PainRangeEnteredBeforeCurrentPain_SurvivesQuestionnaireRoundTrip()
    {
        var issued = new IntakeVisitQuestionnaire { Daily = new() };
        var workspace = issued.ToWorkspace(NoteType.Daily);
        workspace.Subjective.BestPainScore = 2;
        workspace.Subjective.WorstPainScore = 8;
        var answer = IntakeVisitQuestionnaire.FromWorkspace(workspace, issued);
        Assert.Null(answer.CurrentPain);
        Assert.Equal(2, answer.BestPain);
        Assert.Equal(8, answer.WorstPain);
        Assert.NotEmpty(answer.Validate(NoteType.Daily, submitting: true));
    }

    [Fact]
    public void ExplicitZeroIsAnAnswer_AndMissingPainDoesNotBecomeZeroOnSubmission()
    {
        var answer = new IntakeVisitQuestionnaire { Daily = new() };
        Assert.NotEmpty(answer.Validate(NoteType.Daily, submitting: true));
        answer.CurrentPain = 0;
        Assert.Empty(answer.Validate(NoteType.Daily, submitting: true));
        Assert.True(answer.ToWorkspace(NoteType.Daily).Subjective.IsPainScoreDocumented);
        answer.CurrentPain = 11;
        Assert.NotEmpty(answer.Validate(NoteType.Daily));
    }

    [Fact]
    public void ProgressIntake_RepeatCopyOnlyToleratesTheChangedSeedOfAnUnansweredLimitation()
    {
        var noteId = Guid.NewGuid();
        var intakeId = Guid.NewGuid();
        var note = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.ProgressNote,
            SeedContext = new() { SourceIntakeId = Guid.NewGuid() },
            Subjective = new()
            {
                FunctionalLimitations = [new() { BodyPart = BodyPart.Knee, Description = "Standing", Category = "Function" }]
            },
            ProgressQuestionnaire = new() { Activities = new() }
        };
        var issued = ProgressActivityTracking.ForCurrentVisit(note, noteId);
        var original = Assert.Single(issued.Baseline);
        var reviewed = new WorkspaceProgressNoteQuestionnaireV2 { Activities = issued };
        note.SeedContext = new()
        {
            Kind = WorkspaceSeedKind.IntakePrefill,
            FromLockedSubmittedIntake = true,
            SourceIntakeId = intakeId
        };

        Assert.Empty(ProgressActivityTracking.MergeReviewed(note, noteId, reviewed, intakeId).Baseline);
        Assert.Equal(original, Assert.Single(issued.Baseline));
        Assert.Throws<ProgressIntakeConflictException>(() =>
            ProgressActivityTracking.MergeReviewed(note, noteId, reviewed, Guid.NewGuid()));
        issued.Baseline[0] = original with { SourceNoteId = Guid.NewGuid() };
        Assert.Throws<ProgressIntakeConflictException>(() =>
            ProgressActivityTracking.MergeReviewed(note, noteId, reviewed, intakeId));
        issued.Baseline[0] = original with { WordingVersion = "changed" };
        Assert.Throws<ProgressIntakeConflictException>(() =>
            ProgressActivityTracking.MergeReviewed(note, noteId, reviewed, intakeId));
        issued.Baseline[0] = original;
        issued.ImprovedIds.Add(original.Id);
        Assert.Throws<ProgressIntakeConflictException>(() =>
            ProgressActivityTracking.MergeReviewed(note, noteId, reviewed, intakeId));
    }

    [Fact]
    public void ProgressIntake_SeparatesCurrentAdditionsFromEarlierHistoryAndRecordedLimitations()
    {
        var noteId = Guid.NewGuid();
        var priorNoteId = Guid.NewGuid();
        var walking = ProgressActivityTracking.RecordedActivity(BodyPart.Knee, "Walking", "Function", priorNoteId);
        var reaching = ProgressActivityTracking.RecordedActivity(BodyPart.Shoulder, "Reaching", "Function", priorNoteId);
        var stairs = new ProgressActivityReference("stairs", BodyPart.Knee, "Stairs", "Function", "v1", noteId);
        var note = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.ProgressNote,
            ProgressQuestionnaire = new()
            {
                Activities = new() { Baseline = [walking], NewlyDifficult = [reaching, stairs] }
            },
            Subjective = new()
            {
                FunctionalLimitations = [new() { BodyPart = BodyPart.Knee, Description = "Standing", Category = "Function" }]
            }
        };
        var original = JsonSerializer.Serialize(note);
        var issued = ProgressActivityTracking.ForCurrentVisit(note, noteId);
        var standing = ProgressActivityTracking.RecordedActivity(BodyPart.Knee, "Standing", "Function", noteId);
        Assert.Equal(new[] { walking, reaching, standing }, issued.Baseline);
        Assert.Empty(issued.NewlyDifficult);
        Assert.Contains(stairs, ProgressActivityTracking.BaselineFrom(note, noteId).Baseline);

        issued.ImprovedIds.Add(walking.Id);
        var reviewed = new WorkspaceProgressNoteQuestionnaireV2 { Activities = issued };
        var merged = ProgressActivityTracking.MergeReviewed(note, noteId, reviewed);
        Assert.Equal(walking, Assert.Single(merged.Baseline));
        Assert.Equal(walking.Id, Assert.Single(merged.ImprovedIds));
        Assert.Equal(new[] { reaching, stairs }, merged.NewlyDifficult);

        issued.WorseIds.Add(standing.Id);
        var partial = ProgressActivityTracking.MergeReviewed(note, noteId, reviewed);
        Assert.Equal(new[] { walking, standing }, partial.Baseline);
        Assert.Equal(new[] { reaching, stairs }, partial.NewlyDifficult);
        var copy = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.ProgressNote,
            ProgressQuestionnaire = new() { Activities = partial }
        };
        var persisted = new ClinicalNote { Id = noteId, NoteType = NoteType.ProgressNote, ContentJson = original };
        ProgressActivityTracking.ValidateNoteWrite(persisted, JsonSerializer.Serialize(copy));
        persisted.NoteType = NoteType.Daily;
        Assert.Throws<InvalidOperationException>(() => ProgressActivityTracking.ValidateNoteWrite(persisted, JsonSerializer.Serialize(copy)));
        persisted.NoteType = NoteType.ProgressNote;
        partial.Baseline.Add(stairs);
        partial.NewlyDifficult.Remove(stairs);
        Assert.Throws<InvalidOperationException>(() =>
            ProgressActivityTracking.ValidateNoteWrite(persisted, JsonSerializer.Serialize(copy)));

        issued.Baseline[2] = standing with { SourceNoteId = priorNoteId };
        Assert.Throws<ProgressIntakeConflictException>(() => ProgressActivityTracking.MergeReviewed(note, noteId, reviewed));
        Assert.Equal(original, JsonSerializer.Serialize(note));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProgressIntake_IncompleteHistoryCanBeReadButCannotBeReplaced(bool missingBaseline)
    {
        var noteId = Guid.NewGuid();
        var activity = ProgressActivityTracking.RecordedActivity(BodyPart.Knee, "Walking", "Function", Guid.NewGuid());
        var history = missingBaseline
            ? new ProgressActivityTrackingV1 { Baseline = null!, NewlyDifficult = [activity] }
            : new ProgressActivityTrackingV1 { Baseline = [activity], NewlyDifficult = null! };
        var note = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.ProgressNote,
            ProgressQuestionnaire = new() { Activities = history }
        };
        var original = JsonSerializer.Serialize(note);
        var issued = ProgressActivityTracking.ForCurrentVisit(note, noteId);
        Assert.Equal(activity, Assert.Single(issued.Baseline));
        issued.ImprovedIds.Add(activity.Id);
        Assert.Throws<ProgressIntakeConflictException>(() =>
            ProgressActivityTracking.MergeReviewed(note, noteId, new() { Activities = issued }));
        Assert.Equal(original, JsonSerializer.Serialize(note));
    }

    [Fact]
    public void VisitWrites_RejectChangedBaselineAndForgedCatalogOptions()
    {
        var baseline = ProgressActivityTracking.RecordedActivity(BodyPart.Knee, "Walking", "Function");
        var issued = new IntakeResponseDraft
        {
            IntakeFlowVersion = 2,
            VisitQuestionnaire = new()
            {
                Progress = new() { Activities = new() { Baseline = [baseline] } }
            }
        };
        var intake = new IntakeForm
        {
            EncounterNoteId = Guid.NewGuid(),
            QuestionnaireDefinitionId = IntakeQuestionnaireDefinitions.ProgressV1,
            ResponseJson = JsonSerializer.Serialize(issued)
        };
        issued.VisitQuestionnaire.Progress!.Activities!.Baseline.Clear();
        Assert.Throws<InvalidOperationException>(() => IntakeEncounterRules.PrepareShortResponse(intake, JsonSerializer.Serialize(issued)));
        issued.VisitQuestionnaire.Progress.Activities.Baseline = [baseline];
        issued.VisitQuestionnaire.Progress.Activities.NewlyDifficult = [baseline with { Id = "forged" }];
        Assert.Throws<InvalidOperationException>(() => IntakeEncounterRules.PrepareShortResponse(intake, JsonSerializer.Serialize(issued)));
    }

    [Theory]
    [InlineData(BodyPart.Knee, "Walking", true)]
    [InlineData(BodyPart.Knee, "WALKING", true)]
    [InlineData(BodyPart.Shoulder, "Walking", false)]
    [InlineData(BodyPart.Knee, "Standing", false)]
    public void VisitWrites_RejectCatalogActivitiesAlreadyRecorded(BodyPart region, string description, bool duplicate)
    {
        var baseline = ProgressActivityTracking.RecordedActivity(BodyPart.Knee, "Walking", "Recorded category");
        var option = new ProgressActivityReference("catalog-choice", region, description, "Different category", "v1");
        var issued = new IntakeResponseDraft
        {
            IntakeFlowVersion = 2,
            VisitQuestionnaire = new()
            {
                ActivityOptions = [option],
                Progress = new() { Activities = new() { Baseline = [baseline] } }
            }
        };
        var intake = new IntakeForm
        {
            EncounterNoteId = Guid.NewGuid(),
            QuestionnaireDefinitionId = IntakeQuestionnaireDefinitions.ProgressV1,
            ResponseJson = JsonSerializer.Serialize(issued)
        };
        var original = intake.ResponseJson;
        issued.VisitQuestionnaire.Progress!.Activities!.NewlyDifficult = [option];
        if (duplicate)
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                IntakeEncounterRules.PrepareShortResponse(intake, JsonSerializer.Serialize(issued)));
            Assert.Contains("Recorded activities", error.Message);
        }
        else
        {
            var json = IntakeEncounterRules.PrepareShortResponse(intake, JsonSerializer.Serialize(issued));
            var saved = JsonSerializer.Deserialize<IntakeResponseDraft>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal(option, Assert.Single(saved.VisitQuestionnaire!.Progress!.Activities!.NewlyDifficult));
        }
        Assert.Equal(original, intake.ResponseJson);
    }

    [Fact]
    public void VisitWrites_DoNotAcceptClinicianPlanFieldsOrCrossTypeQuestionnaires()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<IntakeVisitQuestionnaire>("""{"plan":{"primaryDischargeReason":"Tampered"}}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var answer = new IntakeVisitQuestionnaire { CurrentPain = 0, Daily = new(), Discharge = new() };
        Assert.NotEmpty(answer.Validate(NoteType.Daily));
        answer.Discharge = null;
        answer.Version = 99;
        Assert.NotEmpty(answer.Validate(NoteType.Daily));
    }
}
