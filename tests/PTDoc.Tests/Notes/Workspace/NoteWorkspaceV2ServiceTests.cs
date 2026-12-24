using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using System.Collections.Immutable;
using System.Text.Json;
using PTDoc.Application.Compliance;
using PTDoc.Application.Intake;
using PTDoc.Application.Identity;
using PTDoc.Application.Notes.Content;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.Outcomes;
using PTDoc.Application.Services;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Compliance;
using PTDoc.Infrastructure.Data;
using PTDoc.Infrastructure.Data.Interceptors;
using PTDoc.Infrastructure.Notes.Workspace;
using PTDoc.Infrastructure.Outcomes;
using PTDoc.Infrastructure.ReferenceData;
using PTDoc.Infrastructure.Services;
using PTDoc.UI.Components.Notes.Models;
using PTDoc.UI.Services;
using Xunit;

namespace PTDoc.Tests.Notes.Workspace;

[Trait("Category", "CoreCi")]
public sealed class NoteWorkspaceV2ServiceTests : IDisposable
{
    private readonly ApplicationDbContext _context;
    private readonly NoteWorkspaceV2Service _service;

    public NoteWorkspaceV2ServiceTests()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"NoteWorkspaceV2_{Guid.NewGuid()}")
            .Options;

        _context = new ApplicationDbContext(options);
        _service = CreateService(_context);
    }

    private static NoteWorkspaceV2Service CreateService(ApplicationDbContext context, string role = Roles.PT,
        IAuditService? auditService = null)
    {
        var registry = new OutcomeMeasureRegistry();
        var intakeReferenceData = new IntakeReferenceDataCatalogService();
        var intakeBodyPartMapper = new IntakeBodyPartMapper(intakeReferenceData);
        var intakeDraftCanonicalizer = new IntakeDraftCanonicalizer(registry, intakeBodyPartMapper, intakeReferenceData);
        var catalogs = new WorkspaceReferenceCatalogService(registry);
        auditService ??= new AuditService(context);
        var rulesEngine = new RulesEngine(context, auditService);
        var validationService = new NoteSaveValidationService(context, rulesEngine, catalogs);
        var carryForwardService = new CarryForwardService(context);

        return new NoteWorkspaceV2Service(
            context,
            new TestIdentityContextAccessor(role),
            new TestTenantContextAccessor(),
            validationService,
            new PlanOfCareCalculator(),
            new AssessmentCompositionService(),
            new GoalManagementService(catalogs),
            registry,
            intakeReferenceData,
            intakeBodyPartMapper,
            intakeDraftCanonicalizer,
            carryForwardService,
            catalogs,
            auditService);
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandaloneOutcomeFirstSaves_ConflictAtomically_WhenBothPassedSourceSelection(bool secondWins)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var setup = new ApplicationDbContext(options);
        await setup.Database.EnsureCreatedAsync();
        var patient = new Patient { FirstName = "Synthetic", LastName = "OutcomeRace" };
        var questionnaire = PatientOutcomeRelease.Catalog.Single(q => q.Definition.InstrumentId == "lefs");
        var answers = questionnaire.Definition.Items.Select(item => new OutcomeAnswer(item.Id, OutcomeAnswerState.Answered, "2")).ToImmutableArray();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var submitted = DateTime.UtcNow.AddMinutes(-5);
        var source = new IntakeForm
        {
            PatientId = patient.Id,
            IsLocked = true,
            SubmittedAt = submitted,
            LastModifiedUtc = submitted.AddMinutes(1),
            ResponseJson = JsonSerializer.Serialize(new IntakeResponseDraft
            {
                PatientOutcomes = new()
                {
                    Choices = [questionnaire],
                    Responses = [new("lefs", questionnaire.Definition.Version, answers,
                        PatientOutcomeRelease.Registry.Score("lefs", questionnaire.Definition.Version, OutcomeAdministration.PatientReported, answers).Result)]
                }
            }, json)
        };
        setup.Patients.Add(patient);
        setup.IntakeForms.Add(source);
        await setup.SaveChangesAsync();
        var sourceVersion = source.LastModifiedUtc;
        var seed = (await CreateService(setup).GetEvaluationSeedAsync(patient.Id))!;
        NoteWorkspaceV2SaveRequest Request(bool reEvaluation) => new()
        {
            PatientId = patient.Id,
            NoteType = NoteType.Evaluation,
            IsReEvaluation = reEvaluation,
            DateOfService = DateTime.UtcNow.Date,
            Payload = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(JsonSerializer.Serialize(seed.Payload, json), json)!
        };

        var firstGate = new OutcomeSaveGate();
        var secondGate = new OutcomeSaveGate();
        // Exercise the production metadata interceptor with a non-advancing clock as well.
        var metadata = new SyncMetadataInterceptor(new TestIdentityContextAccessor(), new OutcomeFixedClock(sourceVersion));
        await using var first = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).AddInterceptors(metadata, firstGate).Options);
        await using var second = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).AddInterceptors(metadata, secondGate).Options);
        Task<NoteWorkspaceV2SaveResponse>? firstSave = null;
        Task<NoteWorkspaceV2SaveResponse>? secondSave = null;
        try
        {
            firstSave = CreateService(first).SaveAsync(Request(false));
            await firstGate.WaitForArrivalAsync(firstSave);
            secondSave = CreateService(second).SaveAsync(Request(true));
            await secondGate.WaitForArrivalAsync(secondSave);
            // Both requests have selected and validated the same source before either commits.
            var winnerGate = secondWins ? secondGate : firstGate;
            var loserGate = secondWins ? firstGate : secondGate;
            var winnerSave = secondWins ? secondSave : firstSave;
            var loserSave = secondWins ? firstSave : secondSave;
            winnerGate.Release.TrySetResult();
            Assert.True((await winnerSave).IsValid);
            loserGate.Release.TrySetResult();
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => loserSave);
        }
        finally
        {
            firstGate.Release.TrySetResult();
            secondGate.Release.TrySetResult();
            // Observe both operations before disposing their shared connection, including
            // when a save fails before reaching its gate or an assertion fails above.
            foreach (var pending in new[] { firstSave, secondSave })
            {
                if (pending is null) continue;
                try { await pending; }
                catch { /* Preserve the failure from the test body; cleanup only drains saves. */ }
            }
        }

        await using var verify = new ApplicationDbContext(options);
        var saved = Assert.Single(await verify.ClinicalNotes.AsNoTracking().ToListAsync());
        Assert.Equal(secondWins, saved.IsReEvaluation);
        var retained = await verify.IntakeForms.AsNoTracking().SingleAsync();
        Assert.True(retained.LastModifiedUtc > sourceVersion);
        Assert.Equal(submitted, retained.SubmittedAt);
        Assert.Equal(source.ResponseJson, retained.ResponseJson);
        Assert.Null(retained.EncounterNoteId);
        var snapshot = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(saved.ContentJson, json)!.IntakeOutcomes!;
        Assert.Equal(source.Id, snapshot.IntakeId);
        Assert.Equal(submitted, snapshot.AnswerVersionUtc);
        Assert.False((await CreateService(verify).SaveAsync(Request(false))).IsValid);
        Assert.Single(await verify.ClinicalNotes.AsNoTracking().ToListAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TenantlessStandaloneSave_UsesDestinationClinic(bool sameClinic, bool legacyPatient)
    {
        Guid? expectedClinic = legacyPatient ? null : Guid.NewGuid();
        var patient = new Patient { FirstName = "Synthetic", LastName = "ClinicSource", ClinicId = expectedClinic };
        var questionnaire = PatientOutcomeRelease.Catalog.Single(q => q.Definition.InstrumentId == "lefs");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var source = new IntakeForm
        {
            PatientId = patient.Id,
            ClinicId = sameClinic ? expectedClinic : Guid.NewGuid(),
            IsLocked = true,
            SubmittedAt = DateTime.UtcNow.AddMinutes(-5),
            LastModifiedUtc = DateTime.UtcNow.AddMinutes(-4),
            ResponseJson = JsonSerializer.Serialize(new IntakeResponseDraft
            {
                PatientOutcomes = new()
                {
                    Choices = [questionnaire],
                    Responses = [new("lefs", questionnaire.Definition.Version, [])]
                }
            }, json)
        };
        _context.Patients.Add(patient);
        _context.IntakeForms.Add(source);
        await _context.SaveChangesAsync();
        var originalVersion = source.LastModifiedUtc;
        var seed = (await _service.GetEvaluationSeedAsync(patient.Id))!;
        var result = await _service.SaveAsync(new()
        {
            PatientId = patient.Id,
            NoteType = NoteType.Evaluation,
            DateOfService = DateTime.UtcNow.Date,
            Payload = seed.Payload
        });
        Assert.Equal(sameClinic, result.IsValid);
        if (sameClinic)
        {
            var saved = Assert.Single(await _context.ClinicalNotes.AsNoTracking().ToListAsync());
            Assert.Equal(expectedClinic, saved.ClinicId);
            Assert.Equal(source.Id, result.Workspace!.Payload.IntakeOutcomes!.IntakeId);
        }
        else
        {
            Assert.Empty(await _context.ClinicalNotes.AsNoTracking().ToListAsync());
            Assert.Equal(originalVersion, (await _context.IntakeForms.AsNoTracking().SingleAsync()).LastModifiedUtc);
            Assert.False(_context.ChangeTracker.HasChanges());
        }
    }

    private sealed class OutcomeSaveGate : SaveChangesInterceptor
    {
        public TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task WaitForArrivalAsync(Task save)
        {
            // Propagate an early save failure instead of waiting for an unreachable gate.
            var completed = await Task.WhenAny(Arrived.Task, save);
            await completed;
            Assert.True(Arrived.Task.IsCompleted, "The save completed without reaching the outcome gate.");
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<ClinicalNote>().Any(entry => entry.State == EntityState.Added))
            {
                Arrived.TrySetResult();
                // The coordinator deliberately holds the loser until the winner finishes.
                // A wall-clock deadline here would test suite load, not database concurrency.
                await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            return result;
        }
    }

    private sealed class OutcomeFixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }

    [Fact]
    public async Task EncounterSeed_UsesOnlyMatchingSubmittedVersion_AndNeverSeedsAnUnrelatedNewNote()
    {
        var patient = new Patient { FirstName = "Synthetic", LastName = "Scoped" };
        var note = new ClinicalNote { PatientId = patient.Id, NoteType = NoteType.Evaluation, IsReEvaluation = true };
        var other = new ClinicalNote { PatientId = patient.Id, NoteType = NoteType.Evaluation };
        _context.Patients.Add(patient);
        _context.ClinicalNotes.AddRange(note, other);
        var intake = new IntakeForm
        {
            PatientId = patient.Id,
            EncounterNoteId = note.Id,
            EncounterIsReEvaluation = true,
            QuestionnaireDefinitionId = IntakeQuestionnaireDefinitions.EvaluationFullV1,
            // Already submitted evaluations can predate validation of insurance visit limits.
            ResponseJson = """{"intakeFlowVersion":2,"medicalHistoryNotes":"Matching visit history","totalVisitLimit":"-1"}""",
            IsLocked = false
        };
        _context.IntakeForms.Add(intake);
        await _context.SaveChangesAsync();
        Assert.Null(await _service.GetEncounterEvaluationSeedAsync(patient.Id, note.Id));
        intake.IsLocked = true;
        intake.SubmittedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        var seed = await _service.GetEncounterEvaluationSeedAsync(patient.Id, note.Id);
        Assert.Equal(intake.Id, seed!.SourceIntakeId);
        Assert.Equal(intake.Id, seed.Payload.SeedContext.SourceIntakeId);
        Assert.Null(await _service.GetEncounterEvaluationSeedAsync(patient.Id, other.Id));
        Assert.Null(await _service.GetEncounterEvaluationSeedAsync(Guid.NewGuid(), note.Id));
        Assert.Null(await _service.GetEvaluationSeedAsync(patient.Id));
        note.SignedUtc = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        Assert.Null(await _service.GetEncounterEvaluationSeedAsync(patient.Id, note.Id));
    }

    [Theory]
    [InlineData(false, null, "Unable to rise from chair without pushing off with hands")]
    [InlineData(true, null, "Unable to rise from chair without pushing off with hands")]
    [InlineData(false, FunctionalLimitationDisplayText.DifficultyV1, "Difficulty with: rise from chair without pushing off with hands")]
    [InlineData(true, FunctionalLimitationDisplayText.DifficultyV1, "Difficulty with: rise from chair without pushing off with hands")]
    public async Task EncounterEvaluationSeed_PreservesOtherDetailsAndConfirmedWording(bool reEvaluation, string? version, string expected)
    {
        var patient = new Patient { FirstName = "Synthetic", LastName = "Wording" };
        var note = new ClinicalNote { PatientId = patient.Id, NoteType = NoteType.Evaluation, IsReEvaluation = reEvaluation };
        var structured = new IntakeStructuredDataDto
        {
            OtherMedications = "Synthetic medication",
            OtherMedicalHistory = "Synthetic history",
            FunctionalLimitations = [new() { Id = "stable-chair-id", BodyPart = "Knee", Category = "Mobility & Transfers", Activity = "Unable to rise from chair without pushing off with hands", WordingVersion = version }]
        };
        var intake = new IntakeForm
        {
            PatientId = patient.Id,
            EncounterNoteId = note.Id,
            EncounterIsReEvaluation = reEvaluation,
            QuestionnaireDefinitionId = IntakeQuestionnaireDefinitions.EvaluationFullV1,
            IsLocked = true,
            SubmittedAt = DateTime.UtcNow,
            StructuredDataJson = IntakeStructuredDataJson.Serialize(structured),
            ResponseJson = JsonSerializer.Serialize(new IntakeResponseDraft { IntakeFlowVersion = 2, StructuredData = structured, MedicalHistoryNotes = "Existing surgery details" }, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        };
        var originalJson = intake.StructuredDataJson;
        _context.Patients.Add(patient);
        _context.ClinicalNotes.Add(note);
        _context.IntakeForms.Add(intake);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var seed = (await _service.GetEncounterEvaluationSeedAsync(patient.Id, note.Id))!;

        Assert.Contains(seed.Payload.Subjective.Medications, item => item.Name == "Synthetic medication");
        Assert.Contains("Synthetic history", seed.Payload.Subjective.Comorbidities);
        Assert.Equal("Existing surgery details", seed.Payload.Subjective.NarrativeContext.PatientHistorySummary);
        var limitation = Assert.Single(seed.Payload.Subjective.FunctionalLimitations);
        Assert.Equal("stable-chair-id", limitation.Id);
        Assert.Equal("Unable to rise from chair without pushing off with hands", limitation.Description);
        Assert.Equal(version, limitation.WordingVersion);
        Assert.Equal(expected, FunctionalLimitationDisplayText.Format(limitation.Description, limitation.WordingVersion));
        Assert.Equal(originalJson, (await _context.IntakeForms.AsNoTracking().SingleAsync()).StructuredDataJson);
        Assert.Equal("{}", (await _context.ClinicalNotes.AsNoTracking().SingleAsync()).ContentJson);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("Previously recorded setback details", false)]
    [InlineData(null, true)]
    public async Task ProgressEncounterSeed_PreservesDestinationSetbackDetails(string? setbackDetails, bool missingQuestionnaire)
    {
        var patient = new Patient { FirstName = "Synthetic", LastName = "Setback" };
        var originalPayload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.ProgressNote,
            ProgressQuestionnaire = missingQuestionnaire ? null! : new() { SetbackDetails = setbackDetails, AdditionalInformation = "Previous answer" }
        };
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            NoteType = NoteType.ProgressNote,
            ContentJson = JsonSerializer.Serialize(originalPayload)
        };
        var draft = new IntakeResponseDraft
        {
            IntakeFlowVersion = 2,
            VisitQuestionnaire = new()
            {
                CurrentPain = 3,
                Progress = new()
                {
                    HasSetbacksOrNewSymptoms = true,
                    SetbackDetails = "Untrusted visit field",
                    AdditionalInformation = "Current patient answer"
                }
            }
        };
        var intake = new IntakeForm
        {
            PatientId = patient.Id,
            EncounterNoteId = note.Id,
            QuestionnaireDefinitionId = IntakeQuestionnaireDefinitions.ProgressV1,
            IsLocked = true,
            SubmittedAt = DateTime.UtcNow,
            ResponseJson = JsonSerializer.Serialize(draft)
        };
        _context.Patients.Add(patient);
        _context.ClinicalNotes.Add(note);
        _context.IntakeForms.Add(intake);
        await _context.SaveChangesAsync();
        var originalNoteJson = note.ContentJson;
        var originalIntakeJson = intake.ResponseJson;

        var seed = await _service.GetEncounterEvaluationSeedAsync(patient.Id, note.Id);

        Assert.NotNull(seed);
        Assert.Equal(setbackDetails, seed.Payload.ProgressQuestionnaire.SetbackDetails);
        Assert.True(seed.Payload.ProgressQuestionnaire.HasSetbacksOrNewSymptoms);
        Assert.Equal("Current patient answer", seed.Payload.ProgressQuestionnaire.AdditionalInformation);
        Assert.Equal(3, seed.Payload.ProgressQuestionnaire.CurrentPainLevel);
        var mapper = new NoteWorkspacePayloadMapper(new IntakeReferenceDataCatalogService(), new OutcomeMeasureRegistry());
        var mapped = mapper.MapToUiPayload(seed.Payload);
        Assert.Equal(setbackDetails, mapped.ProgressSubjective.SetbackDetails);
        Assert.Equal(setbackDetails, mapper.MapToV2Payload(mapped, NoteType.ProgressNote).ProgressQuestionnaire.SetbackDetails);
        Assert.Equal(originalNoteJson, (await _context.ClinicalNotes.AsNoTracking().SingleAsync(n => n.Id == note.Id)).ContentJson);
        Assert.Equal(originalIntakeJson, (await _context.IntakeForms.AsNoTracking().SingleAsync(i => i.Id == intake.Id)).ResponseJson);
    }

    [Fact]
    public async Task ProgressImport_OldIssuedStairsSnapshotCanBeSavedAndReopenedWithoutPromotingStairs()
    {
        var patient = new Patient { FirstName = "Synthetic", LastName = "Cedar", ClinicId = Guid.NewGuid() };
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            NoteType = NoteType.ProgressNote,
            DateOfService = DateTime.UtcNow,
            NoteStatus = NoteStatus.Draft
        };
        var stairs = new ProgressActivityReference("stairs", BodyPart.Knee, "Stairs", "Mobility", "v1", note.Id);
        note.ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.ProgressNote,
            ProgressQuestionnaire = new()
            {
                PercentImproved = 37.5m,
                SetbackDetails = "Preserve",
                Activities = new() { NewlyDifficult = [stairs] }
            }
        });
        var intake = new IntakeForm
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            EncounterNoteId = note.Id,
            QuestionnaireDefinitionId = IntakeQuestionnaireDefinitions.ProgressV1,
            IsLocked = true,
            SubmittedAt = DateTime.UtcNow,
            ResponseJson = JsonSerializer.Serialize(new IntakeResponseDraft
            {
                IntakeFlowVersion = 2,
                VisitQuestionnaire = new()
                {
                    CurrentPain = 3,
                    Progress = new()
                    {
                        PercentImproved = 42.5m,
                        AdditionalInformation = "Cedar Progress intake 35",
                        Activities = new() { Baseline = [stairs] }
                    }
                }
            })
        };
        var locked = intake.ResponseJson;
        _context.AddRange(patient, note, intake);
        await _context.SaveChangesAsync();

        var seed = await _service.GetEncounterEvaluationSeedAsync(patient.Id, note.Id);
        Assert.NotNull(seed);
        var saved = await _service.SaveAsync(new()
        {
            NoteId = note.Id,
            PatientId = patient.Id,
            NoteType = note.NoteType,
            DateOfService = note.DateOfService,
            ExpectedLastModifiedUtc = note.LastModifiedUtc,
            Payload = seed.Payload
        });
        Assert.True(saved.IsValid, string.Join(", ", saved.Errors));
        _context.ChangeTracker.Clear();
        var reopened = await _context.ClinicalNotes.AsNoTracking().SingleAsync();
        var progress = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(reopened.ContentJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!.ProgressQuestionnaire;
        Assert.Equal(42.5m, progress.PercentImproved);
        Assert.Equal("Preserve", progress.SetbackDetails);
        Assert.Equal("Cedar Progress intake 35", progress.AdditionalInformation);
        Assert.Empty(progress.Activities!.Baseline);
        Assert.Equal(stairs, Assert.Single(progress.Activities.NewlyDifficult));
        Assert.Equal(locked, (await _context.IntakeForms.AsNoTracking().SingleAsync()).ResponseJson);
    }

    [Fact]
    public void CurrentVisit_ReviewedProgress_PreservesNewActivitiesAndBaselineWithoutPromotingThem()
    {
        var noteId = Guid.NewGuid();
        var old = ProgressActivityTracking.RecordedActivity(BodyPart.Knee, "Walk", "Mobility", Guid.NewGuid());
        var stairs = new ProgressActivityReference("stairs", BodyPart.Knee, "Stairs", "Mobility", "v1", noteId);
        var bike = new ProgressActivityReference("bike", BodyPart.Knee, "Bike", "Mobility", "v1");
        var destination = new NoteWorkspaceV2Payload
        {
            ProgressQuestionnaire = new()
            {
                PercentImproved = 37.5m,
                Activities = new() { Baseline = [old], NewlyDifficult = [stairs], SameIds = [old.Id] }
            }
        };
        var issued = ProgressActivityTracking.ForCurrentVisit(destination, noteId);
        Assert.Equal(old, Assert.Single(issued.Baseline));
        Assert.Empty(issued.SameIds);
        var reviewed = new WorkspaceProgressNoteQuestionnaireV2
        {
            PercentImproved = 42.5m,
            Activities = new() { Baseline = [old, stairs], ImprovedIds = [old.Id], NewlyDifficult = [bike] }
        };
        var merged = ProgressActivityTracking.MergeReviewed(destination, noteId, reviewed);
        Assert.Equal(old, Assert.Single(merged.Baseline));
        Assert.Equal(new[] { stairs, bike }, merged.NewlyDifficult);
        Assert.Empty(merged.SameIds);
        Assert.Contains(old.Id, merged.ImprovedIds);
        Assert.Single(destination.ProgressQuestionnaire.Activities!.SameIds);
        var before = JsonSerializer.Serialize(destination);
        var copy = new NoteWorkspaceV2Payload
        {
            ProgressQuestionnaire = new() { PercentImproved = 42.5m, Activities = merged }
        };
        ProgressActivityTracking.ValidateJsonWrite(before, JsonSerializer.Serialize(copy));
        Assert.Equal(3, ProgressActivityTracking.BaselineFrom(copy, noteId).Baseline.Count);
        reviewed.Activities!.WorseIds.Add(stairs.Id);
        Assert.Throws<ProgressIntakeConflictException>(() => ProgressActivityTracking.MergeReviewed(destination, noteId, reviewed));
        Assert.Equal(before, JsonSerializer.Serialize(destination));
    }

    [Fact]
    public async Task SharedProgressWriteValidator_RejectsUnknownCatalogIdsAndReplacesClientSuppliedLabels()
    {
        var patient = new Patient { Id = Guid.NewGuid(), ClinicId = Guid.NewGuid(), FirstName = "Synthetic", LastName = "Shared" };
        _context.Patients.Add(patient); await _context.SaveChangesAsync();
        var catalog = new WorkspaceReferenceCatalogService(new OutcomeMeasureRegistry()).GetBodyRegionCatalog(BodyPart.Knee);
        var canonical = ProgressActivityTracking.CatalogOptions(catalog).First();
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.ProgressNote,
            Objective = new() { PrimaryBodyPart = BodyPart.Knee },
            ProgressQuestionnaire = new() { Activities = new() { NewlyDifficult = [canonical with { Id = "unknown" }] } }
        };
        var noteId = Guid.NewGuid();
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ProgressActivityWriteValidator.PrepareJsonAsync(
            _context, null, patient.Id, noteId, JsonSerializer.Serialize(payload, options), default));
        payload.ProgressQuestionnaire.Activities!.NewlyDifficult = [canonical with { Description = "Untrusted display", SourceVersion = "untrusted" }];
        var result = await ProgressActivityWriteValidator.PrepareJsonAsync(_context, null, patient.Id, noteId, JsonSerializer.Serialize(payload, options), default);
        var restored = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(result, options)!;
        var activity = Assert.Single(restored.ProgressQuestionnaire.Activities!.NewlyDifficult);
        Assert.Equal(canonical.Description, activity.Description); Assert.Equal(canonical.SourceVersion, activity.SourceVersion);
        Assert.Equal(noteId, activity.SourceNoteId);
    }

    [Fact]
    public async Task ProgressSeed_CannotReferenceAnUnrelatedOrMissingSignedNote()
    {
        var patient = new Patient { Id = Guid.NewGuid(), ClinicId = Guid.NewGuid(), FirstName = "Synthetic", LastName = "Scope" };
        _context.Patients.Add(patient); await _context.SaveChangesAsync();
        var payload = new NoteWorkspaceV2Payload
        {
            SeedContext = new() { SourceNoteId = Guid.NewGuid() },
            ProgressQuestionnaire = new() { Activities = new() }
        };
        var result = await _service.SaveAsync(new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            NoteType = NoteType.ProgressNote,
            DateOfService = DateTime.UtcNow.Date,
            Payload = payload
        });
        Assert.False(result.IsValid); Assert.Contains(result.Errors, e => e.Contains("accessible signed note"));
        Assert.Empty(_context.ClinicalNotes);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public async Task ProgressPercent_OutOfRangeIsRejectedBeforeSaving(int percent)
    {
        var patient = new Patient { Id = Guid.NewGuid(), ClinicId = Guid.NewGuid(), FirstName = "Synthetic", LastName = "Progress" };
        _context.Patients.Add(patient); await _context.SaveChangesAsync();
        var result = await _service.SaveAsync(new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            NoteType = NoteType.ProgressNote,
            DateOfService = DateTime.UtcNow.Date,
            Payload = new() { ProgressQuestionnaire = new() { PercentImproved = percent } }
        });
        Assert.False(result.IsValid); Assert.Contains(result.Errors, e => e.Contains("between 0 and 100"));
        Assert.Empty(_context.ClinicalNotes);
    }

    [Theory]
    [InlineData(NoteType.Daily)]
    [InlineData(NoteType.ProgressNote)]
    public async Task ReEvaluationComparison_OnlyShowsSignedClinicalContextThroughVisitDate(NoteType priorType)
    {
        var patient = new Patient { ClinicId = Guid.NewGuid(), FirstName = "Synthetic", LastName = "Return" };
        var visit = new DateTime(2026, 4, 15, 12, 0, 0, DateTimeKind.Utc);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        ClinicalNote AddNote(NoteType type, int days)
        {
            var payload = new NoteWorkspaceV2Payload { NoteType = type };
            payload.Assessment.AssessmentNarrative = $"Assessment at {days}";
            payload.Subjective.CurrentLevelOfFunction = "Earlier intake response";
            payload.SeedContext.SourceIntakeId = Guid.NewGuid();
            payload.ProgressQuestionnaire.GoalProgress = "Somewhat";
            payload.Assessment.Goals.Add(new() { Description = "Walk independently", Status = GoalStatus.Met });
            payload.DailyTreatment.ResponseToTreatment = "Treatment response";
            payload.Objective.Metrics.Add(new() { BodyPart = BodyPart.Knee, Name = "Flexion", Value = "80", Unit = "degrees" });
            var note = new ClinicalNote
            {
                PatientId = patient.Id,
                ClinicId = patient.ClinicId,
                NoteType = type,
                NoteStatus = NoteStatus.Signed,
                DateOfService = visit.AddDays(days),
                ContentJson = JsonSerializer.Serialize(payload, json)
            };
            _context.ClinicalNotes.Add(note);
            return note;
        }

        _context.Patients.Add(patient);
        AddNote(NoteType.Evaluation, -20);
        AddNote(NoteType.ProgressNote, -15);
        var baseline = AddNote(NoteType.Evaluation, -10);
        AddNote(NoteType.Evaluation, -9).IsReEvaluation = true;
        AddNote(priorType == NoteType.Daily ? NoteType.ProgressNote : NoteType.Daily, -8);
        var prior = AddNote(priorType, -7);
        AddNote(NoteType.Daily, -6).NoteStatus = NoteStatus.Draft;
        AddNote(NoteType.ProgressNote, -5).IsAddendum = true;
        AddNote(NoteType.Daily, -4).PatientId = Guid.NewGuid();
        AddNote(NoteType.ProgressNote, -3).ClinicId = Guid.NewGuid();
        AddNote(NoteType.Daily, 1);
        AddNote(NoteType.Evaluation, 2);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var beforeRead = DateTime.UtcNow;
        var result = await _service.GetReEvaluationComparisonAsync(patient.Id, DateOnly.FromDateTime(visit));
        Assert.NotNull(result);
        Assert.Equal(baseline.Id, result.Baseline!.NoteId);
        Assert.Equal("Assessment at -10", result.Baseline.Assessment);
        Assert.Contains("Flexion 80 degrees", Assert.Single(result.Baseline.Measurements));
        Assert.Equal(prior.Id, result.PriorStatus!.NoteId);
        Assert.Equal(priorType == NoteType.Daily ? "Treatment response" : null, result.PriorStatus.TreatmentResponse);
        Assert.Equal("Walk independently (Met)", Assert.Single(result.PriorStatus.Goals));
        Assert.DoesNotContain("Somewhat", JsonSerializer.Serialize(result));
        Assert.DoesNotContain("Earlier intake response", JsonSerializer.Serialize(result));
        Assert.DoesNotContain("Intake", JsonSerializer.Serialize(result));
        Assert.Empty(_context.ChangeTracker.Entries<ClinicalNote>());

        var audit = await _context.AuditLogs.AsNoTracking().SingleAsync(a => a.EventType == "ReEvaluationComparisonViewed");
        Assert.Equal(new TestIdentityContextAccessor().GetCurrentUserId(), audit.UserId);
        Assert.Equal(nameof(Patient), audit.EntityType);
        Assert.Equal(patient.Id, audit.EntityId);
        Assert.InRange(audit.TimestampUtc, beforeRead, DateTime.UtcNow);
        using var metadata = JsonDocument.Parse(audit.MetadataJson);
        Assert.Equal(new[] { "ClinicId", "NoteIds" },
            metadata.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(name => name));
        Assert.Equal(patient.ClinicId, metadata.RootElement.GetProperty("ClinicId").GetGuid());
        Assert.Equal(new[] { baseline.Id, prior.Id },
            metadata.RootElement.GetProperty("NoteIds").EnumerateArray().Select(id => id.GetGuid()));

        var atBaseline = await _service.GetReEvaluationComparisonAsync(patient.Id, DateOnly.FromDateTime(baseline.DateOfService));
        Assert.Equal(baseline.Id, atBaseline!.Baseline!.NoteId);
        Assert.Null(atBaseline.PriorStatus);
        Assert.Null(await _service.GetReEvaluationComparisonAsync(Guid.NewGuid(), DateOnly.FromDateTime(visit)));
        var second = await _context.AuditLogs.AsNoTracking()
            .SingleAsync(a => a.EventType == "ReEvaluationComparisonViewed" && a.Id != audit.Id);
        using var baselineMetadata = JsonDocument.Parse(second.MetadataJson);
        Assert.Equal(baseline.Id, Assert.Single(baselineMetadata.RootElement.GetProperty("NoteIds").EnumerateArray()).GetGuid());
    }

    [Fact]
    public async Task ReEvaluationComparison_DoesNotReturnSignedHistoryWhenAuditFails()
    {
        var patient = new Patient { ClinicId = Guid.NewGuid(), FirstName = "Synthetic", LastName = "Audit" };
        var baseline = new ClinicalNote
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            NoteType = NoteType.Evaluation,
            NoteStatus = NoteStatus.Signed,
            DateOfService = DateTime.UtcNow
        };
        _context.AddRange(patient, baseline);
        await _context.SaveChangesAsync();
        var audit = new Mock<IAuditService>();
        var failure = new DbUpdateException("Audit unavailable");
        audit.Setup(a => a.LogRuleEvaluationAsync(It.IsAny<AuditEvent>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var service = CreateService(_context, auditService: audit.Object);

        var error = await Assert.ThrowsAsync<DbUpdateException>(() =>
            service.GetReEvaluationComparisonAsync(patient.Id, DateOnly.FromDateTime(baseline.DateOfService)));
        Assert.Same(failure, error);
    }

    [Fact]
    public async Task ProgressActivityHistory_CarriesNewCatalogActivityIntoNextVisitWithoutChangingSignedSource()
    {
        var patient = new Patient { Id = Guid.NewGuid(), ClinicId = Guid.NewGuid(), FirstName = "Synthetic", LastName = "Progress" };
        var catalogs = new WorkspaceReferenceCatalogService(new OutcomeMeasureRegistry());
        var selected = ProgressActivityTracking.CatalogOptions(catalogs.GetBodyRegionCatalog(BodyPart.Knee)).First();
        var baseline = new ProgressActivityReference("recorded-knee", BodyPart.Knee, "Previously recorded activity", "Function", "recorded");
        var payload = new NoteWorkspaceV2Payload { NoteType = NoteType.ProgressNote };
        payload.Objective.PrimaryBodyPart = BodyPart.Knee;
        payload.ProgressQuestionnaire = new()
        {
            PercentImproved = 45.5m,
            Activities = new()
            { Baseline = [baseline], ImprovedIds = [baseline.Id], NewlyDifficult = [selected] }
        };
        payload.Plan.TreatmentFrequencyDaysPerWeek = [3];
        var source = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            NoteType = NoteType.ProgressNote,
            NoteStatus = NoteStatus.Signed,
            SignatureHash = "synthetic",
            DateOfService = DateTime.UtcNow.AddDays(-1).Date,
            SignedUtc = DateTime.UtcNow.AddDays(-1),
            ContentJson = JsonSerializer.Serialize(payload)
        };
        _context.Patients.Add(patient); _context.ClinicalNotes.Add(source); await _context.SaveChangesAsync();
        var original = source.ContentJson;
        var seed = await _service.GetCarryForwardSeedAsync(patient.Id, NoteType.ProgressNote);
        Assert.NotNull(seed);
        Assert.Equal(2, seed!.Payload.ProgressQuestionnaire.Activities!.Baseline.Count);
        Assert.Contains(seed.Payload.ProgressQuestionnaire.Activities.Baseline, a => a.Id == selected.Id);
        Assert.Empty(seed.Payload.ProgressQuestionnaire.Activities.ImprovedIds);
        Assert.Empty(seed.Payload.ProgressQuestionnaire.Activities.NewlyDifficult);
        Assert.Null(seed.Payload.ProgressQuestionnaire.PercentImproved);
        seed.Payload.ProgressQuestionnaire.PercentImproved = 100;
        seed.Payload.ProgressQuestionnaire.Activities.WorseIds.Add(selected.Id);
        seed.Payload.Plan.TreatmentFrequencyDaysPerWeek = [2];
        var result = await _service.SaveAsync(new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            NoteType = NoteType.ProgressNote,
            DateOfService = DateTime.UtcNow.Date,
            Payload = seed.Payload
        });
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        var loaded = await _service.LoadAsync(patient.Id, result.Workspace!.NoteId);
        Assert.Equal(100, loaded!.Payload.ProgressQuestionnaire.PercentImproved);
        Assert.Contains(selected.Id, loaded.Payload.ProgressQuestionnaire.Activities!.WorseIds);
        Assert.Equal(new[] { 2 }, loaded.Payload.Plan.TreatmentFrequencyDaysPerWeek);
        Assert.Equal(original, source.ContentJson);
        var dailySeed = await _service.GetCarryForwardSeedAsync(patient.Id, NoteType.Daily);
        var daily = await _service.SaveAsync(new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow.Date,
            Payload = dailySeed!.Payload
        });
        Assert.True(daily.IsValid, string.Join("; ", daily.Errors));
        Assert.Equal(45.5m, daily.Workspace!.Payload.ProgressQuestionnaire.PercentImproved);
        Assert.Single(daily.Workspace.Payload.ProgressQuestionnaire.Activities!.NewlyDifficult);
        var legacy = loaded.Payload; legacy.ProgressQuestionnaire.Activities = null;
        var rejected = await _service.SaveAsync(new NoteWorkspaceV2SaveRequest
        {
            NoteId = result.Workspace!.NoteId,
            PatientId = patient.Id,
            ExpectedLastModifiedUtc = loaded.LastModifiedUtc,
            NoteType = NoteType.ProgressNote,
            DateOfService = DateTime.UtcNow.Date,
            Payload = legacy
        });
        Assert.False(rejected.IsValid); Assert.Contains(rejected.Errors, e => e.Contains("compatible client"));
    }

    [Fact]
    public async Task ExistingProgressVisit_KeepsOriginalIntentAndCannotBeRelabeledByPta()
    {
        var patient = new Patient { FirstName = "Synthetic", LastName = "Prior", ClinicId = Guid.NewGuid() };
        var appointment = new Appointment
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            AppointmentType = AppointmentType.ReEvaluation,
            StartTimeUtc = DateTime.UtcNow,
            EndTimeUtc = DateTime.UtcNow.AddMinutes(30)
        };
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            AppointmentId = appointment.Id,
            DateOfService = DateTime.UtcNow,
            NoteType = NoteType.ProgressNote,
            ContentJson = "{}"
        };
        _context.AddRange(patient, appointment, note);
        await _context.SaveChangesAsync();
        var pta = CreateService(_context, Roles.PTA);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => pta.SaveAsync(new()
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            NoteType = NoteType.Daily,
            DateOfService = note.DateOfService
        }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => pta.SaveAsync(new()
        {
            PatientId = patient.Id,
            AppointmentId = appointment.Id,
            NoteType = NoteType.Evaluation,
            DateOfService = note.DateOfService,
            IsReEvaluation = true
        }));
        var saved = await _service.SaveAsync(new()
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            AppointmentId = appointment.Id,
            NoteType = NoteType.ProgressNote,
            DateOfService = note.DateOfService,
            Payload = new()
        });
        Assert.True(saved.IsValid, string.Join(", ", saved.Errors));
        var existing = await _context.ClinicalNotes.AsNoTracking().SingleAsync();
        Assert.Equal(note.Id, existing.Id);
        Assert.Equal(NoteType.ProgressNote, existing.NoteType);
        Assert.False(existing.IsReEvaluation);
    }

    [Theory]
    [InlineData(AppointmentType.ReEvaluation, NoteType.ProgressNote, false)]
    [InlineData(AppointmentType.ReEvaluation, NoteType.Evaluation, false)]
    [InlineData(AppointmentType.InitialEvaluation, NoteType.Evaluation, true)]
    public async Task NewVisit_RejectsMismatchedReEvaluationIntent(AppointmentType type, NoteType noteType, bool reevaluation)
    {
        var patient = new Patient { FirstName = "Synthetic", LastName = "Visit", ClinicId = Guid.NewGuid() };
        var appointment = new Appointment
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            AppointmentType = type,
            StartTimeUtc = DateTime.UtcNow,
            EndTimeUtc = DateTime.UtcNow.AddMinutes(30)
        };
        _context.AddRange(patient, appointment);
        await _context.SaveChangesAsync();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SaveAsync(new()
        {
            PatientId = patient.Id,
            AppointmentId = appointment.Id,
            DateOfService = DateTime.UtcNow,
            NoteType = noteType,
            IsReEvaluation = reevaluation
        }));
        Assert.Contains("does not match the appointment", error.Message);
        Assert.Empty(_context.ClinicalNotes);
    }

    [Fact]
    public async Task SaveAsync_PersistsWorkspaceSnapshotAndLegacyBillingFields()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Test",
            LastName = "Patient",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };
        _context.Patients.Add(patient);

        var appointment = new Appointment
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            ClinicalId = Guid.NewGuid(),
            StartTimeUtc = new DateTime(2026, 3, 30, 17, 0, 0, DateTimeKind.Utc),
            EndTimeUtc = new DateTime(2026, 3, 30, 17, 45, 0, DateTimeKind.Utc),
            AppointmentType = AppointmentType.ReEvaluation,
            Status = AppointmentStatus.CheckedIn
        };
        _context.Appointments.Add(appointment);

        var priorNote = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            NoteType = NoteType.Evaluation,
            DateOfService = new DateTime(2026, 3, 1),
            ContentJson = "{}",
            LastModifiedUtc = DateTime.UtcNow
        };
        priorNote.ObjectiveMetrics.Add(new ObjectiveMetric
        {
            NoteId = priorNote.Id,
            BodyPart = BodyPart.Cervical,
            MetricType = MetricType.ROM,
            Value = "40 degrees"
        });
        _context.ClinicalNotes.Add(priorNote);

        await _context.SaveChangesAsync();

        var saveRequest = new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            AppointmentId = appointment.Id,
            DateOfService = new DateTime(2026, 3, 30),
            NoteType = NoteType.Evaluation,
            IsReEvaluation = true,
            Payload = new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Evaluation,
                Subjective = new WorkspaceSubjectiveV2
                {
                    FunctionalLimitations =
                    [
                        new FunctionalLimitationEntryV2
                        {
                            BodyPart = BodyPart.Cervical,
                            Category = "Mobility",
                            Description = "Unable to turn head fully to look over shoulder while driving"
                        }
                    ],
                    NarrativeContext = new SubjectNarrativeContextV2
                    {
                        ChiefComplaint = "Neck pain with driving"
                    }
                },
                Objective = new WorkspaceObjectiveV2
                {
                    PrimaryBodyPart = BodyPart.Cervical,
                    Metrics =
                    [
                        new ObjectiveMetricInputV2
                        {
                            BodyPart = BodyPart.Cervical,
                            MetricType = MetricType.ROM,
                            Value = "50 degrees"
                        }
                    ],
                    OutcomeMeasures =
                    [
                        new OutcomeMeasureEntryV2
                        {
                            MeasureType = OutcomeMeasureType.NeckDisabilityIndex,
                            Score = 22,
                            RecordedAtUtc = new DateTime(2026, 3, 30, 12, 0, 0, DateTimeKind.Utc)
                        }
                    ],
                    SpecialTests =
                    [
                        new SpecialTestResultV2
                        {
                            Name = "Spurling",
                            Side = "Right",
                            Result = "Positive",
                            Notes = "Reproduces right-sided neck pain"
                        }
                    ],
                    PostureObservation = new PostureObservationV2
                    {
                        Findings = ["Forward head posture"],
                        Other = "Rounded shoulders"
                    },
                    PalpationObservation = new PalpationObservationV2
                    {
                        TenderMuscles = ["Upper trapezius"]
                    }
                },
                Assessment = new WorkspaceAssessmentV2
                {
                    Goals =
                    [
                        new WorkspaceGoalEntryV2
                        {
                            Description = "Patient will rotate head >=60 degrees to check over shoulder while seated within 3 weeks.",
                            Category = "Mobility",
                            Status = GoalStatus.Active
                        }
                    ]
                },
                Plan = new WorkspacePlanV2
                {
                    TreatmentFrequencyDaysPerWeek = [2],
                    TreatmentDurationWeeks = [6],
                    TreatmentFocuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    {
                        "Cervical joint mobility",
                        "Deep neck flexor activation"
                    },
                    SelectedCptCodes =
                    [
                        new PlannedCptCodeV2
                        {
                            Code = "97110",
                            Description = "Therapeutic exercises",
                            Units = 2,
                            Modifiers = ["GP"],
                            ModifierOptions = ["GP", "KX", "CQ"],
                            SuggestedModifiers = ["GP"],
                            ModifierSource = "Commonly used CPT codes and modifiers.md"
                        }
                    ]
                }
            }
        };

        var saved = await _service.SaveAsync(saveRequest);
        Assert.True(saved.IsValid);
        Assert.NotNull(saved.Workspace);

        var workspace = saved.Workspace!;
        var reloaded = await _service.LoadAsync(patient.Id, workspace.NoteId);

        Assert.NotNull(reloaded);
        Assert.NotEqual(Guid.Empty, workspace.NoteId);
        Assert.Single(_context.OutcomeMeasureResults.Where(result => result.NoteId == workspace.NoteId));
        Assert.Single(_context.PatientGoals.Where(goal => goal.PatientId == patient.Id));

        var persistedNote = await _context.ClinicalNotes.FirstAsync(note => note.Id == workspace.NoteId);
        Assert.Equal(appointment.Id, persistedNote.AppointmentId);
        Assert.Contains("97110", persistedNote.CptCodesJson);
        Assert.Contains("\"GP\"", persistedNote.CptCodesJson);
        Assert.Contains("\"schemaVersion\":2", persistedNote.ContentJson);
        Assert.True(persistedNote.IsReEvaluation);
        Assert.False(string.IsNullOrWhiteSpace(workspace.Payload.Plan.PlanOfCareNarrative));
        Assert.True(reloaded.IsReEvaluation);

        var currentMetric = Assert.Single(reloaded!.Payload.Objective.Metrics);
        Assert.Null(currentMetric.PreviousValue); // Unclassified legacy rows do not identify a comparable movement.
        Assert.Equal(2, reloaded.Payload.Plan.TreatmentFrequencyDaysPerWeek.Single());
        Assert.Equal(6, reloaded.Payload.Plan.TreatmentDurationWeeks.Single());

        var outcomeMeasure = Assert.Single(reloaded.Payload.Objective.OutcomeMeasures);
        Assert.Equal(OutcomeMeasureType.NeckDisabilityIndex, outcomeMeasure.MeasureType);
        Assert.Equal(5d, outcomeMeasure.MinimumDetectableChange);
        var specialTest = Assert.Single(reloaded.Payload.Objective.SpecialTests);
        Assert.Equal("Spurling", specialTest.Name);
        Assert.Equal("Right", specialTest.Side);
        Assert.Equal("Positive", specialTest.Result);
        Assert.Equal("Reproduces right-sided neck pain", specialTest.Notes);
        Assert.Contains("Forward head posture", reloaded.Payload.Objective.PostureObservation.Findings);
        Assert.Equal("Rounded shoulders", reloaded.Payload.Objective.PostureObservation.Other);
        Assert.Contains("Upper trapezius", reloaded.Payload.Objective.PalpationObservation.TenderMuscles);
        var cptEntry = Assert.Single(reloaded.Payload.Plan.SelectedCptCodes);
        Assert.Equal(["GP"], cptEntry.Modifiers);
        Assert.Equal(["CQ", "GP", "KX"], cptEntry.ModifierOptions.OrderBy(value => value).ToArray());
        Assert.Equal(["GP"], cptEntry.SuggestedModifiers);
        Assert.Equal("docs/clinicrefdata/Commonly used CPT codes and modifiers.md", cptEntry.ModifierSource);
    }

    [Fact]
    public async Task SaveAsync_DryNeedlingPayload_CannotPersistBillableCptData()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Dry",
            LastName = "Needling",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();

        var saved = await _service.SaveAsync(new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            DateOfService = new DateTime(2026, 7, 27),
            NoteType = NoteType.Daily,
            Payload = new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Daily,
                DryNeedling = new WorkspaceDryNeedlingV2
                {
                    BillingDesignation = "Billable",
                    DateOfTreatment = new DateTime(2026, 7, 27),
                    Location = "Hip",
                    NeedlingType = "Deep dry needling"
                },
                Objective = new WorkspaceObjectiveV2
                {
                    ExerciseRows =
                    [
                        new ExerciseRowV2
                        {
                            SuggestedExercise = "Hip mobility",
                            CptCode = "97110",
                            CptDescription = "Therapeutic exercise",
                            TimeMinutes = 15
                        }
                    ]
                },
                Plan = new WorkspacePlanV2
                {
                    SelectedCptCodes =
                    [
                        new PlannedCptCodeV2
                        {
                            Code = "97140",
                            Description = "Manual therapy",
                            Units = 1,
                            Minutes = 15
                        }
                    ],
                    GeneralInterventions =
                    [
                        new GeneralInterventionEntryV2
                        {
                            Name = "Manual therapy",
                            CptCode = "97140",
                            CptDescription = "Manual therapy",
                            TimeMinutes = 15
                        }
                    ]
                }
            }
        });

        Assert.True(saved.IsValid);
        Assert.NotNull(saved.Workspace);
        Assert.Equal(DryNeedlingBillingPolicy.NonBillableDesignation, saved.Workspace!.Payload.DryNeedling!.BillingDesignation);
        Assert.Empty(saved.Workspace.Payload.Plan.SelectedCptCodes);
        Assert.Null(saved.Workspace.Payload.Objective.ExerciseRows.Single().CptCode);
        Assert.Null(saved.Workspace.Payload.Plan.GeneralInterventions.Single().CptCode);

        var stored = await _context.ClinicalNotes
            .AsNoTracking()
            .SingleAsync(note => note.Id == saved.Workspace.NoteId);
        Assert.Equal("[]", stored.CptCodesJson);
        Assert.Equal(0, stored.TotalTreatmentMinutes);
        Assert.DoesNotContain("97140", stored.ContentJson, StringComparison.Ordinal);
        Assert.Contains("\"billingDesignation\":\"Non-billable\"", stored.ContentJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AdditionalFunctionalLimitations_RoundTripsThroughUiMapperDatabaseAndReload()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Roundtrip",
            LastName = "Patient",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();
        var mapper = new NoteWorkspacePayloadMapper(
            new IntakeReferenceDataCatalogService(),
            new OutcomeMeasureRegistry());
        const string exactValue = "Unable to carry laundry upstairs for more than one trip; 18 lb basket.";
        var uiPayload = new NoteWorkspacePayload
        {
            WorkspaceNoteType = "Evaluation Note",
            StructuredPayload = new NoteWorkspaceV2Payload { NoteType = NoteType.Evaluation },
            Subjective = new SubjectiveVm { AdditionalFunctionalLimitations = exactValue },
            Objective = new ObjectiveVm(),
            Assessment = new AssessmentWorkspaceVm(),
            Plan = new PlanVm()
        };

        var saved = await _service.SaveAsync(new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            DateOfService = new DateTime(2026, 7, 11),
            NoteType = NoteType.Evaluation,
            Payload = mapper.MapToV2Payload(uiPayload, NoteType.Evaluation)
        });

        Assert.True(saved.IsValid);
        Assert.NotNull(saved.Workspace);
        var reloaded = await _service.LoadAsync(patient.Id, saved.Workspace!.NoteId);
        Assert.NotNull(reloaded);
        var reloadedUi = mapper.MapToUiPayload(reloaded!.Payload);
        Assert.Equal(exactValue, reloaded.Payload.Subjective.AdditionalFunctionalLimitations);
        Assert.Equal(exactValue, reloadedUi.Subjective.AdditionalFunctionalLimitations);
        var stored = await _context.ClinicalNotes.AsNoTracking().SingleAsync(note => note.Id == saved.Workspace.NoteId);
        Assert.Contains(exactValue, stored.ContentJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SaveAsync_ExistingAppointmentAssociationCannotBeChanged()
    {
        var clinicId = Guid.NewGuid();
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Linked",
            LastName = "Patient",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = clinicId
        };
        var originalAppointment = new Appointment
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ClinicId = clinicId,
            ClinicalId = Guid.NewGuid(),
            StartTimeUtc = new DateTime(2026, 6, 2, 16, 0, 0, DateTimeKind.Utc),
            EndTimeUtc = new DateTime(2026, 6, 2, 16, 45, 0, DateTimeKind.Utc),
            AppointmentType = AppointmentType.FollowUp,
            Status = AppointmentStatus.CheckedIn
        };
        var otherAppointment = new Appointment
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ClinicId = clinicId,
            ClinicalId = Guid.NewGuid(),
            StartTimeUtc = new DateTime(2026, 6, 3, 16, 0, 0, DateTimeKind.Utc),
            EndTimeUtc = new DateTime(2026, 6, 3, 16, 45, 0, DateTimeKind.Utc),
            AppointmentType = AppointmentType.FollowUp,
            Status = AppointmentStatus.CheckedIn
        };
        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ClinicId = clinicId,
            AppointmentId = originalAppointment.Id,
            NoteType = NoteType.Daily,
            DateOfService = new DateTime(2026, 6, 2),
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload { NoteType = NoteType.Daily }),
            LastModifiedUtc = DateTime.UtcNow,
            NoteStatus = NoteStatus.Draft
        };

        _context.Clinics.Add(new Clinic
        {
            Id = clinicId,
            Name = "Appointment Guard Clinic",
            Slug = "appointment-guard-clinic",
            IsActive = true
        });
        _context.Patients.Add(patient);
        _context.Appointments.AddRange(originalAppointment, otherAppointment);
        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SaveAsync(new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            AppointmentId = otherAppointment.Id,
            DateOfService = note.DateOfService,
            NoteType = NoteType.Daily,
            Payload = new NoteWorkspaceV2Payload { NoteType = NoteType.Daily }
        }));

        Assert.Equal("Appointment association cannot be changed once set.", ex.Message);
        Assert.Equal(originalAppointment.Id, (await _context.ClinicalNotes.FindAsync(note.Id))!.AppointmentId);
    }

    [Fact]
    public async Task SaveAsync_StaleExpectedLastModifiedUtc_RejectsWithoutChangingStoredContent()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Concurrency",
            LastName = "Patient",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };
        var lastModifiedUtc = new DateTime(2026, 7, 11, 12, 0, 0, DateTimeKind.Utc);
        var originalPayload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Evaluation,
            Subjective = new WorkspaceSubjectiveV2
            {
                AdditionalFunctionalLimitations = "Original functional limitation"
            }
        };
        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            NoteType = NoteType.Evaluation,
            NoteStatus = NoteStatus.Draft,
            DateOfService = new DateTime(2026, 7, 11),
            ContentJson = JsonSerializer.Serialize(originalPayload),
            CreatedUtc = lastModifiedUtc,
            LastModifiedUtc = lastModifiedUtc
        };

        _context.Patients.Add(patient);
        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();

        var staleRequest = new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            DateOfService = note.DateOfService,
            NoteType = note.NoteType,
            ExpectedLastModifiedUtc = lastModifiedUtc.AddMinutes(-1),
            Payload = new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Evaluation,
                Subjective = new WorkspaceSubjectiveV2
                {
                    AdditionalFunctionalLimitations = "Stale overwrite"
                }
            }
        };

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => _service.SaveAsync(staleRequest));

        var stored = await _context.ClinicalNotes.AsNoTracking().SingleAsync(existing => existing.Id == note.Id);
        Assert.Equal(lastModifiedUtc, stored.LastModifiedUtc);
        Assert.Contains("Original functional limitation", stored.ContentJson, StringComparison.Ordinal);
        Assert.DoesNotContain("Stale overwrite", stored.ContentJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SaveAsync_ExistingNoteWithObjectiveMetrics_ReplacesMetricsOnRelationalProvider()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var context = new ApplicationDbContext(options);
        await context.Database.EnsureCreatedAsync();

        var service = CreateService(context);
        var clinicId = Guid.NewGuid();
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Metric",
            LastName = "Patient",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = clinicId
        };
        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            NoteType = NoteType.Evaluation,
            DateOfService = new DateTime(2026, 5, 19),
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload { NoteType = NoteType.Evaluation }),
            LastModifiedUtc = DateTime.UtcNow,
            NoteStatus = NoteStatus.Draft
        };

        note.ObjectiveMetrics.Add(new ObjectiveMetric
        {
            NoteId = note.Id,
            BodyPart = BodyPart.Hip,
            MetricType = MetricType.ROM,
            Value = "92 degrees"
        });

        context.Clinics.Add(new Clinic
        {
            Id = clinicId,
            Name = "Metric Clinic",
            Slug = "metric-clinic",
            IsActive = true
        });
        context.Patients.Add(patient);
        context.ClinicalNotes.Add(note);
        await context.SaveChangesAsync();

        var result = await service.SaveAsync(new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            DateOfService = note.DateOfService,
            NoteType = NoteType.Evaluation,
            Payload = new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Evaluation,
                Objective = new WorkspaceObjectiveV2
                {
                    Metrics =
                    [
                        new ObjectiveMetricInputV2
                        {
                            BodyPart = BodyPart.Hip,
                            MetricType = MetricType.ROM,
                            Value = "96 degrees"
                        }
                    ]
                }
            }
        });

        Assert.True(result.IsValid);
        var metric = Assert.Single(await context.ObjectiveMetrics.Where(item => item.NoteId == note.Id).ToListAsync());
        Assert.Equal("96 degrees", metric.Value);
    }

    [Fact]
    public async Task SaveAsync_BlankObjectiveMetricRows_RemainInWorkspacePayloadAfterSaveAndReload()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var context = new ApplicationDbContext(options);
        await context.Database.EnsureCreatedAsync();

        var service = CreateService(context);
        var clinicId = Guid.NewGuid();
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Seed",
            LastName = "Patient",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = clinicId
        };
        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ClinicId = clinicId,
            NoteType = NoteType.Evaluation,
            DateOfService = new DateTime(2026, 5, 19),
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload { NoteType = NoteType.Evaluation }),
            LastModifiedUtc = DateTime.UtcNow,
            NoteStatus = NoteStatus.Draft
        };

        context.Clinics.Add(new Clinic
        {
            Id = clinicId,
            Name = "Metric Clinic",
            Slug = "metric-clinic",
            IsActive = true
        });
        context.Patients.Add(patient);
        context.ClinicalNotes.Add(note);
        await context.SaveChangesAsync();

        var result = await service.SaveAsync(new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            DateOfService = note.DateOfService,
            NoteType = NoteType.Evaluation,
            Payload = new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Evaluation,
                Objective = new WorkspaceObjectiveV2
                {
                    PrimaryBodyPart = BodyPart.Knee,
                    Metrics =
                    [
                        new ObjectiveMetricInputV2
                        {
                            Name = "Knee Flexion: 0-135 degrees",
                            BodyPart = BodyPart.Knee,
                            MetricType = MetricType.ROM,
                            Value = string.Empty
                        }
                    ]
                }
            }
        });

        Assert.True(result.IsValid);
        Assert.NotNull(result.Workspace);
        var savedWorkspace = result.Workspace!;
        var savedMetric = Assert.Single(savedWorkspace.Payload.Objective.Metrics);
        Assert.Equal("Knee Flexion: 0-135 degrees", savedMetric.Name);
        Assert.Equal(string.Empty, savedMetric.Value);

        var reloaded = await service.LoadAsync(patient.Id, note.Id);
        var reloadedMetric = Assert.Single(reloaded!.Payload.Objective.Metrics);
        Assert.Equal("Knee Flexion: 0-135 degrees", reloadedMetric.Name);
        Assert.Equal(string.Empty, reloadedMetric.Value);
    }

    [Fact]
    public async Task SaveAsync_SignedNote_ThrowsImmutableError()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Locked",
            LastName = "Patient",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };
        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            NoteType = NoteType.ProgressNote,
            DateOfService = new DateTime(2026, 3, 30),
            ContentJson = "{}",
            LastModifiedUtc = DateTime.UtcNow,
            SignatureHash = "SIGNED_HASH",
            SignedUtc = DateTime.UtcNow,
            NoteStatus = NoteStatus.Signed
        };

        _context.Patients.Add(patient);
        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();

        var request = new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            DateOfService = note.DateOfService,
            NoteType = note.NoteType,
            Payload = new NoteWorkspaceV2Payload
            {
                NoteType = note.NoteType
            }
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SaveAsync(request));

        Assert.Equal("Signed notes cannot be modified. Create addendum.", ex.Message);
    }

    [Fact]
    public async Task SaveAsync_MissingTimedMinutes_ReturnsWarningAndPersistsWorkspace()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Test",
            LastName = "Patient",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid(),
            PayerInfoJson = """{"PayerType":"Medicare"}"""
        };
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();

        var result = await _service.SaveAsync(new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            DateOfService = new DateTime(2026, 3, 30),
            NoteType = NoteType.ProgressNote,
            Payload = new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.ProgressNote,
                Plan = new WorkspacePlanV2
                {
                    SelectedCptCodes =
                    [
                        new PlannedCptCodeV2
                        {
                            Code = "97110",
                            Description = "Therapeutic exercises",
                            Units = 2
                        }
                    ]
                }
            }
        });

        Assert.True(result.IsValid);
        Assert.NotNull(result.Workspace);
        Assert.Contains(result.Warnings, warning => warning.Contains("Timed CPT minutes are missing", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SaveAsync_MoreThanFourDiagnosisCodes_ReturnsValidationError()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Diagnosis",
            LastName = "Limit",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();

        var result = await _service.SaveAsync(new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            DateOfService = new DateTime(2026, 4, 2),
            NoteType = NoteType.Evaluation,
            Payload = new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Evaluation,
                Assessment = new WorkspaceAssessmentV2
                {
                    DiagnosisCodes =
                    [
                        new DiagnosisCodeV2 { Code = "M25.561", Description = "Pain in right knee" },
                        new DiagnosisCodeV2 { Code = "M25.562", Description = "Pain in left knee" },
                        new DiagnosisCodeV2 { Code = "M54.5", Description = "Low back pain" },
                        new DiagnosisCodeV2 { Code = "M54.2", Description = "Cervicalgia" },
                        new DiagnosisCodeV2 { Code = "R26.2", Description = "Difficulty in walking" }
                    ]
                }
            }
        });

        Assert.False(result.IsValid);
        Assert.Contains("Maximum of 4 ICD-10 diagnosis codes allowed.", result.Errors);
        Assert.Null(result.Workspace);
    }

    [Fact]
    public async Task SaveAsync_RejectsHistoricalOnlyVasAsNewOutcomeEntry()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Outcome",
            LastName = "Validation",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();

        var result = await _service.SaveAsync(new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            DateOfService = new DateTime(2026, 4, 3),
            NoteType = NoteType.ProgressNote,
            Payload = new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.ProgressNote,
                Objective = new WorkspaceObjectiveV2
                {
                    OutcomeMeasures =
                    [
                        new OutcomeMeasureEntryV2
                        {
                            MeasureType = OutcomeMeasureType.VAS,
                            Score = 5,
                            RecordedAtUtc = new DateTime(2026, 4, 3, 12, 0, 0, DateTimeKind.Utc)
                        }
                    ]
                }
            }
        });

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error => error.Contains("VAS", StringComparison.OrdinalIgnoreCase));
        Assert.Null(result.Workspace);
        Assert.Empty(_context.OutcomeMeasureResults);
    }

    [Fact]
    public async Task SaveAsync_RejectsUnknownSourceAndInvalidStructuredInterventionValues()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Intervention",
            LastName = "Validation",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();

        var result = await _service.SaveAsync(new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            DateOfService = new DateTime(2026, 4, 3),
            NoteType = NoteType.Evaluation,
            Payload = new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Evaluation,
                Objective = new WorkspaceObjectiveV2
                {
                    ExerciseRows =
                    [
                        new ExerciseRowV2
                        {
                            SourceItemId = "unknown-exercise",
                            IsSourceBacked = true,
                            Prescription = new ExercisePrescriptionV2 { Sets = 1000, Frequency = "---" }
                        }
                    ]
                },
                Plan = new WorkspacePlanV2
                {
                    GeneralInterventions =
                    [
                        new GeneralInterventionEntryV2
                        {
                            Kind = InterventionKind.ManualTechnique,
                            Name = "Custom mobilization"
                        }
                    ]
                }
            }
        });

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error => error.Contains("unknown intervention-library item", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, error => error.Contains("Body region is required", StringComparison.OrdinalIgnoreCase));
        Assert.Null(result.Workspace);
        Assert.Empty(_context.ClinicalNotes);
    }

    [Fact]
    public async Task SaveAsync_CanonicalizesKnownSourceBackedInterventionSnapshot()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Catalog",
            LastName = "Snapshot",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();

        var result = await _service.SaveAsync(new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            DateOfService = new DateTime(2026, 4, 4),
            NoteType = NoteType.Evaluation,
            Payload = new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Evaluation,
                Objective = new WorkspaceObjectiveV2
                {
                    ExerciseRows =
                    [
                        new ExerciseRowV2
                        {
                            SourceItemId = "exercise-pendulum-swings",
                            SuggestedExercise = "Untrusted display text",
                            ActualExercisePerformed = "Untrusted display text",
                            Category = "Untrusted category",
                            InterventionRegion = InterventionRegion.Knee,
                            IsSourceBacked = true,
                            Prescription = new ExercisePrescriptionV2 { Sets = 2, Repetitions = 10, Frequency = "daily" }
                        }
                    ]
                }
            }
        });

        Assert.True(result.IsValid);
        var exercise = Assert.Single(result.Workspace!.Payload.Objective.ExerciseRows);
        Assert.Equal("Pendulum Exercise", exercise.SuggestedExercise);
        Assert.Equal("Pendulum Exercise", exercise.ActualExercisePerformed);
        Assert.Equal("Range of Motion", exercise.Category);
        Assert.Equal(InterventionRegion.Shoulder, exercise.InterventionRegion);
        Assert.Equal("2 sets; 10 reps; daily", exercise.SetsRepsDuration);
    }

    [Fact]
    public async Task SaveAsync_RejectsUnknownOutcomeMeasureType()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Outcome",
            LastName = "Unknown",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();

        var result = await _service.SaveAsync(new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            DateOfService = new DateTime(2026, 4, 3),
            NoteType = NoteType.ProgressNote,
            Payload = new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.ProgressNote,
                Objective = new WorkspaceObjectiveV2
                {
                    OutcomeMeasures =
                    [
                        new OutcomeMeasureEntryV2
                        {
                            MeasureType = (OutcomeMeasureType)999,
                            Score = 5,
                            RecordedAtUtc = new DateTime(2026, 4, 3, 12, 0, 0, DateTimeKind.Utc)
                        }
                    ]
                }
            }
        });

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error => error.Contains("not recognized", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, error => error.Contains("999", StringComparison.OrdinalIgnoreCase));
        Assert.Null(result.Workspace);
        Assert.Empty(_context.OutcomeMeasureResults);
    }

    [Fact]
    public async Task SaveAsync_AllowsUnchangedHistoricalVasRowsOnExistingNote()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Outcome",
            LastName = "History",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };
        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            NoteType = NoteType.ProgressNote,
            DateOfService = new DateTime(2026, 4, 3),
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.ProgressNote
            }),
            LastModifiedUtc = DateTime.UtcNow
        };
        var recordedAtUtc = new DateTime(2026, 4, 3, 12, 0, 0, DateTimeKind.Utc);
        var persistedRecordedAt = DateTime.SpecifyKind(recordedAtUtc, DateTimeKind.Unspecified);

        _context.Patients.Add(patient);
        _context.ClinicalNotes.Add(note);
        _context.OutcomeMeasureResults.Add(new OutcomeMeasureResult
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            MeasureType = OutcomeMeasureType.VAS,
            Score = 5,
            ClinicianId = Guid.NewGuid(),
            DateRecorded = persistedRecordedAt,
            ClinicId = patient.ClinicId
        });
        await _context.SaveChangesAsync();

        var result = await _service.SaveAsync(new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            DateOfService = note.DateOfService,
            NoteType = note.NoteType,
            Payload = new NoteWorkspaceV2Payload
            {
                NoteType = note.NoteType,
                Objective = new WorkspaceObjectiveV2
                {
                    OutcomeMeasures =
                    [
                        new OutcomeMeasureEntryV2
                        {
                            MeasureType = OutcomeMeasureType.VAS,
                            Score = 5,
                            RecordedAtUtc = recordedAtUtc
                        }
                    ]
                }
            }
        });

        Assert.True(result.IsValid);
        var persisted = Assert.Single(_context.OutcomeMeasureResults.Where(entry => entry.NoteId == note.Id));
        Assert.Equal(OutcomeMeasureType.VAS, persisted.MeasureType);
        Assert.Equal(5, persisted.Score);
        Assert.Equal(persistedRecordedAt.Ticks, persisted.DateRecorded.Ticks);
    }

    [Theory]
    [InlineData(null, "Unable to rise from chair without pushing off with hands")]
    [InlineData(FunctionalLimitationDisplayText.DifficultyV1, "Difficulty with: rise from chair without pushing off with hands")]
    public async Task GetEvaluationSeedAsync_PrefersSubmittedIntakeAndKeepsRecommendedMeasuresSeparate(string? wordingVersion, string expectedDescription)
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Seed",
            LastName = "Patient",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };

        var submittedDraft = new IntakeResponseDraft
        {
            PatientId = patient.Id,
            PainSeverityScore = 6,
            PainSeverityProvided = true,
            UsesAssistiveDevices = true,
            MedicalHistoryNotes = "History of recurrent knee pain.",
            CurrentLevelOfFunction = "Can perform household tasks with pacing; requires seated breaks for community walking.",
            FunctionalLimitations = "Difficulty walking longer than 10 minutes.",
            SelectedComorbidities = ["Hypertension (High Blood Pressure)"],
            SelectedAssistiveDevices = ["Cane"],
            SelectedLivingSituations = ["Lives alone"],
            SelectedHouseLayoutOptions = ["Single-Story Home: Bedroom and bathroom on main floor"],
            RecommendedOutcomeMeasures = ["LEFS", "KOOS"],
            InitialOutcomeMeasureReports =
            [
                new InitialOutcomeMeasureReportDraft
                {
                    AssignedMeasureAbbreviation = "LEFS",
                    ScoreText = "42/80",
                    CompletedDate = new DateTime(2026, 4, 1),
                    Notes = "Completed at prior clinic."
                }
            ]
        };

        var newerDraft = new IntakeResponseDraft
        {
            PatientId = patient.Id,
            PainSeverityScore = 2,
            PainSeverityProvided = true,
            RecommendedOutcomeMeasures = ["DASH"]
        };

        _context.Patients.Add(patient);
        _context.IntakeForms.Add(CreateIntakeForm(
            patient.Id,
            submittedDraft,
            new IntakeStructuredDataDto
            {
                SchemaVersion = "2026-03-30",
                MedicationIds = ["zestril-lisinopril"],
                OtherMedications = "Synthetic additional medication",
                OtherMedicalHistory = "Synthetic additional history",
                PainDescriptorIds = ["aching"],
                FunctionalLimitations =
                [
                    new IntakeFunctionalLimitationSelectionDto
                    {
                        Id = "knee-mobility-chair-rise",
                        BodyPart = "Knee",
                        Category = "Mobility & Transfers",
                        Activity = "Unable to rise from chair without pushing off with hands",
                        WordingVersion = wordingVersion
                    }
                ],
                Subjective = new IntakeSubjectiveDataDto
                {
                    PriorFunctionalLevel = ["Independent"],
                    OnsetDate = new DateTime(2026, 3, 15),
                    KnownCause = "Twisted knee stepping off a curb.",
                    HasImaging = true,
                    ImagingModalities = ["MRI"],
                    ImagingFindings = "Meniscus tear reported."
                },
                BodyPartSelections =
                [
                    new IntakeBodyPartSelectionDto
                    {
                        BodyPartId = "knee",
                        Lateralities = ["left"]
                    }
                ]
            },
            selectedBodyRegion: "LeftKneeFront",
            submittedAt: new DateTime(2026, 4, 5, 12, 0, 0, DateTimeKind.Utc),
            isLocked: false,
            lastModifiedUtc: new DateTime(2026, 4, 5, 12, 0, 0, DateTimeKind.Utc)));
        _context.IntakeForms.Add(CreateIntakeForm(
            patient.Id,
            newerDraft,
            new IntakeStructuredDataDto
            {
                SchemaVersion = "2026-03-30",
                BodyPartSelections =
                [
                    new IntakeBodyPartSelectionDto
                    {
                        BodyPartId = "shoulder",
                        Lateralities = ["right"]
                    }
                ]
            },
            selectedBodyRegion: "RightShoulderFront",
            submittedAt: null,
            isLocked: false,
            lastModifiedUtc: new DateTime(2026, 4, 6, 12, 0, 0, DateTimeKind.Utc)));

        await _context.SaveChangesAsync();

        var seed = await _service.GetEvaluationSeedAsync(patient.Id);

        Assert.NotNull(seed);
        Assert.True(seed!.FromLockedSubmittedIntake);
        Assert.Equal(WorkspaceSeedKind.IntakePrefill, seed.Payload.SeedContext.Kind);
        Assert.Equal(seed.SourceIntakeId, seed.Payload.SeedContext.SourceIntakeId);
        Assert.True(seed.Payload.SeedContext.FromLockedSubmittedIntake);
        Assert.Equal(6, seed.Payload.Subjective.CurrentPainScore);
        Assert.True(seed.Payload.Subjective.IsPainScoreDocumented);
        Assert.Contains("Lives alone", seed.Payload.Subjective.LivingSituation);
        Assert.Equal(
            "Single-Story Home: Bedroom and bathroom on main floor",
            seed.Payload.Subjective.OtherLivingSituation);
        Assert.Contains("Hypertension (High Blood Pressure)", seed.Payload.Subjective.Comorbidities);
        Assert.Contains("Cane", seed.Payload.Subjective.AssistiveDevice.Devices);
        Assert.True(seed.Payload.Subjective.TakingMedications);
        Assert.Contains(seed.Payload.Subjective.Medications, x => x.Name == "Zestril / Lisinopril");
        Assert.Contains(seed.Payload.Subjective.Medications, x => x.Name == "Synthetic additional medication");
        Assert.Contains("Synthetic additional history", seed.Payload.Subjective.Comorbidities);
        Assert.Equal(
            "Can perform household tasks with pacing; requires seated breaks for community walking.",
            seed.Payload.Subjective.CurrentLevelOfFunction);
        Assert.Equal("Difficulty walking longer than 10 minutes.", seed.Payload.Subjective.AdditionalFunctionalLimitations);
        var seededLimitation = Assert.Single(seed.Payload.Subjective.FunctionalLimitations);
        Assert.Equal(BodyPart.Knee, seededLimitation.BodyPart);
        Assert.Equal("Mobility & Transfers", seededLimitation.Category);
        Assert.Equal("Unable to rise from chair without pushing off with hands", seededLimitation.Description);
        Assert.Equal(wordingVersion, seededLimitation.WordingVersion);
        Assert.Equal(expectedDescription, FunctionalLimitationDisplayText.Format(seededLimitation.Description, seededLimitation.WordingVersion));
        Assert.Equal("knee-mobility-chair-rise", seededLimitation.Id);
        Assert.Contains("Independent", seed.Payload.Subjective.PriorFunctionalLevel);
        Assert.Equal(new DateTime(2026, 3, 15), seed.Payload.Subjective.OnsetDate);
        Assert.Equal("Twisted knee stepping off a curb.", seed.Payload.Subjective.KnownCause);
        Assert.True(seed.Payload.Subjective.Imaging.HasImaging);
        Assert.Contains("MRI", seed.Payload.Subjective.Imaging.Modalities);
        Assert.Equal("Meniscus tear reported.", seed.Payload.Subjective.Imaging.Findings);
        Assert.Equal("Difficulty walking longer than 10 minutes.", seed.Payload.Assessment.FunctionalLimitationsSummary);
        Assert.Contains("Left leg", seed.Payload.Subjective.Locations);
        Assert.Equal(BodyPart.Knee, seed.Payload.Objective.PrimaryBodyPart);
        Assert.Equal(["LEFS", "NPRS", "PSFS"], seed.Payload.Objective.RecommendedOutcomeMeasures.OrderBy(value => value).ToArray());
        Assert.Contains("42/80", seed.Payload.Objective.ClinicalObservationNotes ?? string.Empty, StringComparison.Ordinal);
        Assert.Empty(seed.Payload.Objective.OutcomeMeasures);
        Assert.Empty(_context.OutcomeMeasureResults);
    }

    [Fact]
    public async Task GetEvaluationSeedAsync_FallsBackToLatestUnlockedDraftWhenNoSubmittedIntakeExists()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Draft",
            LastName = "Only",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };

        var draft = new IntakeResponseDraft
        {
            PatientId = patient.Id,
            PainSeverityScore = 3,
            PainSeverityProvided = true,
            RecommendedOutcomeMeasures = ["DASH"],
            SelectedLivingSituations = ["Lives with spouse/partner"]
        };

        _context.Patients.Add(patient);
        _context.IntakeForms.Add(CreateIntakeForm(
            patient.Id,
            draft,
            new IntakeStructuredDataDto
            {
                SchemaVersion = "2026-03-30",
                BodyPartSelections =
                [
                    new IntakeBodyPartSelectionDto
                    {
                        BodyPartId = "shoulder",
                        Lateralities = ["right"]
                    }
                ]
            },
            selectedBodyRegion: "RightShoulderFront",
            submittedAt: null,
            isLocked: false,
            lastModifiedUtc: new DateTime(2026, 4, 6, 12, 0, 0, DateTimeKind.Utc)));

        await _context.SaveChangesAsync();

        var seed = await _service.GetEvaluationSeedAsync(patient.Id);

        Assert.NotNull(seed);
        Assert.False(seed!.FromLockedSubmittedIntake);
        Assert.Equal(WorkspaceSeedKind.IntakePrefill, seed.Payload.SeedContext.Kind);
        Assert.False(seed.Payload.SeedContext.FromLockedSubmittedIntake);
        Assert.Equal(3, seed.Payload.Subjective.CurrentPainScore);
        Assert.True(seed.Payload.Subjective.IsPainScoreDocumented);
        Assert.Contains("Right shoulder", seed.Payload.Subjective.Locations);
        Assert.Equal(BodyPart.Shoulder, seed.Payload.Objective.PrimaryBodyPart);
        Assert.Equal(["DASH", "NPRS", "PSFS", "QuickDASH"], seed.Payload.Objective.RecommendedOutcomeMeasures.OrderBy(value => value).ToArray());
    }

    [Fact]
    public async Task GetEvaluationSeedAsync_DoesNotMarkUndocumentedZeroPainAsDocumented()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "No",
            LastName = "PainScore",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };

        var draft = new IntakeResponseDraft
        {
            PatientId = patient.Id,
            PainSeverityScore = 0,
            PainSeverityProvided = false
        };

        _context.Patients.Add(patient);
        _context.IntakeForms.Add(CreateIntakeForm(
            patient.Id,
            draft,
            new IntakeStructuredDataDto { SchemaVersion = "2026-03-30" },
            selectedBodyRegion: string.Empty,
            submittedAt: new DateTime(2026, 4, 6, 12, 0, 0, DateTimeKind.Utc),
            isLocked: true,
            lastModifiedUtc: new DateTime(2026, 4, 6, 12, 0, 0, DateTimeKind.Utc)));

        await _context.SaveChangesAsync();

        var seed = await _service.GetEvaluationSeedAsync(patient.Id);

        Assert.NotNull(seed);
        Assert.Equal(0, seed!.Payload.Subjective.CurrentPainScore);
        Assert.False(seed.Payload.Subjective.IsPainScoreDocumented);
        Assert.DoesNotContain("Pain", seed.Payload.Subjective.Problems);
    }

    [Fact]
    public async Task GetEvaluationSeedAsync_ReturnsNull_WhenNewerEvaluationAlreadyExists()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Consumed",
            LastName = "Seed",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };

        var intakeTimestamp = new DateTime(2026, 4, 5, 12, 0, 0, DateTimeKind.Utc);
        var draft = new IntakeResponseDraft
        {
            PatientId = patient.Id,
            PainSeverityScore = 5,
            PainSeverityProvided = true,
            RecommendedOutcomeMeasures = ["LEFS"]
        };

        _context.Patients.Add(patient);
        _context.IntakeForms.Add(CreateIntakeForm(
            patient.Id,
            draft,
            new IntakeStructuredDataDto
            {
                SchemaVersion = "2026-03-30",
                BodyPartSelections =
                [
                    new IntakeBodyPartSelectionDto
                    {
                        BodyPartId = "knee",
                        Lateralities = ["left"]
                    }
                ]
            },
            selectedBodyRegion: "LeftKneeFront",
            submittedAt: intakeTimestamp,
            isLocked: true,
            lastModifiedUtc: intakeTimestamp));
        _context.ClinicalNotes.Add(new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            NoteType = NoteType.Evaluation,
            DateOfService = intakeTimestamp.Date.AddDays(1),
            ContentJson = "{}",
            CreatedUtc = intakeTimestamp.AddHours(2),
            LastModifiedUtc = intakeTimestamp.AddHours(2)
        });

        await _context.SaveChangesAsync();

        var seed = await _service.GetEvaluationSeedAsync(patient.Id);

        Assert.Null(seed);
    }

    [Fact]
    public async Task GetCarryForwardSeedAsync_UsesLatestSignedEligibleSource_AndClearsVisitSpecificData()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Carry",
            LastName = "Forward",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };

        var sourceNote = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            NoteType = NoteType.Evaluation,
            DateOfService = new DateTime(2026, 4, 1),
            CreatedUtc = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc),
            LastModifiedUtc = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc),
            SignatureHash = "signed",
            SignedUtc = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc),
            NoteStatus = NoteStatus.Signed,
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Evaluation,
                Subjective = new WorkspaceSubjectiveV2
                {
                    Problems = ["Pain"],
                    Locations = ["Left knee"],
                    CurrentPainScore = 6,
                    Comorbidities = ["Hypertension"],
                    Medications = [new MedicationEntryV2 { Name = "Ibuprofen" }]
                },
                Objective = new WorkspaceObjectiveV2
                {
                    PrimaryBodyPart = BodyPart.Knee,
                    Metrics =
                    [
                        new ObjectiveMetricInputV2
                        {
                            BodyPart = BodyPart.Knee,
                            MetricType = MetricType.ROM,
                            Value = "100"
                        }
                    ],
                    RecommendedOutcomeMeasures = ["LEFS"],
                    OutcomeMeasures =
                    [
                        new OutcomeMeasureEntryV2
                        {
                            MeasureType = OutcomeMeasureType.LEFS,
                            Score = 44,
                            RecordedAtUtc = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc)
                        }
                    ],
                    ClinicalObservationNotes = "Prior observation"
                },
                Assessment = new WorkspaceAssessmentV2
                {
                    AssessmentNarrative = "Prior assessment",
                    DiagnosisCodes = [new DiagnosisCodeV2 { Code = "M25.562", Description = "Pain in left knee" }],
                    Goals = [new WorkspaceGoalEntryV2 { Description = "Return to stairs", Status = GoalStatus.Active }]
                },
                Plan = new WorkspacePlanV2
                {
                    TreatmentFrequencyDaysPerWeek = [2],
                    TreatmentDurationWeeks = [6],
                    TreatmentFocuses = ["Strength"],
                    GeneralInterventions =
                    [
                        new GeneralInterventionEntryV2
                        {
                            Name = "Gait training",
                            Category = "Therapeutic activity",
                            Notes = "Prior cues"
                        }
                    ],
                    HomeExerciseProgramNotes = "Continue bridges and heel raises.",
                    SelectedCptCodes = [new PlannedCptCodeV2 { Code = "97110", Units = 2 }],
                    ClinicalSummary = "Prior plan summary"
                },
                DailyTreatment = new WorkspaceDailyTreatmentV2
                {
                    ChangesSinceLastVisit = "Prior visit update",
                    ResponseToTreatment = "Prior treatment response",
                    BarriersToProgress = "Prior barrier"
                }
            })
        };

        _context.Patients.Add(patient);
        _context.ClinicalNotes.Add(sourceNote);
        _context.PatientGoals.Add(new PatientGoal
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            Description = "Return to stairs",
            Category = "Mobility",
            Timeframe = GoalTimeframe.ShortTerm,
            Status = GoalStatus.Active,
            Source = GoalSource.ClinicianAuthored,
            OriginatingNoteId = sourceNote.Id,
            CreatedUtc = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc)
        });
        _context.OutcomeMeasureResults.Add(new OutcomeMeasureResult
        {
            PatientId = patient.Id,
            NoteId = sourceNote.Id,
            MeasureType = OutcomeMeasureType.LEFS,
            Score = 44,
            ClinicianId = Guid.NewGuid(),
            DateRecorded = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc),
            ClinicId = patient.ClinicId
        });
        await _context.SaveChangesAsync();

        var originalContent = sourceNote.ContentJson;
        var dailySeed = await _service.GetCarryForwardSeedAsync(patient.Id, NoteType.Daily);
        Assert.NotNull(dailySeed);
        Assert.Empty(dailySeed.Payload.Subjective.Problems);
        Assert.Null(dailySeed.Payload.Subjective.OtherProblem);
        Assert.False(dailySeed.Payload.Subjective.IsPainScoreDocumented);
        Assert.Equal(0, dailySeed.Payload.Subjective.CurrentPainScore);
        Assert.Null(dailySeed.Payload.DailyTreatment.Questionnaire);
        Assert.Single(dailySeed.Payload.Assessment.DiagnosisCodes);
        Assert.Equal(originalContent, sourceNote.ContentJson);

        var seed = await _service.GetCarryForwardSeedAsync(patient.Id, NoteType.ProgressNote);

        Assert.NotNull(seed);
        Assert.Equal(sourceNote.Id, seed!.SourceNoteId);
        Assert.Equal(NoteType.Evaluation, seed.SourceNoteType);
        Assert.Equal(NoteType.ProgressNote, seed.TargetNoteType);
        Assert.Equal(NoteType.ProgressNote, seed.Payload.NoteType);
        Assert.Equal(WorkspaceSeedKind.SignedCarryForward, seed.Payload.SeedContext.Kind);
        Assert.Equal(sourceNote.Id, seed.Payload.SeedContext.SourceNoteId);
        Assert.Equal(NoteType.Evaluation, seed.Payload.SeedContext.SourceNoteType);
        Assert.Contains("Pain", seed.Payload.Subjective.Problems);
        Assert.Equal(6, seed.Payload.Subjective.CurrentPainScore);
        Assert.Equal("Ibuprofen", Assert.Single(seed.Payload.Subjective.Medications).Name);
        Assert.Equal(BodyPart.Knee, seed.Payload.Objective.PrimaryBodyPart);
        Assert.Equal(["LEFS"], seed.Payload.Objective.RecommendedOutcomeMeasures);
        Assert.Empty(seed.Payload.Objective.Metrics);
        Assert.Empty(seed.Payload.Objective.OutcomeMeasures);
        Assert.Null(seed.Payload.Objective.ClinicalObservationNotes);
        Assert.Empty(seed.Payload.Plan.SelectedCptCodes);
        Assert.Null(seed.Payload.Plan.ClinicalSummary);
        var intervention = Assert.Single(seed.Payload.Plan.GeneralInterventions);
        Assert.Equal("Gait training", intervention.Name);
        Assert.Equal("Prior cues", intervention.Notes);
        Assert.Equal("Continue bridges and heel raises.", seed.Payload.Plan.HomeExerciseProgramNotes);
        Assert.Equal(string.Empty, seed.Payload.DailyTreatment.ChangesSinceLastVisit);
        Assert.Equal(string.Empty, seed.Payload.DailyTreatment.ResponseToTreatment);
        Assert.Equal(string.Empty, seed.Payload.DailyTreatment.BarriersToProgress);
        Assert.Single(seed.Payload.Assessment.DiagnosisCodes);
        Assert.Single(seed.Payload.Assessment.Goals);
        Assert.Equal(string.Empty, seed.Payload.Assessment.AssessmentNarrative);
    }

    [Fact]
    public async Task LoadAsync_DraftLegacyNote_BackfillsCanonicalWorkspacePayload()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Legacy",
            LastName = "Draft",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };

        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            NoteType = NoteType.ProgressNote,
            NoteStatus = NoteStatus.Draft,
            DateOfService = new DateTime(2026, 4, 10),
            ContentJson = """
                          {
                            "subjective": {
                              "currentPainScore": 4,
                              "functionalLimitations": ["Difficulty walking"]
                            },
                            "assessment": {
                              "assessmentNarrative": "Legacy narrative"
                            }
                          }
                          """,
            CreatedUtc = DateTime.UtcNow,
            LastModifiedUtc = DateTime.UtcNow
        };

        _context.Patients.Add(patient);
        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();

        var loaded = await _service.LoadAsync(patient.Id, note.Id);

        Assert.NotNull(loaded);
        Assert.Equal(4, loaded!.Payload.Subjective.CurrentPainScore);
        Assert.Equal("Legacy narrative", loaded.Payload.Assessment.AssessmentNarrative);

        var stored = await _context.ClinicalNotes
            .AsNoTracking()
            .FirstAsync(existing => existing.Id == note.Id);
        using var storedJson = JsonDocument.Parse(stored.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, storedJson.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(4, storedJson.RootElement.GetProperty("subjective").GetProperty("currentPainScore").GetInt32());
    }

    [Fact]
    public async Task LoadAsync_DraftLegacyTypedEvaluationContent_BackfillsCanonicalWorkspacePayload()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Legacy",
            LastName = "TypedEval",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };

        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            NoteType = NoteType.Evaluation,
            NoteStatus = NoteStatus.Draft,
            DateOfService = new DateTime(2026, 4, 12),
            ContentJson = JsonSerializer.Serialize(new EvaluationContent
            {
                SubjectiveComplaints = "Right shoulder pain after tennis",
                FunctionalLimitations = "Unable to lift overhead",
                Assessment = "Presentation consistent with shoulder impingement",
                PlanOfCare = new PlanOfCareContent
                {
                    FrequencyDuration = "2x/week for 6 weeks",
                    SkilledInterventions = "Therapeutic exercise",
                    ShortTermGoals = ["Reach overhead without pain"]
                }
            }),
            CreatedUtc = DateTime.UtcNow,
            LastModifiedUtc = DateTime.UtcNow
        };

        _context.Patients.Add(patient);
        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();

        var loaded = await _service.LoadAsync(patient.Id, note.Id);

        Assert.NotNull(loaded);
        Assert.Equal("Right shoulder pain after tennis", loaded!.Payload.Subjective.NarrativeContext.ChiefComplaint);
        Assert.Equal("Presentation consistent with shoulder impingement", loaded.Payload.Assessment.AssessmentNarrative);
        Assert.Contains("2x/week for 6 weeks", loaded.Payload.Plan.PlanOfCareNarrative);
        Assert.Contains(loaded.Payload.Assessment.Goals, goal => goal.Description == "Reach overhead without pain");

        var stored = await _context.ClinicalNotes
            .AsNoTracking()
            .FirstAsync(existing => existing.Id == note.Id);
        using var storedJson = JsonDocument.Parse(stored.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, storedJson.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(
            "Right shoulder pain after tennis",
            storedJson.RootElement.GetProperty("subjective").GetProperty("narrativeContext").GetProperty("chiefComplaint").GetString());
    }

    [Fact]
    public async Task LoadAsync_DraftLegacyDryNeedlingNote_BackfillsCanonicalWorkspacePayload()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Legacy",
            LastName = "DryNeedling",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };

        var legacyContent = """
                            {
                              "workspaceNoteType": "Dry Needling Note",
                              "dryNeedling": {
                                "dateOfTreatment": "2026-04-11T00:00:00Z",
                                "location": "Upper trapezius",
                                "needlingType": "Deep dry needling",
                                "painBefore": 6,
                                "painAfter": 2,
                                "responseDescription": "Improved cervical rotation",
                                "additionalNotes": "No adverse response"
                              }
                            }
                            """;

        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            NoteStatus = NoteStatus.Draft,
            DateOfService = new DateTime(2026, 4, 11),
            ContentJson = legacyContent,
            CreatedUtc = DateTime.UtcNow,
            LastModifiedUtc = DateTime.UtcNow
        };

        _context.Patients.Add(patient);
        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();

        var loaded = await _service.LoadAsync(patient.Id, note.Id);

        Assert.NotNull(loaded);
        Assert.NotNull(loaded!.Payload.DryNeedling);
        Assert.Equal("Upper trapezius", loaded.Payload.DryNeedling!.Location);
        Assert.Equal("Deep dry needling", loaded.Payload.DryNeedling.NeedlingType);
        Assert.Equal(6, loaded.Payload.DryNeedling.PainBefore);
        Assert.Equal(2, loaded.Payload.DryNeedling.PainAfter);

        var stored = await _context.ClinicalNotes
            .AsNoTracking()
            .FirstAsync(existing => existing.Id == note.Id);
        using var storedJson = JsonDocument.Parse(stored.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, storedJson.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Upper trapezius", storedJson.RootElement.GetProperty("dryNeedling").GetProperty("location").GetString());
    }

    [Fact]
    public async Task LoadAsync_SignedLegacyNote_DoesNotBackfillCanonicalWorkspacePayload()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Legacy",
            LastName = "Signed",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };

        var legacyContent = """
                            {
                              "subjective": {
                                "currentPainScore": 6
                              }
                            }
                            """;

        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            NoteType = NoteType.ProgressNote,
            NoteStatus = NoteStatus.Signed,
            SignatureHash = "signed-hash",
            SignedUtc = new DateTime(2026, 4, 10, 12, 0, 0, DateTimeKind.Utc),
            DateOfService = new DateTime(2026, 4, 10),
            ContentJson = legacyContent,
            CreatedUtc = DateTime.UtcNow,
            LastModifiedUtc = DateTime.UtcNow
        };

        _context.Patients.Add(patient);
        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();

        var loaded = await _service.LoadAsync(patient.Id, note.Id);

        Assert.NotNull(loaded);
        Assert.Equal(NoteStatus.Signed, loaded!.NoteStatus);
        Assert.Equal(6, loaded!.Payload.Subjective.CurrentPainScore);

        var stored = await _context.ClinicalNotes
            .AsNoTracking()
            .FirstAsync(existing => existing.Id == note.Id);
        Assert.Equal(legacyContent, stored.ContentJson);
    }

    [Fact]
    public async Task LoadAsync_SignedDryNeedlingNote_NormalizesDerivedViewWithoutRewritingArtifact()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Signed",
            LastName = "DryNeedling",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };
        var signedPayload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            DryNeedling = new WorkspaceDryNeedlingV2
            {
                BillingDesignation = "Billable",
                Location = "Hip",
                NeedlingType = "Deep dry needling"
            },
            Plan = new WorkspacePlanV2
            {
                SelectedCptCodes =
                [
                    new PlannedCptCodeV2
                    {
                        Code = "97140",
                        Description = "Manual therapy",
                        Units = 1
                    }
                ]
            }
        };
        var signedContent = JsonSerializer.Serialize(signedPayload);
        const string signedCptCodes = """[{"code":"97140","units":1}]""";
        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            NoteStatus = NoteStatus.Signed,
            SignatureHash = "signed-dry-needling-hash",
            SignedUtc = new DateTime(2026, 7, 27, 12, 0, 0, DateTimeKind.Utc),
            DateOfService = new DateTime(2026, 7, 27),
            ContentJson = signedContent,
            CptCodesJson = signedCptCodes,
            TotalTreatmentMinutes = 15,
            CreatedUtc = DateTime.UtcNow,
            LastModifiedUtc = DateTime.UtcNow
        };
        _context.Patients.Add(patient);
        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();

        var loaded = await _service.LoadAsync(patient.Id, note.Id);

        Assert.NotNull(loaded);
        Assert.Equal(DryNeedlingBillingPolicy.NonBillableDesignation, loaded!.Payload.DryNeedling!.BillingDesignation);
        Assert.Empty(loaded.Payload.Plan.SelectedCptCodes);

        var stored = await _context.ClinicalNotes
            .AsNoTracking()
            .SingleAsync(existing => existing.Id == note.Id);
        Assert.Equal(signedContent, stored.ContentJson);
        Assert.Equal(signedCptCodes, stored.CptCodesJson);
        Assert.Equal(15, stored.TotalTreatmentMinutes);
    }

    [Fact]
    public async Task LoadAsync_InvalidLegacyJson_DoesNotOverwriteOriginalContent()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Legacy",
            LastName = "Invalid",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };

        const string invalidContent = """{"subjective": }""";

        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            NoteType = NoteType.ProgressNote,
            NoteStatus = NoteStatus.Draft,
            DateOfService = new DateTime(2026, 4, 10),
            ContentJson = invalidContent,
            CreatedUtc = DateTime.UtcNow,
            LastModifiedUtc = DateTime.UtcNow
        };

        _context.Patients.Add(patient);
        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();

        var loaded = await _service.LoadAsync(patient.Id, note.Id);

        Assert.NotNull(loaded);
        Assert.Equal(NoteType.ProgressNote, loaded!.Payload.NoteType);

        var stored = await _context.ClinicalNotes
            .AsNoTracking()
            .FirstAsync(existing => existing.Id == note.Id);
        Assert.Equal(invalidContent, stored.ContentJson);
    }

    [Fact]
    public async Task LoadAsync_UnrecognizedJsonObject_DoesNotTranslateOrBackfill()
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Legacy",
            LastName = "Unknown",
            DateOfBirth = new DateTime(1990, 1, 1),
            ClinicId = Guid.NewGuid()
        };

        const string unrelatedContent = """{"foo":"bar"}""";

        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            NoteType = NoteType.ProgressNote,
            NoteStatus = NoteStatus.Draft,
            DateOfService = new DateTime(2026, 4, 10),
            ContentJson = unrelatedContent,
            CreatedUtc = DateTime.UtcNow,
            LastModifiedUtc = DateTime.UtcNow
        };

        _context.Patients.Add(patient);
        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();

        var loaded = await _service.LoadAsync(patient.Id, note.Id);

        Assert.NotNull(loaded);
        Assert.Equal(NoteType.ProgressNote, loaded!.Payload.NoteType);
        Assert.Equal(0, loaded.Payload.Subjective.CurrentPainScore);
        Assert.Empty(loaded.Payload.Assessment.AssessmentNarrative);

        var stored = await _context.ClinicalNotes
            .AsNoTracking()
            .FirstAsync(existing => existing.Id == note.Id);
        Assert.Equal(unrelatedContent, stored.ContentJson);
    }

    public void Dispose()
    {
        _context.Database.EnsureDeleted();
        _context.Dispose();
    }

    private static IntakeForm CreateIntakeForm(
        Guid patientId,
        IntakeResponseDraft draft,
        IntakeStructuredDataDto structuredData,
        string selectedBodyRegion,
        DateTime? submittedAt,
        bool isLocked,
        DateTime lastModifiedUtc)
    {
        draft.SelectedBodyRegion = selectedBodyRegion;
        draft.StructuredData = structuredData;

        return new IntakeForm
        {
            Id = Guid.NewGuid(),
            PatientId = patientId,
            TemplateVersion = "1.0",
            AccessToken = Guid.NewGuid().ToString("N"),
            ResponseJson = JsonSerializer.Serialize(draft),
            StructuredDataJson = IntakeStructuredDataJson.Serialize(structuredData),
            PainMapData = "{}",
            Consents = "{}",
            SubmittedAt = submittedAt,
            IsLocked = isLocked,
            LastModifiedUtc = lastModifiedUtc
        };
    }

    private sealed class TestIdentityContextAccessor(string role = Roles.PT) : IIdentityContextAccessor
    {
        private static readonly Guid UserId = Guid.Parse("00000000-0000-0000-0000-000000000111");

        public Guid GetCurrentUserId() => UserId;
        public Guid? TryGetCurrentUserId() => UserId;
        public string GetCurrentUsername() => "tester";
        public string? GetCurrentUserRole() => role;
    }

    private sealed class TestTenantContextAccessor : ITenantContextAccessor
    {
        public Guid? GetCurrentClinicId() => null;
    }
    [Theory]
    [InlineData(NoteType.Daily, false, false)]
    [InlineData(NoteType.Daily, true, false)]
    [InlineData(NoteType.ProgressNote, false, false)]
    [InlineData(NoteType.Daily, true, true)]
    public async Task DailyQuestionnaire_RejectsOmissionAcrossTypesAndVariants_AndInvalidDryNeedlingAnswers(
        NoteType requestedType, bool dryNeedling, bool invalidVersion)
    {
        var patient = new Patient { FirstName = "Synthetic", LastName = "Retention" };
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            DailyTreatment = new() { Questionnaire = new() { HepAdherence = "Daily" } }
        };
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            ContentJson = JsonSerializer.Serialize(payload),
            DateOfService = new DateTime(2026, 11, 6),
            LastModifiedUtc = new DateTime(2026, 11, 6, 12, 0, 0, DateTimeKind.Utc)
        };
        _context.AddRange(patient, note);
        await _context.SaveChangesAsync();
        var originalJson = note.ContentJson;
        var originalModified = note.LastModifiedUtc;
        payload.DailyTreatment.Questionnaire = invalidVersion ? new() { Version = 99 } : null;
        payload.DryNeedling = dryNeedling ? new() : null;

        var response = await _service.SaveAsync(new()
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            NoteType = requestedType,
            DateOfService = note.DateOfService,
            ExpectedLastModifiedUtc = originalModified,
            Payload = payload
        });

        Assert.False(response.IsValid);
        Assert.Contains(response.Errors, error => error.Contains(invalidVersion ? "version" : "compatible client"));
        Assert.Equal(originalJson, note.ContentJson);
        Assert.Equal(originalModified, note.LastModifiedUtc);
        Assert.Equal(NoteType.Daily, note.NoteType);
        Assert.False(_context.ChangeTracker.HasChanges());
        Assert.Equal(originalJson, (await _context.ClinicalNotes.AsNoTracking().SingleAsync()).ContentJson);
    }

    [Theory]
    [InlineData("omit", NoteType.Daily)]
    [InlineData("add", NoteType.Daily)]
    [InlineData("score", NoteType.Daily)]
    [InlineData("type", NoteType.Daily)]
    [InlineData("timestamp", NoteType.Daily)]
    [InlineData("duplicate", NoteType.Daily)]
    [InlineData("omit", NoteType.ProgressNote)]
    public async Task DailyOutcomes_RejectChangesBeforeMutatingTrackedNoteOrEvidence(string change, NoteType requestedType)
    {
        var patient = new Patient { FirstName = "Synthetic", LastName = "Outcomes" };
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            ContentJson = "{}",
            DateOfService = new DateTime(2026, 11, 6),
            LastModifiedUtc = DateTime.UtcNow.AddMinutes(-1)
        };
        var recorded = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var clinician = Guid.NewGuid();
        var first = new OutcomeMeasureResult { PatientId = patient.Id, NoteId = note.Id, MeasureType = OutcomeMeasureType.LEFS, Score = 44, DateRecorded = recorded, ClinicianId = clinician };
        var second = new OutcomeMeasureResult { PatientId = patient.Id, NoteId = note.Id, MeasureType = OutcomeMeasureType.LEFS, Score = 50, DateRecorded = recorded, ClinicianId = clinician };
        var metric = new ObjectiveMetric { NoteId = note.Id, BodyPart = BodyPart.Knee, MetricType = MetricType.ROM, Value = "90" };
        _context.AddRange(patient, note, first, second, metric);
        await _context.SaveChangesAsync();
        var originalModified = note.LastModifiedUtc;
        var payload = new NoteWorkspaceV2Payload
        {
            Objective = new()
            {
                OutcomeMeasures =
                [
                    new() { MeasureType = first.MeasureType, Score = first.Score, RecordedAtUtc = recorded },
                    new() { MeasureType = second.MeasureType, Score = second.Score, RecordedAtUtc = recorded }
                ]
            }
        };
        var entries = payload.Objective.OutcomeMeasures;
        switch (change)
        {
            case "omit": entries.Clear(); break;
            case "add": entries.Add(new() { MeasureType = OutcomeMeasureType.LEFS, Score = 55, RecordedAtUtc = recorded }); break;
            case "score": entries[0].Score++; break;
            case "type": entries[0].MeasureType = OutcomeMeasureType.QuickDASH; break;
            case "timestamp": entries[0].RecordedAtUtc = recorded.AddTicks(1); break;
            case "duplicate": entries[1].Score = first.Score; break;
        }

        var response = await _service.SaveAsync(new()
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            NoteType = requestedType,
            DateOfService = note.DateOfService,
            ExpectedLastModifiedUtc = originalModified,
            Payload = payload
        });

        Assert.False(response.IsValid);
        Assert.Contains(response.Errors, error => error.Contains("read-only"));
        Assert.Equal("{}", note.ContentJson);
        Assert.Equal(NoteType.Daily, note.NoteType);
        Assert.Equal(originalModified, note.LastModifiedUtc);
        Assert.False(_context.ChangeTracker.HasChanges());
        await _context.SaveChangesAsync(); // A later save in the same context must not persist a rejected edit.
        var outcomes = await _context.OutcomeMeasureResults.AsNoTracking().OrderBy(result => result.Score).ToListAsync();
        Assert.Equal(new[] { first.Id, second.Id }, outcomes.Select(result => result.Id));
        Assert.Equal(new[] { 44d, 50d }, outcomes.Select(result => result.Score));
        Assert.All(outcomes, result => { Assert.Equal(clinician, result.ClinicianId); Assert.Equal(recorded, result.DateRecorded); });
        Assert.Equal("90", (await _context.ObjectiveMetrics.AsNoTracking().SingleAsync()).Value);
    }

    [Fact]
    public async Task DailyOutcomes_RejectNewResultOnCreate()
    {
        var patient = new Patient { FirstName = "Synthetic", LastName = "NewDaily" };
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();
        var response = await _service.SaveAsync(new()
        {
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            DateOfService = new DateTime(2026, 11, 6),
            Payload = new() { Objective = new() { OutcomeMeasures = [new() { MeasureType = OutcomeMeasureType.LEFS, Score = 44, RecordedAtUtc = DateTime.UtcNow }] } }
        });
        Assert.False(response.IsValid);
        Assert.Contains(response.Errors, error => error.Contains("read-only"));
        Assert.Empty(_context.ClinicalNotes);
        Assert.Empty(_context.OutcomeMeasureResults);
        Assert.False(_context.ChangeTracker.HasChanges());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DailyOutcomes_UnchangedReorderedOrDuplicateHistoryRetainsOriginalRows(bool identicalEntries, bool forgedMetadata)
    {
        var patient = new Patient { FirstName = "Synthetic", LastName = "Historical" };
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            DateOfService = new DateTime(2026, 11, 6),
            LastModifiedUtc = DateTime.UtcNow.AddMinutes(-1)
        };
        var recorded = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var first = new OutcomeMeasureResult
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            MeasureType = OutcomeMeasureType.VAS,
            Score = 3,
            DateRecorded = recorded,
            ClinicianId = Guid.NewGuid()
        };
        var second = new OutcomeMeasureResult
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            MeasureType = identicalEntries ? OutcomeMeasureType.VAS : OutcomeMeasureType.LEFS,
            Score = identicalEntries ? 3 : 44,
            DateRecorded = recorded,
            ClinicianId = Guid.NewGuid()
        };
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            Objective = new()
            {
                OutcomeMeasures =
                [
                    new() { MeasureType = first.MeasureType, Score = first.Score, RecordedAtUtc = recorded },
                    new() { MeasureType = second.MeasureType, Score = second.Score, RecordedAtUtc = recorded }
                ]
            }
        };
        foreach (var entry in payload.Objective.OutcomeMeasures)
            entry.MinimumDetectableChange = new OutcomeMeasureRegistry().GetDefinition(entry.MeasureType).MinimumClinicallyImportantDifference;
        note.ContentJson = JsonSerializer.Serialize(payload);
        _context.AddRange(patient, note, first, second);
        await _context.SaveChangesAsync();
        foreach (var entry in payload.Objective.OutcomeMeasures)
            entry.MinimumDetectableChange = forgedMetadata ? 999 : null;
        payload.Objective.OutcomeMeasures.Reverse();
        payload.DailyTreatment.SubjectiveUpdate = "Unrelated draft edit";

        var response = await _service.SaveAsync(new()
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            NoteType = NoteType.Daily,
            DateOfService = note.DateOfService,
            ExpectedLastModifiedUtc = note.LastModifiedUtc,
            Payload = payload
        });

        Assert.True(response.IsValid, string.Join("; ", response.Errors));
        var rows = await _context.OutcomeMeasureResults.AsNoTracking().ToDictionaryAsync(result => result.Id);
        Assert.Equal(2, rows.Count);
        foreach (var original in new[] { first, second })
        {
            var persisted = rows[original.Id];
            Assert.Equal(original.ClinicianId, persisted.ClinicianId);
            Assert.Equal(original.Score, persisted.Score);
            Assert.Equal(original.MeasureType, persisted.MeasureType);
            Assert.Equal(recorded, persisted.DateRecorded);
        }
        var savedNote = await _context.ClinicalNotes.AsNoTracking().SingleAsync(n => n.Id == note.Id);
        var savedPayload = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(savedNote.ContentJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        foreach (var entry in savedPayload.Objective.OutcomeMeasures)
            Assert.Equal(new OutcomeMeasureRegistry().GetDefinition(entry.MeasureType).MinimumClinicallyImportantDifference,
                entry.MinimumDetectableChange);
        Assert.Equal("Unrelated draft edit", response.Workspace!.Payload.DailyTreatment.SubjectiveUpdate);
    }

    [Fact]
    public async Task DailyQuestionnaire_SaveReloadKeepsEveryAnswerAndHistoricalOutcomeProvenance()
    {
        var patient = new Patient { Id = Guid.NewGuid(), ClinicId = Guid.NewGuid(), FirstName = "Synthetic", LastName = "Daily" };
        var historicalClinician = Guid.NewGuid();
        var historicalResult = new OutcomeMeasureResult
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            ClinicianId = historicalClinician,
            MeasureType = OutcomeMeasureType.LEFS,
            Score = 44,
            DateRecorded = new DateTime(2026, 1, 1)
        };
        var questionnaire = new DailyQuestionnaireV1
        {
            OverallCondition = "Improved slightly",
            PainChange = "Decreased",
            DailyActivityEase = "More ease",
            ImprovedActivities = ["Walking"],
            SameActivities = ["Stairs"],
            WorseActivities = ["Lifting"],
            NewDifficultyActivities = ["Work tasks"],
            HepAdherence = "Daily",
            AdditionalInformation = "Synthetic report"
        };
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            Subjective = new() { CurrentPainScore = 0, IsPainScoreDocumented = true, BestPainScore = 0, WorstPainScore = 8, PainFrequency = "Only with specific activities", OtherLocation = "Left lateral knee" },
            DailyTreatment = new() { Questionnaire = questionnaire, PreviousTreatment = "Legacy evidence" },
            Objective = new() { OutcomeMeasures = [new() { MeasureType = historicalResult.MeasureType, Score = 44, RecordedAtUtc = historicalResult.DateRecorded }] }
        };
        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            NoteType = NoteType.Daily,
            DateOfService = new DateTime(2026, 10, 26),
            ContentJson = JsonSerializer.Serialize(payload),
            LastModifiedUtc = DateTime.UtcNow
        };
        historicalResult.NoteId = note.Id;
        _context.Patients.Add(patient); _context.ClinicalNotes.Add(note); _context.OutcomeMeasureResults.Add(historicalResult);
        await _context.SaveChangesAsync();
        var originalResultId = historicalResult.Id;
        var saved = await _service.SaveAsync(new()
        {
            NoteId = note.Id,
            PatientId = patient.Id,
            DateOfService = note.DateOfService,
            NoteType = NoteType.Daily,
            ExpectedLastModifiedUtc = note.LastModifiedUtc,
            Payload = payload
        });
        Assert.True(saved.IsValid, string.Join("; ", saved.Errors));
        var loaded = await _service.LoadAsync(patient.Id, note.Id);
        Assert.NotNull(loaded);
        Assert.Equal(JsonSerializer.Serialize(questionnaire), JsonSerializer.Serialize(loaded.Payload.DailyTreatment.Questionnaire));
        Assert.Equal("Legacy evidence", loaded.Payload.DailyTreatment.PreviousTreatment);
        Assert.True(loaded.Payload.Subjective.IsPainScoreDocumented);
        Assert.Equal(0, loaded.Payload.Subjective.CurrentPainScore);
        Assert.Equal("Only with specific activities", loaded.Payload.Subjective.PainFrequency);
        Assert.Equal("Left lateral knee", loaded.Payload.Subjective.OtherLocation);
        var outcome = Assert.Single(await _context.OutcomeMeasureResults.AsNoTracking().Where(o => o.NoteId == note.Id).ToListAsync());
        Assert.Equal(originalResultId, outcome.Id); Assert.Equal(historicalClinician, outcome.ClinicianId);
        payload.DailyTreatment.Questionnaire!.Version = 99;
        var invalid = await _service.SaveAsync(new()
        {
            NoteId = note.Id,
            PatientId = patient.Id,
            DateOfService = note.DateOfService,
            NoteType = NoteType.Daily,
            ExpectedLastModifiedUtc = loaded.LastModifiedUtc,
            Payload = payload
        });
        Assert.False(invalid.IsValid);
        Assert.Contains(invalid.Errors, e => e.Contains("version"));
        payload.DailyTreatment.Questionnaire = null;
        var olderClient = await _service.SaveAsync(new()
        {
            NoteId = note.Id,
            PatientId = patient.Id,
            DateOfService = note.DateOfService,
            NoteType = NoteType.Daily,
            ExpectedLastModifiedUtc = loaded.LastModifiedUtc,
            Payload = payload
        });
        Assert.False(olderClient.IsValid);
        Assert.Contains(olderClient.Errors, e => e.Contains("compatible client"));
        Assert.Equal(1, (await _service.LoadAsync(patient.Id, note.Id))!.Payload.DailyTreatment.Questionnaire!.Version);
    }

    [Fact]
    public async Task SignedRomLoad_PreservesAbsentComparisonAndSignatureDespiteMatchingHistory()
    {
        var patient = new Patient { FirstName = "Synthetic", LastName = "Signed", ClinicId = Guid.NewGuid() };
        var row = ObjectiveMetricDimensions.CreateRomRows(BodyPart.Cervical,
            new("cervical:flexion", "Flexion", null, "degrees", null, null))[0];
        row.Value = "41";
        var original = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
        {
            Objective = new() { MeasurementSchemaVersion = 1, Metrics = [row] }
        });
        var signed = new ClinicalNote
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            DateOfService = new DateTime(2026, 4, 2),
            NoteStatus = NoteStatus.Signed,
            SignatureHash = "synthetic-signature",
            ContentJson = original
        };
        var prior = new ClinicalNote { PatientId = patient.Id, ClinicId = patient.ClinicId, DateOfService = signed.DateOfService.AddDays(-1) };
        prior.ObjectiveMetrics.Add(new ObjectiveMetric
        {
            BodyPart = row.BodyPart,
            MetricType = row.MetricType,
            MovementId = row.MovementId,
            MotionMode = row.MotionMode,
            Unit = row.Unit,
            Value = "38"
        });
        _context.AddRange(patient, prior, signed);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        var load = await _service.LoadAsync(patient.Id, signed.Id);
        var savedRow = Assert.Single(load!.Payload.Objective.Metrics);
        Assert.Null(savedRow.PreviousValue);
        Assert.Equal("41", savedRow.Value);
        var stored = await _context.ClinicalNotes.AsNoTracking().SingleAsync(n => n.Id == signed.Id);
        Assert.Equal(original, stored.ContentJson);
        Assert.Equal("synthetic-signature", stored.SignatureHash);
    }

    [Theory]
    [InlineData(MetricType.Girth, false, false, "4/5")]
    [InlineData(MetricType.MMT, false, false, null)]
    [InlineData(MetricType.Girth, true, false, null)]
    [InlineData(MetricType.Girth, false, true, null)]
    public async Task NonRomPreview_PreservesUnclassifiedGradesAndOnlyMatchesUnambiguousOtherMeasures(MetricType kind, bool secondHistory, bool secondCurrent, string? expected)
    {
        var patient = new Patient { FirstName = "Synthetic", LastName = "Strength", ClinicId = Guid.NewGuid() };
        var prior = new ClinicalNote { PatientId = patient.Id, ClinicId = patient.ClinicId, DateOfService = DateTime.UnixEpoch };
        prior.ObjectiveMetrics.Add(new ObjectiveMetric { BodyPart = BodyPart.Knee, MetricType = kind, Value = "4/5" });
        if (secondHistory)
            prior.ObjectiveMetrics.Add(new ObjectiveMetric { BodyPart = BodyPart.Knee, MetricType = kind, Value = "3/5" });
        var rows = new List<ObjectiveMetricInputV2> { new() { Name = "Flexion", BodyPart = BodyPart.Knee, MetricType = kind, Value = "5/5" } };
        if (secondCurrent)
            rows.Add(new() { Name = "Extension", BodyPart = BodyPart.Knee, MetricType = kind, Value = "4/5" });
        var draft = new ClinicalNote
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            DateOfService = prior.DateOfService.AddDays(1),
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload { Objective = new() { Metrics = rows } })
        };
        _context.AddRange(patient, prior, draft);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        var loaded = await _service.LoadAsync(patient.Id, draft.Id);
        Assert.Equal(rows.Count, loaded!.Payload.Objective.Metrics.Count);
        Assert.All(loaded.Payload.Objective.Metrics, row => Assert.Equal(expected, row.PreviousValue));
    }

    [Fact]
    public async Task RomDimensions_KeepSixCellsAndTheirOwnPriorValuesAcrossTypedJsonAndReload()
    {
        var patient = new Patient { Id = Guid.NewGuid(), ClinicId = Guid.NewGuid(), FirstName = "Synthetic", LastName = "ROM" };
        var rows = ObjectiveMetricDimensions.CreateRomRows(BodyPart.Knee, new("knee:flexion", "Flexion", "0-135 degrees", "degrees", "source.md", "v1"))
            .Concat(ObjectiveMetricDimensions.CreateRomRows(BodyPart.Cervical, new("cervical:flexion", "Flexion", "0-45 degrees", "degrees", "source.md", "v1"))).ToList();
        var prior = new ClinicalNote { Id = Guid.NewGuid(), PatientId = patient.Id, ClinicId = patient.ClinicId, NoteType = NoteType.Evaluation, DateOfService = new DateTime(2026, 1, 1), ContentJson = "{}" };
        _context.Patients.Add(patient); _context.ClinicalNotes.Add(prior);
        for (var i = 0; i < rows.Count; i++)
        {
            var m = rows[i]; m.Value = (100 + i).ToString();
            _context.ObjectiveMetrics.Add(new()
            {
                NoteId = prior.Id,
                Name = m.Name,
                MovementId = m.MovementId,
                BodyPart = m.BodyPart,
                MetricType = m.MetricType,
                Side = m.Side,
                MotionMode = m.MotionMode,
                Unit = m.Unit,
                Value = (80 + i).ToString()
            });
        }
        await _context.SaveChangesAsync();
        var result = await _service.SaveAsync(new()
        {
            PatientId = patient.Id,
            NoteType = NoteType.Evaluation,
            DateOfService = new DateTime(2026, 2, 1),
            Payload = new() { Objective = new() { MeasurementSchemaVersion = 1, Metrics = rows } }
        });
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        var loaded = await _service.LoadAsync(patient.Id, result.Workspace!.NoteId); Assert.NotNull(loaded);
        var storedJson = await _context.ClinicalNotes.Where(n => n.Id == loaded.NoteId).Select(n => n.ContentJson).SingleAsync();
        var stored = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(storedJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.DoesNotContain("editorRowId", storedJson, StringComparison.OrdinalIgnoreCase);
        var typed = await _context.ObjectiveMetrics.Where(m => m.NoteId == loaded.NoteId).ToListAsync(); Assert.Equal(6, typed.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var key = ObjectiveMetricDimensions.Key(rows[i]);
            var jsonRow = Assert.Single(loaded.Payload.Objective.Metrics.Where(m => ObjectiveMetricDimensions.Key(m) == key));
            var typedRow = Assert.Single(typed.Where(m => ObjectiveMetricDimensions.Key(m) == key));
            Assert.Equal((100 + i).ToString(), jsonRow.Value); Assert.Equal(jsonRow.Value, typedRow.Value);
            Assert.Equal(jsonRow.PreviousValue, typedRow.PreviousValue);
            Assert.Equal(typedRow.PreviousValue, stored.Objective.Metrics.Single(m => ObjectiveMetricDimensions.Key(m) == key).PreviousValue);
            Assert.Equal((80 + i).ToString(), jsonRow.PreviousValue); Assert.Equal(rows[i].NormValue, typedRow.NormValue);
            Assert.Equal("source.md", typedRow.ReferenceDocumentPath);
        }
        var stale = loaded.LastModifiedUtc.AddSeconds(-1);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => _service.SaveAsync(new()
        {
            PatientId = patient.Id,
            NoteId = loaded.NoteId,
            NoteType = NoteType.Evaluation,
            DateOfService = loaded.DateOfService,
            ExpectedLastModifiedUtc = stale,
            Payload = loaded.Payload
        }));
        Assert.Equal(6, await _context.ObjectiveMetrics.CountAsync(m => m.NoteId == loaded.NoteId));
    }

    [Fact]
    public async Task UnversionedWorkspaceReconcilesSharedAndTypedOnlyGradesBeforeReplacingRows()
    {
        var patient = new Patient { FirstName = "Synthetic", LastName = "Mixed", ClinicId = Guid.NewGuid() };
        var payload = new NoteWorkspaceV2Payload
        {
            Objective = new()
            {
                Metrics =
                [
                    new() { MetricType = MetricType.ROM, BodyPart = BodyPart.Knee, Value = "110" },
                    new() { MetricType = MetricType.Other, BodyPart = BodyPart.Knee, Name = "Original label", Value = "shared" },
                    new() { MetricType = MetricType.Other, BodyPart = BodyPart.Knee, IsAuthoredOther = true, Value = "editable" }
                ]
            }
        };
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            NoteType = NoteType.Evaluation,
            DateOfService = new DateTime(2026, 3, 1),
            ContentJson = JsonSerializer.Serialize(payload)
        };
        note.ObjectiveMetrics.Add(new() { MetricType = MetricType.Other, BodyPart = BodyPart.Knee, Value = "shared" });
        note.ObjectiveMetrics.Add(new() { MetricType = MetricType.Other, BodyPart = BodyPart.Hip, Value = "typed only" });
        for (var i = 0; i < 2; i++)
            note.ObjectiveMetrics.Add(new() { MetricType = MetricType.MMT, BodyPart = BodyPart.Knee, Value = "archived" });
        _context.AddRange(patient, note);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var loaded = (await _service.LoadAsync(patient.Id, note.Id))!;
        var rows = loaded.Payload.Objective.Metrics;
        Assert.Equal(6, rows.Count);
        Assert.Equal("Original label", Assert.Single(rows, row => row.Value == "shared").Name);
        Assert.Equal(2, rows.Count(row => row.Value == "archived"));
        Assert.Single(rows, row => row.Value == "typed only");
        var request = new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            DateOfService = note.DateOfService,
            NoteType = note.NoteType,
            Payload = loaded.Payload
        };
        var historical = rows.First(row => row.Value == "archived");
        rows.Remove(historical);
        Assert.False((await _service.SaveAsync(request)).IsValid);
        Assert.Equal(4, await _context.ObjectiveMetrics.CountAsync(m => m.NoteId == note.Id));
        rows.Add(historical);
        Assert.Single(rows, row => row.IsAuthoredOther).Value = "updated";
        var saved = await _service.SaveAsync(request);
        Assert.True(saved.IsValid, string.Join("; ", saved.Errors));
        _context.ChangeTracker.Clear();
        var reloaded = (await _service.LoadAsync(patient.Id, note.Id))!;
        var after = reloaded.Payload.Objective.Metrics;
        Assert.Equal(6, after.Count);
        Assert.Equal("updated", Assert.Single(after, row => row.IsAuthoredOther).Value);
        after.RemoveAll(row => row.IsAuthoredOther);
        request.Payload = reloaded.Payload;
        Assert.True((await _service.SaveAsync(request)).IsValid);
        var persisted = await _context.ObjectiveMetrics.AsNoTracking().Where(m => m.NoteId == note.Id).ToListAsync();
        Assert.Equal(5, persisted.Count);
        Assert.Equal(2, persisted.Count(row => row.Value == "archived"));
        Assert.Single(persisted, row => row.Value == "typed only");
        Assert.DoesNotContain(persisted, row => row.Value == "updated");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public async Task PreviousStrengthRequiresAConfirmedV2GradeEvenWhenTheLegacyValueMatchesTheCatalog(int? version)
    {
        var patient = new Patient { FirstName = "Synthetic", LastName = "History", ClinicId = Guid.NewGuid() };
        var row = GradedObservations.New(BodyPart.Knee, MetricType.MMT, "knee:flexion", "Flexion", "Left");
        row.Value = GradedObservations.Grades(MetricType.MMT)[3];
        var objective = new WorkspaceObjectiveV2 { MeasurementSchemaVersion = version, Metrics = [row] };
        var prior = new ClinicalNote
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            DateOfService = DateTime.UnixEpoch,
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload { Objective = objective })
        };
        prior.ObjectiveMetrics.Add(new()
        {
            MetricType = MetricType.MMT,
            BodyPart = row.BodyPart,
            MovementId = row.MovementId,
            Name = row.Name,
            Side = row.Side,
            Unit = row.Unit,
            ReferenceDocumentPath = row.ReferenceDocumentPath,
            ReferenceVersion = row.ReferenceVersion,
            Value = row.Value
        });
        objective.MeasurementSchemaVersion = 2;
        var confirmedJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload { Objective = objective });
        row.Value = "";
        var draft = new ClinicalNote
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            DateOfService = prior.DateOfService.AddDays(1),
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload { Objective = objective })
        };
        _context.AddRange(patient, prior, draft);
        await _context.SaveChangesAsync();
        var loaded = (await _service.LoadAsync(patient.Id, draft.Id))!;
        Assert.Null(Assert.Single(loaded.Payload.Objective.Metrics).PreviousValue);
        var history = (await _service.LoadAsync(patient.Id, prior.Id))!.Payload;
        Assert.True(Assert.Single(history.Objective.Metrics).IsLegacyMmt);
        Assert.NotEmpty(ObjectiveMetricDimensions.ValidateJsonRevision(prior.ContentJson, confirmedJson));
        history.Objective.MeasurementSchemaVersion = 2;
        var promoted = JsonSerializer.Serialize(history);
        Assert.Empty(ObjectiveMetricDimensions.ValidateJsonRevision(prior.ContentJson, promoted));
        prior.ContentJson = promoted;
        await _context.SaveChangesAsync();
        loaded = (await _service.LoadAsync(patient.Id, draft.Id))!;
        Assert.Null(Assert.Single(loaded.Payload.Objective.Metrics).PreviousValue);
        prior.ContentJson = confirmedJson;
        await _context.SaveChangesAsync();
        loaded = (await _service.LoadAsync(patient.Id, draft.Id))!;
        Assert.Equal(GradedObservations.Grades(MetricType.MMT)[3], Assert.Single(loaded.Payload.Objective.Metrics).PreviousValue);
    }

    [Fact]
    public async Task PreviousStrengthCountsOneConfirmedGradeAlongsideAnIdenticalLegacyCopy()
    {
        var patient = new Patient { FirstName = "Synthetic", LastName = "History", ClinicId = Guid.NewGuid() };
        var grade = GradedObservations.Grades(MetricType.MMT)[3];
        static ObjectiveMetricInputV2 Strength() => GradedObservations.New(BodyPart.Knee, MetricType.MMT, "knee:flexion", "Flexion", "Left");
        ClinicalNote Note(DateTime date, params ObjectiveMetricInputV2[] rows) => new()
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            DateOfService = date,
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
            {
                Objective = new() { MeasurementSchemaVersion = 2, Metrics = rows.ToList() }
            })
        };
        static ObjectiveMetric TypedCopy(ObjectiveMetricInputV2 row) => new()
        {
            MetricType = row.MetricType,
            BodyPart = row.BodyPart,
            MovementId = row.MovementId,
            Name = row.Name,
            Side = row.Side,
            Unit = row.Unit,
            Value = row.Value
        };

        var legacy = Strength();
        legacy.IsLegacyMmt = true;
        legacy.Value = grade;
        var confirmed = Strength();
        confirmed.Value = grade;
        var prior = Note(DateTime.UnixEpoch, legacy, confirmed);
        prior.ObjectiveMetrics.Add(TypedCopy(legacy));
        prior.ObjectiveMetrics.Add(TypedCopy(confirmed));
        var draft = Note(prior.DateOfService.AddDays(1), Strength());
        _context.AddRange(patient, prior, draft);
        await _context.SaveChangesAsync();

        var loaded = (await _service.LoadAsync(patient.Id, draft.Id))!;
        Assert.Equal(grade, Assert.Single(loaded.Payload.Objective.Metrics).PreviousValue);
        Assert.Equal(2, await _context.ObjectiveMetrics.CountAsync(m => m.NoteId == prior.Id));

        // Separate notes on the same day still provide two independent candidates.
        var second = Note(prior.DateOfService, confirmed);
        second.ObjectiveMetrics.Add(TypedCopy(confirmed));
        _context.Add(second);
        await _context.SaveChangesAsync();
        loaded = (await _service.LoadAsync(patient.Id, draft.Id))!;
        Assert.Null(Assert.Single(loaded.Payload.Objective.Metrics).PreviousValue);
    }

    [Fact]
    public async Task SeparateGrades_SqliteRoundTripKeepsKindsAndSidesAndRejectsCrossGrade()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        using var context = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await context.Database.EnsureCreatedAsync();
        var service = CreateService(context);
        var patient = new Patient { FirstName = "Synthetic", LastName = "Grades", ClinicId = Guid.NewGuid() };
        context.Clinics.Add(new Clinic { Id = patient.ClinicId!.Value, Name = "Synthetic", Slug = "synthetic-grades" });
        context.Patients.Add(patient);
        await context.SaveChangesAsync();
        var rom = ObjectiveMetricDimensions.CreateRomRows(BodyPart.Knee, new("knee:flexion", "Flexion", null, "degrees", null, null)).ToList();
        rom[0].Value = "105";
        var mmt = GradedObservations.SeedMmt(rom, []);
        mmt[0].Value = GradedObservations.Grades(MetricType.MMT)[9];
        mmt[1].Value = GradedObservations.Grades(MetricType.MMT)[10];
        var left = GradedObservations.New(BodyPart.Knee, MetricType.JointMobility, "joint:1", "Retained assessment", "Left");
        var right = GradedObservations.New(BodyPart.Knee, MetricType.JointMobility, "joint:1", "Removed assessment", "Right");
        left.Value = GradedObservations.Grades(MetricType.JointMobility)[2];
        right.Value = GradedObservations.Grades(MetricType.JointMobility)[3];
        var saved = await service.SaveAsync(new()
        {
            PatientId = patient.Id,
            NoteType = NoteType.Evaluation,
            DateOfService = new(2026, 3, 1),
            Payload = new() { Objective = new() { MeasurementSchemaVersion = 2, Metrics = rom.Concat(mmt).Concat([left, right]).ToList() } }
        });
        Assert.True(saved.IsValid, string.Join("; ", saved.Errors));
        var loaded = await service.LoadAsync(patient.Id, saved.Workspace!.NoteId);
        Assert.NotNull(loaded);
        var typed = await context.ObjectiveMetrics.Where(m => m.NoteId == loaded.NoteId).AsNoTracking().ToListAsync();
        Assert.Equal(8, typed.Count);
        Assert.Equal("105", typed.Single(m => m.MetricType == MetricType.ROM && m.Side == "Left" && m.MotionMode == RomMotionMode.Active).Value);
        Assert.Equal(left.Value, typed.Single(m => m.MetricType == MetricType.JointMobility && m.Side == "Left").Value);
        Assert.Equal(right.Value, typed.Single(m => m.MetricType == MetricType.JointMobility && m.Side == "Right").Value);
        var before = (await context.ClinicalNotes.AsNoTracking().SingleAsync()).ContentJson;
        var strength = loaded.Payload.Objective.Metrics.Single(m => m.MetricType == MetricType.MMT && m.Side == "Left");
        strength.Value = left.Value;
        var revision = new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            NoteId = loaded.NoteId,
            NoteType = NoteType.Evaluation,
            DateOfService = loaded.DateOfService,
            ExpectedLastModifiedUtc = loaded.LastModifiedUtc,
            Payload = loaded.Payload
        };
        var rejected = await service.SaveAsync(revision);
        Assert.False(rejected.IsValid);
        Assert.Equal(before, (await context.ClinicalNotes.AsNoTracking().SingleAsync()).ContentJson);
        Assert.Equal(mmt[0].Value, (await context.ObjectiveMetrics.AsNoTracking().SingleAsync(m => m.MetricType == MetricType.MMT && m.Side == "Left")).Value);

        strength.Value = mmt[0].Value;
        loaded.Payload.Objective.Metrics.RemoveAll(m => m.MetricType == MetricType.ROM || m.MetricType == MetricType.JointMobility && m.Side == "Right");
        var removed = await service.SaveAsync(revision);
        Assert.True(removed.IsValid, string.Join("; ", removed.Errors));
        var after = await service.LoadAsync(patient.Id, loaded.NoteId);
        Assert.Equal(2, after!.Payload.Objective.MeasurementSchemaVersion);
        var remaining = after.Payload.Objective.Metrics;
        Assert.Equal(2, remaining.Count(m => m.MetricType == MetricType.MMT));
        Assert.Equal(left.Value, Assert.Single(remaining, m => m.MetricType == MetricType.JointMobility).Value);
        Assert.Equal(3, await context.ObjectiveMetrics.CountAsync(m => m.NoteId == loaded.NoteId));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => service.SaveAsync(revision));
    }

}
