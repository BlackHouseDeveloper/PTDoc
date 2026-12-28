using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using PTDoc.Application.Compliance;
using PTDoc.Application.DTOs;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.ReferenceData;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Outcomes;
using PTDoc.Infrastructure.ReferenceData;
using PTDoc.Tests.Integrations;
using PTDoc.UI.Components.Notes.Models;
using PTDoc.UI.Services;
using Xunit;

namespace PTDoc.Tests.Notes.Workspace;

[Trait("Category", "CoreCi")]
public sealed class NoteWorkspaceApiServiceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task SaveDraftAsync_PreservesRomEditorIdentityWithoutPuttingItInClinicalJson()
    {
        var rows = new List<ObjectiveMetricRowEntry>
        {
            new() { Name = "Flexion", BodyPart = "Other", MetricType = MetricType.ROM, Value = "24", PreviousValue = "20" },
            new() { Name = "Flexion", BodyPart = "Other", MetricType = MetricType.ROM, Value = "24" }
        };
        var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            Assert.DoesNotContain("editorRowId", body, StringComparison.OrdinalIgnoreCase);
            var saved = JsonSerializer.Deserialize<NoteWorkspaceV2SaveRequest>(body, JsonOptions)!.Payload;
            saved.Objective.Metrics.Reverse();
            Assert.All(saved.Objective.Metrics, row => Assert.Equal(BodyPart.Other, row.BodyPart));
            return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new NoteWorkspaceV2SaveResponse
            {
                Workspace = new() { NoteId = Guid.NewGuid(), Payload = saved }
            }, JsonOptions));
        });
        var result = await CreateService(handler).SaveDraftAsync(new NoteWorkspaceDraft
        {
            PatientId = Guid.NewGuid(),
            WorkspaceNoteType = "Evaluation Note",
            DateOfService = DateTime.UtcNow.Date,
            Payload = new() { Objective = new() { SelectedBodyPart = "Knee", Metrics = rows } }
        });
        Assert.True(result.Success);
        Assert.Equal(rows.Select(row => row.EditorRowId).Reverse(), result.Payload!.Objective.Metrics.Select(row => row.EditorRowId));
    }

    [Fact]
    public async Task SaveDraftAsync_RestoresAllKeyedObjectiveRowsAfterFilteringAndNormalization()
    {
        var objective = new ObjectiveVm
        {
            Metrics =
            [
                new() { Name = "Flexion", MetricType = MetricType.MMT, Value = "4/5" },
                new() { Name = "Flexion", MetricType = MetricType.MMT, Value = "3/5" }
            ],
            SpecialTests =
            [
                new(),
                new() { Name = "Test", Result = "Positive", Notes = "First" },
                new() { Name = "Test", Result = "Positive", Notes = "Second" },
                new() { Name = "Test", Result = "Positive", Notes = "Second" }
            ],
            ExerciseRows =
            [
                new(),
                new() { SuggestedExercise = "Exercise", Notes = "First" },
                new() { SuggestedExercise = "Repeat", Notes = "Start\nslow" },
                new() { SuggestedExercise = "Repeat", Notes = "Start slow" },
                new()
                {
                    SuggestedExercise = "Exercise",
                    Notes = "Second\nset",
                    SetsRepsDuration = "10  reps",
                    AssistanceLevel = "Min  Assist",
                    Cueing = "Verbal\tcueing"
                },
                new() { SourceItemId = "catalog-row", SuggestedExercise = "Former name" }
            ]
        };
        var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            Assert.DoesNotContain("editorRowId", body, StringComparison.OrdinalIgnoreCase);
            var saved = JsonSerializer.Deserialize<NoteWorkspaceV2SaveRequest>(body, JsonOptions)!.Payload;
            saved.Objective.Metrics.Reverse();
            saved.Objective.Metrics[0].PreviousValue = "2/5";
            saved.Objective.Metrics[1].PreviousValue = "3/5";
            Assert.Equal(3, saved.Objective.SpecialTests.Count);
            saved.Objective.SpecialTests.Reverse();
            Assert.Equal(5, saved.Objective.ExerciseRows.Count);
            saved.Objective.ExerciseRows.Reverse();
            saved.Objective.ExerciseRows[0].SuggestedExercise = "Current catalog name";
            var normalized = saved.Objective.ExerciseRows[1];
            normalized.Notes = "Second set";
            normalized.SetsRepsDuration = "10 reps";
            normalized.AssistanceLevel = "Min Assist";
            normalized.Cueing = "Verbal cueing";
            foreach (var row in saved.Objective.ExerciseRows.Where(row => row.SuggestedExercise == "Repeat"))
                row.Notes = "Start slow";
            return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new NoteWorkspaceV2SaveResponse
            {
                Workspace = new() { NoteId = Guid.NewGuid(), Payload = saved }
            }, JsonOptions));
        });
        var result = await CreateService(handler).SaveDraftAsync(new NoteWorkspaceDraft
        {
            PatientId = Guid.NewGuid(),
            WorkspaceNoteType = "Evaluation Note",
            DateOfService = DateTime.UtcNow.Date,
            Payload = new() { Objective = objective }
        });
        Assert.True(result.Success);
        var returned = result.Payload!.Objective;
        Assert.Equal(objective.Metrics.Select(r => r.EditorRowId).Reverse(), returned.Metrics.Select(r => r.EditorRowId));
        Assert.Equal("2/5", returned.Metrics[0].PreviousValue);
        // Identical special-test snapshots keep occurrence order.
        Assert.Equal(new[] { objective.SpecialTests[2].EditorRowId, objective.SpecialTests[3].EditorRowId, objective.SpecialTests[1].EditorRowId },
            returned.SpecialTests.Select(r => r.EditorRowId));
        // The two "Repeat" rows are identical after normalization and retain submission order.
        Assert.Equal(new[] { 5, 4, 2, 3, 1 }.Select(index => objective.ExerciseRows[index].EditorRowId),
            returned.ExerciseRows.Select(row => row.EditorRowId));
    }

    [Fact]
    public async Task SaveDraftAsync_ProgressNote_UsesV2WorkspaceEndpoint()
    {
        var patientId = Guid.NewGuid();
        var appointmentId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        string? requestBody = null;

        var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/v2/notes/workspace/", request.RequestUri!.AbsolutePath);
            requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);

            var response = new NoteWorkspaceV2SaveResponse
            {
                Workspace = new NoteWorkspaceV2LoadResponse
                {
                    NoteId = noteId,
                    PatientId = patientId,
                    DateOfService = new DateTime(2026, 3, 30, 0, 0, 0, DateTimeKind.Utc),
                    NoteType = NoteType.ProgressNote,
                    IsSigned = false,
                    HasEncounterIntake = true,
                    Payload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.ProgressNote
                    }
                }
            };

            return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(response, JsonOptions));
        });

        var service = CreateService(handler);

        var result = await service.SaveDraftAsync(new NoteWorkspaceDraft
        {
            PatientId = patientId,
            AppointmentId = appointmentId,
            WorkspaceNoteType = "Progress Note",
            DateOfService = new DateTime(2026, 3, 30, 0, 0, 0, DateTimeKind.Utc),
            Payload = new NoteWorkspacePayload
            {
                WorkspaceNoteType = "Progress Note",
                Subjective = new SubjectiveVm
                {
                    CurrentLevelOfFunction = "Independent with basic ADLs; requires rest breaks for prolonged ambulation."
                },
                Objective = new ObjectiveVm(),
                Assessment = new AssessmentWorkspaceVm
                {
                    AssessmentNarrative = "Clinician assessment"
                },
                Plan = new PlanVm
                {
                    TreatmentFrequency = "2x/week",
                    TreatmentDuration = "6 weeks"
                }
            }
        });

        Assert.True(result.Success);
        Assert.True(result.HasEncounterIntake);
        Assert.Equal(noteId, result.NoteId);
        Assert.NotNull(requestBody);

        using var document = JsonDocument.Parse(requestBody!);
        Assert.Equal(patientId, document.RootElement.GetProperty("patientId").GetGuid());
        Assert.Equal(appointmentId, document.RootElement.GetProperty("appointmentId").GetGuid());
        Assert.Equal("Clinician assessment", document.RootElement.GetProperty("payload")
            .GetProperty("assessment")
            .GetProperty("assessmentNarrative")
            .GetString());
        Assert.Equal("Independent with basic ADLs; requires rest breaks for prolonged ambulation.",
            document.RootElement.GetProperty("payload")
                .GetProperty("subjective")
                .GetProperty("currentLevelOfFunction")
                .GetString());
        var frequencyDays = document.RootElement.GetProperty("payload")
            .GetProperty("plan")
            .GetProperty("treatmentFrequencyDaysPerWeek")
            .EnumerateArray()
            .Select(element => element.GetInt32())
            .ToArray();
        var durationWeeks = document.RootElement.GetProperty("payload")
            .GetProperty("plan")
            .GetProperty("treatmentDurationWeeks")
            .EnumerateArray()
            .Select(element => element.GetInt32())
            .ToArray();

        Assert.Equal(new[] { 2 }, frequencyDays);
        Assert.Equal(new[] { 6 }, durationWeeks);
    }

    [Fact]
    public async Task SaveDraftAsync_ReEvaluation_SendsIsReEvaluationFlag()
    {
        var patientId = Guid.NewGuid();
        string? requestBody = null;

        var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/v2/notes/workspace/", request.RequestUri!.AbsolutePath);
            requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);

            return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new NoteWorkspaceV2SaveResponse
            {
                Workspace = new NoteWorkspaceV2LoadResponse
                {
                    NoteId = Guid.NewGuid(),
                    PatientId = patientId,
                    DateOfService = new DateTime(2026, 4, 12, 0, 0, 0, DateTimeKind.Utc),
                    NoteType = NoteType.Evaluation,
                    IsReEvaluation = true,
                    Payload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Evaluation
                    }
                }
            }, JsonOptions));
        });

        var service = CreateService(handler);

        var result = await service.SaveDraftAsync(new NoteWorkspaceDraft
        {
            PatientId = patientId,
            WorkspaceNoteType = "Evaluation Note",
            DateOfService = new DateTime(2026, 4, 12, 0, 0, 0, DateTimeKind.Utc),
            IsReEvaluation = true,
            Payload = new NoteWorkspacePayload
            {
                WorkspaceNoteType = "Evaluation Note",
                Subjective = new SubjectiveVm(),
                Objective = new ObjectiveVm(),
                Assessment = new AssessmentWorkspaceVm(),
                Plan = new PlanVm()
            }
        });

        Assert.True(result.Success);
        Assert.True(result.IsReEvaluation);
        Assert.NotNull(requestBody);

        using var document = JsonDocument.Parse(requestBody!);
        Assert.True(document.RootElement.GetProperty("isReEvaluation").GetBoolean());
    }

    [Fact]
    public async Task SaveDraftAsync_ExistingNote_SendsExpectedLastModifiedUtcAndMapsConflict()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var expectedLastModifiedUtc = new DateTime(2026, 7, 11, 16, 30, 0, DateTimeKind.Utc);
        string? requestBody = null;
        var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.Conflict)
            {
                Content = new StringContent(
                    """{"errors":["The note workspace changed while it was being saved."],"warnings":[]}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        var service = CreateService(handler);

        var result = await service.SaveDraftAsync(new NoteWorkspaceDraft
        {
            NoteId = noteId,
            IsExistingNote = true,
            ExpectedLastModifiedUtc = expectedLastModifiedUtc,
            PatientId = patientId,
            WorkspaceNoteType = "Evaluation Note",
            DateOfService = new DateTime(2026, 7, 11),
            Payload = new NoteWorkspacePayload
            {
                WorkspaceNoteType = "Evaluation Note",
                Subjective = new SubjectiveVm(),
                Objective = new ObjectiveVm(),
                Assessment = new AssessmentWorkspaceVm(),
                Plan = new PlanVm()
            }
        });

        Assert.False(result.Success);
        Assert.True(result.IsConflict);
        Assert.NotNull(requestBody);
        using var document = JsonDocument.Parse(requestBody!);
        Assert.Equal(noteId, document.RootElement.GetProperty("noteId").GetGuid());
        Assert.Equal(
            expectedLastModifiedUtc,
            document.RootElement.GetProperty("expectedLastModifiedUtc").GetDateTime());
    }

    [Fact]
    public async Task SaveDraftAsync_NormalizesRecommendedOutcomeMeasuresInPostBody()
    {
        var patientId = Guid.NewGuid();
        string? requestBody = null;

        var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/v2/notes/workspace/", request.RequestUri!.AbsolutePath);
            requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);

            return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new NoteWorkspaceV2SaveResponse
            {
                Workspace = new NoteWorkspaceV2LoadResponse
                {
                    NoteId = Guid.NewGuid(),
                    PatientId = patientId,
                    DateOfService = new DateTime(2026, 4, 12, 0, 0, 0, DateTimeKind.Utc),
                    NoteType = NoteType.Evaluation,
                    Payload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Evaluation
                    }
                }
            }, JsonOptions));
        });

        var service = CreateService(handler);

        var result = await service.SaveDraftAsync(new NoteWorkspaceDraft
        {
            PatientId = patientId,
            WorkspaceNoteType = "Evaluation Note",
            DateOfService = new DateTime(2026, 4, 12, 0, 0, 0, DateTimeKind.Utc),
            Payload = new NoteWorkspacePayload
            {
                WorkspaceNoteType = "Evaluation Note",
                Subjective = new SubjectiveVm(),
                Objective = new ObjectiveVm
                {
                    RecommendedOutcomeMeasures = ["KOOS", "QuickDASH", "VAS/NPRS", "NPRS/VAS", "VAS"]
                },
                Assessment = new AssessmentWorkspaceVm(),
                Plan = new PlanVm()
            }
        });

        Assert.True(result.Success);
        Assert.NotNull(requestBody);

        using var document = JsonDocument.Parse(requestBody!);
        var measures = document.RootElement.GetProperty("payload")
            .GetProperty("objective")
            .GetProperty("recommendedOutcomeMeasures")
            .EnumerateArray()
            .Select(element => element.GetString() ?? string.Empty)
            .ToArray();

        Assert.Equal(["NPRS", "QuickDASH"], measures);
        Assert.DoesNotContain(measures, value => string.Equals(value, "KOOS", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(measures, value => string.Equals(value, "DASH", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(measures, value => string.Equals(value, "VAS", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(measures, value => string.Equals(value, "VAS/NPRS", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(measures, value => string.Equals(value, "NPRS/VAS", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SaveDraftAsync_DischargeNote_UsesV2WorkspaceEndpoint()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var calledV2Endpoint = false;

        var handler = new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v2/notes/workspace/")
            {
                calledV2Endpoint = true;

                return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new NoteWorkspaceV2SaveResponse
                {
                    Workspace = new NoteWorkspaceV2LoadResponse
                    {
                        NoteId = noteId,
                        PatientId = patientId,
                        DateOfService = new DateTime(2026, 4, 6, 0, 0, 0, DateTimeKind.Utc),
                        NoteType = NoteType.Discharge,
                        Payload = new NoteWorkspaceV2Payload
                        {
                            NoteType = NoteType.Discharge
                        }
                    }
                }, JsonOptions));
            }

            throw new InvalidOperationException($"Unexpected request to {request.RequestUri}");
        });

        var service = CreateService(handler);

        var result = await service.SaveDraftAsync(new NoteWorkspaceDraft
        {
            PatientId = patientId,
            WorkspaceNoteType = "Discharge Note",
            DateOfService = new DateTime(2026, 4, 6, 0, 0, 0, DateTimeKind.Utc),
            Payload = new NoteWorkspacePayload
            {
                WorkspaceNoteType = "Discharge Note",
                Subjective = new SubjectiveVm(),
                Objective = new ObjectiveVm(),
                Assessment = new AssessmentWorkspaceVm(),
                Plan = new PlanVm
                {
                    TreatmentFrequency = "1x/week",
                    TreatmentDuration = "2 weeks"
                }
            }
        });

        Assert.True(result.Success);
        Assert.True(calledV2Endpoint);
    }

    [Fact]
    public async Task SaveDraftAsync_DryNeedlingNote_UsesV2WorkspaceEndpoint()
    {
        var patientId = Guid.NewGuid();
        string? requestBody = null;

        var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/v2/notes/workspace/", request.RequestUri!.AbsolutePath);
            requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);

            return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new NoteWorkspaceV2SaveResponse
            {
                Workspace = new NoteWorkspaceV2LoadResponse
                {
                    NoteId = Guid.NewGuid(),
                    PatientId = patientId,
                    DateOfService = new DateTime(2026, 4, 14, 0, 0, 0, DateTimeKind.Utc),
                    NoteType = NoteType.Daily,
                    Payload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Daily,
                        DryNeedling = new WorkspaceDryNeedlingV2
                        {
                            DateOfTreatment = new DateTime(2026, 4, 14, 0, 0, 0, DateTimeKind.Utc),
                            Location = "Gluteal region",
                            NeedlingType = "Deep dry needling"
                        }
                    }
                }
            }, JsonOptions));
        });

        var service = CreateService(handler);

        var result = await service.SaveDraftAsync(new NoteWorkspaceDraft
        {
            PatientId = patientId,
            WorkspaceNoteType = "Dry Needling Note",
            DateOfService = new DateTime(2026, 4, 14, 0, 0, 0, DateTimeKind.Utc),
            Payload = new NoteWorkspacePayload
            {
                WorkspaceNoteType = "Dry Needling Note",
                DryNeedling = new DryNeedlingVm
                {
                    DateOfTreatment = new DateTime(2026, 4, 14, 0, 0, 0, DateTimeKind.Utc),
                    Location = "Gluteal region",
                    NeedlingType = "Deep dry needling",
                    PainBefore = 7,
                    PainAfter = 3,
                    ResponseDescription = "Improved tolerance",
                    AdditionalNotes = "No adverse response"
                }
            }
        });

        Assert.True(result.Success);
        Assert.NotNull(requestBody);

        using var document = JsonDocument.Parse(requestBody!);
        Assert.Equal((int)NoteType.Daily, document.RootElement.GetProperty("noteType").GetInt32());
        var dryNeedling = document.RootElement.GetProperty("payload").GetProperty("dryNeedling");
        Assert.Equal("Gluteal region", dryNeedling.GetProperty("location").GetString());
        Assert.Equal("Deep dry needling", dryNeedling.GetProperty("needlingType").GetString());
        Assert.Equal(7, dryNeedling.GetProperty("painBefore").GetInt32());
        Assert.Equal(3, dryNeedling.GetProperty("painAfter").GetInt32());
    }

    [Fact]
    public async Task LoadAsync_PreservesStructuredPayloadOnSubsequentSave()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        string? saveRequestBody = null;
        var calledLegacyNotesEndpoint = false;

        var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == $"/api/v2/notes/workspace/{patientId}/{noteId}")
            {
                return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new NoteWorkspaceV2LoadResponse
                {
                    NoteId = noteId,
                    PatientId = patientId,
                    DateOfService = new DateTime(2026, 4, 6, 0, 0, 0, DateTimeKind.Utc),
                    NoteType = NoteType.ProgressNote,
                    Payload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.ProgressNote,
                        SeedContext = new WorkspaceSeedContextV2
                        {
                            Kind = WorkspaceSeedKind.SignedCarryForward,
                            SourceNoteId = Guid.NewGuid(),
                            SourceNoteType = NoteType.Evaluation,
                            SourceReferenceDateUtc = new DateTime(2026, 4, 1)
                        },
                        Subjective = new WorkspaceSubjectiveV2
                        {
                            TakingMedications = true,
                            AssistiveDevice = new AssistiveDeviceDetailsV2
                            {
                                UsesAssistiveDevice = true,
                                Devices = ["cane"]
                            },
                            LivingSituation = ["lives-alone"],
                            OtherLivingSituation = "single-story-main-floor-bed-bath; Basement laundry",
                            Comorbidities = ["hypertension"],
                            FunctionalLimitations =
                            [
                                new FunctionalLimitationEntryV2
                                {
                                    Id = "lim-1",
                                    BodyPart = BodyPart.Knee,
                                    Category = "Mobility",
                                    Description = "Difficulty squatting",
                                    IsSourceBacked = true,
                                    Notes = "Worse on stairs"
                                }
                            ],
                            Medications =
                            [
                                new MedicationEntryV2
                                {
                                    Name = "zestril-lisinopril",
                                    Dosage = "10 mg",
                                    Frequency = "daily"
                                }
                            ]
                        },
                        Objective = new WorkspaceObjectiveV2
                        {
                            PrimaryBodyPart = BodyPart.Knee,
                            Metrics =
                            [
                                new ObjectiveMetricInputV2
                                {
                                    Name = "ROM",
                                    BodyPart = BodyPart.Knee,
                                    MetricType = MetricType.ROM,
                                    Value = "110",
                                    NormValue = "135"
                                }
                            ],
                            SpecialTests =
                            [
                                new SpecialTestResultV2
                                {
                                    Name = "McMurray",
                                    Result = "Positive"
                                }
                            ],
                            PalpationObservation = new PalpationObservationV2
                            {
                                TenderMuscles = ["Quadriceps"]
                            }
                        },
                        Assessment = new WorkspaceAssessmentV2
                        {
                            MotivationLevel = "Motivated — willing to participate with occasional prompting",
                            MotivatingFactors = ["Reduce pain", "Maintain independence"],
                            PatientPersonalGoals = "Walk without guarding",
                            MotivationNotes = "Patient is engaged in the session.",
                            SupportSystemLevel = "Moderate — some support available",
                            SupportSystemDetails = "Spouse available after work.",
                            SupportAdditionalNotes = "Needs transportation backup for late visits."
                        },
                        Plan = new WorkspacePlanV2
                        {
                            TreatmentFocuses = ["Mobility"],
                            GeneralInterventions =
                            [
                                new GeneralInterventionEntryV2
                                {
                                    Name = "Manual therapy",
                                    Category = "Manual",
                                    IsSourceBacked = true,
                                    CptCode = "97110",
                                    CptDescription = "Therapeutic exercise",
                                    TimeMinutes = 30
                                }
                            ],
                            SelectedCptCodes =
                            [
                                new PlannedCptCodeV2
                                {
                                    Code = "97110",
                                    Description = "Therapeutic exercise",
                                    Units = 2,
                                    Minutes = 30,
                                    Modifiers = ["GP"],
                                    ModifierOptions = ["GP", "KX", "CQ"],
                                    SuggestedModifiers = ["GP"],
                                    ModifierSource = "Commonly used CPT codes and modifiers.md"
                                }
                            ]
                        }
                    }
                }, JsonOptions));
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/v2/notes/workspace/")
            {
                saveRequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);

                return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new NoteWorkspaceV2SaveResponse
                {
                    Workspace = new NoteWorkspaceV2LoadResponse
                    {
                        NoteId = noteId,
                        PatientId = patientId,
                        DateOfService = new DateTime(2026, 4, 6, 0, 0, 0, DateTimeKind.Utc),
                        NoteType = NoteType.ProgressNote,
                        Payload = new NoteWorkspaceV2Payload
                        {
                            NoteType = NoteType.ProgressNote
                        }
                    }
                }, JsonOptions));
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == $"/api/v1/patients/{patientId}/notes")
            {
                calledLegacyNotesEndpoint = true;
            }

            throw new InvalidOperationException($"Unexpected request to {request.RequestUri}");
        });

        var service = CreateService(handler);
        var loaded = await service.LoadAsync(patientId, noteId);

        Assert.True(loaded.Success);
        Assert.NotNull(loaded.Payload.StructuredPayload);
        Assert.True(loaded.Payload.Subjective.TakingMedications);
        Assert.True(loaded.Payload.Subjective.UsesAssistiveDevice);
        Assert.Contains("Cane", loaded.Payload.Subjective.SelectedAssistiveDeviceLabels);
        Assert.Contains("Lives alone", loaded.Payload.Subjective.LivingSituation);
        Assert.Contains("Single-Story Home: Bedroom and bathroom on main floor", loaded.Payload.Subjective.SelectedHouseLayoutLabels);
        Assert.Equal("Basement laundry", loaded.Payload.Subjective.OtherLivingSituation);
        Assert.Contains("Hypertension (High Blood Pressure)", loaded.Payload.Subjective.Comorbidities);
        Assert.Contains("Zestril / Lisinopril", loaded.Payload.Subjective.SelectedMedicationLabels);
        Assert.Single(loaded.Payload.Subjective.StructuredFunctionalLimitations);
        Assert.Equal(BodyPart.Knee.ToString(), loaded.Payload.Subjective.StructuredFunctionalLimitations[0].BodyPart);
        Assert.Single(loaded.Payload.Objective.SpecialTests);
        Assert.Single(loaded.Payload.Plan.GeneralInterventions);
        Assert.Equal("Motivated — willing to participate with occasional prompting", loaded.Payload.Assessment.MotivationLevel);
        Assert.Contains("Reduce pain", loaded.Payload.Assessment.MotivatingFactors);
        Assert.Equal("Needs transportation backup for late visits.", loaded.Payload.Assessment.SupportAdditionalNotes);

        loaded.Payload.Subjective.StructuredFunctionalLimitations[0].Notes = "Needs railing on stairs";
        loaded.Payload.Subjective.OtherAssistiveDevice = "Custom hand rail";
        loaded.Payload.Subjective.SelectedMedicationLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Zestril / Lisinopril"
        };
        loaded.Payload.Subjective.MedicationDetails = "Fish oil";
        loaded.Payload.Objective.SelectedBodyPart = BodyPart.Knee.ToString();
        loaded.Payload.Objective.Metrics[0].Value = "115";
        loaded.Payload.Objective.SpecialTests[0].Notes = "Medial joint line pain";
        loaded.Payload.Plan.GeneralInterventions[0].Notes = "Mobilization grade III";
        loaded.Payload.Assessment.AssessmentNarrative = "Improving steadily";
        loaded.Payload.Assessment.MotivationLevel = "Highly motivated — eager to participate and comply";
        loaded.Payload.Assessment.MotivatingFactors = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Reduce pain",
            "Return to work"
        };
        loaded.Payload.Assessment.SupportAdditionalNotes = "Family will help with transportation.";
        loaded.Payload.Plan.TreatmentFrequency = "2x/week";
        loaded.Payload.Plan.TreatmentDuration = "6 weeks";

        var saved = await service.SaveDraftAsync(new NoteWorkspaceDraft
        {
            NoteId = noteId,
            PatientId = patientId,
            WorkspaceNoteType = "Progress Note",
            DateOfService = new DateTime(2026, 4, 6, 0, 0, 0, DateTimeKind.Utc),
            IsExistingNote = true,
            Payload = loaded.Payload
        });

        Assert.True(saved.Success);
        Assert.NotNull(saveRequestBody);
        Assert.False(calledLegacyNotesEndpoint);

        using var document = JsonDocument.Parse(saveRequestBody!);
        var payload = document.RootElement.GetProperty("payload");
        var objective = payload.GetProperty("objective");
        var specialTests = objective.GetProperty("specialTests");
        var metrics = objective.GetProperty("metrics");
        var subjective = payload.GetProperty("subjective");

        Assert.Equal((int)WorkspaceSeedKind.SignedCarryForward, payload.GetProperty("seedContext").GetProperty("kind").GetInt32());
        Assert.Equal("Mobility", payload.GetProperty("plan").GetProperty("treatmentFocuses")[0].GetString());
        Assert.Equal("10 mg", subjective.GetProperty("medications")[0].GetProperty("dosage").GetString());
        Assert.Equal("Mobility", subjective.GetProperty("functionalLimitations")[0].GetProperty("category").GetString());
        Assert.Equal("Needs railing on stairs", subjective.GetProperty("functionalLimitations")[0].GetProperty("notes").GetString());
        Assert.Equal("Cane", subjective.GetProperty("assistiveDevice").GetProperty("devices")[0].GetString());
        Assert.Equal("Custom hand rail", subjective.GetProperty("assistiveDevice").GetProperty("otherDevice").GetString());
        Assert.Equal("Hypertension (High Blood Pressure)", subjective.GetProperty("comorbidities")[0].GetString());
        Assert.Equal(
            "Single-Story Home: Bedroom and bathroom on main floor; Basement laundry",
            subjective.GetProperty("otherLivingSituation").GetString());
        Assert.Contains(subjective.GetProperty("medications").EnumerateArray(), element =>
            string.Equals(element.GetProperty("name").GetString(), "Fish oil", StringComparison.Ordinal));
        Assert.True(specialTests.GetArrayLength() > 0, $"Expected objective.specialTests to contain at least one entry. Payload: {saveRequestBody}");
        Assert.True(metrics.GetArrayLength() > 0, $"Expected objective.metrics to contain at least one entry. Payload: {saveRequestBody}");
        Assert.Equal("McMurray", specialTests[0].GetProperty("name").GetString());
        Assert.Equal("Medial joint line pain", specialTests[0].GetProperty("notes").GetString());
        Assert.Equal((int)MetricType.ROM, metrics[0].GetProperty("metricType").GetInt32());
        Assert.Equal("115", metrics[0].GetProperty("value").GetString());
        Assert.Equal("Highly motivated — eager to participate and comply", payload.GetProperty("assessment").GetProperty("motivationLevel").GetString());
        var motivatingFactors = payload.GetProperty("assessment").GetProperty("motivatingFactors")
            .EnumerateArray()
            .Select(element => element.GetString())
            .ToArray();
        Assert.Contains("Reduce pain", motivatingFactors);
        Assert.Contains("Return to work", motivatingFactors);
        Assert.Equal("Family will help with transportation.", payload.GetProperty("assessment").GetProperty("supportAdditionalNotes").GetString());
        Assert.Equal("Manual therapy", payload.GetProperty("plan").GetProperty("generalInterventions")[0].GetProperty("name").GetString());
        Assert.Equal("Mobilization grade III", payload.GetProperty("plan").GetProperty("generalInterventions")[0].GetProperty("notes").GetString());
        Assert.Equal("GP", payload.GetProperty("plan").GetProperty("selectedCptCodes")[0].GetProperty("modifiers")[0].GetString());
        Assert.Equal("docs/clinicrefdata/Commonly used CPT codes and modifiers.md", payload.GetProperty("plan").GetProperty("selectedCptCodes")[0].GetProperty("modifierSource").GetString());
    }

    [Fact]
    public async Task LoadAsync_DryNeedlingNote_UsesV2WorkspacePayload()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();

        var handler = new StubHttpMessageHandler((request, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == $"/api/v2/notes/workspace/{patientId}/{noteId}")
            {
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new NoteWorkspaceV2LoadResponse
                {
                    NoteId = noteId,
                    PatientId = patientId,
                    DateOfService = new DateTime(2026, 4, 9, 0, 0, 0, DateTimeKind.Utc),
                    NoteType = NoteType.Daily,
                    Payload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Daily,
                        DryNeedling = new WorkspaceDryNeedlingV2
                        {
                            DateOfTreatment = new DateTime(2026, 4, 9, 0, 0, 0, DateTimeKind.Utc),
                            Location = "Gluteal region",
                            NeedlingType = "Deep dry needling",
                            PainBefore = 6,
                            PainAfter = 3,
                            ResponseDescription = "Improved mobility",
                            AdditionalNotes = "Tolerated well"
                        }
                    }
                }, JsonOptions)));
            }

            throw new InvalidOperationException($"Unexpected request to {request.RequestUri}");
        });

        var service = CreateService(handler);
        var loaded = await service.LoadAsync(patientId, noteId);

        Assert.True(loaded.Success);
        Assert.Equal("Dry Needling Note", loaded.Payload.WorkspaceNoteType);
        Assert.NotNull(loaded.Payload.StructuredPayload);
        Assert.Equal("Gluteal region", loaded.Payload.DryNeedling.Location);
        Assert.Equal("Deep dry needling", loaded.Payload.DryNeedling.NeedlingType);
    }

    [Fact]
    public async Task LoadAsync_ReEvaluation_PreservesFlag()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();

        var handler = new StubHttpMessageHandler(request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == $"/api/v2/notes/workspace/{patientId}/{noteId}")
            {
                return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new NoteWorkspaceV2LoadResponse
                {
                    NoteId = noteId,
                    PatientId = patientId,
                    DateOfService = new DateTime(2026, 4, 11, 0, 0, 0, DateTimeKind.Utc),
                    NoteType = NoteType.Evaluation,
                    IsReEvaluation = true,
                    HasEncounterIntake = true,
                    Payload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Evaluation
                    }
                }, JsonOptions));
            }

            throw new InvalidOperationException($"Unexpected request to {request.RequestUri}");
        });

        var service = CreateService(handler);
        var loaded = await service.LoadAsync(patientId, noteId);

        Assert.True(loaded.Success);
        Assert.True(loaded.IsReEvaluation);
        Assert.True(loaded.HasEncounterIntake);
    }

    [Fact]
    public async Task LoadAsync_StandardDailyNote_DoesNotUseLegacyCompatibilityPath()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var calledLegacyNotesEndpoint = false;

        var handler = new StubHttpMessageHandler((request, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == $"/api/v2/notes/workspace/{patientId}/{noteId}")
            {
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new NoteWorkspaceV2LoadResponse
                {
                    NoteId = noteId,
                    PatientId = patientId,
                    DateOfService = new DateTime(2026, 4, 9, 0, 0, 0, DateTimeKind.Utc),
                    NoteType = NoteType.Daily,
                    Payload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Daily,
                        Subjective = new WorkspaceSubjectiveV2
                        {
                            CurrentPainScore = 3
                        }
                    }
                }, JsonOptions)));
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == $"/api/v1/patients/{patientId}/notes")
            {
                calledLegacyNotesEndpoint = true;
            }

            throw new InvalidOperationException($"Unexpected request to {request.RequestUri}");
        });

        var service = CreateService(handler);
        var loaded = await service.LoadAsync(patientId, noteId);

        Assert.True(loaded.Success);
        Assert.False(calledLegacyNotesEndpoint);
        Assert.Equal("Daily Treatment Note", loaded.Payload.WorkspaceNoteType);
        Assert.NotNull(loaded.Payload.StructuredPayload);
        Assert.Equal(3, loaded.Payload.Subjective.CurrentPainScore);
    }

    [Fact]
    public async Task SaveDraftAsync_PreservesExplicitMedicationDecisionWithoutMedicationEntries()
    {
        var patientId = Guid.NewGuid();
        string? saveRequestBody = null;

        var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/v2/notes/workspace/")
            {
                saveRequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new NoteWorkspaceV2SaveResponse
                {
                    Workspace = new NoteWorkspaceV2LoadResponse
                    {
                        NoteId = Guid.NewGuid(),
                        PatientId = patientId,
                        DateOfService = new DateTime(2026, 4, 7, 0, 0, 0, DateTimeKind.Utc),
                        NoteType = NoteType.Evaluation,
                        Payload = new NoteWorkspaceV2Payload
                        {
                            NoteType = NoteType.Evaluation
                        }
                    }
                }, JsonOptions));
            }

            throw new InvalidOperationException($"Unexpected request to {request.RequestUri}");
        });

        var service = CreateService(handler);

        var result = await service.SaveDraftAsync(new NoteWorkspaceDraft
        {
            PatientId = patientId,
            WorkspaceNoteType = "Evaluation Note",
            DateOfService = new DateTime(2026, 4, 7, 0, 0, 0, DateTimeKind.Utc),
            Payload = new NoteWorkspacePayload
            {
                WorkspaceNoteType = "Evaluation Note",
                Subjective = new SubjectiveVm
                {
                    TakingMedications = false,
                    MedicationDetails = null
                },
                Objective = new ObjectiveVm(),
                Assessment = new AssessmentWorkspaceVm(),
                Plan = new PlanVm()
            }
        });

        Assert.True(result.Success);
        Assert.NotNull(saveRequestBody);

        using var document = JsonDocument.Parse(saveRequestBody!);
        var subjective = document.RootElement.GetProperty("payload").GetProperty("subjective");
        Assert.False(subjective.GetProperty("takingMedications").GetBoolean());
        Assert.Equal(0, subjective.GetProperty("medications").GetArrayLength());
    }

    [Fact]
    public async Task SaveDraftAsync_UsesStructuredExerciseAndInterventionCollectionsOnly()
    {
        var patientId = Guid.NewGuid();
        string? saveRequestBody = null;

        var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/v2/notes/workspace/")
            {
                saveRequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new NoteWorkspaceV2SaveResponse
                {
                    Workspace = new NoteWorkspaceV2LoadResponse
                    {
                        NoteId = Guid.NewGuid(),
                        PatientId = patientId,
                        DateOfService = new DateTime(2026, 4, 8, 0, 0, 0, DateTimeKind.Utc),
                        NoteType = NoteType.ProgressNote,
                        Payload = new NoteWorkspaceV2Payload
                        {
                            NoteType = NoteType.ProgressNote
                        }
                    }
                }, JsonOptions));
            }

            throw new InvalidOperationException($"Unexpected request to {request.RequestUri}");
        });

        var service = CreateService(handler);

        var result = await service.SaveDraftAsync(new NoteWorkspaceDraft
        {
            PatientId = patientId,
            WorkspaceNoteType = "Progress Note",
            DateOfService = new DateTime(2026, 4, 8, 0, 0, 0, DateTimeKind.Utc),
            Payload = new NoteWorkspacePayload
            {
                WorkspaceNoteType = "Progress Note",
                StructuredPayload = new NoteWorkspaceV2Payload
                {
                    NoteType = NoteType.ProgressNote
                },
                Subjective = new SubjectiveVm(),
                Objective = new ObjectiveVm
                {
                    ExerciseRows =
                    [
                        new ExerciseRowEntry
                        {
                            SuggestedExercise = "Heel slides",
                            ActualExercisePerformed = "Heel slides",
                            CptCode = "97110",
                            CptDescription = "Therapeutic exercise",
                            TimeMinutes = 12,
                            AssistanceLevel = "Standby assist",
                            Cueing = "Verbal cueing",
                            IncludeInHomeExerciseProgram = true
                        }
                    ]
                },
                Assessment = new AssessmentWorkspaceVm(),
                Plan = new PlanVm
                {
                    GeneralInterventions =
                    [
                        new GeneralInterventionEntry
                        {
                            Name = "Manual therapy",
                            Category = "Manual",
                            CptCode = "97140",
                            CptDescription = "Manual therapy",
                            TimeMinutes = 10,
                            AssistanceLevel = "Contact guard assist",
                            Cueing = "Tactile cueing",
                            Response = "Improved mobility",
                            IncludeInHomeExerciseProgram = true
                        }
                    ]
                }
            }
        });

        Assert.True(result.Success);
        Assert.NotNull(saveRequestBody);

        using var document = JsonDocument.Parse(saveRequestBody!);
        var payload = document.RootElement.GetProperty("payload");
        var exerciseRows = payload.GetProperty("objective").GetProperty("exerciseRows");
        var interventions = payload.GetProperty("plan").GetProperty("generalInterventions");

        Assert.Single(exerciseRows.EnumerateArray());
        Assert.Equal("Heel slides", exerciseRows[0].GetProperty("actualExercisePerformed").GetString());
        Assert.Equal("97110", exerciseRows[0].GetProperty("cptCode").GetString());
        Assert.Equal("Therapeutic exercise", exerciseRows[0].GetProperty("cptDescription").GetString());
        Assert.Equal(12, exerciseRows[0].GetProperty("timeMinutes").GetInt32());
        Assert.Equal("Standby assist", exerciseRows[0].GetProperty("assistanceLevel").GetString());
        Assert.Equal("Verbal cueing", exerciseRows[0].GetProperty("cueing").GetString());
        Assert.True(exerciseRows[0].GetProperty("includeInHomeExerciseProgram").GetBoolean());
        Assert.Single(interventions.EnumerateArray());
        Assert.Equal("Manual therapy", interventions[0].GetProperty("name").GetString());
        Assert.Equal("97140", interventions[0].GetProperty("cptCode").GetString());
        Assert.Equal("Manual therapy", interventions[0].GetProperty("cptDescription").GetString());
        Assert.Equal(10, interventions[0].GetProperty("timeMinutes").GetInt32());
        Assert.Equal("Contact guard assist", interventions[0].GetProperty("assistanceLevel").GetString());
        Assert.Equal("Tactile cueing", interventions[0].GetProperty("cueing").GetString());
        Assert.Equal("Improved mobility", interventions[0].GetProperty("response").GetString());
        Assert.True(interventions[0].GetProperty("includeInHomeExerciseProgram").GetBoolean());
    }

    [Fact]
    public async Task SaveDraftAsync_ComplianceFailure_ReturnsStructuredValidationPayload()
    {
        var handler = new StubHttpMessageHandler(_ =>
        {
            var response = new NoteWorkspaceV2SaveResponse
            {
                IsValid = false,
                Errors = ["Progress Note required"],
                Warnings = ["Minutes fall below standard 8-minute threshold"],
                RequiresOverride = true,
                RuleType = ComplianceRuleType.EightMinuteRule,
                IsOverridable = true,
                OverrideRequirements =
                [
                    new OverrideRequirement
                    {
                        RuleType = ComplianceRuleType.EightMinuteRule,
                        Message = "Minutes fall below standard 8-minute threshold",
                        AttestationText = "Configured attestation text"
                    }
                ]
            };

            return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(response, JsonOptions),
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var service = CreateService(handler);

        var result = await service.SaveDraftAsync(new NoteWorkspaceDraft
        {
            PatientId = Guid.NewGuid(),
            WorkspaceNoteType = "Progress Note",
            DateOfService = new DateTime(2026, 3, 30, 0, 0, 0, DateTimeKind.Utc),
            Payload = new NoteWorkspacePayload
            {
                WorkspaceNoteType = "Progress Note",
                Subjective = new SubjectiveVm
                {
                    CurrentLevelOfFunction = "Independent with basic ADLs; requires rest breaks for prolonged ambulation."
                },
                Objective = new ObjectiveVm(),
                Assessment = new AssessmentWorkspaceVm(),
                Plan = new PlanVm()
            }
        });

        Assert.False(result.Success);
        Assert.Equal("Progress Note required", result.ErrorMessage);
        Assert.Collection(result.Errors, error => Assert.Equal("Progress Note required", error));
        Assert.Collection(result.Warnings, warning => Assert.Equal("Minutes fall below standard 8-minute threshold", warning));
        Assert.True(result.RequiresOverride);
        Assert.Equal(ComplianceRuleType.EightMinuteRule, result.RuleType);
        Assert.True(result.IsOverridable);
        Assert.Equal("Configured attestation text", Assert.Single(result.OverrideRequirements).AttestationText);
    }

    [Fact]
    public async Task SaveDraftAsync_WithOverrideSubmission_SendsOverridePayload()
    {
        var patientId = Guid.NewGuid();
        string? requestBody = null;

        var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new NoteWorkspaceV2SaveResponse
            {
                Workspace = new NoteWorkspaceV2LoadResponse
                {
                    NoteId = Guid.NewGuid(),
                    PatientId = patientId,
                    DateOfService = new DateTime(2026, 4, 6, 0, 0, 0, DateTimeKind.Utc),
                    NoteType = NoteType.Evaluation,
                    Payload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Evaluation
                    }
                }
            }, JsonOptions));
        });

        var service = CreateService(handler);

        var result = await service.SaveDraftAsync(new NoteWorkspaceDraft
        {
            PatientId = patientId,
            WorkspaceNoteType = "Evaluation Note",
            DateOfService = new DateTime(2026, 4, 6, 0, 0, 0, DateTimeKind.Utc),
            Override = new OverrideSubmission
            {
                RuleType = ComplianceRuleType.EightMinuteRule,
                Reason = "Clinical judgment supports an override for this billing scenario."
            },
            Payload = new NoteWorkspacePayload
            {
                WorkspaceNoteType = "Evaluation Note",
                Subjective = new SubjectiveVm(),
                Objective = new ObjectiveVm(),
                Assessment = new AssessmentWorkspaceVm(),
                Plan = new PlanVm()
            }
        });

        Assert.True(result.Success);
        Assert.NotNull(requestBody);

        using var document = JsonDocument.Parse(requestBody!);
        var overrideElement = document.RootElement.GetProperty("override");
        Assert.Equal("EightMinuteRule", overrideElement.GetProperty("ruleType").GetString());
        Assert.Equal("Clinical judgment supports an override for this billing scenario.", overrideElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task GetBodyRegionCatalogAsync_UsesV2CatalogEndpoint()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/v2/notes/workspace/catalogs/body-regions/Knee", request.RequestUri!.AbsolutePath);

            return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new BodyRegionCatalog
            {
                BodyPart = BodyPart.Knee,
                FunctionalLimitationCategories =
                [
                    new CatalogCategory
                    {
                        Name = "Mobility",
                        Items = ["Difficulty squatting"]
                    }
                ]
            }, JsonOptions));
        });

        var service = CreateService(handler);
        var catalog = await service.GetBodyRegionCatalogAsync(BodyPart.Knee);

        Assert.Equal(BodyPart.Knee, catalog.BodyPart);
        Assert.Equal("Mobility", Assert.Single(catalog.FunctionalLimitationCategories).Name);
    }

    [Fact]
    public async Task GetInterventionLibraryCatalogAsync_UsesV2EndpointAndCachesSuccessfulResponse()
    {
        var requestCount = 0;
        var handler = new StubHttpMessageHandler(request =>
        {
            requestCount++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/v2/notes/workspace/catalogs/interventions", request.RequestUri!.AbsolutePath);
            return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new InterventionLibraryCatalog
            {
                Version = "test-v1",
                Provenance = new ReferenceDataProvenance
                {
                    DocumentPath = "tests/fixtures/interventions.json",
                    Version = "test-v1"
                },
                Items =
                [
                    new InterventionLibraryItem
                    {
                        Id = "exercise-test",
                        Kind = InterventionKind.Exercise,
                        Name = "Test exercise",
                        Category = "Strengthening",
                        Region = InterventionRegion.Shoulder
                    }
                ]
            }, JsonOptions));
        });

        var service = CreateService(handler);
        var first = await service.GetInterventionLibraryCatalogAsync();
        var second = await service.GetInterventionLibraryCatalogAsync();

        Assert.Same(first, second);
        Assert.Equal(1, requestCount);
    }

    [Fact]
    public async Task GetBodyRegionCatalogAsync_PreservesAvailabilityAndProvenanceFields()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/v2/notes/workspace/catalogs/body-regions/Shoulder", request.RequestUri!.AbsolutePath);

            return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new BodyRegionCatalog
            {
                BodyPart = BodyPart.Shoulder,
                FunctionalLimitations = CatalogAvailability.Available(
                    "Upper-extremity functional limitations now come from this workspace catalog asset; the archived clinic worksheet is historical reference only.",
                    new ReferenceDataProvenance
                    {
                        DocumentPath = "src/PTDoc.Application/Data/WorkspaceReferenceCatalog.json",
                        Version = "2026-04-23",
                        Notes = "Branch 5 runtime-canonical upper-extremity functional limitations; archived clinic worksheet retained for historical reference only."
                    }),
                GoalTemplates = CatalogAvailability.Missing(
                    "No validated upper-extremity goal source loaded; goal templates remain unavailable until a validated source exists."),
                FunctionalLimitationCategories =
                [
                    new CatalogCategory
                    {
                        Name = "ADLs",
                        Items = ["Unable to brush teeth or hair with affected arm"]
                    }
                ]
            }, JsonOptions));
        });

        var service = CreateService(handler);
        var catalog = await service.GetBodyRegionCatalogAsync(BodyPart.Shoulder);

        Assert.Equal(BodyPart.Shoulder, catalog.BodyPart);
        Assert.True(catalog.FunctionalLimitations.IsAvailable);
        Assert.Equal(
            "Upper-extremity functional limitations now come from this workspace catalog asset; the archived clinic worksheet is historical reference only.",
            catalog.FunctionalLimitations.Notes);
        Assert.Equal("src/PTDoc.Application/Data/WorkspaceReferenceCatalog.json", catalog.FunctionalLimitations.Provenance?.DocumentPath);
        Assert.False(catalog.GoalTemplates.IsAvailable);
        Assert.Null(catalog.GoalTemplates.Provenance);
        Assert.Equal("ADLs", Assert.Single(catalog.FunctionalLimitationCategories).Name);
    }

    [Fact]
    public async Task SearchCptAsync_UsesV2LookupEndpoint()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/v2/notes/workspace/lookup/cpt", request.RequestUri!.AbsolutePath);
            Assert.Equal("?q=97110&take=10", request.RequestUri!.Query);

            return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new[]
            {
                new CodeLookupEntry
                {
                    Code = "97110",
                    Description = "Therapeutic exercise",
                    Source = "Commonly used CPT codes and modifiers.md",
                    Provenance = new ReferenceDataProvenance
                    {
                        DocumentPath = "Commonly used CPT codes and modifiers.md",
                        Version = "2026-04-23"
                    },
                    ModifierOptions = ["GP", "KX", "CQ"],
                    SuggestedModifiers = ["GP"],
                    ModifierSource = "Commonly used CPT codes and modifiers.md"
                }
            }, JsonOptions));
        });

        var service = CreateService(handler);
        var results = await service.SearchCptAsync("97110", 10);

        var entry = Assert.Single(results);
        Assert.Equal("97110", entry.Code);
        Assert.Equal("Therapeutic exercise", entry.Description);
        Assert.Equal("docs/clinicrefdata/Commonly used CPT codes and modifiers.md", entry.Source);
        Assert.Equal("docs/clinicrefdata/Commonly used CPT codes and modifiers.md", entry.Provenance?.DocumentPath);
        Assert.Equal(["CQ", "GP", "KX"], entry.ModifierOptions.OrderBy(value => value).ToArray());
        Assert.Equal(["GP"], entry.SuggestedModifiers);
        Assert.Equal("docs/clinicrefdata/Commonly used CPT codes and modifiers.md", entry.ModifierSource);
    }

    [Fact]
    public async Task SearchCptAsync_NormalizesArchivedLegacyClinicReferencePaths()
    {
        var handler = new StubHttpMessageHandler(_ =>
        {
            return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new[]
            {
                new CodeLookupEntry
                {
                    Code = "97110",
                    Description = "Therapeutic exercise",
                    Source = "Docs/ClinicRefData/EXERCISE TABLE.MD",
                    Provenance = new ReferenceDataProvenance
                    {
                        DocumentPath = "Docs/ClinicRefData/LIMITATIONS BY BODY PART.MD",
                        Version = "2026-04-23"
                    },
                    ModifierSource = "Docs/ClinicRefData/Archive/LIMITATIONS BY BODY PART.MD"
                }
            }, JsonOptions));
        });

        var service = CreateService(handler);
        var entry = Assert.Single(await service.SearchCptAsync("97110", 10));

        Assert.Equal("docs/clinicrefdata/archive/Exercise Table.md", entry.Source);
        Assert.Equal("docs/clinicrefdata/archive/limitations by body part.md", entry.Provenance?.DocumentPath);
        Assert.Equal("docs/clinicrefdata/archive/limitations by body part.md", entry.ModifierSource);
    }

    [Fact]
    public async Task SearchIcd10Async_NormalizesLookupProvenance()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/v2/notes/workspace/lookup/icd10", request.RequestUri!.AbsolutePath);
            Assert.Equal("?q=pelvic&take=8", request.RequestUri!.Query);

            return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new[]
            {
                new CodeLookupEntry
                {
                    Code = "R10.2",
                    Description = "Pelvic and perineal pain",
                    Source = "ICD-10 codes.md",
                    Provenance = new ReferenceDataProvenance
                    {
                        DocumentPath = "ICD-10 codes.md",
                        Version = "2026-04-23"
                    }
                }
            }, JsonOptions));
        });

        var service = CreateService(handler);
        var results = await service.SearchIcd10Async("pelvic", 8);

        var entry = Assert.Single(results);
        Assert.Equal("R10.2", entry.Code);
        Assert.Equal("docs/clinicrefdata/ICD-10 codes.md", entry.Source);
        Assert.Equal("docs/clinicrefdata/ICD-10 codes.md", entry.Provenance?.DocumentPath);
    }

    [Fact]
    public async Task GetEvaluationSeedAsync_MapsRecommendedMeasuresSeparatelyFromRecordedScores()
    {
        var patientId = Guid.NewGuid();

        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"/api/v2/notes/workspace/{patientId}/evaluation-seed", request.RequestUri!.AbsolutePath);

            return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new NoteWorkspaceV2EvaluationSeedResponse
            {
                PatientId = patientId,
                SourceIntakeId = Guid.NewGuid(),
                FromLockedSubmittedIntake = true,
                Payload = new NoteWorkspaceV2Payload
                {
                    NoteType = NoteType.Evaluation,
                    SeedContext = new WorkspaceSeedContextV2
                    {
                        Kind = WorkspaceSeedKind.IntakePrefill,
                        SourceIntakeId = Guid.NewGuid(),
                        FromLockedSubmittedIntake = true,
                        SourceReferenceDateUtc = new DateTime(2026, 4, 5, 12, 0, 0, DateTimeKind.Utc)
                    },
                    Subjective = new WorkspaceSubjectiveV2
                    {
                        CurrentPainScore = 5
                    },
                    Objective = new WorkspaceObjectiveV2
                    {
                        PrimaryBodyPart = BodyPart.Knee,
                        RecommendedOutcomeMeasures = ["LEFS", "KOOS"],
                        OutcomeMeasures = []
                    }
                }
            }, JsonOptions));
        });

        var service = CreateService(handler);
        var result = await service.GetEvaluationSeedAsync(patientId);

        Assert.True(result.Success);
        Assert.True(result.HasSeed);
        Assert.True(result.FromLockedSubmittedIntake);
        Assert.NotNull(result.Payload.StructuredPayload);
        Assert.Equal(WorkspaceSeedKind.IntakePrefill, result.Payload.StructuredPayload!.SeedContext.Kind);
        Assert.Equal(5, result.Payload.Subjective.CurrentPainScore);
        Assert.Equal(BodyPart.Knee.ToString(), result.Payload.Objective.SelectedBodyPart);
        Assert.Equal(["LEFS"], result.Payload.Objective.RecommendedOutcomeMeasures);
        Assert.Empty(result.Payload.Objective.OutcomeMeasures);
    }

    [Fact]
    public async Task GetCarryForwardSeedAsync_MapsStructuredPayloadAndSourceMetadata()
    {
        var patientId = Guid.NewGuid();

        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"/api/v2/notes/workspace/{patientId}/carry-forward", request.RequestUri!.AbsolutePath);
            Assert.Equal("?noteType=ProgressNote", request.RequestUri!.Query);

            return StubHttpMessageHandler.JsonResponse(JsonSerializer.Serialize(new NoteWorkspaceV2CarryForwardResponse
            {
                PatientId = patientId,
                SourceNoteId = Guid.NewGuid(),
                SourceNoteType = NoteType.Evaluation,
                SourceNoteDateOfService = new DateTime(2026, 4, 1),
                TargetNoteType = NoteType.ProgressNote,
                Payload = new NoteWorkspaceV2Payload
                {
                    NoteType = NoteType.ProgressNote,
                    SeedContext = new WorkspaceSeedContextV2
                    {
                        Kind = WorkspaceSeedKind.SignedCarryForward,
                        SourceNoteId = Guid.NewGuid(),
                        SourceNoteType = NoteType.Evaluation,
                        SourceReferenceDateUtc = new DateTime(2026, 4, 1)
                    },
                    Subjective = new WorkspaceSubjectiveV2
                    {
                        CurrentPainScore = 4,
                        Medications = [new MedicationEntryV2 { Name = "Ibuprofen" }]
                    },
                    Objective = new WorkspaceObjectiveV2
                    {
                        PrimaryBodyPart = BodyPart.Knee,
                        RecommendedOutcomeMeasures = ["LEFS"],
                        OutcomeMeasures = []
                    },
                    Plan = new WorkspacePlanV2
                    {
                        SelectedCptCodes = []
                    }
                }
            }, JsonOptions));
        });

        var service = CreateService(handler);
        var result = await service.GetCarryForwardSeedAsync(patientId, "Progress Note");

        Assert.True(result.Success);
        Assert.True(result.HasSeed);
        Assert.Equal("Evaluation Note", result.SourceNoteType);
        Assert.Equal(new DateTime(2026, 4, 1), result.SourceNoteDateOfService);
        Assert.NotNull(result.Payload.StructuredPayload);
        Assert.Equal(WorkspaceSeedKind.SignedCarryForward, result.Payload.StructuredPayload!.SeedContext.Kind);
        Assert.Equal(4, result.Payload.Subjective.CurrentPainScore);
        Assert.Equal("Ibuprofen", result.Payload.Subjective.MedicationDetails);
        Assert.Equal(BodyPart.Knee.ToString(), result.Payload.Objective.SelectedBodyPart);
        Assert.Equal(["LEFS"], result.Payload.Objective.RecommendedOutcomeMeasures);
        Assert.Empty(result.Payload.Objective.OutcomeMeasures);
    }

    [Fact]
    public async Task AcceptAiSuggestionAsync_PostsAcceptancePayload()
    {
        var noteId = Guid.NewGuid();
        string? requestBody = null;

        var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal($"/api/v1/notes/{noteId}/accept-ai-suggestion", request.RequestUri!.AbsolutePath);
            requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return StubHttpMessageHandler.JsonResponse("""{"success":true}""");
        });

        var service = CreateService(handler);

        var result = await service.AcceptAiSuggestionAsync(noteId, "assessment", "Accepted AI text", "Assessment");

        Assert.True(result.Success);
        Assert.NotNull(requestBody);

        using var document = JsonDocument.Parse(requestBody!);
        Assert.Equal("assessment", document.RootElement.GetProperty("section").GetString());
        Assert.Equal("Accepted AI text", document.RootElement.GetProperty("generatedText").GetString());
        Assert.Equal("Assessment", document.RootElement.GetProperty("generationType").GetString());
    }

    [Fact]
    public async Task SubmitAsync_PostsConsentAndIntentPayload()
    {
        var noteId = Guid.NewGuid();
        string? requestBody = null;

        var handler = new StubHttpMessageHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal($"/api/v1/notes/{noteId}/sign", request.RequestUri!.AbsolutePath);
            requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return StubHttpMessageHandler.JsonResponse("""{"success":true,"requiresCoSign":false}""");
        });

        var service = CreateService(handler);

        var result = await service.SubmitAsync(noteId, consentAccepted: true, intentConfirmed: true);

        Assert.True(result.Success);
        Assert.False(result.RequiresCoSign);
        Assert.NotNull(requestBody);

        using var document = JsonDocument.Parse(requestBody!);
        Assert.True(document.RootElement.GetProperty("consentAccepted").GetBoolean());
        Assert.True(document.RootElement.GetProperty("intentConfirmed").GetBoolean());
    }

    [Fact]
    public async Task EncounterSeed_ConflictingActivityHistoryDoesNotOfferAReplacement()
    {
        var service = CreateService(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent("""{"error":"Reload the latest draft. No answers were replaced."}""")
        }));
        var result = await service.GetEncounterEvaluationSeedAsync(Guid.NewGuid(), Guid.NewGuid());
        Assert.False(result.Success);
        Assert.False(result.HasSeed);
        Assert.Contains("No answers were replaced", result.ErrorMessage);
    }

    [Fact]
    public async Task ExportPdfAsync_ReturnsPdfBytesAndHeaders()
    {
        var noteId = Guid.NewGuid();
        var expectedBytes = Encoding.UTF8.GetBytes("%PDF-1.7\n%%EOF");

        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal($"/api/v1/notes/{noteId}/export/pdf", request.RequestUri!.AbsolutePath);

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(expectedBytes)
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
            response.Content.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment")
            {
                FileName = "\"signed-note.pdf\""
            };

            return response;
        });

        var service = CreateService(handler);

        var result = await service.ExportPdfAsync(noteId);

        Assert.True(result.Success);
        Assert.Equal("signed-note.pdf", result.FileName);
        Assert.Equal("application/pdf", result.ContentType);
        Assert.Equal(expectedBytes, result.Content);
    }

    [Theory]
    [InlineData("text/html", "%PDF-1.7")]
    [InlineData(null, "%PDF-1.7")]
    [InlineData("application/pdf", "")]
    [InlineData("application/pdf", "<html>Log in</html>")]
    public async Task ExportPdfAsync_RejectsMissingOrInvalidPdf(string? mediaType, string body)
    {
        var service = CreateService(new StubHttpMessageHandler(_ =>
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            if (mediaType is not null)
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));

        var result = await service.ExportPdfAsync(Guid.NewGuid());
        Assert.False(result.Success);
        Assert.Contains("did not return a PDF", result.ErrorMessage);
    }

    [Fact]
    public async Task ExportPdfAsync_WhenServerRejectsExport_ReturnsVisibleErrorMessage()
    {
        var noteId = Guid.NewGuid();

        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal($"/api/v1/notes/{noteId}/export/pdf", request.RequestUri!.AbsolutePath);

            return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            {
                Content = new StringContent("""{"error":"This note cannot be exported because it does not contain clinical documentation yet."}""")
            };
        });

        var service = CreateService(handler);

        var result = await service.ExportPdfAsync(noteId);

        Assert.False(result.Success);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("does not contain clinical documentation", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    private static NoteWorkspaceApiService CreateService(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://localhost")
        };

        return new NoteWorkspaceApiService(
            client,
            new IntakeReferenceDataCatalogService(),
            new OutcomeMeasureRegistry());
    }
}
