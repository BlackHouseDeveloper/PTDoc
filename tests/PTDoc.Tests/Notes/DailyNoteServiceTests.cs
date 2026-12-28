using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using PTDoc.Application.AI;
using PTDoc.Application.DTOs;
using PTDoc.Application.Identity;
using PTDoc.Application.Notes.Content;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.ReferenceData;
using PTDoc.Application.Sync;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Compliance;
using PTDoc.Infrastructure.Data;
using PTDoc.Infrastructure.Notes.Workspace;
using PTDoc.Infrastructure.Outcomes;
using PTDoc.Infrastructure.ReferenceData;
using PTDoc.Infrastructure.Services;
using Xunit;

namespace PTDoc.Tests.Notes;

/// <summary>
/// Unit tests for DailyNoteService covering: upsert-by-date, tenant scoping (ClinicId),
/// signed-note immutability (upsert skips signed notes), CPT billing-unit calculation,
/// medical-necessity checks, FK validation, and AI-first narrative generation.
/// </summary>
[Trait("Category", "CoreCi")]
public class DailyNoteServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _db;
    private readonly Mock<IAiClinicalGenerationService> _aiMock;
    private readonly Mock<ITenantContextAccessor> _tenantMock;
    private readonly Mock<IIdentityContextAccessor> _identityMock;
    private readonly Mock<ISyncEngine> _syncMock;
    private readonly ITreatmentTaxonomyCatalogService _taxonomyCatalog;
    private readonly DailyNoteService _service;

    private static readonly Guid TestClinicId = Guid.NewGuid();
    private static readonly Guid TestUserId = Guid.NewGuid();

    public DailyNoteServiceTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();

        _tenantMock = new Mock<ITenantContextAccessor>();
        _tenantMock.Setup(x => x.GetCurrentClinicId()).Returns((Guid?)null);

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(_connection, x => x.MigrationsAssembly("PTDoc.Infrastructure.Migrations.Sqlite"))
            .Options;

        _db = new ApplicationDbContext(options, _tenantMock.Object);
        _db.Database.Migrate();

        _aiMock = new Mock<IAiClinicalGenerationService>();
        _identityMock = new Mock<IIdentityContextAccessor>();
        _identityMock.Setup(x => x.GetCurrentUserId()).Returns(TestUserId);
        _syncMock = new Mock<ISyncEngine>();
        _taxonomyCatalog = new TreatmentTaxonomyCatalogService();
        var auditService = new AuditService(_db);
        var rulesEngine = new RulesEngine(_db, auditService);
        var catalogs = new WorkspaceReferenceCatalogService(new OutcomeMeasureRegistry());
        var validationService = new NoteSaveValidationService(_db, rulesEngine, catalogs);

        _service = new DailyNoteService(
            _db,
            _aiMock.Object,
            _tenantMock.Object,
            _identityMock.Object,
            _syncMock.Object,
            _taxonomyCatalog,
            validationService);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task<Patient> CreatePatientAsync(string payerType = "Commercial")
    {
        var clinic = new Clinic
        {
            Id = Guid.NewGuid(),
            Name = "Test Clinic",
            Slug = $"test-clinic-{Guid.NewGuid():N}"
        };
        _db.Set<Clinic>().Add(clinic);
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            ClinicId = clinic.Id,
            FirstName = "Jane",
            LastName = "Doe",
            DateOfBirth = new DateTime(1980, 1, 1),
            PayerInfoJson = JsonSerializer.Serialize(new { PayerType = payerType })
        };
        _db.Patients.Add(patient);
        await _db.SaveChangesAsync();
        return patient;
    }

    private static SaveDailyNoteRequest BuildRequest(Guid patientId, DateTime? date = null) => new()
    {
        PatientId = patientId,
        DateOfService = date ?? DateTime.UtcNow.Date,
        Content = new DailyNoteContentDto
        {
            FocusedActivities = new List<string> { "gait training" },
            CueTypes = new List<int> { 0 },
            CurrentPainScore = 4,
            AssessmentNarrative = "Patient tolerated treatment well.",
            TreatmentTargets = new List<int> { 0 }
        }
    };

    // ── 1. SaveDraftAsync — returns error for non-existent patient ─────────────

    [Fact]
    public async Task SaveDraftAsync_NonExistentPatient_ReturnsError()
    {
        var request = BuildRequest(Guid.NewGuid());

        var (response, error) = await _service.SaveDraftAsync(request);

        Assert.Null(response);
        Assert.NotNull(error);
        Assert.Contains(request.PatientId.ToString(), error);
    }

    [Fact]
    public async Task SaveDraftAsync_JsonRequest_WithWorkspaceV2Content_PersistsCanonicalNote()
    {
        var patient = await CreatePatientAsync();
        var request = new SaveDailyNoteJsonRequest
        {
            PatientId = patient.Id,
            DateOfService = new DateTime(2026, 4, 18),
            Content = JsonSerializer.SerializeToElement(new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Daily,
                Subjective = new WorkspaceSubjectiveV2
                {
                    CurrentPainScore = 4,
                    FunctionalLimitations =
                    [
                        new FunctionalLimitationEntryV2
                        {
                            Description = "Walking more than 10 minutes"
                        }
                    ]
                },
                Assessment = new WorkspaceAssessmentV2
                {
                    AssessmentNarrative = "Patient tolerated treatment well."
                },
                Plan = new WorkspacePlanV2
                {
                    TreatmentFocuses = ["gait training"]
                }
            })
        };

        var (response, error) = await _service.SaveDraftAsync(request);

        Assert.Null(error);
        Assert.NotNull(response);
        Assert.Equal(4, response!.Content.CurrentPainScore);
        Assert.Contains(response.Content.LimitedActivities, activity => activity.ActivityName == "Walking more than 10 minutes");
        Assert.Contains("gait training", response.Content.FocusedActivities);

        var stored = await _db.ClinicalNotes.SingleAsync(note => note.Id == response.NoteId);
        using var storedJson = JsonDocument.Parse(stored.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, storedJson.RootElement.GetProperty("schemaVersion").GetInt32());
    }

    [Fact]
    public async Task SaveDraftAsync_JsonRequest_WithLegacyWorkspaceContent_NormalizesThroughSharedCanonicalizer()
    {
        var patient = await CreatePatientAsync();
        var request = new SaveDailyNoteJsonRequest
        {
            PatientId = patient.Id,
            DateOfService = new DateTime(2026, 4, 19),
            Content = JsonSerializer.SerializeToElement(new
            {
                subjective = new
                {
                    currentPainScore = 6,
                    functionalLimitations = new[] { "Standing longer than 15 minutes" }
                },
                assessment = new
                {
                    assessmentNarrative = "Legacy workspace daily assessment"
                },
                plan = new
                {
                    treatmentFocuses = new[] { "balance training" }
                }
            })
        };

        var (response, error) = await _service.SaveDraftAsync(request);

        Assert.Null(error);
        Assert.NotNull(response);
        Assert.Equal(6, response!.Content.CurrentPainScore);
        Assert.Contains(response.Content.LimitedActivities, activity => activity.ActivityName == "Standing longer than 15 minutes");
        Assert.Equal("Legacy workspace daily assessment", response.Content.AssessmentNarrative);

        var stored = await _db.ClinicalNotes.SingleAsync(note => note.Id == response.NoteId);
        using var storedJson = JsonDocument.Parse(stored.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, storedJson.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(
            "Standing longer than 15 minutes",
            storedJson.RootElement.GetProperty("subjective").GetProperty("functionalLimitations")[0].GetProperty("description").GetString());
    }

    // ── 2. SaveDraftAsync — creates note with ClinicId set ────────────────────

    [Fact]
    public async Task SaveDraftAsync_ValidRequest_SetsClinicId()
    {
        _tenantMock.Setup(x => x.GetCurrentClinicId()).Returns(TestClinicId);
        // Create patient with matching ClinicId so it's visible under the tenant filter
        var clinic = new Clinic { Id = TestClinicId, Name = "Tenant Clinic" };
        _db.Set<Clinic>().Add(clinic);
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            ClinicId = TestClinicId,
            FirstName = "Jane",
            LastName = "Doe",
            DateOfBirth = new DateTime(1980, 1, 1)
        };
        _db.Patients.Add(patient);
        await _db.SaveChangesAsync();
        var request = BuildRequest(patient.Id);

        var (response, error) = await _service.SaveDraftAsync(request);

        Assert.Null(error);
        Assert.NotNull(response);
        var saved = await _db.ClinicalNotes.FindAsync(response!.NoteId);
        Assert.Equal(TestClinicId, saved!.ClinicId);
    }

    // ── 3. SaveDraftAsync — upsert: same patient+date returns updated note ────

    [Fact]
    public async Task SaveDraftAsync_SamePatientAndDate_Upserts()
    {
        var patient = await CreatePatientAsync();
        var date = new DateTime(2026, 3, 30);
        var request = BuildRequest(patient.Id, date);

        var (first, _) = await _service.SaveDraftAsync(request);
        Assert.NotNull(first);

        request.Content.CurrentPainScore = 7;
        var (second, _) = await _service.SaveDraftAsync(request);
        Assert.NotNull(second);

        Assert.Equal(first!.NoteId, second!.NoteId);
        var count = _db.ClinicalNotes.Count(n => n.PatientId == patient.Id && n.NoteType == NoteType.Daily);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task SaveDraftAsync_PersistsCanonicalWorkspaceV2Content()
    {
        var patient = await CreatePatientAsync();
        var request = BuildRequest(patient.Id, new DateTime(2026, 4, 6));
        request.Content.FunctionalLimitations = "Difficulty standing longer than 15 minutes";
        request.Content.Exercises =
        [
            new ExerciseEntryDto
            {
                ExerciseName = "Sit to stands",
                Notes = "2 x 10"
            }
        ];
        request.Content.CptCodes =
        [
            new CptCodeEntryDto
            {
                Code = "97110",
                Description = "Therapeutic exercise",
                Units = 1,
                Minutes = 16
            }
        ];

        var (response, error) = await _service.SaveDraftAsync(request);

        Assert.Null(error);
        Assert.NotNull(response);

        var stored = await _db.ClinicalNotes.FindAsync(response!.NoteId);
        Assert.NotNull(stored);

        using var storedJson = JsonDocument.Parse(stored!.ContentJson);
        Assert.True(storedJson.RootElement.TryGetProperty("schemaVersion", out var schemaVersion));
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, schemaVersion.GetInt32());
        Assert.True(storedJson.RootElement.TryGetProperty("subjective", out var subjective));
        Assert.Equal("Difficulty standing longer than 15 minutes", subjective.GetProperty("additionalFunctionalLimitations").GetString());
        Assert.True(storedJson.RootElement.TryGetProperty("objective", out var objective));
        Assert.True(objective.TryGetProperty("exerciseRows", out var exerciseRows));
        Assert.Single(exerciseRows.EnumerateArray());
        Assert.True(storedJson.RootElement.TryGetProperty("plan", out var plan));
        Assert.True(plan.TryGetProperty("selectedCptCodes", out var cptCodes));
        Assert.Single(cptCodes.EnumerateArray());

        Assert.Equal("Difficulty standing longer than 15 minutes", response.Content.FunctionalLimitations);
        Assert.Contains(response.Content.Exercises, item => item.ExerciseName == "Sit to stands");
        Assert.Contains(response.Content.CptCodes, item => item.Code == "97110");
    }

    [Fact]
    public async Task SaveDraftAsync_KnownTreatmentTaxonomySelection_NormalizesCanonicalLabels()
    {
        var patient = await CreatePatientAsync();
        var request = BuildRequest(patient.Id);
        request.Content.TreatmentTaxonomySelections =
        [
            new TreatmentTaxonomySelectionDto
            {
                CategoryId = "foot-ankle",
                ItemId = "talocrural-joint-arthrokinematics",
                CategoryTitle = "client text should be replaced",
                ItemLabel = "client text should be replaced"
            }
        ];

        var (response, error) = await _service.SaveDraftAsync(request);

        Assert.Null(error);
        Assert.NotNull(response);
        var selection = Assert.Single(response!.Content.TreatmentTaxonomySelections);
        Assert.Equal("Foot & Ankle", selection.CategoryTitle);
        Assert.Equal("Talocrural joint arthrokinematics (e.g., posterior glide of talus)", selection.ItemLabel);
    }

    [Fact]
    public async Task SaveDraftAsync_UnknownTreatmentTaxonomySelection_ReturnsError()
    {
        var patient = await CreatePatientAsync();
        var request = BuildRequest(patient.Id);
        request.Content.TreatmentTaxonomySelections =
        [
            new TreatmentTaxonomySelectionDto
            {
                CategoryId = "foot-ankle",
                ItemId = "unknown-item"
            }
        ];

        var (response, error) = await _service.SaveDraftAsync(request);

        Assert.Null(response);
        Assert.Contains("Unknown treatment taxonomy selection", error);
    }

    // ── 4. SaveDraftAsync — sets LastModifiedUtc and enqueues sync ─────────────

    [Fact]
    public async Task SaveDraftAsync_Create_EnqueuesSyncCreate()
    {
        var patient = await CreatePatientAsync();
        var request = BuildRequest(patient.Id);

        var before = DateTime.UtcNow.AddSeconds(-1);
        var (response, _) = await _service.SaveDraftAsync(request);

        var saved = await _db.ClinicalNotes.FindAsync(response!.NoteId);
        Assert.True(saved!.LastModifiedUtc >= before);
        Assert.Equal(TestUserId, saved.ModifiedByUserId);

        _syncMock.Verify(s => s.EnqueueAsync("ClinicalNote", response.NoteId, SyncOperation.Create, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SaveDraftAsync_Update_EnqueuesSyncUpdate()
    {
        var patient = await CreatePatientAsync();
        var date = new DateTime(2026, 3, 30);
        var request = BuildRequest(patient.Id, date);

        var (first, _) = await _service.SaveDraftAsync(request);
        _syncMock.Reset();

        var (_, _) = await _service.SaveDraftAsync(request);

        _syncMock.Verify(s => s.EnqueueAsync("ClinicalNote", first!.NoteId, SyncOperation.Update, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── 5. SaveDraftAsync — signed note is not overwritten (immutability) ─────

    [Fact]
    public async Task SaveDraftAsync_SignedNote_ReturnsErrorAndDoesNotCreateNewDraft()
    {
        var patient = await CreatePatientAsync();
        var date = new DateTime(2026, 3, 30);

        // Create and sign a note directly in the DB
        var signedNote = new ClinicalNote
        {
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            DateOfService = date,
            ContentJson = "{}",
            CptCodesJson = "[]",
            SignedUtc = DateTime.UtcNow,
            SignatureHash = "signed"
        };
        _db.ClinicalNotes.Add(signedNote);
        await _db.SaveChangesAsync();

        // SaveDraft should reject any same-day edit attempt once the primary note is finalized.
        var request = BuildRequest(patient.Id, date);
        var (response, error) = await _service.SaveDraftAsync(request);

        Assert.Null(response);
        Assert.Equal("Signed notes cannot be modified. Create addendum.", error);
        Assert.Equal(1, _db.ClinicalNotes.Count(n => n.PatientId == patient.Id && n.NoteType == NoteType.Daily));
    }

    [Fact]
    public async Task GetByTaxonomyAsync_ExcludesAddendumNotes()
    {
        var patient = await CreatePatientAsync();
        var request = BuildRequest(patient.Id, new DateTime(2026, 4, 1));
        request.Content.TreatmentTaxonomySelections =
        [
            new TreatmentTaxonomySelectionDto
            {
                CategoryId = "foot-ankle",
                ItemId = "talocrural-joint-arthrokinematics"
            }
        ];

        var primaryResult = await _service.SaveDraftAsync(request);
        Assert.NotNull(primaryResult.DailyNote);

        var addendum = new ClinicalNote
        {
            PatientId = patient.Id,
            ParentNoteId = primaryResult.DailyNote!.NoteId,
            IsAddendum = true,
            NoteType = NoteType.Daily,
            DateOfService = request.DateOfService,
            ContentJson = "{}",
            CptCodesJson = "[]",
            LastModifiedUtc = DateTime.UtcNow
        };
        _db.ClinicalNotes.Add(addendum);
        _db.NoteTaxonomySelections.Add(new NoteTaxonomySelection
        {
            ClinicalNoteId = addendum.Id,
            CategoryId = "foot-ankle",
            CategoryTitle = "Foot & Ankle",
            CategoryKind = 0,
            ItemId = "talocrural-joint-arthrokinematics",
            ItemLabel = "Talocrural joint arthrokinematics (e.g., posterior glide of talus)"
        });
        await _db.SaveChangesAsync();

        var results = await _service.GetByTaxonomyAsync("foot-ankle");

        Assert.Single(results);
        Assert.Equal(primaryResult.DailyNote.NoteId, results[0].NoteId);
    }

    [Fact]
    public async Task SaveDraftAsync_PnHardStop_ReturnsStructuredErrorAndDoesNotPersist()
    {
        var patient = await CreatePatientAsync("Medicare");
        await SeedSignedEvaluationAsync(patient.Id, new DateTime(2026, 3, 1));
        await SeedDailyNotesAsync(patient.Id, new DateTime(2026, 3, 2), 10);

        var request = BuildRequest(patient.Id, new DateTime(2026, 4, 3));

        var result = await _service.SaveDraftAsync(request);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error => error.Contains("Progress Note required", StringComparison.OrdinalIgnoreCase));
        Assert.Null(result.DailyNote);
        Assert.Equal(11, _db.ClinicalNotes.Count(n => n.PatientId == patient.Id));
    }

    [Fact]
    public async Task SaveDraftAsync_MissingTimedMinutes_ReturnsWarningAndPersistsDraft()
    {
        var patient = await CreatePatientAsync("Medicare");
        var request = BuildRequest(patient.Id);
        request.Content.CptCodes =
        [
            new CptCodeEntryDto
            {
                Code = "97110",
                Units = 2
            }
        ];

        var result = await _service.SaveDraftAsync(request);

        Assert.True(result.IsValid);
        Assert.NotNull(result.DailyNote);
        Assert.Contains(result.Warnings, warning => warning.Contains("Timed CPT minutes are missing", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SaveDraftAsync_LessThanFiveTimedMinutes_BlocksPersistence()
    {
        var patient = await CreatePatientAsync("Medicare");
        var request = BuildRequest(patient.Id);
        request.Content.CptCodes =
        [
            new CptCodeEntryDto
            {
                Code = "97110",
                Units = 1,
                Minutes = 4
            }
        ];

        var result = await _service.SaveDraftAsync(request);

        Assert.False(result.IsValid);
        Assert.Contains("Minimum 5 minutes required", result.Errors);
        Assert.Null(result.DailyNote);
    }

    // ── 6. CalculateCptTime — 8-minute rule ───────────────────────────────────

    [Theory]
    [InlineData(8, 1)]
    [InlineData(15, 1)]
    [InlineData(22, 1)]
    [InlineData(23, 2)]
    [InlineData(30, 2)]
    [InlineData(37, 2)]
    [InlineData(38, 3)]
    public void CalculateCptTime_EightMinuteRule_ReturnsCorrectUnits(int minutes, int expectedUnits)
    {
        var request = new CptTimeCalculationRequest
        {
            CptCodes = new List<CptCodeEntryDto> { new() { Code = "97110", Minutes = minutes } }
        };

        var result = _service.CalculateCptTime(request);

        Assert.Equal(expectedUnits, result.TotalBillingUnits);
        Assert.Equal(minutes, result.TotalMinutes);
    }

    [Fact]
    public void CalculateCptTime_MultipleCodes_SumsTotals()
    {
        var request = new CptTimeCalculationRequest
        {
            CptCodes = new List<CptCodeEntryDto>
            {
                new() { Code = "97110", Minutes = 23 }, // 2 units
                new() { Code = "97140", Minutes = 15 }  // 1 unit
            }
        };

        var result = _service.CalculateCptTime(request);

        Assert.Equal(3, result.TotalBillingUnits);
        Assert.Equal(38, result.TotalMinutes);
    }

    [Fact]
    public void CalculateCptTime_AggregatesAcrossTimedCodes()
    {
        var request = new CptTimeCalculationRequest
        {
            CptCodes = new List<CptCodeEntryDto>
            {
                new() { Code = "97110", Minutes = 8 },
                new() { Code = "97140", Minutes = 8 }
            }
        };

        var result = _service.CalculateCptTime(request);

        Assert.Equal(1, result.TotalBillingUnits);
        Assert.Equal(16, result.TotalMinutes);
    }

    // ── 7. CheckMedicalNecessity — passes when all required fields present ────

    [Fact]
    public void CheckMedicalNecessity_AllRequiredFieldsPresent_Passes()
    {
        var content = new DailyNoteContentDto
        {
            FocusedActivities = new List<string> { "gait training" },
            CueTypes = new List<int> { 0 },
            CurrentPainScore = 4,
            AssessmentNarrative = "Patient tolerated treatment well.",
            TreatmentTargets = new List<int> { 0 },
            CptCodes = new List<CptCodeEntryDto> { new() { Code = "97110", Minutes = 15 } },
            PlanDirection = 0
        };

        var result = _service.CheckMedicalNecessity(content);

        Assert.True(result.Passes);
        Assert.Empty(result.MissingElements);
    }

    // ── 8. CheckMedicalNecessity — fails when required fields missing ──────────

    [Fact]
    public void CheckMedicalNecessity_EmptyContent_FailsWithMissingElements()
    {
        var content = new DailyNoteContentDto();

        var result = _service.CheckMedicalNecessity(content);

        Assert.False(result.Passes);
        Assert.NotEmpty(result.MissingElements);
    }

    [Fact]
    public void CheckMedicalNecessity_MissingClinicalReasoning_FailsWithReasoningElement()
    {
        var content = new DailyNoteContentDto
        {
            FocusedActivities = new List<string> { "balance training" },
            CueTypes = new List<int> { 0 },
            CurrentPainScore = 3,
            TreatmentTargets = new List<int> { 0 }
            // No AssessmentNarrative / ClinicalInterpretation
        };

        var result = _service.CheckMedicalNecessity(content);

        Assert.False(result.Passes);
        Assert.Contains(result.MissingElements, m => m.Contains("Clinical reasoning"));
    }

    [Fact]
    public void CheckMedicalNecessity_WorkspaceV2Payload_UsesCanonicalMappedFields()
    {
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            Subjective = new WorkspaceSubjectiveV2
            {
                CurrentPainScore = 3,
                FunctionalLimitations =
                [
                    new FunctionalLimitationEntryV2
                    {
                        Description = "Stairs"
                    }
                ]
            },
            Objective = new WorkspaceObjectiveV2
            {
                Metrics =
                [
                    new ObjectiveMetricInputV2
                    {
                        Name = "ROM",
                        BodyPart = BodyPart.Knee,
                        MetricType = MetricType.ROM,
                        Value = "110"
                    }
                ]
            },
            Assessment = new WorkspaceAssessmentV2
            {
                AssessmentNarrative = "Patient tolerated treatment well."
            },
            Plan = new WorkspacePlanV2
            {
                TreatmentFocuses = ["gait training"],
                SelectedCptCodes =
                [
                    new PlannedCptCodeV2
                    {
                        Code = "97110",
                        Units = 1,
                        Minutes = 15
                    }
                ],
                GeneralInterventions =
                [
                    new GeneralInterventionEntryV2
                    {
                        Name = "Strength"
                    }
                ],
                FollowUpInstructions = "Continue plan next visit."
            }
        };

        var result = _service.CheckMedicalNecessity(JsonSerializer.SerializeToElement(payload));

        Assert.False(result.Passes);
        Assert.DoesNotContain(result.MissingElements, m => m.Contains("Functional deficits", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.MissingElements, m => m.Contains("Clinical reasoning", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.MissingElements, m => m.Contains("Goal connection", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Warnings, m => m.Contains("No CPT codes", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.MissingElements, m => m.Contains("Skilled cueing", StringComparison.OrdinalIgnoreCase));
    }

    // ── 9. GenerateAssessmentNarrativeAsync — AI-first, template fallback ──────

    [Fact]
    public async Task GenerateAssessmentNarrativeAsync_AiSucceeds_ReturnsAiNarrative()
    {
        var aiNarrative = "AI-generated assessment narrative.";
        _aiMock.Setup(x => x.GenerateAssessmentAsync(It.IsAny<AssessmentGenerationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AssessmentGenerationResult
            {
                GeneratedText = aiNarrative,
                Confidence = 0.9,
                Success = true,
                SourceInputs = new AssessmentGenerationRequest { NoteId = Guid.Empty, ChiefComplaint = "test", IsNoteSigned = false }
            });

        var content = new DailyNoteContentDto { FocusedActivities = new List<string> { "gait training" } };
        var result = await _service.GenerateAssessmentNarrativeAsync(content);

        Assert.Equal(aiNarrative, result);
    }

    [Fact]
    public async Task GenerateAssessmentNarrativeAsync_WorkspaceV2Payload_UsesCanonicalTreatmentFocuses()
    {
        AssessmentGenerationRequest? capturedRequest = null;
        _aiMock.Setup(x => x.GenerateAssessmentAsync(It.IsAny<AssessmentGenerationRequest>(), It.IsAny<CancellationToken>()))
            .Callback<AssessmentGenerationRequest, CancellationToken>((request, _) => capturedRequest = request)
            .ReturnsAsync(new AssessmentGenerationResult
            {
                GeneratedText = "AI-generated assessment narrative.",
                Confidence = 0.9,
                Success = true,
                SourceInputs = new AssessmentGenerationRequest
                {
                    NoteId = Guid.Empty,
                    ChiefComplaint = "gait training",
                    IsNoteSigned = false
                }
            });

        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            Plan = new WorkspacePlanV2
            {
                TreatmentFocuses = ["gait training"]
            },
            Objective = new WorkspaceObjectiveV2
            {
                ClinicalObservationNotes = "Observed improved step symmetry."
            },
            Assessment = new WorkspaceAssessmentV2
            {
                FunctionalLimitationsSummary = "Difficulty with prolonged walking."
            }
        };

        var result = await _service.GenerateAssessmentNarrativeAsync(JsonSerializer.SerializeToElement(payload));

        Assert.Equal("AI-generated assessment narrative.", result);
        Assert.NotNull(capturedRequest);
        Assert.Equal("gait training", capturedRequest!.ChiefComplaint);
        Assert.Equal("Observed improved step symmetry.", capturedRequest.ExaminationFindings);
        Assert.Equal("Difficulty with prolonged walking.", capturedRequest.FunctionalLimitations);
    }

    private async Task SeedSignedEvaluationAsync(Guid patientId, DateTime dateOfService)
    {
        _db.ClinicalNotes.Add(new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patientId,
            NoteType = NoteType.Evaluation,
            DateOfService = dateOfService,
            SignatureHash = "signed",
            SignedUtc = dateOfService.AddHours(1),
            LastModifiedUtc = dateOfService
        });
        await _db.SaveChangesAsync();
    }

    private async Task SeedDailyNotesAsync(Guid patientId, DateTime startDate, int count)
    {
        for (var index = 0; index < count; index++)
        {
            _db.ClinicalNotes.Add(new ClinicalNote
            {
                Id = Guid.NewGuid(),
                PatientId = patientId,
                NoteType = NoteType.Daily,
                DateOfService = startDate.AddDays(index),
                LastModifiedUtc = startDate.AddDays(index)
            });
        }

        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task GenerateAssessmentNarrativeAsync_AiFails_ReturnsTemplateFallback()
    {
        _aiMock.Setup(x => x.GenerateAssessmentAsync(It.IsAny<AssessmentGenerationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AssessmentGenerationResult
            {
                GeneratedText = string.Empty,
                Confidence = 0,
                Success = false,
                ErrorMessage = "AI unavailable",
                SourceInputs = new AssessmentGenerationRequest { NoteId = Guid.Empty, ChiefComplaint = "test", IsNoteSigned = false }
            });

        var content = new DailyNoteContentDto { FocusedActivities = new List<string> { "balance training" } };
        var result = await _service.GenerateAssessmentNarrativeAsync(content);

        // Falls back to template — must mention the focused activity
        Assert.Contains("balance training", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GenerateAssessmentNarrativeAsync_AiThrows_ReturnsTemplateFallback()
    {
        _aiMock.Setup(x => x.GenerateAssessmentAsync(It.IsAny<AssessmentGenerationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("connection refused"));

        var content = new DailyNoteContentDto { FocusedActivities = new List<string> { "therapeutic exercise" } };
        var result = await _service.GenerateAssessmentNarrativeAsync(content);

        Assert.Contains("therapeutic exercise", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GenerateAssessmentNarrativeAsync_Cancelled_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        _aiMock.Setup(x => x.GenerateAssessmentAsync(It.IsAny<AssessmentGenerationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var content = new DailyNoteContentDto { FocusedActivities = new List<string> { "gait" } };

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            _service.GenerateAssessmentNarrativeAsync(content, cts.Token));
    }

    // ── 10. GetByIdAsync — returns null for unknown note ─────────────────────

    [Fact]
    public async Task GetByIdAsync_UnknownId_ReturnsNull()
    {
        var result = await _service.GetByIdAsync(Guid.NewGuid());
        Assert.Null(result);
    }

    // ── 11. GetEvalCarryForwardAsync — returns empty when no eval note ─────────

    [Fact]
    public async Task GetEvalCarryForwardAsync_NoEvalNote_ReturnsEmptyActivities()
    {
        var patient = await CreatePatientAsync();

        var result = await _service.GetEvalCarryForwardAsync(patient.Id);

        Assert.Equal(patient.Id, result.PatientId);
        Assert.Empty(result.Activities);
        Assert.Null(result.EvalNoteId);
    }

    [Fact]
    public async Task GetByIdAsync_WorkspaceV2DailyNote_MapsCanonicalContent()
    {
        var patient = await CreatePatientAsync();
        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            DateOfService = new DateTime(2026, 4, 4),
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Daily,
                Subjective = new WorkspaceSubjectiveV2
                {
                    CurrentPainScore = 5,
                    FunctionalLimitations =
                    [
                        new FunctionalLimitationEntryV2
                        {
                            Description = "Walking more than 10 minutes"
                        }
                    ]
                },
                Objective = new WorkspaceObjectiveV2
                {
                    ExerciseRows =
                    [
                        new ExerciseRowV2
                        {
                            ActualExercisePerformed = "Clamshells",
                            SetsRepsDuration = "2 x 12"
                        }
                    ],
                    ClinicalObservationNotes = "Guarded gait pattern"
                },
                Assessment = new WorkspaceAssessmentV2
                {
                    AssessmentNarrative = "Responding well to treatment"
                },
                Plan = new WorkspacePlanV2
                {
                    TreatmentFocuses = ["Gait training"],
                    FollowUpInstructions = "Progress walking tolerance",
                    HomeExerciseProgramNotes = "Continue clamshells at home"
                }
            })
        };
        _db.ClinicalNotes.Add(note);
        await _db.SaveChangesAsync();

        var result = await _service.GetByIdAsync(note.Id);

        Assert.NotNull(result);
        Assert.Equal(5, result!.Content.CurrentPainScore);
        Assert.Contains(result.Content.LimitedActivities, activity => activity.ActivityName == "Walking more than 10 minutes");
        Assert.Contains("Gait training", result.Content.FocusedActivities);
        Assert.Contains(result.Content.Exercises, exercise => exercise.ExerciseName == "Clamshells");
        Assert.Equal("Progress walking tolerance", result.Content.NextSessionPlan);
        Assert.Equal("Responding well to treatment", result.Content.AssessmentNarrative);
    }

    [Fact]
    public async Task GetByIdAsync_LegacyWorkspaceDailyNote_MapsCanonicalContent()
    {
        var patient = await CreatePatientAsync();
        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            DateOfService = new DateTime(2026, 4, 5),
            ContentJson = """
                          {
                            "subjective": {
                              "currentPainScore": 7,
                              "functionalLimitations": ["Walking more than 5 minutes"]
                            },
                            "objective": {
                              "clinicalObservationNotes": "Antalgic gait"
                            },
                            "assessment": {
                              "assessmentNarrative": "Legacy workspace daily assessment"
                            },
                            "plan": {
                              "followUpInstructions": "Continue gait progression"
                            }
                          }
                          """
        };
        _db.ClinicalNotes.Add(note);
        await _db.SaveChangesAsync();

        var result = await _service.GetByIdAsync(note.Id);

        Assert.NotNull(result);
        Assert.Equal(7, result!.Content.CurrentPainScore);
        Assert.Contains(result.Content.LimitedActivities, activity => activity.ActivityName == "Walking more than 5 minutes");
        Assert.Equal("Antalgic gait", result.Content.ClinicalObservations);
        Assert.Equal("Legacy workspace daily assessment", result.Content.AssessmentNarrative);
        Assert.Equal("Continue gait progression", result.Content.NextSessionPlan);
    }

    [Fact]
    public async Task GetEvalCarryForwardAsync_WorkspaceV2Evaluation_ReadsCanonicalActivitiesAndPlan()
    {
        var patient = await CreatePatientAsync();
        var evalNote = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            NoteType = NoteType.Evaluation,
            DateOfService = new DateTime(2026, 4, 1),
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Evaluation,
                Subjective = new WorkspaceSubjectiveV2
                {
                    FunctionalLimitations =
                    [
                        new FunctionalLimitationEntryV2
                        {
                            Description = "Unable to lift overhead"
                        }
                    ]
                },
                Assessment = new WorkspaceAssessmentV2
                {
                    DiagnosisCodes =
                    [
                        new DiagnosisCodeV2
                        {
                            Code = "M25.511",
                            Description = "Pain in right shoulder"
                        }
                    ]
                },
                Plan = new WorkspacePlanV2
                {
                    PlanOfCareNarrative = "Treat 2x/week for 6 weeks"
                }
            })
        };
        _db.ClinicalNotes.Add(evalNote);
        await _db.SaveChangesAsync();

        var result = await _service.GetEvalCarryForwardAsync(patient.Id);

        Assert.Equal(evalNote.Id, result.EvalNoteId);
        Assert.Contains("Unable to lift overhead", result.Activities);
        Assert.Equal("M25.511 - Pain in right shoulder", result.PrimaryDiagnosis);
        Assert.Equal("Treat 2x/week for 6 weeks", result.PlanOfCare);
    }

    [Fact]
    public async Task GetEvalCarryForwardAsync_LegacyEvaluationContent_CanonicalizesBeforeProjection()
    {
        var patient = await CreatePatientAsync();
        var evalNote = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            NoteType = NoteType.Evaluation,
            DateOfService = new DateTime(2026, 4, 2),
            ContentJson = JsonSerializer.Serialize(new EvaluationContent
            {
                FunctionalLimitations = "Unable to carry groceries",
                Assessment = "Shoulder pain impacting ADLs",
                PlanOfCare = new PlanOfCareContent
                {
                    FrequencyDuration = "2x/week for 6 weeks",
                    SkilledInterventions = "Therapeutic exercise",
                    ShortTermGoals = ["Reach overhead without pain"]
                }
            })
        };
        _db.ClinicalNotes.Add(evalNote);
        await _db.SaveChangesAsync();

        var result = await _service.GetEvalCarryForwardAsync(patient.Id);

        Assert.Equal(evalNote.Id, result.EvalNoteId);
        Assert.Contains("Unable to carry groceries", result.Activities);
        Assert.Contains("2x/week for 6 weeks", result.PlanOfCare);
        Assert.Contains("Therapeutic exercise", result.PlanOfCare);
    }

    // ── 12. NoteTaxonomySelections join-table persistence ────────────────────

    [Fact]
    public async Task SaveDraftAsync_WithTaxonomySelections_PersistsJoinTableRows()
    {
        var patient = await CreatePatientAsync();
        var request = BuildRequest(patient.Id);
        request.Content.TreatmentTaxonomySelections =
        [
            new TreatmentTaxonomySelectionDto
            {
                CategoryId = "foot-ankle",
                ItemId = "talocrural-joint-arthrokinematics",
                CategoryTitle = "ignore",
                ItemLabel = "ignore"
            }
        ];

        var (response, error) = await _service.SaveDraftAsync(request);

        Assert.Null(error);
        Assert.NotNull(response);

        var rows = _db.NoteTaxonomySelections
            .Where(s => s.ClinicalNoteId == response!.NoteId)
            .ToList();

        var row = Assert.Single(rows);
        Assert.Equal("foot-ankle", row.CategoryId);
        Assert.Equal("talocrural-joint-arthrokinematics", row.ItemId);
        Assert.Equal("Foot & Ankle", row.CategoryTitle);
        Assert.Equal("Talocrural joint arthrokinematics (e.g., posterior glide of talus)", row.ItemLabel);
    }

    [Fact]
    public async Task SaveDraftAsync_UpdateNote_ReplacesExistingJoinTableRows()
    {
        var patient = await CreatePatientAsync();
        var date = new DateTime(2026, 3, 30);
        var request = BuildRequest(patient.Id, date);
        request.Content.TreatmentTaxonomySelections =
        [
            new TreatmentTaxonomySelectionDto
            {
                CategoryId = "foot-ankle",
                ItemId = "talocrural-joint-arthrokinematics",
                CategoryTitle = "x",
                ItemLabel = "x"
            }
        ];
        var (first, _) = await _service.SaveDraftAsync(request);
        Assert.NotNull(first);

        // Update with a different selection
        request.Content.TreatmentTaxonomySelections =
        [
            new TreatmentTaxonomySelectionDto
            {
                CategoryId = "knee",
                ItemId = "quad-control-activation",
                CategoryTitle = "x",
                ItemLabel = "x"
            }
        ];
        var (second, error) = await _service.SaveDraftAsync(request);

        Assert.Null(error);
        Assert.NotNull(second);
        Assert.Equal(first!.NoteId, second!.NoteId); // same note updated

        var rows = _db.NoteTaxonomySelections
            .Where(s => s.ClinicalNoteId == second.NoteId)
            .ToList();

        var row = Assert.Single(rows);
        Assert.Equal("knee", row.CategoryId);
        Assert.Equal("quad-control-activation", row.ItemId);
    }

    // ── 13. GetByTaxonomyAsync — first-class taxonomy filter queries ──────────

    [Fact]
    public async Task GetByTaxonomyAsync_FiltersByCategory_ReturnsMatchingNotes()
    {
        var patient = await CreatePatientAsync();

        // Note 1: has foot-ankle selection
        var r1 = BuildRequest(patient.Id, new DateTime(2026, 3, 28));
        r1.Content.TreatmentTaxonomySelections =
        [
            new TreatmentTaxonomySelectionDto
            {
                CategoryId = "foot-ankle",
                ItemId = "talocrural-joint-arthrokinematics",
                CategoryTitle = "x",
                ItemLabel = "x"
            }
        ];
        await _service.SaveDraftAsync(r1);

        // Note 2: no taxonomy — should not be returned
        var r2 = BuildRequest(patient.Id, new DateTime(2026, 3, 29));
        await _service.SaveDraftAsync(r2);

        var results = await _service.GetByTaxonomyAsync("foot-ankle");

        Assert.Single(results);
        Assert.Equal(new DateTime(2026, 3, 28), results[0].DateOfService.Date);
    }

    [Fact]
    public async Task GetByTaxonomyAsync_FiltersByCategoryAndItem_ReturnsOnlyExactMatch()
    {
        var patient = await CreatePatientAsync();

        // Note 1: foot-ankle / talocrural-joint-arthrokinematics
        var r1 = BuildRequest(patient.Id, new DateTime(2026, 3, 27));
        r1.Content.TreatmentTaxonomySelections =
        [
            new TreatmentTaxonomySelectionDto
            {
                CategoryId = "foot-ankle",
                ItemId = "talocrural-joint-arthrokinematics",
                CategoryTitle = "x",
                ItemLabel = "x"
            }
        ];
        await _service.SaveDraftAsync(r1);

        // Note 2: foot-ankle / subtalar-joint-arthrokinematics — same category, different item
        var r2 = BuildRequest(patient.Id, new DateTime(2026, 3, 28));
        r2.Content.TreatmentTaxonomySelections =
        [
            new TreatmentTaxonomySelectionDto
            {
                CategoryId = "foot-ankle",
                ItemId = "subtalar-joint-arthrokinematics",
                CategoryTitle = "x",
                ItemLabel = "x"
            }
        ];
        await _service.SaveDraftAsync(r2);

        var results = await _service.GetByTaxonomyAsync("foot-ankle", itemId: "talocrural-joint-arthrokinematics");

        Assert.Single(results);
        Assert.Equal(new DateTime(2026, 3, 27), results[0].DateOfService.Date);
    }

    [Fact]
    public async Task GetByTaxonomyAsync_UnknownCategory_ReturnsEmpty()
    {
        var patient = await CreatePatientAsync();
        var request = BuildRequest(patient.Id);
        await _service.SaveDraftAsync(request);

        var results = await _service.GetByTaxonomyAsync("nonexistent-category");

        Assert.Empty(results);
    }

    [Fact]
    public async Task GetByTaxonomyAsync_WithPatientFilter_ScopesToPatient()
    {
        var patient1 = await CreatePatientAsync();
        var patient2 = await CreatePatientAsync();

        var selectionEntry = new TreatmentTaxonomySelectionDto
        {
            CategoryId = "foot-ankle",
            ItemId = "talocrural-joint-arthrokinematics",
            CategoryTitle = "x",
            ItemLabel = "x"
        };

        var r1 = BuildRequest(patient1.Id, new DateTime(2026, 3, 28));
        r1.Content.TreatmentTaxonomySelections = [selectionEntry];
        await _service.SaveDraftAsync(r1);

        var r2 = BuildRequest(patient2.Id, new DateTime(2026, 3, 28));
        r2.Content.TreatmentTaxonomySelections = [selectionEntry];
        await _service.SaveDraftAsync(r2);

        var results = await _service.GetByTaxonomyAsync("foot-ankle", patientId: patient1.Id);

        Assert.Single(results);
        Assert.Equal(patient1.Id, results[0].PatientId);
    }
    [Fact]
    public async Task VersionedDaily_LegacyReaderIncludesAnswersButLegacyWriterCannotEraseThem()
    {
        var patient = await CreatePatientAsync();
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            Subjective = new() { CurrentPainScore = 0, IsPainScoreDocumented = true },
            DailyTreatment = new() { Questionnaire = new() { OverallCondition = "Improved slightly", AdditionalInformation = "Synthetic current report" } }
        };
        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            NoteType = NoteType.Daily,
            NoteStatus = NoteStatus.Draft,
            DateOfService = DateTime.UtcNow.Date,
            ContentJson = JsonSerializer.Serialize(payload),
            LastModifiedUtc = DateTime.UtcNow
        };
        _db.ClinicalNotes.Add(note); await _db.SaveChangesAsync();
        var original = note.ContentJson;
        var read = await _service.GetByIdAsync(note.Id);
        Assert.NotNull(read);
        Assert.Equal(0, read.Content.CurrentPainScore);
        Assert.Contains("Synthetic current report", read.Content.PatientAdditionalComments);
        var result = await _service.SaveDraftAsync(BuildRequest(patient.Id));
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("versioned questionnaire"));
        Assert.Equal(original, (await _db.ClinicalNotes.AsNoTracking().SingleAsync(n => n.Id == note.Id)).ContentJson);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    public async Task ExplicitDailyOtherRemainsEditableAndRemovableAfterReload(int? schemaVersion)
    {
        var patient = await CreatePatientAsync();
        var request = BuildRequest(patient.Id);
        request.Content.MeasurementSchemaVersion = schemaVersion;
        request.Content.ObjectiveMeasures =
        [
            new() { MeasureType = (int)ObjectiveMeasureType.Other, Specificity = "Observation", Value = "first" }
        ];
        var created = await _service.SaveDraftAsync(request);
        Assert.True(created.IsValid, string.Join("; ", created.Errors));
        var id = created.DailyNote!.NoteId;

        var read = (await _service.GetByIdAsync(id))!;
        Assert.Single(read.Content.ObjectiveMeasures).Value = "revised";
        request.Content = read.Content;
        var edited = await _service.SaveDraftAsync(new SaveDailyNoteJsonRequest
        {
            PatientId = patient.Id,
            DateOfService = request.DateOfService,
            Content = JsonSerializer.SerializeToElement(request.Content)
        });
        Assert.True(edited.IsValid, string.Join("; ", edited.Errors));
        read = (await _service.GetByIdAsync(id))!;
        Assert.Equal("revised", Assert.Single(read.Content.ObjectiveMeasures).Value);
        if (schemaVersion.HasValue)
            Assert.Equal("revised", (await _db.ObjectiveMetrics.AsNoTracking().SingleAsync(row => row.NoteId == id)).Value);
        read.Content.ObjectiveMeasures.Clear();
        request.Content = read.Content;
        var removed = await _service.SaveDraftAsync(request);
        Assert.True(removed.IsValid, string.Join("; ", removed.Errors));
        Assert.Empty((await _service.GetByIdAsync(id))!.Content.ObjectiveMeasures);
        Assert.False(await _db.ObjectiveMetrics.AnyAsync(row => row.NoteId == id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DailyCannotRedesignateOrRemoveAHistoricalOtherAlongsideANewOne(bool legacyDailyJson)
    {
        var patient = await CreatePatientAsync();
        var request = BuildRequest(patient.Id);
        var created = await _service.SaveDraftAsync(request);
        Assert.True(created.IsValid, string.Join("; ", created.Errors));
        var noteId = created.DailyNote!.NoteId;
        var note = await _db.ClinicalNotes.SingleAsync(n => n.Id == noteId);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var payload = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(note.ContentJson, json)!;
        payload.Objective.Metrics = [new() { MetricType = MetricType.Other, Name = "Original", Value = "archived" }];
        request.Content.ObjectiveMeasures = [new() { MeasureType = (int)ObjectiveMeasureType.Other, Specificity = "Original", Value = "archived" }];
        note.ContentJson = legacyDailyJson
            ? JsonSerializer.Serialize(new { objectiveMeasures = request.Content.ObjectiveMeasures }, json)
            : JsonSerializer.Serialize(payload, json);
        await _db.SaveChangesAsync();

        var original = note.ContentJson;
        var archived = Assert.Single(request.Content.ObjectiveMeasures);
        request.Content.ObjectiveMeasures.Clear();
        Assert.False((await _service.SaveDraftAsync(request)).IsValid);
        Assert.Equal(original, (await _db.ClinicalNotes.AsNoTracking().SingleAsync(n => n.Id == noteId)).ContentJson);

        // A Daily client echoes the original row without workspace-only metadata.
        request.Content.ObjectiveMeasures.Add(archived);
        request.Content.ObjectiveMeasures.Add(new() { MeasureType = (int)ObjectiveMeasureType.Other, Value = "new" });
        var saved = await _service.SaveDraftAsync(request);
        Assert.True(saved.IsValid, string.Join("; ", saved.Errors));
        var stored = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(note.ContentJson, json)!.Objective.Metrics;
        Assert.False(stored.Single(row => row.Value == "archived").IsAuthoredOther);
        Assert.True(stored.Single(row => row.Value == "new").IsAuthoredOther);
        request.Content.ObjectiveMeasures.RemoveAll(row => row.Value == "archived");
        Assert.False((await _service.SaveDraftAsync(request)).IsValid);
    }

    [Fact]
    public async Task GetByIdAsync_LegacyNullObjectiveMeasuresRetainsTypedMeasurements()
    {
        var patient = await CreatePatientAsync();
        var created = await _service.SaveDraftAsync(BuildRequest(patient.Id));
        var noteId = created.DailyNote!.NoteId;
        var note = await _db.ClinicalNotes.SingleAsync(n => n.Id == noteId);
        const string original = """{"objectiveMeasures":null}""";
        note.ContentJson = original;
        _db.ObjectiveMetrics.Add(new ObjectiveMetric
        {
            NoteId = noteId,
            BodyPart = BodyPart.Other,
            MetricType = MetricType.Other,
            Value = "typed only"
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var read = (await _service.GetByIdAsync(noteId))!;
        Assert.Equal("typed only", Assert.Single(read.Content.ObjectiveMeasures).Value);
        Assert.Equal(original, (await _db.ClinicalNotes.AsNoTracking().SingleAsync(n => n.Id == noteId)).ContentJson);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyDailyUpgradePreservesTypedOnlyOtherWithoutDoubleCountingSharedRows(bool workspaceJson)
    {
        var patient = await CreatePatientAsync();
        var request = BuildRequest(patient.Id);
        var created = await _service.SaveDraftAsync(request);
        var noteId = created.DailyNote!.NoteId;
        var note = await _db.ClinicalNotes.SingleAsync(n => n.Id == noteId);
        request.Content.ObjectiveMeasures = [Other("shared")];
        note.ContentJson = workspaceJson
            ? JsonSerializer.Serialize(new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Daily,
                Objective = new() { Metrics = [new() { MetricType = MetricType.Other, Value = "shared" }] }
            })
            : JsonSerializer.Serialize(new { objectiveMeasures = request.Content.ObjectiveMeasures });
        foreach (var value in new[] { "shared", "typed only" })
            _db.ObjectiveMetrics.Add(new ObjectiveMetric { NoteId = noteId, BodyPart = BodyPart.Other, MetricType = MetricType.Other, Value = value });
        await _db.SaveChangesAsync();
        var read = (await _service.GetByIdAsync(noteId))!;
        Assert.Equal(new[] { "shared", "typed only" }, read.Content.ObjectiveMeasures.Select(row => row.Value));

        request.Content.MeasurementSchemaVersion = 2;
        request.Content.ObjectiveMeasures.Add(Other("new"));
        var incomplete = await _service.SaveDraftAsync(request);
        Assert.False(incomplete.IsValid);
        Assert.Equal(2, await _db.ObjectiveMetrics.CountAsync(row => row.NoteId == noteId));

        request.Content.ObjectiveMeasures.Add(Other("typed only"));
        var complete = await _service.SaveDraftAsync(request);
        Assert.True(complete.IsValid, string.Join("; ", complete.Errors));
        var rows = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(note.ContentJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Objective.Metrics;
        Assert.Equal("new", Assert.Single(rows, row => row.IsAuthoredOther).Value);
        Assert.Equal(new[] { "shared", "typed only" }, rows.Where(row => !row.IsAuthoredOther).Select(row => row.Value));

        static ObjectiveMeasureEntryDto Other(string value) => new() { MeasureType = (int)ObjectiveMeasureType.Other, Value = value };
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(null, false)]
    [InlineData(null, true)]
    public async Task DailyReadAndPromotionKeepAnIdentifiedLegacyMmtUnclassified(int? version, bool rawDaily)
    {
        var patient = await CreatePatientAsync();
        var request = BuildRequest(patient.Id);
        var created = await _service.SaveDraftAsync(request);
        var note = await _db.ClinicalNotes.SingleAsync(n => n.Id == created.DailyNote!.NoteId);
        var grades = GradedObservations.Grades(MetricType.MMT);
        var typed = new ObjectiveMetric
        {
            NoteId = note.Id,
            BodyPart = BodyPart.Knee,
            MetricType = MetricType.MMT,
            MovementId = "knee:flexion",
            Name = "Flexion",
            Side = "Left",
            Unit = "grade",
            Value = version is null ? grades[3] : "old scale",
            PreviousValue = version is null ? grades[2] : "prior",
            ReferenceVersion = "archived"
        };
        _db.ObjectiveMetrics.Add(typed);
        note.ContentJson = rawDaily
            ? JsonSerializer.Serialize(new DailyNoteContentDto
            {
                ObjectiveMeasures = [new()
                {
                    MeasureType = (int)ObjectiveMeasureType.MMT, BodyPart = "Knee", Specificity = typed.Name,
                    MovementId = typed.MovementId, Side = typed.Side, Unit = typed.Unit, Value = typed.Value,
                    BaselineValue = typed.PreviousValue, ReferenceVersion = typed.ReferenceVersion
                }]
            })
            : JsonSerializer.Serialize(new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Daily,
                Objective = new() { MeasurementSchemaVersion = version, Metrics = [ObjectiveMetricInputV2.FromMetric(typed)] }
            });
        await _db.SaveChangesAsync();
        var read = (await _service.GetByIdAsync(note.Id))!;
        Assert.True(Assert.Single(read.Content.ObjectiveMeasures).IsLegacyMmt);
        request.Content.MeasurementSchemaVersion = 2;
        request.Content.ObjectiveMeasures = read.Content.ObjectiveMeasures;
        request.Content.ObjectiveMeasures[0].IsLegacyMmt = false;
        Assert.False((await _service.SaveDraftAsync(request)).IsValid);
        request.Content.ObjectiveMeasures[0].IsLegacyMmt = true;
        var saved = await _service.SaveDraftAsync(request);
        Assert.True(saved.IsValid, string.Join("; ", saved.Errors));
        Assert.Empty(ObjectiveMetricDimensions.RecordedStrengthGrades(note.ContentJson));
        _db.ChangeTracker.Clear();
        var content = (await _service.GetByIdAsync(note.Id))!.Content;
        Assert.Equal(2, content.MeasurementSchemaVersion);
        var reloaded = Assert.Single(content.ObjectiveMeasures);
        Assert.True(reloaded.IsLegacyMmt);
        Assert.Equal((typed.Value, typed.PreviousValue, typed.MovementId, typed.ReferenceVersion),
            (reloaded.Value, reloaded.BaselineValue, reloaded.MovementId, reloaded.ReferenceVersion));
        request.Content.ObjectiveMeasures[0].Value = "changed";
        Assert.False((await _service.SaveDraftAsync(request)).IsValid);
    }

    [Fact]
    public async Task GradedDailyReadAndSavePreserveBothEnumsGradesAndProvenanceInJsonAndTypedRows()
    {
        var patient = await CreatePatientAsync();
        var request = BuildRequest(patient.Id);
        var mmt = GradedObservations.Grades(MetricType.MMT);
        var joint = GradedObservations.Grades(MetricType.JointMobility);
        request.Content.MeasurementSchemaVersion = 2;
        request.Content.ObjectiveMeasures =
        [
            new() { MeasureType = (int)ObjectiveMeasureType.MMT, Specificity = "Flexion", BodyPart = "Knee",
                MovementId = "knee:flexion", Side = "Left", Unit = "grade", Value = mmt[4], BaselineValue = mmt[3], IsWithinNormalLimits = true },
            new() { MeasureType = (int)ObjectiveMeasureType.JointMobility, Specificity = "Patella", BodyPart = "Knee",
                MovementId = "joint:1", Side = "Right", Unit = "grade", Value = joint[2], BaselineValue = joint[3] }
        ];
        foreach (var row in request.Content.ObjectiveMeasures)
        {
            row.ReferenceDocumentPath = "synthetic-grading.md";
            row.ReferenceVersion = "fixture-version";
        }
        var saved = await _service.SaveDraftAsync(request);
        Assert.True(saved.IsValid, string.Join("; ", saved.Errors));
        var noteId = saved.DailyNote!.NoteId;
        var read = await _service.GetByIdAsync(noteId);
        Assert.Equal(2, read!.Content.MeasurementSchemaVersion);
        Assert.Equal(request.Content.ObjectiveMeasures.Select(row => row.MeasureType), read.Content.ObjectiveMeasures.Select(row => row.MeasureType));
        var posted = await _service.SaveDraftAsync(new SaveDailyNoteJsonRequest
        {
            PatientId = patient.Id,
            DateOfService = request.DateOfService,
            Content = JsonSerializer.SerializeToElement(read.Content)
        });
        Assert.True(posted.IsValid, string.Join("; ", posted.Errors));
        _db.ChangeTracker.Clear();
        var persisted = await _db.ClinicalNotes.SingleAsync(n => n.Id == noteId);
        var json = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(persisted.ContentJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var typed = (await _db.ObjectiveMetrics.Where(m => m.NoteId == noteId).ToListAsync()).Select(ObjectiveMetricInputV2.FromMetric);
        foreach (var rows in new[] { json.Objective.Metrics.AsEnumerable(), typed })
        {
            var strength = Assert.Single(rows, row => row.MetricType == MetricType.MMT);
            var mobility = Assert.Single(rows, row => row.MetricType == MetricType.JointMobility);
            Assert.Equal(("Left", mmt[4], mmt[3], true), (strength.Side, strength.Value, strength.PreviousValue, strength.IsWithinNormalLimits));
            Assert.Equal(("Right", joint[2], joint[3]), (mobility.Side, mobility.Value, mobility.PreviousValue));
            Assert.All(rows, row => Assert.Equal(("grade", "synthetic-grading.md", "fixture-version"),
                (row.Unit, row.ReferenceDocumentPath, row.ReferenceVersion)));
        }
    }

    [Fact]
    public async Task VersionedRom_LegacyDailyApiRoundTripsDimensionsAndRejectsOlderWriter()
    {
        var patient = await CreatePatientAsync();
        var request = BuildRequest(patient.Id);
        request.Content.MeasurementSchemaVersion = 1;
        var rows = ObjectiveMetricDimensions.CreateRomRows(BodyPart.Knee,
            new("knee:flexion", "Flexion", "reference", "degrees", "source.md", "v1"));
        request.Content.ObjectiveMeasures = rows.Select((row, index) => new ObjectiveMeasureEntryDto
        {
            MeasureType = (int)ObjectiveMeasureType.ROM,
            BodyPart = row.BodyPart.ToString(),
            Specificity = row.Name,
            MovementId = row.MovementId,
            Side = row.Side,
            MotionMode = row.MotionMode,
            Unit = row.Unit,
            Value = index == 0 ? "108" : "",
            BaselineValue = (95 + index).ToString(),
            Notes = row.NormValue,
            ReferenceDocumentPath = row.ReferenceDocumentPath,
            ReferenceVersion = row.ReferenceVersion,
            IsWithinNormalLimits = index == 0
        }).ToList();
        var saved = await _service.SaveDraftAsync(request);
        Assert.True(saved.IsValid, string.Join("; ", saved.Errors));
        var note = await _db.ClinicalNotes.SingleAsync();
        var read = await _service.GetByIdAsync(note.Id);
        Assert.Equal(1, read!.Content.MeasurementSchemaVersion);
        var posted = new SaveDailyNoteJsonRequest
        {
            PatientId = patient.Id,
            DateOfService = request.DateOfService,
            Content = JsonSerializer.SerializeToElement(read.Content)
        };
        Assert.True((await _service.SaveDraftAsync(posted)).IsValid);
        _db.ChangeTracker.Clear();
        var original = (await _db.ClinicalNotes.SingleAsync()).ContentJson;
        var typed = await _db.ObjectiveMetrics.Where(m => m.NoteId == note.Id).ToListAsync();
        Assert.Equal(4, typed.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var metric = typed.Single(m => ObjectiveMetricDimensions.Key(m) == ObjectiveMetricDimensions.Key(rows[i]));
            Assert.Equal(i == 0 ? "108" : "", metric.Value);
            Assert.Equal(i == 0, metric.IsWNL);
            Assert.Equal((95 + i).ToString(), metric.PreviousValue);
            Assert.Equal("source.md", metric.ReferenceDocumentPath);
            Assert.Equal("v1", metric.ReferenceVersion);
        }
        var older = await _service.SaveDraftAsync(BuildRequest(patient.Id));
        Assert.False(older.IsValid);
        Assert.Equal(original, (await _db.ClinicalNotes.AsNoTracking().SingleAsync()).ContentJson);
    }

    [Fact]
    public async Task DailyRoundTrip_PreservesWnlOnlyObservationWithoutInferringDimensions()
    {
        var patient = await CreatePatientAsync();
        var request = BuildRequest(patient.Id);
        request.Content.MeasurementSchemaVersion = 1;
        request.Content.ObjectiveMeasures =
        [
            new()
            {
                Specificity = "Rotation",
                BodyPart = "Cervical",
                MeasureType = (int)ObjectiveMeasureType.ROM,
                IsWithinNormalLimits = true,
                BaselineValue = "41",
                Notes = "recorded reference",
                ReferenceDocumentPath = "fixture.md",
                ReferenceVersion = "v1"
            },
            new() { Specificity = "Empty placeholder", BodyPart = "Cervical", MeasureType = (int)ObjectiveMeasureType.ROM }
        ];
        Assert.True((await _service.SaveDraftAsync(request)).IsValid);
        var note = await _db.ClinicalNotes.SingleAsync();
        var daily = (await _service.GetByIdAsync(note.Id))!.Content;
        var observed = Assert.Single(daily.ObjectiveMeasures);
        Assert.True(observed.IsWithinNormalLimits);
        Assert.Equal("Rotation", observed.Specificity);
        Assert.True((await _service.SaveDraftAsync(new SaveDailyNoteJsonRequest
        {
            PatientId = patient.Id,
            DateOfService = request.DateOfService,
            Content = JsonSerializer.SerializeToElement(daily)
        })).IsValid);
        _db.ChangeTracker.Clear();
        var typed = await _db.ObjectiveMetrics.SingleAsync(m => m.NoteId == note.Id);
        var stored = await _db.ClinicalNotes.SingleAsync(n => n.Id == note.Id);
        var row = Assert.Single(JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(stored.ContentJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Objective.Metrics);
        Assert.True(typed.IsWNL && row.IsWithinNormalLimits);
        Assert.Equal(string.Empty, typed.Value);
        Assert.Equal(typed.Value, row.Value);
        Assert.Equal("41", typed.PreviousValue);
        Assert.Equal("recorded reference", typed.NormValue);
        Assert.Equal("fixture.md", typed.ReferenceDocumentPath);
        Assert.Equal("v1", typed.ReferenceVersion);
        Assert.Equal((typed.PreviousValue, typed.NormValue, typed.ReferenceDocumentPath, typed.ReferenceVersion),
            (row.PreviousValue, row.NormValue, row.ReferenceDocumentPath, row.ReferenceVersion));
        Assert.Null(typed.MotionMode);
        Assert.Null(row.MotionMode);
        Assert.Null(typed.Side);
        Assert.Null(row.Side);
    }

    [Theory]
    [InlineData("""{"schemaVersion":2,"objective":{"measurementSchemaVersion":1}}""")]
    [InlineData("""{"schemaVersion":2,"objective":{"measurementSchemaVersion":1,"metrics":[{"motionMode":"unknown"}]}}""")]
    [InlineData("""{"measurementSchemaVersion":1}""")]
    [InlineData("""{"measurementSchemaVersion":1,"objectiveMeasures":[{"motionMode":"unknown"}]}""")]
    public async Task DailyJson_RejectsIncompleteMeasurementsBeforeFirstSaveAndUpdate(string json)
    {
        var patient = await CreatePatientAsync();
        var valid = BuildRequest(patient.Id);
        var invalid = new SaveDailyNoteJsonRequest
        {
            PatientId = patient.Id,
            DateOfService = valid.DateOfService,
            Content = JsonSerializer.Deserialize<JsonElement>(json)
        };
        Assert.False((await _service.SaveDraftAsync(invalid)).IsValid);
        Assert.Empty(await _db.ClinicalNotes.ToListAsync());

        valid.Content.MeasurementSchemaVersion = 1;
        valid.Content.ObjectiveMeasures = [new() { MeasureType = (int)ObjectiveMeasureType.ROM, Specificity = "Flexion", BodyPart = "Knee", Side = "Left", MotionMode = RomMotionMode.Active, Value = "81" }];
        Assert.True((await _service.SaveDraftAsync(valid)).IsValid);
        var before = (await _db.ClinicalNotes.AsNoTracking().SingleAsync()).ContentJson;
        var rowId = (await _db.ObjectiveMetrics.AsNoTracking().SingleAsync()).Id;
        Assert.False((await _service.SaveDraftAsync(invalid)).IsValid);
        Assert.Equal(before, (await _db.ClinicalNotes.AsNoTracking().SingleAsync()).ContentJson);
        var after = await _db.ObjectiveMetrics.AsNoTracking().SingleAsync();
        Assert.Equal(rowId, after.Id);
        Assert.Equal("81", after.Value);
    }

}
