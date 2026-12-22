using Bunit;
using Microsoft.AspNetCore.Components;
using PTDoc.Core.Models;
using PTDoc.UI.Components.Notes;
using PTDoc.UI.Components.Notes.Models;
using PTDoc.UI.Components.Notes.Workspace.DischargeNote;
using Xunit;

namespace PTDoc.Tests.UI.Notes;

[Trait("Category", "CoreCi")]
public sealed class SoapReviewPageTests : TestContext
{
    [Theory]
    [InlineData("", true, "Within normal limits")]
    [InlineData("40", true, "40 (Within normal limits)")]
    [InlineData("", false, "")]
    public void ReviewAndDischarge_KeepRecordedWnlSeparateFromTheReference(string value, bool wnl, string expectedResult)
    {
        var objective = new ObjectiveVm
        {
            Metrics = [new() { Name = "Flexion", MetricType = MetricType.ROM, BodyPart = "Cervical", Value = value, IsWithinNormalLimits = wnl, NormValue = "recorded reference" }]
        };
        var review = RenderComponent<SoapReviewPage>(p => p.Add(c => c.Note, new SoapNoteVm { Objective = objective }));
        var rom = Assert.Single(review.FindAll(".soap-review-page__field-value"), field => field.TextContent.Contains("Cervical Flexion"));
        var expected = wnl ? $"{expectedResult} • Norm recorded reference" : "Norm recorded reference";
        Assert.Equal($"Cervical Flexion: {expected}", rom.TextContent);

        var outcomes = RenderComponent<FinalOutcomesSummaryCard>(p => p
            .Add(c => c.Subjective, new SubjectiveVm()).Add(c => c.DischargeSubjective, new DischargeSubjectiveVm())
            .Add(c => c.Objective, objective));
        if (wnl)
        {
            var card = Assert.Single(outcomes.FindAll("article"));
            Assert.Equal("Cervical Flexion", card.QuerySelector("h4")?.TextContent);
            Assert.Equal(expectedResult, card.QuerySelector("p")?.TextContent);
        }
        else
        {
            Assert.Empty(outcomes.FindAll("article"));
        }
    }

    [Fact]
    public void SigningReviewShowsJointAssessmentSideAndGradeSeparatelyFromHistoricalAndStrengthRows()
    {
        var rows = new List<ObjectiveMetricRowEntry>
        {
            new() { MetricType = MetricType.JointMobility, MovementId = "knee:joint", BodyPart = "Knee", Name = "Patella", Side = "Left", Value = "left grade" },
            new() { MetricType = MetricType.JointMobility, MovementId = "knee:joint", BodyPart = "Knee", Name = "Patella", Side = "Right", Value = "right grade" },
            new() { MetricType = MetricType.JointMobility, MovementId = "neck:joint", BodyPart = "Cervical", Name = "Accessory", Value = "spine grade" },
            new() { MetricType = MetricType.MMT, MovementId = "knee:flexion", BodyPart = "Knee", Side = "Left", Name = "Flexion", Value = "strength" },
            new() { MetricType = MetricType.MMT, MovementId = "knee:flexion", IsLegacyMmt = true, BodyPart = "Knee", Side = "Left", Value = "combined scale" },
            new() { MetricType = MetricType.MMT, Name = "Recorded", Value = "original scale" }
        };
        var review = RenderComponent<SoapReviewPage>(p => p.Add(c => c.Note, new SoapNoteVm { Objective = new() { Metrics = rows } }));
        var joint = Assert.Single(review.FindAll(".soap-review-page__field-panel"),
            panel => panel.QuerySelector(".soap-review-page__field-label")?.TextContent == "Joint Mobility");
        Assert.Contains("Knee Patella (Left): left grade", joint.TextContent);
        Assert.Contains("Knee Patella (Right): right grade", joint.TextContent);
        Assert.Contains("Cervical Accessory (Unsided): spine grade", joint.TextContent);
        Assert.DoesNotContain("strength", joint.TextContent);
        var history = Assert.Single(review.FindAll(".soap-review-page__field-panel"),
            panel => panel.QuerySelector(".soap-review-page__field-label")?.TextContent == "Historical observations (unclassified)");
        Assert.Contains("original scale", history.TextContent);
        Assert.Contains("combined scale", history.TextContent);
        Assert.DoesNotContain("combined scale", Assert.Single(review.FindAll(".soap-review-page__field-panel"),
            panel => panel.QuerySelector(".soap-review-page__field-label")?.TextContent == "Manual Muscle Test").TextContent);
    }

    [Fact]
    public void ReviewAndDischarge_ShowTheDimensionsOfEachRomReading()
    {
        var objective = new ObjectiveVm();
        foreach (var side in new[] { "Left", "Right" })
        {
            foreach (var mode in new[] { RomMotionMode.Active, RomMotionMode.Passive })
            {
                objective.Metrics.Add(new ObjectiveMetricRowEntry
                {
                    MetricType = MetricType.ROM,
                    BodyPart = "Knee",
                    Name = "Flexion",
                    Side = side,
                    MotionMode = mode,
                    Unit = "degrees",
                    Value = (90 + objective.Metrics.Count).ToString(),
                    PreviousValue = "85"
                });
            }
        }
        objective.Metrics.Add(new ObjectiveMetricRowEntry { MetricType = MetricType.ROM, BodyPart = "Cervical", Name = "Flexion", Unit = "degrees", Value = "40" });

        var review = RenderComponent<SoapReviewPage>(p => p.Add(c => c.Note, new SoapNoteVm { Objective = objective }));
        var outcomes = RenderComponent<FinalOutcomesSummaryCard>(p => p
            .Add(c => c.Subjective, new SubjectiveVm()).Add(c => c.DischargeSubjective, new DischargeSubjectiveVm())
            .Add(c => c.Objective, objective));
        var cards = outcomes.FindAll("article");
        Assert.Equal(5, cards.Count);
        foreach (var row in objective.Metrics)
        {
            var label = row.Side is null ? "Cervical Flexion (degrees)" : $"Knee Flexion {row.Side} {row.MotionMode} (degrees)";
            Assert.Contains($"{label}: {row.Value}", review.Markup);
            var card = Assert.Single(cards, card => card.QuerySelector("h4")?.TextContent == label);
            Assert.Equal(row.Value, card.QuerySelector("p")?.TextContent);
            if (row.PreviousValue is not null) Assert.Contains("Previous 85", card.TextContent);
        }
    }

    [Theory]
    [InlineData(null, "Unable to rise from chair")]
    [InlineData("difficulty-v1", "Difficulty with: rise from chair")]
    public void Review_UsesConfirmedWordingOnceWithoutChangingCanonicalValue(string? version, string display)
    {
        const string canonical = "Unable to rise from chair";
        var note = new SoapNoteVm
        {
            Subjective = new()
            {
                FunctionalLimitations = [canonical],
                StructuredFunctionalLimitations =
            [new() { Id = "stable-chair", Description = canonical, WordingVersion = version }]
            }
        };
        var cut = RenderComponent<SoapReviewPage>(p => p.Add(c => c.Note, note));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(cut.Markup, System.Text.RegularExpressions.Regex.Escape(display)));
        if (version is not null) Assert.DoesNotContain(canonical, cut.Markup);
        Assert.Equal(canonical, Assert.Single(note.Subjective.StructuredFunctionalLimitations).Description);
    }

    [Fact]
    public void SoapReviewPage_RendersStructuredObjectiveAndPlanFields()
    {
        var note = new SoapNoteVm
        {
            PatientName = "Pat Example",
            PatientId = "PT-123",
            NoteType = "Progress Note",
            Subjective = new SubjectiveVm
            {
                StructuredFunctionalLimitations =
                [
                    new FunctionalLimitationEditorEntry
                    {
                        BodyPart = "Knee",
                        Category = "Mobility",
                        Description = "Difficulty squatting"
                    }
                ]
            },
            Objective = new ObjectiveVm
            {
                Metrics =
                [
                    new ObjectiveMetricRowEntry
                    {
                        Name = "Knee flexion 0-135",
                        MetricType = PTDoc.Core.Models.MetricType.ROM,
                        Value = "115",
                        NormValue = "135"
                    }
                ],
                SpecialTests =
                [
                    new SpecialTestEntry
                    {
                        Name = "McMurray",
                        Result = "Positive",
                        Notes = "Medial pain"
                    }
                ],
                TenderMuscles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Quadriceps" },
                PostureFindings = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Forward trunk lean" },
                ExerciseRows =
                [
                    new ExerciseRowEntry
                    {
                        SuggestedExercise = "Heel slides",
                        ActualExercisePerformed = "Heel slides",
                        SetsRepsDuration = "2 x 10",
                        CptCode = "97110",
                        CptDescription = "Therapeutic exercise",
                        TimeMinutes = 12,
                        AssistanceLevel = "Standby Assist",
                        Cueing = "Verbal cueing",
                        IncludeInHomeExerciseProgram = true
                    }
                ]
            },
            Assessment = new AssessmentWorkspaceVm
            {
                AssessmentNarrative = "Progress assessment is visit-specific.",
                OverallPrognosis = "Excellent",
                DiagnosisCodes =
                [
                    new Icd10Entry { Code = "M25.561", Description = "Pain in right knee" }
                ]
            },
            Plan = new PlanVm
            {
                TreatmentFrequency = "2x/week",
                TreatmentDuration = "6 weeks",
                FollowUpInstructions = "Plan for next visit is progressive loading.",
                TreatmentFocuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Mobility" },
                GeneralInterventions =
                [
                    new GeneralInterventionEntry
                    {
                        Name = "Manual therapy",
                        Category = "Manual",
                        CptCode = "97140",
                        CptDescription = "Manual therapy",
                        TimeMinutes = 10,
                        AssistanceLevel = "Contact Guard",
                        Cueing = "Tactile cueing",
                        Response = "Improved mobility",
                        IncludeInHomeExerciseProgram = true
                    }
                ],
                HomeExerciseProgramNotes = "Continue knee HEP"
            }
        };

        var cut = RenderComponent<SoapReviewPage>(parameters => parameters
            .Add(component => component.Note, note)
            .Add(component => component.OnEditSection, EventCallback.Factory.Create<SoapSection>(this, _ => { }))
            .Add(component => component.OnBackToEdit, EventCallback.Factory.Create(this, () => { }))
            .Add(component => component.OnRegenerateSummary, EventCallback.Factory.Create(this, () => { }))
            .Add(component => component.OnRegenerateGoals, EventCallback.Factory.Create(this, () => { }))
            .Add(component => component.OnExportPdf, EventCallback.Factory.Create(this, () => { }))
            .Add(component => component.OnSubmit, EventCallback.Factory.Create(this, () => { })));

        Assert.Contains("Difficulty squatting", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Knee flexion 0-135", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("McMurray: Positive", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Tender muscles: Quadriceps", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Mobility", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Manual therapy (Manual)", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("CPT: 97140", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Assistance: Contact Guard", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Cueing: Tactile cueing", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Response: Improved mobility", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("HEP linked", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Continue knee HEP", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Heel slides", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("CPT: 97110", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Progress assessment is visit-specific.", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Plan for next visit", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Prognosis", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("M25.561", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void SoapReviewPage_DischargeNote_RendersDischargeSpecificSubjectiveAndPlan()
    {
        var note = new SoapNoteVm
        {
            PatientName = "Pat Example",
            PatientId = "PT-123",
            NoteType = "Discharge Note",
            Subjective = new SubjectiveVm
            {
                CurrentPainScore = 1,
                BestPainScore = 0,
                WorstPainScore = 3,
                IsPainScoreDocumented = true
            },
            DischargeSubjective = new DischargeSubjectiveVm
            {
                GoalsMetStatus = "All functional goals met.",
                RemainingDifficulty = "Mild soreness after prolonged walking.",
                PercentImproved = 90,
                PatientReportedOutcome = "Patient is confident with independent HEP."
            },
            Plan = new PlanVm
            {
                DischargeDocumentationMode = "MD/provider-initiated discharge",
                IsNonBillableDischarge = true,
                PrimaryDischargeReason = "Reached goals",
                DischargeRecommendations = "Continue HEP three times weekly.",
                PostDischargeInstructions = "Return to PT if function declines.",
                FullDischargeSummary = "Discharged to independent self-management.",
                CompletedDischargeChecklistItems =
                [
                    "All goals reviewed and final status documented"
                ]
            }
        };

        var cut = RenderComponent<SoapReviewPage>(parameters => parameters
            .Add(component => component.Note, note)
            .Add(component => component.OnEditSection, EventCallback.Factory.Create<SoapSection>(this, _ => { }))
            .Add(component => component.OnBackToEdit, EventCallback.Factory.Create(this, () => { }))
            .Add(component => component.OnRegenerateSummary, EventCallback.Factory.Create(this, () => { }))
            .Add(component => component.OnRegenerateGoals, EventCallback.Factory.Create(this, () => { }))
            .Add(component => component.OnExportPdf, EventCallback.Factory.Create(this, () => { }))
            .Add(component => component.OnSubmit, EventCallback.Factory.Create(this, () => { })));

        Assert.Contains("Discharge Status", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("90% improved", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Mild soreness after prolonged walking.", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Documentation Mode", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("MD/provider-initiated discharge", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Non-billable - MD/provider-initiated discharge", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Discharge Reason", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Reached goals", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Continue HEP three times weekly.", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Discharged to independent self-management.", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Frequency", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Response to Treatment", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void SoapReviewPage_ReadOnlyHidesMutationControls()
    {
        var cut = RenderComponent<SoapReviewPage>(parameters => parameters
            .Add(component => component.Note, new SoapNoteVm { NoteType = "Progress Note" })
            .Add(component => component.IsReadOnly, true)
            .Add(component => component.CanSubmit, false)
            .Add(component => component.OnEditSection, EventCallback.Factory.Create<SoapSection>(this, _ => { }))
            .Add(component => component.OnBackToEdit, EventCallback.Factory.Create(this, () => { }))
            .Add(component => component.OnRegenerateSummary, EventCallback.Factory.Create(this, () => { }))
            .Add(component => component.OnRegenerateGoals, EventCallback.Factory.Create(this, () => { }))
            .Add(component => component.OnExportPdf, EventCallback.Factory.Create(this, () => { }))
            .Add(component => component.OnSubmit, EventCallback.Factory.Create(this, () => { })));

        var buttonLabels = cut.FindAll("button")
            .Select(button => button.TextContent.Trim())
            .ToArray();

        Assert.DoesNotContain("Edit", buttonLabels);
        Assert.DoesNotContain("Regenerate", buttonLabels);
        Assert.DoesNotContain("Back to Edit", buttonLabels);
        Assert.DoesNotContain("Submit & Lock Note", buttonLabels);
        Assert.Contains("Export PDF", buttonLabels);
    }
}
