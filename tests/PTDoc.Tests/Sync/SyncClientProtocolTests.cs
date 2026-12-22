using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PTDoc.Application.Compliance;
using PTDoc.Application.NoteTemplates;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.Services;
using PTDoc.Application.Sync;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Compliance;
using PTDoc.Infrastructure.Data;
using PTDoc.Infrastructure.Sync;
using System.Text.Json;
using Xunit;

namespace PTDoc.Tests.Sync;

/// <summary>
/// Tests for the server-side sync protocol: ReceiveClientPushAsync and GetClientDeltaAsync.
/// Covers Sprint R requirements:
///  - Entity allowlist expansion (Patient, Appointment, IntakeForm, ClinicalNote, ObjectiveMetric, AuditLog)
///  - Conflict detection (timestamps, signed notes, locked intakes)
///  - Conflict resolution rules (draft LWW, signed immutable, intake locked)
///  - Reconnect sync and multi-device conflict scenarios
/// </summary>
[Xunit.Trait("Category", "OfflineSync")]
public class SyncClientProtocolTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TenantlessOutcomePush_RequiresDestinationClinic(bool update, bool sameClinic)
    {
        using var context = CreateInMemoryContext();
        var patient = new Patient { FirstName = "Synthetic", LastName = "ClinicOutcome", ClinicId = Guid.NewGuid() };
        var note = new ClinicalNote { PatientId = patient.Id, ClinicId = patient.ClinicId, NoteType = NoteType.Evaluation, ContentJson = "{}" };
        var questionnaire = PTDoc.Infrastructure.Outcomes.PatientOutcomeRelease.Catalog.Single(q => q.Definition.InstrumentId == "lefs");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var source = new IntakeForm
        {
            PatientId = patient.Id,
            EncounterNoteId = note.Id,
            ClinicId = sameClinic ? patient.ClinicId : Guid.NewGuid(),
            QuestionnaireDefinitionId = PTDoc.Application.Intake.IntakeQuestionnaireDefinitions.EvaluationFullV1,
            IsLocked = true,
            SubmittedAt = DateTime.UtcNow.AddMinutes(-5),
            ResponseJson = JsonSerializer.Serialize(new PTDoc.Application.Services.IntakeResponseDraft
            {
                PatientOutcomes = new()
                {
                    Choices = [questionnaire],
                    Responses = [new("lefs", questionnaire.Definition.Version, [])]
                }
            }, json)
        };
        context.Patients.Add(patient);
        context.IntakeForms.Add(source);
        if (update) context.ClinicalNotes.Add(note);
        await context.SaveChangesAsync();
        var payload = new NoteWorkspaceV2Payload { IntakeOutcomes = PTDoc.Infrastructure.Notes.Workspace.IntakeOutcomeProjection.From(source) };
        var request = new ClientSyncPushRequest
        {
            Items = [new ClientSyncPushItem
            {
                EntityType = "ClinicalNote", ServerId = note.Id, LocalId = 1, OperationId = Guid.NewGuid(),
                Operation = update ? "Update" : "Create", LastModifiedUtc = DateTime.UtcNow,
                DataJson = JsonSerializer.Serialize(new { patientId = patient.Id, noteType = "Evaluation", contentJson = JsonSerializer.Serialize(payload, json) })
            }]
        };
        var engine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var result = await engine.ReceiveClientPushAsync(request);
        Assert.Equal(sameClinic ? 1 : 0, result.AcceptedCount);
        if (!sameClinic) Assert.Equal("Error", Assert.Single(result.Items).Status);
        var notes = await context.ClinicalNotes.AsNoTracking().ToListAsync();
        if (sameClinic)
        {
            var saved = Assert.Single(notes);
            Assert.Equal(patient.ClinicId, saved.ClinicId);
            Assert.Equal(source.Id, JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(saved.ContentJson, json)!.IntakeOutcomes!.IntakeId);
        }
        else if (update) Assert.Equal("{}", Assert.Single(notes).ContentJson);
        else Assert.Empty(notes);
        Assert.Equal(sameClinic ? 1 : 0, (await engine.ReceiveClientPushAsync(request)).AcceptedCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutcomeSnapshotPush_RejectsDuplicatePropertiesWithoutPersistingChanges(bool update)
    {
        using var context = CreateInMemoryContext();
        var patient = new Patient { FirstName = "Synthetic", LastName = "OutcomeSync", ClinicId = Guid.NewGuid() };
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            NoteType = NoteType.Evaluation,
            ContentJson = "{}",
            LastModifiedUtc = DateTime.UtcNow.AddMinutes(-5)
        };
        context.Patients.Add(patient);
        if (update) context.ClinicalNotes.Add(note);
        await context.SaveChangesAsync();
        var originalVersion = note.LastModifiedUtc;
        var snapshot = JsonSerializer.Serialize(new PTDoc.Application.Outcomes.WorkspaceIntakeOutcomeSnapshot(
            Guid.NewGuid(), DateTime.UtcNow, [], []));
        var content = $"{{\"intakeOutcomes\":null,\"IntakeOutcomes\":{snapshot}}}";
        var engine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var request = new ClientSyncPushRequest
        {
            Items = [new ClientSyncPushItem
            {
                EntityType = "ClinicalNote", ServerId = update ? note.Id : Guid.Empty,
                LocalId = 1, OperationId = Guid.NewGuid(), Operation = update ? "Update" : "Create",
                LastModifiedUtc = DateTime.UtcNow,
                DataJson = JsonSerializer.Serialize(new { patientId = patient.Id, noteType = "Evaluation", contentJson = content })
            }]
        };

        var response = await engine.ReceiveClientPushAsync(request);
        Assert.Equal(0, response.AcceptedCount);
        Assert.Equal("Error", Assert.Single(response.Items).Status);
        await context.SaveChangesAsync();
        var notes = await context.ClinicalNotes.AsNoTracking().ToListAsync();
        if (update)
        {
            var retained = Assert.Single(notes);
            Assert.Equal("{}", retained.ContentJson);
            Assert.Equal(originalVersion, retained.LastModifiedUtc);
        }
        else Assert.Empty(notes);
        var replay = await engine.ReceiveClientPushAsync(request);
        Assert.Equal(0, replay.AcceptedCount);
        Assert.Equal("Error", Assert.Single(replay.Items).Status);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task IssuedIntake_RejectsSyncTypeChangesWithoutMutatingNote(bool dryNeedling, bool submitted)
    {
        using var context = CreateInMemoryContext();
        var patient = new Patient { FirstName = "Synthetic", LastName = "TypeLock", ClinicId = Guid.NewGuid() };
        var payload = new NoteWorkspaceV2Payload { NoteType = dryNeedling ? NoteType.Daily : NoteType.Evaluation };
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            NoteType = payload.NoteType,
            ContentJson = JsonSerializer.Serialize(payload),
            LastModifiedUtc = DateTime.UtcNow.AddMinutes(-5)
        };
        var intake = new IntakeForm
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            EncounterNoteId = note.Id,
            QuestionnaireDefinitionId = PTDoc.Application.Intake.IntakeQuestionnaireDefinitions.ForNoteType(note.NoteType),
            IsLocked = submitted,
            SubmittedAt = submitted ? DateTime.UtcNow : null,
            ResponseJson = "{\"answer\":\"retain\"}",
            Consents = "{\"treatmentConsentAccepted\":true}"
        };
        context.Patients.Add(patient);
        context.ClinicalNotes.Add(note);
        context.IntakeForms.Add(intake);
        await context.SaveChangesAsync();
        var originalJson = note.ContentJson;
        var originalVersion = note.LastModifiedUtc;
        payload.DryNeedling = dryNeedling ? new() : null;
        var engine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var request = new ClientSyncPushRequest
        {
            Items = [new ClientSyncPushItem
            {
                EntityType = "ClinicalNote", ServerId = note.Id, LocalId = 1, OperationId = Guid.NewGuid(),
                Operation = "Update", LastModifiedUtc = DateTime.UtcNow,
                DataJson = JsonSerializer.Serialize(new { isReEvaluation = !dryNeedling, contentJson = JsonSerializer.Serialize(payload) })
            }]
        };

        var result = await engine.ReceiveClientPushAsync(request);
        Assert.Equal(0, result.AcceptedCount);
        Assert.Equal("Error", Assert.Single(result.Items).Status);
        await context.SaveChangesAsync();
        var saved = await context.ClinicalNotes.AsNoTracking().SingleAsync();
        Assert.Equal(originalJson, saved.ContentJson);
        Assert.Equal(originalVersion, saved.LastModifiedUtc);
        Assert.False(saved.IsReEvaluation);
        var retained = await context.IntakeForms.AsNoTracking().SingleAsync();
        Assert.Equal(intake.ResponseJson, retained.ResponseJson);
        Assert.Equal(intake.Consents, retained.Consents);
        var replay = await engine.ReceiveClientPushAsync(request);
        Assert.Equal("Error", Assert.Single(replay.Items).Status);
    }

    private ApplicationDbContext CreateInMemoryContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        return new ApplicationDbContext(options);
    }

    private static ISignatureService CreateSignatureService(ApplicationDbContext context, Mock<IAuditService>? auditMock = null)
    {
        var audit = auditMock?.Object ?? Mock.Of<IAuditService>();
        var clinicalRules = new Mock<IClinicalRulesEngine>();
        clinicalRules
            .Setup(engine => engine.RunClinicalValidationAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RuleEvaluationResult>());

        var addendumService = new AddendumService(context, audit);

        return new SignatureService(
            context,
            audit,
            clinicalRules.Object,
            new HashService(),
            addendumService);
    }

    [Theory]
    [InlineData(false, "version")]
    [InlineData(true, "version")]
    [InlineData(false, "partial")]
    [InlineData(true, "partial")]
    [InlineData(true, "prior-partial")]
    [InlineData(true, "omit")]
    [InlineData(true, "legacy")]
    [InlineData(false, "missing-schema")]
    [InlineData(true, "missing-schema")]
    public async Task ProgressHistoryPush_RejectsInvalidOrOmittedEvidenceWithoutPersistingDraftChanges(bool update, string change)
    {
        using var context = CreateInMemoryContext();
        var patient = new Patient { FirstName = "Synthetic", LastName = "DailySync", ClinicId = Guid.NewGuid() };
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.ProgressNote,
            ProgressQuestionnaire = new() { PercentImproved = 37.5m }
        };
        if (change == "prior-partial") payload.ProgressQuestionnaire.Activities = new() { Baseline = null! };
        var originalJson = JsonSerializer.Serialize(payload);
        var originalModified = DateTime.UtcNow.AddMinutes(-5);
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            NoteType = NoteType.ProgressNote,
            ContentJson = originalJson,
            LastModifiedUtc = originalModified
        };
        context.Patients.Add(patient);
        if (update) context.ClinicalNotes.Add(note);
        await context.SaveChangesAsync();
        if (change == "prior-partial") payload.ProgressQuestionnaire.Activities = new();
        if (change == "version") payload.ProgressQuestionnaire.Activities = new() { Version = 99 };
        if (change == "partial") payload.ProgressQuestionnaire.Activities = new() { Baseline = null! };
        if (change == "omit") payload.ProgressQuestionnaire.PercentImproved = null;
        var content = change switch
        {
            "legacy" => "{\"subjective\":\"Older client edit\"}",
            "missing-schema" => "{\"subjective\":\"Legacy content\",\"progressQuestionnaire\":{\"percentImproved\":37.5}}",
            _ => JsonSerializer.Serialize(payload)
        };
        var engine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var request = new ClientSyncPushRequest
        {
            Items = [new ClientSyncPushItem
            {
                EntityType = "ClinicalNote", ServerId = update ? note.Id : Guid.Empty,
                LocalId = 1, OperationId = Guid.NewGuid(), Operation = update ? "Update" : "Create",
                LastModifiedUtc = DateTime.UtcNow,
                DataJson = JsonSerializer.Serialize(new { patientId = patient.Id, noteType = "ProgressNote", contentJson = content })
            }]
        };

        var response = await engine.ReceiveClientPushAsync(request);
        Assert.Equal(0, response.AcceptedCount);
        Assert.Equal("Error", Assert.Single(response.Items).Status);
        await context.SaveChangesAsync(); // Receipt saves and later saves must not leak rejected note changes.
        var notes = await context.ClinicalNotes.AsNoTracking().ToListAsync();
        if (update)
        {
            var saved = Assert.Single(notes);
            Assert.Equal(originalJson, saved.ContentJson);
            Assert.Equal(originalModified, saved.LastModifiedUtc);
            Assert.Equal(originalJson, note.ContentJson);
        }
        else Assert.Empty(notes);
        var replay = await engine.ReceiveClientPushAsync(request);
        Assert.Equal(0, replay.AcceptedCount);
        Assert.Equal("Error", Assert.Single(replay.Items).Status);
    }

    [Theory]
    [InlineData(false, "version")]
    [InlineData(true, "version")]
    [InlineData(false, "answer")]
    [InlineData(true, "answer")]
    [InlineData(true, "omit")]
    [InlineData(true, "legacy")]
    [InlineData(false, "missing-schema")]
    [InlineData(true, "missing-schema")]
    [InlineData(false, "null-section")]
    [InlineData(false, "outcome")]
    [InlineData(true, "outcome")]
    [InlineData(true, "outcome-omit")]
    [InlineData(true, "outcome-score")]
    [InlineData(true, "outcome-metadata")]
    public async Task DailyQuestionnairePush_RejectsInvalidOrOmittedAnswersWithoutPersistingDraftChanges(bool update, string change)
    {
        using var context = CreateInMemoryContext();
        var patient = new Patient { FirstName = "Synthetic", LastName = "DailySync", ClinicId = Guid.NewGuid() };
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            DailyTreatment = new() { Questionnaire = new() { HepAdherence = "Daily" } }
        };
        if (change.StartsWith("outcome-", StringComparison.Ordinal))
            payload.Objective.OutcomeMeasures = [new() { MeasureType = OutcomeMeasureType.VAS, Score = 3, MinimumDetectableChange = 2 }];
        var originalJson = JsonSerializer.Serialize(payload);
        var originalModified = DateTime.UtcNow.AddMinutes(-5);
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            NoteType = NoteType.Daily,
            ContentJson = originalJson,
            LastModifiedUtc = originalModified
        };
        context.Patients.Add(patient);
        if (update) context.ClinicalNotes.Add(note);
        await context.SaveChangesAsync();
        if (change == "outcome") payload.Objective.OutcomeMeasures = [new() { MeasureType = OutcomeMeasureType.VAS, Score = 3 }];
        if (change == "outcome-omit") payload.Objective.OutcomeMeasures.Clear();
        if (change == "outcome-score") payload.Objective.OutcomeMeasures[0].Score = 4;
        if (change == "outcome-metadata") payload.Objective.OutcomeMeasures[0].MinimumDetectableChange = 999;
        payload.DryNeedling = new();
        if (change == "version") payload.DailyTreatment.Questionnaire!.Version = 99;
        if (change == "answer") payload.DailyTreatment.Questionnaire!.HepAdherence = "invented";
        if (change == "omit") payload.DailyTreatment.Questionnaire = null;
        var content = change switch
        {
            "null-section" => "{\"schemaVersion\":2,\"dailyTreatment\":null}",
            "legacy" => """{"subjective":"Older client edit"}""",
            "missing-schema" => """{"subjective":"Legacy content","dailyTreatment":{"questionnaire":{"version":1,"hepAdherence":"Daily"}}}""",
            _ => JsonSerializer.Serialize(payload)
        };
        var engine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var request = new ClientSyncPushRequest
        {
            Items = [new ClientSyncPushItem
            {
                EntityType = "ClinicalNote", ServerId = update ? note.Id : Guid.Empty,
                LocalId = 1, OperationId = Guid.NewGuid(), Operation = update ? "Update" : "Create",
                LastModifiedUtc = DateTime.UtcNow,
                DataJson = JsonSerializer.Serialize(new { patientId = patient.Id, noteType = "Daily", contentJson = content })
            }]
        };

        var response = await engine.ReceiveClientPushAsync(request);
        Assert.Equal(0, response.AcceptedCount);
        Assert.Equal("Error", Assert.Single(response.Items).Status);
        await context.SaveChangesAsync(); // Receipt saves and later saves must not leak rejected note changes.
        var notes = await context.ClinicalNotes.AsNoTracking().ToListAsync();
        if (update)
        {
            var saved = Assert.Single(notes);
            Assert.Equal(originalJson, saved.ContentJson);
            Assert.Equal(originalModified, saved.LastModifiedUtc);
            Assert.Equal(originalJson, note.ContentJson);
        }
        else Assert.Empty(notes);
        var replay = await engine.ReceiveClientPushAsync(request);
        Assert.Equal(0, replay.AcceptedCount);
        Assert.Equal("Error", Assert.Single(replay.Items).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DailyQuestionnairePush_AcceptsValidCreateAndUpdate(bool update)
    {
        using var context = CreateInMemoryContext();
        var patient = new Patient { FirstName = "Synthetic", LastName = "DailySync", ClinicId = Guid.NewGuid() };
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            DailyTreatment = new() { Questionnaire = new() { HepAdherence = "Daily" } }
        };
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            NoteType = NoteType.Daily,
            ContentJson = JsonSerializer.Serialize(payload),
            LastModifiedUtc = DateTime.UtcNow.AddMinutes(-5)
        };
        context.Patients.Add(patient);
        if (update) context.ClinicalNotes.Add(note);
        await context.SaveChangesAsync();
        payload.DailyTreatment.Questionnaire!.HepAdherence = "Rarely";
        var engine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var response = await engine.ReceiveClientPushAsync(new ClientSyncPushRequest
        {
            Items = [new ClientSyncPushItem
            {
                EntityType = "ClinicalNote", ServerId = update ? note.Id : Guid.Empty,
                LocalId = 1, OperationId = Guid.NewGuid(), Operation = update ? "Update" : "Create",
                LastModifiedUtc = DateTime.UtcNow,
                DataJson = JsonSerializer.Serialize(new { patientId = patient.Id, noteType = "Daily", contentJson = JsonSerializer.Serialize(payload) })
            }]
        });

        Assert.Equal(1, response.AcceptedCount);
        var saved = await context.ClinicalNotes.AsNoTracking().SingleAsync();
        var reloaded = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(saved.ContentJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal("Rarely", reloaded.DailyTreatment.Questionnaire!.HepAdherence);
    }

    // ── GetClientDeltaAsync – entity allowlist tests ──────────────────────────

    [Theory]
    [InlineData("Update")]
    [InlineData("Delete")]
    public async Task LegacySync_CannotChangeEncounterIntake(string operation)
    {
        using var context = CreateInMemoryContext();
        var noteId = Guid.NewGuid();
        var form = new IntakeForm { PatientId = Guid.NewGuid(), EncounterNoteId = noteId, QuestionnaireDefinitionId = "evaluation-full-v1", ResponseJson = "{\"saved\":true}", LastModifiedUtc = DateTime.UtcNow.AddMinutes(-1) };
        context.IntakeForms.Add(form);
        await context.SaveChangesAsync();
        var engine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var result = await engine.ReceiveClientPushAsync(new ClientSyncPushRequest
        {
            Items = [new ClientSyncPushItem { EntityType = "IntakeForm", ServerId = form.Id, LocalId = 1, OperationId = Guid.NewGuid(), Operation = operation, DataJson = "{\"responseJson\":\"{}\"}", LastModifiedUtc = DateTime.UtcNow }]
        });
        Assert.Equal(0, result.AcceptedCount);
        Assert.Equal("{\"saved\":true}", (await context.IntakeForms.AsNoTracking().SingleAsync()).ResponseJson);
        var pulled = await engine.GetClientDeltaAsync(DateTime.MinValue, ["IntakeForm"]);
        Assert.Empty(pulled.Items);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LegacyDelta_ExcludesEncounterForms_AndPreservesPatientWideForms(bool allTypes, bool incremental)
    {
        using var context = CreateInMemoryContext();
        var watermark = DateTime.UtcNow.AddMinutes(-5);
        var patientId = Guid.NewGuid();
        var legacy = new IntakeForm { PatientId = patientId, LastModifiedUtc = watermark.AddMinutes(1) };
        var draft = new IntakeForm { PatientId = patientId, EncounterNoteId = Guid.NewGuid(), QuestionnaireDefinitionId = "evaluation-full-v1", LastModifiedUtc = watermark.AddMinutes(1) };
        var submitted = new IntakeForm { PatientId = patientId, EncounterNoteId = Guid.NewGuid(), QuestionnaireDefinitionId = "evaluation-full-v1", IsLocked = true, SubmittedAt = watermark, LastModifiedUtc = watermark.AddMinutes(1) };
        context.IntakeForms.AddRange(legacy, draft, submitted);
        await context.SaveChangesAsync();
        var engine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);

        var pulled = await engine.GetClientDeltaAsync(incremental ? watermark : null, allTypes ? null : ["IntakeForm"]);

        var item = Assert.Single(pulled.Items.Where(item => item.EntityType == "IntakeForm"));
        Assert.Equal(legacy.Id, item.ServerId);
        Assert.DoesNotContain(pulled.Items, item => item.ServerId == draft.Id || item.ServerId == submitted.Id);
        Assert.Equal(3, await context.IntakeForms.CountAsync());
    }

    [Fact]
    public async Task GetClientDeltaAsync_ReturnsIntakeForms_ModifiedAfterWatermark()
    {
        // Arrange
        var context = CreateInMemoryContext();
        var watermark = DateTime.UtcNow.AddMinutes(-5);

        var patient = new Patient
        {
            FirstName = "Test",
            LastName = "Patient",
            LastModifiedUtc = watermark.AddMinutes(-10),
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);

        var form = new IntakeForm
        {
            PatientId = patient.Id,
            TemplateVersion = "1.0",
            AccessToken = Guid.NewGuid().ToString(),
            StructuredDataJson = "{\"schemaVersion\":\"2026-03-30\",\"bodyPartSelections\":[{\"bodyPartId\":\"knee\",\"lateralities\":[\"left\"]}]}",
            ReviewedAtUtc = watermark.AddMinutes(2),
            ReviewedByUserId = Guid.NewGuid(),
            LastModifiedUtc = watermark.AddMinutes(1) // after watermark
        };
        var oldForm = new IntakeForm
        {
            PatientId = patient.Id,
            TemplateVersion = "1.0",
            AccessToken = Guid.NewGuid().ToString(),
            LastModifiedUtc = watermark.AddMinutes(-2) // before watermark
        };
        context.IntakeForms.AddRange(form, oldForm);
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(
            context,
            NullLogger<SyncEngine>.Instance,
            signatureService: CreateSignatureService(context));

        // Act
        var result = await syncEngine.GetClientDeltaAsync(watermark, new[] { "IntakeForm" });

        // Assert
        Assert.Single(result.Items);
        Assert.Equal("IntakeForm", result.Items[0].EntityType);
        Assert.Equal(form.Id, result.Items[0].ServerId);
        Assert.Contains("IsLocked", result.Items[0].DataJson);
        Assert.Contains("StructuredDataJson", result.Items[0].DataJson);
        Assert.Contains("ReviewedAtUtc", result.Items[0].DataJson);
        Assert.Contains("ReviewedByUserId", result.Items[0].DataJson);
    }

    [Fact]
    public async Task GetClientDeltaAsync_ReturnsClinicalNotes_ModifiedAfterWatermark()
    {
        // Arrange
        var context = CreateInMemoryContext();
        var watermark = DateTime.UtcNow.AddMinutes(-5);

        var patient = new Patient
        {
            FirstName = "Test",
            LastName = "Patient",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);

        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            CreatedUtc = DateTime.UtcNow.AddHours(-1),
            ParentNoteId = Guid.NewGuid(),
            IsAddendum = true,
            ContentJson = "{\"subjective\":\"Draft note\"}",
            LastModifiedUtc = watermark.AddMinutes(1) // after watermark
        };
        var oldNote = new ClinicalNote
        {
            PatientId = patient.Id,
            NoteType = NoteType.Evaluation,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{\"subjective\":\"Old note\"}",
            LastModifiedUtc = watermark.AddMinutes(-3) // before watermark
        };
        context.ClinicalNotes.AddRange(note, oldNote);
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(
            context,
            NullLogger<SyncEngine>.Instance,
            signatureService: CreateSignatureService(context));

        // Act
        var result = await syncEngine.GetClientDeltaAsync(watermark, new[] { "ClinicalNote" });

        // Assert
        Assert.Single(result.Items);
        Assert.Equal("ClinicalNote", result.Items[0].EntityType);
        Assert.Equal(note.Id, result.Items[0].ServerId);
        Assert.Contains("NoteType", result.Items[0].DataJson);
        Assert.Contains("CreatedUtc", result.Items[0].DataJson);
        Assert.Contains("ParentNoteId", result.Items[0].DataJson);
        Assert.Contains("IsAddendum", result.Items[0].DataJson);

        using var itemDocument = JsonDocument.Parse(result.Items[0].DataJson);
        using var contentDocument = JsonDocument.Parse(itemDocument.RootElement.GetProperty("ContentJson").GetString()!);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, contentDocument.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Draft note", contentDocument.RootElement.GetProperty("subjective").GetProperty("narrativeContext").GetProperty("chiefComplaint").GetString());
    }

    [Fact]
    public async Task GetClientDeltaAsync_DryNeedlingNote_OmitsDerivedCptCharges()
    {
        var context = CreateInMemoryContext();
        var watermark = DateTime.UtcNow.AddMinutes(-5);
        var patient = new Patient
        {
            FirstName = "Dry",
            LastName = "Needling",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);

        var contentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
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
        });
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = contentJson,
            CptCodesJson = """[{"code":"97140","units":1}]""",
            LastModifiedUtc = watermark.AddMinutes(1)
        };
        context.ClinicalNotes.Add(note);
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(
            context,
            NullLogger<SyncEngine>.Instance,
            signatureService: CreateSignatureService(context));

        var result = await syncEngine.GetClientDeltaAsync(watermark, new[] { "ClinicalNote" });

        var item = Assert.Single(result.Items);
        using var itemDocument = JsonDocument.Parse(item.DataJson);
        Assert.Equal("[]", itemDocument.RootElement.GetProperty("CptCodesJson").GetString());
        using var normalizedContent = JsonDocument.Parse(
            itemDocument.RootElement.GetProperty("ContentJson").GetString()!);
        Assert.Equal(
            DryNeedlingBillingPolicy.NonBillableDesignation,
            normalizedContent.RootElement.GetProperty("dryNeedling").GetProperty("billingDesignation").GetString());
        Assert.Empty(normalizedContent.RootElement.GetProperty("plan").GetProperty("selectedCptCodes").EnumerateArray());
    }

    [Fact]
    public async Task GetClientDeltaAsync_ReturnsObjectiveMetrics_WhenParentNoteModifiedAfterWatermark()
    {
        // Arrange
        var context = CreateInMemoryContext();
        var watermark = DateTime.UtcNow.AddMinutes(-5);

        var patient = new Patient
        {
            FirstName = "Test",
            LastName = "Patient",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);

        var recentNote = new ClinicalNote
        {
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{}",
            LastModifiedUtc = watermark.AddMinutes(1) // after watermark
        };
        var oldNote = new ClinicalNote
        {
            PatientId = patient.Id,
            NoteType = NoteType.Evaluation,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{}",
            LastModifiedUtc = watermark.AddMinutes(-2) // before watermark
        };
        context.ClinicalNotes.AddRange(recentNote, oldNote);
        await context.SaveChangesAsync();

        var recentMetric = new ObjectiveMetric
        {
            NoteId = recentNote.Id,
            BodyPart = BodyPart.Knee,
            MetricType = MetricType.ROM,
            Value = "90",
            Name = "Knee flexion",
            MovementId = "knee:knee-flexion",
            Side = "Left",
            Unit = "degrees",
            MotionMode = RomMotionMode.Passive,
            NormValue = "0-135 degrees",
            PreviousValue = "80",
            ReferenceDocumentPath = "docs/clinicrefdata/Normal ROM Measurements.md",
            ReferenceVersion = "2026-04-18",
            IsWNL = false
        };
        var oldMetric = new ObjectiveMetric
        {
            NoteId = oldNote.Id,
            BodyPart = BodyPart.Shoulder,
            MetricType = MetricType.MMT,
            Value = "4",
            IsWNL = true
        };
        context.ObjectiveMetrics.AddRange(recentMetric, oldMetric);
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(
            context,
            NullLogger<SyncEngine>.Instance,
            signatureService: CreateSignatureService(context));

        // Act
        var result = await syncEngine.GetClientDeltaAsync(watermark, new[] { "ObjectiveMetric" });

        // Assert: only the metric from the recently-modified note is returned
        Assert.Single(result.Items);
        Assert.Equal("ObjectiveMetric", result.Items[0].EntityType);
        Assert.Equal(recentMetric.Id, result.Items[0].ServerId);
        Assert.Contains("NoteId", result.Items[0].DataJson);
        using var metricJson = JsonDocument.Parse(result.Items[0].DataJson);
        Assert.Equal("Left", metricJson.RootElement.GetProperty("Side").GetString());
        Assert.Equal("knee:knee-flexion", metricJson.RootElement.GetProperty("MovementId").GetString());
        Assert.Equal((int)RomMotionMode.Passive, metricJson.RootElement.GetProperty("MotionMode").GetInt32());
        Assert.Equal("degrees", metricJson.RootElement.GetProperty("Unit").GetString());
        Assert.Equal("80", metricJson.RootElement.GetProperty("PreviousValue").GetString());

    }

    [Fact]
    public async Task GetClientDeltaAsync_ReturnsAuditLogs_AfterWatermark()
    {
        // Arrange
        var context = CreateInMemoryContext();
        var watermark = DateTime.UtcNow.AddMinutes(-5);

        var recentLog = new AuditLog
        {
            EventType = "PatientAccess",
            Severity = "Info",
            TimestampUtc = watermark.AddMinutes(1),
            CorrelationId = Guid.NewGuid().ToString()
        };
        var oldLog = new AuditLog
        {
            EventType = "Login",
            Severity = "Info",
            TimestampUtc = watermark.AddMinutes(-2),
            CorrelationId = Guid.NewGuid().ToString()
        };
        context.AuditLogs.AddRange(recentLog, oldLog);
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(
            context,
            NullLogger<SyncEngine>.Instance,
            signatureService: CreateSignatureService(context));

        // Act
        var result = await syncEngine.GetClientDeltaAsync(watermark, new[] { "AuditLog" });

        // Assert
        Assert.Single(result.Items);
        Assert.Equal("AuditLog", result.Items[0].EntityType);
        Assert.Equal(recentLog.Id, result.Items[0].ServerId);
        Assert.Contains("EventType", result.Items[0].DataJson);
    }

    [Fact]
    public async Task ReceiveClientPushAsync_ThrowsArgumentException_WhenOperationIdIsEmpty()
    {
        var context = CreateInMemoryContext();
        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);

        var request = new ClientSyncPushRequest
        {
            Items =
            [
                new ClientSyncPushItem
                {
                    OperationId = Guid.Empty, // missing idempotency key — must be rejected
                    EntityType = "Patient",
                    ServerId = Guid.NewGuid(),
                    LocalId = 1,
                    Operation = "Create",
                    DataJson = "{}",
                    LastModifiedUtc = DateTime.UtcNow
                }
            ]
        };

        await Assert.ThrowsAsync<ArgumentException>(() => syncEngine.ReceiveClientPushAsync(request));
    }

    [Fact]
    public async Task ReceiveClientPushAsync_Replays_DuplicateOperationId_WithoutDuplicateWrite()
    {
        var context = CreateInMemoryContext();
        var syncEngine = new SyncEngine(
            context,
            NullLogger<SyncEngine>.Instance,
            signatureService: CreateSignatureService(context));
        var operationId = Guid.NewGuid();
        var patientId = Guid.NewGuid();
        var timestamp = DateTime.UtcNow;

        var request = new ClientSyncPushRequest
        {
            Items =
            [
                new ClientSyncPushItem
                {
                    OperationId = operationId,
                    EntityType = "Patient",
                    ServerId = patientId,
                    LocalId = 7,
                    Operation = "Create",
                    DataJson = JsonSerializer.Serialize(new
                    {
                        firstName = "Offline",
                        lastName = "Replay",
                        dateOfBirth = new DateTime(1991, 1, 1),
                        lastModifiedUtc = timestamp
                    }),
                    LastModifiedUtc = timestamp
                }
            ]
        };

        var first = await syncEngine.ReceiveClientPushAsync(request);
        var second = await syncEngine.ReceiveClientPushAsync(request);

        Assert.Equal(1, first.AcceptedCount);
        Assert.Equal(1, second.AcceptedCount);
        Assert.Equal(patientId, second.Items[0].ServerId);
        Assert.Equal(1, await context.Patients.CountAsync());
        Assert.Equal(1, await context.SyncQueueItems.CountAsync(q => q.Id == operationId));
    }

    [Fact]
    public async Task ReceiveClientPushAsync_TricarePolicyRetainsTypeInDelta()
    {
        await using var context = CreateInMemoryContext();
        var patient = new Patient { FirstName = "Offline", LastName = "Policy", ClinicId = Guid.NewGuid() };
        context.Patients.Add(patient);
        await context.SaveChangesAsync();
        var engine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var policyId = Guid.NewGuid();
        var modified = DateTime.UtcNow;
        var response = await engine.ReceiveClientPushAsync(new ClientSyncPushRequest
        {
            Items =
            [
                new ClientSyncPushItem
                {
                    EntityType = "PatientInsurancePolicy",
                    ServerId = policyId,
                    LocalId = 1,
                    OperationId = Guid.NewGuid(),
                    Operation = "Create",
                    LastModifiedUtc = modified,
                    DataJson = JsonSerializer.Serialize(new
                    {
                        patientId = patient.Id,
                        coveragePriority = InsuranceCoveragePriority.Primary,
                        payerType = 8,
                        carrierDisplayName = "TRICARE Carrier",
                        memberOrPolicyNumber = "TRI-SYNC"
                    })
                }
            ]
        });
        Assert.Equal(1, response.AcceptedCount);
        Assert.Equal("Accepted", Assert.Single(response.Items).Status);
        var stored = await context.PatientInsurancePolicies.AsNoTracking().SingleAsync();
        Assert.Equal(InsurancePayerType.Tricare, stored.PayerType);
        Assert.Equal(patient.ClinicId, stored.ClinicId);
        var delta = await engine.GetClientDeltaAsync(modified.AddMinutes(-1), ["PatientInsurancePolicy"], userRoles: [Roles.PT]);
        var item = Assert.Single(delta.Items);
        Assert.Equal(policyId, item.ServerId);
        using var json = JsonDocument.Parse(item.DataJson);
        Assert.Equal(8, json.RootElement.GetProperty("PayerType").GetInt32());
    }

    [Fact]
    public async Task ReceiveClientPushAsync_AppliesPatientPayload_ToServerDatabase()
    {
        var context = CreateInMemoryContext();
        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var patientId = Guid.NewGuid();

        var request = new ClientSyncPushRequest
        {
            Items =
            [
                new ClientSyncPushItem
                {
                    EntityType = "Patient",
                    ServerId = patientId,
                    LocalId = 1,
                    OperationId = Guid.NewGuid(),
                    Operation = "Create",
                    DataJson = JsonSerializer.Serialize(new
                    {
                        firstName = "Offline",
                        lastName = "Patient",
                        dateOfBirth = new DateTime(1990, 6, 15),
                        email = "offline@example.com",
                        phone = "555-1234",
                        medicalRecordNumber = "MRN-001",
                        lastModifiedUtc = DateTime.UtcNow
                    }),
                    LastModifiedUtc = DateTime.UtcNow
                }
            ]
        };

        var response = await syncEngine.ReceiveClientPushAsync(request);

        Assert.Equal(1, response.AcceptedCount);
        Assert.Equal("Accepted", response.Items[0].Status);

        var savedPatient = await context.Patients.AsNoTracking().FirstOrDefaultAsync(p => p.Id == patientId);
        Assert.NotNull(savedPatient);
        Assert.Equal("Offline", savedPatient!.FirstName);
        Assert.Equal("Patient", savedPatient.LastName);
        Assert.Equal("MRN-001", savedPatient.MedicalRecordNumber);
    }

    [Fact]
    public async Task ReceiveClientPushAsync_RescheduleClearsStaleVisitTypeAndOverlapAuthorization()
    {
        var context = CreateInMemoryContext();
        var patient = new Patient
        {
            FirstName = "Offline",
            LastName = "Reschedule",
            DateOfBirth = new DateTime(1990, 6, 15),
            LastModifiedUtc = DateTime.UtcNow.AddMinutes(-10),
            ModifiedByUserId = Guid.NewGuid()
        };
        var originalStart = new DateTime(2026, 8, 25, 16, 0, 0, DateTimeKind.Utc);
        var appointment = new Appointment
        {
            PatientId = patient.Id,
            ClinicalId = Guid.NewGuid(),
            StartTimeUtc = originalStart,
            EndTimeUtc = originalStart.AddMinutes(45),
            AppointmentType = AppointmentType.FollowUp,
            VisitTypeId = Guid.NewGuid(),
            AuthorizedOverlap = true,
            Status = AppointmentStatus.Scheduled,
            LastModifiedUtc = DateTime.UtcNow.AddMinutes(-5),
            ModifiedByUserId = Guid.NewGuid(),
            SyncState = SyncState.Synced
        };
        context.AddRange(patient, appointment);
        await context.SaveChangesAsync();

        var updatedStart = originalStart.AddHours(2);
        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var response = await syncEngine.ReceiveClientPushAsync(new ClientSyncPushRequest
        {
            Items =
            [
                new ClientSyncPushItem
                {
                    EntityType = "Appointment",
                    ServerId = appointment.Id,
                    LocalId = 17,
                    OperationId = Guid.NewGuid(),
                    Operation = "Update",
                    DataJson = JsonSerializer.Serialize(new
                    {
                        startTimeUtc = updatedStart,
                        endTimeUtc = updatedStart.AddMinutes(60),
                        appointmentType = (int)AppointmentType.ReEvaluation,
                        status = (int)AppointmentStatus.Scheduled
                    }),
                    LastModifiedUtc = DateTime.UtcNow
                }
            ]
        });

        Assert.Equal(1, response.AcceptedCount);
        Assert.Null(appointment.VisitTypeId);
        Assert.False(appointment.AuthorizedOverlap);
        Assert.Equal(AppointmentType.ReEvaluation, appointment.AppointmentType);
        Assert.Equal(updatedStart, appointment.StartTimeUtc);
    }

    [Fact]
    public async Task ReceiveClientPushAsync_DryNeedlingNote_CannotPersistBillableCptData()
    {
        var context = CreateInMemoryContext();
        var patient = new Patient
        {
            FirstName = "Offline",
            LastName = "DryNeedling",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);
        await context.SaveChangesAsync();

        var contentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            DryNeedling = new WorkspaceDryNeedlingV2
            {
                BillingDesignation = "Billable",
                Location = "Shoulder",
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
        });
        var noteId = Guid.NewGuid();
        var templateVersionId = Guid.NewGuid();
        var noteTemplates = new Mock<INoteTemplateAdministrationService>();
        noteTemplates
            .Setup(service => service.ResolveAsync(
                NoteType.Daily,
                NoteTemplateVariant.DryNeedling,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteTemplateVersionDto
            {
                Id = templateVersionId,
                Status = NoteTemplateVersionStatus.Published
            });
        var request = new ClientSyncPushRequest
        {
            Items =
            [
                new ClientSyncPushItem
                {
                    EntityType = "ClinicalNote",
                    ServerId = noteId,
                    LocalId = 22,
                    OperationId = Guid.NewGuid(),
                    Operation = "Create",
                    DataJson = JsonSerializer.Serialize(new
                    {
                        patientId = patient.Id,
                        noteType = NoteType.Daily,
                        dateOfService = DateTime.UtcNow,
                        contentJson,
                        cptCodesJson = """[{"code":"97140","units":1}]"""
                    }),
                    LastModifiedUtc = DateTime.UtcNow
                }
            ]
        };
        var syncEngine = new SyncEngine(
            context,
            NullLogger<SyncEngine>.Instance,
            signatureService: CreateSignatureService(context),
            noteTemplates: noteTemplates.Object);

        var response = await syncEngine.ReceiveClientPushAsync(request);

        Assert.Equal(1, response.AcceptedCount);
        var savedNote = await context.ClinicalNotes.AsNoTracking().SingleAsync(note => note.Id == noteId);
        Assert.Equal(templateVersionId, savedNote.TemplateVersionId);
        Assert.Equal("[]", savedNote.CptCodesJson);
        Assert.Equal(0, savedNote.TotalTreatmentMinutes);
        var savedPayload = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(
            savedNote.ContentJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(savedPayload?.DryNeedling);
        Assert.Equal(
            DryNeedlingBillingPolicy.NonBillableDesignation,
            savedPayload!.DryNeedling!.BillingDesignation);
        Assert.Empty(savedPayload.Plan.SelectedCptCodes);
    }

    [Fact]
    public async Task ReceiveClientPushAsync_Writes_SyncAuditEvents_WithoutPhi()
    {
        var context = CreateInMemoryContext();
        var auditService = new AuditService(context);
        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance, auditService: auditService);
        var operationId = Guid.NewGuid();
        var patientId = Guid.NewGuid();
        var timestamp = DateTime.UtcNow;

        var request = new ClientSyncPushRequest
        {
            Items =
            [
                new ClientSyncPushItem
                {
                    OperationId = operationId,
                    EntityType = "Patient",
                    ServerId = patientId,
                    LocalId = 3,
                    Operation = "Create",
                    DataJson = JsonSerializer.Serialize(new
                    {
                        firstName = "Hidden",
                        lastName = "Phi",
                        dateOfBirth = new DateTime(1992, 2, 2),
                        lastModifiedUtc = timestamp
                    }),
                    LastModifiedUtc = timestamp
                }
            ]
        };

        await syncEngine.ReceiveClientPushAsync(request);

        var auditLogs = await context.AuditLogs
            .Where(a => a.EventType == "SYNC_START" || a.EventType == "SYNC_SUCCESS")
            .ToListAsync();

        Assert.Equal(2, auditLogs.Count);
        Assert.All(auditLogs, log => Assert.DoesNotContain("Hidden", log.MetadataJson, StringComparison.OrdinalIgnoreCase));
        Assert.All(auditLogs, log => Assert.DoesNotContain("Phi", log.MetadataJson, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetClientDeltaAsync_DefaultTypes_IncludesAllAllowedEntities()
    {
        // Arrange: seed one row for each Sprint R entity type
        var context = CreateInMemoryContext();
        var watermark = DateTime.UtcNow.AddHours(-1);

        var patient = new Patient
        {
            FirstName = "Default",
            LastName = "Test",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);

        var appointment = new Appointment
        {
            PatientId = patient.Id,
            StartTimeUtc = DateTime.UtcNow,
            EndTimeUtc = DateTime.UtcNow.AddHours(1),
            AppointmentType = AppointmentType.ReEvaluation,
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        appointment.AssignClinicalVisitOrdinal(3);
        context.Appointments.Add(appointment);

        context.IntakeForms.Add(new IntakeForm
        {
            PatientId = patient.Id,
            TemplateVersion = "1.0",
            AccessToken = Guid.NewGuid().ToString(),
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        });

        var clinicalNote = new ClinicalNote
        {
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{}",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.ClinicalNotes.Add(clinicalNote);

        // ObjectiveMetric.NoteId references clinicalNote.Id which is set in the initializer
        // (Guid.NewGuid()), so no intermediate save is needed.
        context.ObjectiveMetrics.Add(new ObjectiveMetric
        {
            NoteId = clinicalNote.Id,
            BodyPart = BodyPart.Knee,
            MetricType = MetricType.ROM,
            Value = "90",
            IsWNL = false
        });

        context.AuditLogs.Add(new AuditLog
        {
            EventType = "PatientAccess",
            Severity = "Info",
            TimestampUtc = DateTime.UtcNow,
            CorrelationId = Guid.NewGuid().ToString()
        });

        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(
            context,
            NullLogger<SyncEngine>.Instance,
            signatureService: CreateSignatureService(context));

        // Act: pull with no entity type filter (uses default allowlist)
        var result = await syncEngine.GetClientDeltaAsync(sinceUtc: watermark, entityTypes: null);

        // Assert: all six Sprint R entity types are present
        Assert.NotNull(result);
        Assert.True(result.SyncedAt > DateTime.MinValue);

        var entityTypes = result.Items.Select(i => i.EntityType).Distinct().ToHashSet();
        Assert.Contains("Patient", entityTypes);
        Assert.Contains("Appointment", entityTypes);
        Assert.Contains("IntakeForm", entityTypes);
        Assert.Contains("ClinicalNote", entityTypes);
        Assert.Contains("ObjectiveMetric", entityTypes);
        Assert.Contains("AuditLog", entityTypes);

        var appointmentPayload = result.Items.Single(item => item.EntityType == "Appointment");
        using var appointmentJson = JsonDocument.Parse(appointmentPayload.DataJson);
        Assert.Equal(3, appointmentJson.RootElement.GetProperty("ClinicalVisitOrdinal").GetInt32());
        Assert.Equal((int)AppointmentType.ReEvaluation, appointmentJson.RootElement.GetProperty("AppointmentType").GetInt32());
    }

    [Fact]
    public async Task GetClientDeltaAsync_AideRole_DoesNotReceiveClinicalNotes()
    {
        var context = CreateInMemoryContext();
        await SeedClinicalNoteAsync(context, "{\"subjective\":\"Patient reports pain\"}");
        context.ProviderDirectoryEntries.Add(new ProviderDirectoryEntry { ClinicId = context.Patients.Select(patient => patient.ClinicId).First(), FirstName = "Directory", LastName = "Provider", Status = ProviderDirectoryStatus.Active, LastModifiedUtc = DateTime.UtcNow });
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var result = await syncEngine.GetClientDeltaAsync(DateTime.UtcNow.AddMinutes(-2), null, userRoles: [Roles.Aide]);

        Assert.Empty(result.Items.Where(i => i.EntityType == "ClinicalNote"));
        Assert.Empty(result.Items.Where(i => i.EntityType == "ProviderDirectoryEntry"));
        Assert.NotEmpty(result.Items.Where(i => i.EntityType == "Patient"));
    }

    [Fact]
    public async Task GetClientDeltaAsync_FrontDeskRole_DoesNotReceiveClinicalNotes()
    {
        var context = CreateInMemoryContext();
        await SeedClinicalNoteAsync(context, "{\"subjective\":\"Initial eval\"}");

        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var result = await syncEngine.GetClientDeltaAsync(DateTime.UtcNow.AddMinutes(-2), null, userRoles: [Roles.FrontDesk]);

        Assert.Empty(result.Items.Where(i => i.EntityType == "ClinicalNote"));
    }

    [Fact]
    public async Task GetClientDeltaAsync_PatientRole_DoesNotReceiveClinicalNotes_OrAuditLogs()
    {
        var context = CreateInMemoryContext();
        await SeedClinicalNoteAsync(context, "{\"subjective\":\"Follow-up\"}");
        var patient = await context.Patients.FirstAsync();
        var policy = new PatientInsurancePolicy { PatientId = patient.Id, ClinicId = patient.ClinicId, CoveragePriority = InsuranceCoveragePriority.Primary, CarrierDisplayName = "Example", Status = InsurancePolicyStatus.Active, LastModifiedUtc = DateTime.UtcNow };
        context.PatientInsurancePolicies.Add(policy);
        context.PatientInsuranceAuthorizations.Add(new PatientInsuranceAuthorization { PatientId = patient.Id, PatientInsurancePolicyId = policy.Id, ClinicId = patient.ClinicId, LastModifiedUtc = DateTime.UtcNow });
        context.AuditLogs.Add(new AuditLog
        {
            EventType = "SyncEvent",
            Severity = "Info",
            TimestampUtc = DateTime.UtcNow,
            CorrelationId = Guid.NewGuid().ToString()
        });
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var result = await syncEngine.GetClientDeltaAsync(DateTime.UtcNow.AddMinutes(-2), null, userRoles: [Roles.Patient]);

        Assert.Empty(result.Items.Where(i => i.EntityType == "ClinicalNote"));
        Assert.Empty(result.Items.Where(i => i.EntityType == "AuditLog"));
        Assert.Empty(result.Items.Where(i => i.EntityType == "PatientInsurancePolicy"));
        Assert.Empty(result.Items.Where(i => i.EntityType == "PatientInsuranceAuthorization"));
    }

    [Fact]
    public async Task GetClientDeltaAsync_ClinicalStaff_ReceiveClinicalNotes()
    {
        var context = CreateInMemoryContext();
        await SeedClinicalNoteAsync(context, "{\"subjective\":\"Clinical content\"}");

        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var result = await syncEngine.GetClientDeltaAsync(DateTime.UtcNow.AddMinutes(-2), null, userRoles: [Roles.PT]);

        Assert.NotEmpty(result.Items.Where(i => i.EntityType == "ClinicalNote"));
    }

    [Fact]
    public async Task GetClientDeltaAsync_NoRoles_ReceivesClinicalNotes_ByDefault()
    {
        var context = CreateInMemoryContext();
        await SeedClinicalNoteAsync(context, "{}");

        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var result = await syncEngine.GetClientDeltaAsync(DateTime.UtcNow.AddMinutes(-2), null, userRoles: null);

        Assert.NotEmpty(result.Items.Where(i => i.EntityType == "ClinicalNote"));
    }

    // ── ReceiveClientPushAsync – conflict rules tests ─────────────────────────

    [Fact]
    public async Task ReceiveClientPushAsync_RejectsPush_WhenClinicalNoteIsSigned()
    {
        // Arrange
        var context = CreateInMemoryContext();
        var noteId = Guid.NewGuid();

        var patient = new Patient
        {
            FirstName = "Alice",
            LastName = "Smith",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);

        var signedNote = new ClinicalNote
        {
            Id = noteId,
            PatientId = patient.Id,
            NoteType = NoteType.Evaluation,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{\"text\":\"Signed evaluation\"}",
            SignatureHash = "abc123def456", // signed → immutable
            SignedUtc = DateTime.UtcNow.AddHours(-1),
            SignedByUserId = Guid.NewGuid(),
            LastModifiedUtc = DateTime.UtcNow.AddHours(-1),
            ModifiedByUserId = Guid.NewGuid()
        };
        context.ClinicalNotes.Add(signedNote);
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(
            context,
            NullLogger<SyncEngine>.Instance,
            signatureService: CreateSignatureService(context));

        var request = new ClientSyncPushRequest
        {
            Items = new List<ClientSyncPushItem>
            {
                new ClientSyncPushItem
                {
                    EntityType = "ClinicalNote",
                    ServerId = noteId,
                    LocalId = 1,
                    OperationId = Guid.NewGuid(),
                    Operation = "Update",
                    DataJson = "{\"text\":\"Modified signed note\"}",
                    LastModifiedUtc = DateTime.UtcNow // client is newer, but note is signed
                }
            }
        };

        // Act
        var response = await syncEngine.ReceiveClientPushAsync(request);

        // Assert: original note is preserved and the conflict is redirected into an addendum
        Assert.Equal(0, response.AcceptedCount);
        Assert.Equal(1, response.ConflictCount);
        Assert.Single(response.Items);
        Assert.Equal("Conflict", response.Items[0].Status);
        Assert.Contains("addendum", response.Items[0].Error, StringComparison.OrdinalIgnoreCase);
        var conflict = Assert.IsType<ConflictResult>(response.Items[0].Conflict);
        Assert.Equal(ConflictType.SignedConflict, conflict.ConflictType);
        Assert.Equal(ConflictResolution.AddendumCreated, conflict.ResolutionType);
        Assert.NotNull(conflict.NewEntityId);

        var addendum = await context.ClinicalNotes.FindAsync(conflict.NewEntityId);
        Assert.NotNull(addendum);
        Assert.True(addendum!.IsAddendum);
    }

    [Fact]
    public async Task ReceiveClientPushAsync_RejectsPush_WhenClinicalNoteIsPendingCoSign()
    {
        var context = CreateInMemoryContext();
        var noteId = Guid.NewGuid();

        var patient = new Patient
        {
            FirstName = "Piper",
            LastName = "Pending",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);

        context.ClinicalNotes.Add(new ClinicalNote
        {
            Id = noteId,
            PatientId = patient.Id,
            NoteType = NoteType.ProgressNote,
            NoteStatus = NoteStatus.PendingCoSign,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{\"text\":\"Pending co-sign note\"}",
            SignatureHash = null,
            LastModifiedUtc = DateTime.UtcNow.AddHours(-1),
            ModifiedByUserId = Guid.NewGuid()
        });
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(
            context,
            NullLogger<SyncEngine>.Instance,
            signatureService: CreateSignatureService(context));
        var request = new ClientSyncPushRequest
        {
            Items = new List<ClientSyncPushItem>
            {
                new ClientSyncPushItem
                {
                    EntityType = "ClinicalNote",
                    ServerId = noteId,
                    LocalId = 2,
                    OperationId = Guid.NewGuid(),
                    Operation = "Update",
                    DataJson = "{\"text\":\"Attempted pending note edit\"}",
                    LastModifiedUtc = DateTime.UtcNow
                }
            }
        };

        var response = await syncEngine.ReceiveClientPushAsync(request);

        Assert.Equal(0, response.AcceptedCount);
        Assert.Equal(1, response.ConflictCount);
        Assert.Equal("Conflict", response.Items[0].Status);
        Assert.Contains("Pending", response.Items[0].Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReceiveClientPushAsync_ReplaysSignedConflict_WithoutCreatingDuplicateAddendum()
    {
        var context = CreateInMemoryContext();
        var noteId = Guid.NewGuid();
        var operationId = Guid.NewGuid();

        var patient = new Patient
        {
            FirstName = "Replay",
            LastName = "Signed",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);
        context.ClinicalNotes.Add(new ClinicalNote
        {
            Id = noteId,
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            ContentJson = "{\"text\":\"Signed\"}",
            SignatureHash = "signed-hash",
            SignedUtc = DateTime.UtcNow.AddMinutes(-5),
            SignedByUserId = Guid.NewGuid(),
            LastModifiedUtc = DateTime.UtcNow.AddMinutes(-5),
            ModifiedByUserId = Guid.NewGuid()
        });
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(
            context,
            NullLogger<SyncEngine>.Instance,
            signatureService: CreateSignatureService(context));

        var request = new ClientSyncPushRequest
        {
            Items =
            [
                new ClientSyncPushItem
                {
                    OperationId = operationId,
                    EntityType = "ClinicalNote",
                    ServerId = noteId,
                    LocalId = 4,
                    Operation = "Update",
                    DataJson = "{\"text\":\"offline conflict\"}",
                    LastModifiedUtc = DateTime.UtcNow
                }
            ]
        };

        var first = await syncEngine.ReceiveClientPushAsync(request);
        var second = await syncEngine.ReceiveClientPushAsync(request);

        Assert.Equal(1, await context.ClinicalNotes.CountAsync(n => n.IsAddendum));
        Assert.Equal("Conflict", first.Items[0].Status);
        Assert.Equal("Conflict", second.Items[0].Status);
        var firstConflict = Assert.IsType<ConflictResult>(first.Items[0].Conflict);
        var secondConflict = Assert.IsType<ConflictResult>(second.Items[0].Conflict);
        Assert.Equal(firstConflict.NewEntityId, secondConflict.NewEntityId);
    }

    [Fact]
    public async Task ReceiveClientPushAsync_ConflictAuditMetadata_DoesNotContainPayloadText()
    {
        var context = CreateInMemoryContext();
        var noteId = Guid.NewGuid();
        var auditService = new AuditService(context);
        var signatureService = CreateSignatureService(context);

        var patient = new Patient
        {
            FirstName = "Audit",
            LastName = "Safety",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);
        context.ClinicalNotes.Add(new ClinicalNote
        {
            Id = noteId,
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            ContentJson = "{\"text\":\"Signed\"}",
            SignatureHash = "signed-hash",
            SignedUtc = DateTime.UtcNow.AddMinutes(-5),
            SignedByUserId = Guid.NewGuid(),
            LastModifiedUtc = DateTime.UtcNow.AddMinutes(-5),
            ModifiedByUserId = Guid.NewGuid()
        });
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(
            context,
            NullLogger<SyncEngine>.Instance,
            auditService: auditService,
            signatureService: signatureService);

        var request = new ClientSyncPushRequest
        {
            Items =
            [
                new ClientSyncPushItem
                {
                    EntityType = "ClinicalNote",
                    ServerId = noteId,
                    LocalId = 6,
                    OperationId = Guid.NewGuid(),
                    Operation = "Update",
                    DataJson = "{\"text\":\"tampered payload content\"}",
                    LastModifiedUtc = DateTime.UtcNow
                }
            ]
        };

        await syncEngine.ReceiveClientPushAsync(request);

        var conflictLogs = await context.AuditLogs
            .Where(log => log.EventType == "CONFLICT_DETECTED" || log.EventType == "ADDENDUM_CREATED")
            .ToListAsync();

        Assert.NotEmpty(conflictLogs);
        Assert.DoesNotContain(conflictLogs, log => (log.MetadataJson ?? string.Empty).Contains("tampered payload content", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ReceiveClientPushAsync_NewerDraftCannotClearRecordedRevocation()
    {
        using var context = CreateInMemoryContext();
        var patient = new Patient { FirstName = "Synthetic", LastName = "Sync" };
        const string evidence = """{"phiReleaseAuthorized":true,"revokedConsentKeys":["phiReleaseAuthorized"],"writtenRevocationReceived":true}""";
        var intake = new IntakeForm { PatientId = patient.Id, Consents = evidence, LastModifiedUtc = DateTime.UtcNow };
        context.AddRange(patient, intake);
        await context.SaveChangesAsync();
        var engine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var response = await engine.ReceiveClientPushAsync(new ClientSyncPushRequest
        {
            Items = [new ClientSyncPushItem
            {
                EntityType = "IntakeForm", ServerId = intake.Id, LocalId = 1, OperationId = Guid.NewGuid(),
                Operation = "Update", DataJson = """{"consents":"{}"}""", LastModifiedUtc = intake.LastModifiedUtc.AddMinutes(1)
            }]
        });
        Assert.Equal(0, response.AcceptedCount);
        Assert.Equal(1, response.ConflictCount);
        Assert.Equal(evidence, (await context.IntakeForms.AsNoTracking().SingleAsync()).Consents);
    }

    [Fact]
    public async Task ReceiveClientPushAsync_RejectsPush_WhenIntakeFormIsLocked()
    {
        // Arrange
        var context = CreateInMemoryContext();
        var formId = Guid.NewGuid();

        var patient = new Patient
        {
            FirstName = "Bob",
            LastName = "Jones",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);

        var lockedIntake = new IntakeForm
        {
            Id = formId,
            PatientId = patient.Id,
            TemplateVersion = "1.0",
            AccessToken = Guid.NewGuid().ToString(),
            IsLocked = true, // locked after eval
            LastModifiedUtc = DateTime.UtcNow.AddHours(-1),
            ModifiedByUserId = Guid.NewGuid()
        };
        context.IntakeForms.Add(lockedIntake);
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(
            context,
            NullLogger<SyncEngine>.Instance,
            signatureService: CreateSignatureService(context));

        var request = new ClientSyncPushRequest
        {
            Items = new List<ClientSyncPushItem>
            {
                new ClientSyncPushItem
                {
                    EntityType = "IntakeForm",
                    ServerId = formId,
                    LocalId = 1,
                    OperationId = Guid.NewGuid(),
                    Operation = "Update",
                    DataJson = "{\"response\":\"modified\"}",
                    LastModifiedUtc = DateTime.UtcNow // client is newer, but intake is locked
                }
            }
        };

        // Act
        var response = await syncEngine.ReceiveClientPushAsync(request);

        // Assert: push rejected due to locked intake
        Assert.Equal(0, response.AcceptedCount);
        Assert.Equal(1, response.ConflictCount);
        Assert.Single(response.Items);
        Assert.Equal("Conflict", response.Items[0].Status);
        Assert.Contains("locked", response.Items[0].Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiveClientPushAsync_AppliesIntakeFormPayload_WhenUnlocked(bool create)
    {
        var context = CreateInMemoryContext();
        var patient = new Patient
        {
            FirstName = "Unlocked",
            LastName = "Intake",
            DateOfBirth = new DateTime(1980, 1, 1),
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);

        var lastModifiedUtc = DateTime.UtcNow;
        var sourceId = Guid.NewGuid();
        var intake = new IntakeForm
        {
            PatientId = patient.Id,
            TemplateVersion = "1.0",
            AccessToken = Guid.NewGuid().ToString("N"),
            ResponseJson = JsonSerializer.Serialize(new { prefilledPrimaryPolicyId = sourceId, prefilledPrimaryPolicyModifiedUtc = lastModifiedUtc }),
            IsLocked = false,
            LastModifiedUtc = lastModifiedUtc.AddMinutes(-10),
            ModifiedByUserId = Guid.NewGuid(),
            SyncState = SyncState.Pending
        };
        if (!create) context.IntakeForms.Add(intake);
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var request = new ClientSyncPushRequest
        {
            Items =
            [
                new ClientSyncPushItem
                {
                    EntityType = "IntakeForm",
                    ServerId = intake.Id,
                    LocalId = 1,
                    OperationId = Guid.NewGuid(),
                    Operation = create ? "Create" : "Update",
                    DataJson = JsonSerializer.Serialize(new
                    {
                        patientId = patient.Id,
                        responseJson = JsonSerializer.Serialize(new { q1 = "updated answer", prefilledPrimaryPolicyId = Guid.NewGuid(), profileUpdate = new { action = 1, expectedFingerprint = "unverified" } }),
                        painMapData = "{\"regions\":[]}",
                        consents = "{}",
                        templateVersion = "1.0",
                        lastModifiedUtc = lastModifiedUtc
                    }),
                    LastModifiedUtc = lastModifiedUtc
                }
            ]
        };

        var response = await syncEngine.ReceiveClientPushAsync(request);

        Assert.Equal(1, response.AcceptedCount);

        var updated = await context.IntakeForms.AsNoTracking().FirstAsync(row => row.Id == intake.Id);
        using var saved = JsonDocument.Parse(updated.ResponseJson);
        Assert.Equal("updated answer", saved.RootElement.GetProperty("q1").GetString());
        Assert.False(saved.RootElement.TryGetProperty("profileUpdate", out _));
        if (create)
        {
            Assert.False(saved.RootElement.TryGetProperty("prefilledPrimaryPolicyId", out _));
            Assert.True(saved.RootElement.TryGetProperty("profilePrefillSourceModifiedUtc", out _));
        }
        else
        {
            Assert.Equal(sourceId, saved.RootElement.GetProperty("prefilledPrimaryPolicyId").GetGuid());
            Assert.Equal(lastModifiedUtc, saved.RootElement.GetProperty("prefilledPrimaryPolicyModifiedUtc").GetDateTime());
        }
        Assert.Equal(SyncState.Synced, updated.SyncState);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("stale")]
    [InlineData("current")]
    public async Task ReceiveClientPushAsync_ProfileRevisionOverridesNewerClientClock(string revision)
    {
        using var context = CreateInMemoryContext();
        var patient = new Patient { FirstName = "Synthetic", LastName = "Offline" };
        var acceptedRevision = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var intake = new IntakeForm
        {
            PatientId = patient.Id,
            AccessToken = Guid.NewGuid().ToString("N"),
            ResponseJson = JsonSerializer.Serialize(new
            {
                profileSourceRevision = acceptedRevision,
                prefilledPrimaryPolicyId = sourceId,
                memberOrPolicyNumber = "CURRENT"
            }),
            LastModifiedUtc = now.AddMinutes(-1)
        };
        context.AddRange(patient, intake);
        await context.SaveChangesAsync();
        var original = intake.ResponseJson;
        var incoming = new System.Text.Json.Nodes.JsonObject { ["memberOrPolicyNumber"] = "Offline answer" };
        if (revision != "missing") incoming["profileSourceRevision"] = revision == "current" ? acceptedRevision : Guid.NewGuid();
        var engine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var response = await engine.ReceiveClientPushAsync(new ClientSyncPushRequest
        {
            Items =
            [
                new ClientSyncPushItem
                {
                    EntityType = "IntakeForm", ServerId = intake.Id, LocalId = 1,
                    OperationId = Guid.NewGuid(), Operation = "Update", LastModifiedUtc = now,
                    DataJson = JsonSerializer.Serialize(new { responseJson = incoming.ToJsonString() })
                }
            ]
        });
        var result = Assert.Single(response.Items);
        var saved = await context.IntakeForms.AsNoTracking().SingleAsync();
        if (revision == "current")
        {
            Assert.Equal(1, response.AcceptedCount);
            using var json = JsonDocument.Parse(saved.ResponseJson);
            Assert.Equal("Offline answer", json.RootElement.GetProperty("memberOrPolicyNumber").GetString());
            Assert.Equal(sourceId, json.RootElement.GetProperty("prefilledPrimaryPolicyId").GetGuid());
            Assert.Equal(acceptedRevision, json.RootElement.GetProperty("profileSourceRevision").GetGuid());
        }
        else
        {
            Assert.Equal(0, response.AcceptedCount);
            Assert.Equal("Conflict", result.Status);
            Assert.Equal(ConflictResolution.ManualRequired, result.Conflict!.ResolutionType);
            Assert.Equal(original, saved.ResponseJson);
        }
    }

    [Fact]
    public async Task ReceiveClientPushAsync_RejectsPush_WhenServerVersionIsNewer()
    {
        // Arrange: multi-device conflict, server has a more recent draft note
        var context = CreateInMemoryContext();
        var noteId = Guid.NewGuid();

        var patient = new Patient
        {
            FirstName = "Carol",
            LastName = "Davis",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);

        var serverNote = new ClinicalNote
        {
            Id = noteId,
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{\"text\":\"Server version, newer\"}",
            LastModifiedUtc = DateTime.UtcNow, // server is newer
            ModifiedByUserId = Guid.NewGuid()
        };
        context.ClinicalNotes.Add(serverNote);
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(
            context,
            NullLogger<SyncEngine>.Instance,
            signatureService: CreateSignatureService(context));

        var request = new ClientSyncPushRequest
        {
            Items = new List<ClientSyncPushItem>
            {
                new ClientSyncPushItem
                {
                    EntityType = "ClinicalNote",
                    ServerId = noteId,
                    LocalId = 1,
                    OperationId = Guid.NewGuid(),
                    Operation = "Update",
                    DataJson = "{\"text\":\"Client version, older\"}",
                    LastModifiedUtc = DateTime.UtcNow.AddHours(-1) // client is older
                }
            }
        };

        // Act
        var response = await syncEngine.ReceiveClientPushAsync(request);

        // Assert: conflict detected (server wins for newer server version)
        Assert.Equal(0, response.AcceptedCount);
        Assert.Equal(1, response.ConflictCount);
        Assert.Equal("Conflict", response.Items[0].Status);
        Assert.Contains("newer", response.Items[0].Error, StringComparison.OrdinalIgnoreCase);
        var conflict = Assert.IsType<ConflictResult>(response.Items[0].Conflict);
        Assert.Equal(ConflictType.DraftConflict, conflict.ConflictType);
        Assert.Equal(ConflictResolution.ServerWins, conflict.ResolutionType);
        Assert.Single(await context.Set<SyncConflictArchive>().ToListAsync());
    }

    [Fact]
    public async Task ReceiveClientPushAsync_AcceptsPush_DraftNote_WhenClientIsNewer()
    {
        // Arrange: multi-device conflict, client has a more recent draft note (last-write-wins)
        var context = CreateInMemoryContext();
        var noteId = Guid.NewGuid();

        var patient = new Patient
        {
            FirstName = "Dan",
            LastName = "Evans",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);

        var serverNote = new ClinicalNote
        {
            Id = noteId,
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{\"text\":\"Server version, older\"}",
            LastModifiedUtc = DateTime.UtcNow.AddHours(-1), // server is older
            ModifiedByUserId = Guid.NewGuid()
        };
        context.ClinicalNotes.Add(serverNote);
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);

        var request = new ClientSyncPushRequest
        {
            Items = new List<ClientSyncPushItem>
            {
                new ClientSyncPushItem
                {
                    EntityType = "ClinicalNote",
                    ServerId = noteId,
                    LocalId = 1,
                    OperationId = Guid.NewGuid(),
                    Operation = "Update",
                    DataJson = "{\"text\":\"Client version, newer\"}",
                    LastModifiedUtc = DateTime.UtcNow // client is newer → last-write-wins, should be accepted
                }
            }
        };

        // Act
        var response = await syncEngine.ReceiveClientPushAsync(request);

        // Assert: accepted, client wins (last-write-wins for draft note)
        Assert.Equal(1, response.AcceptedCount);
        Assert.Equal(0, response.ConflictCount);
        Assert.Equal("Accepted", response.Items[0].Status);
        var conflict = Assert.IsType<ConflictResult>(response.Items[0].Conflict);
        Assert.Equal(ConflictType.DraftConflict, conflict.ConflictType);
        Assert.Equal(ConflictResolution.LocalWins, conflict.ResolutionType);
        Assert.Single(await context.Set<SyncConflictArchive>().ToListAsync());
    }

    [Fact]
    public async Task ReceiveClientPushAsync_AcceptsNewEntity_WhenNoServerVersionExists()
    {
        // Arrange: offline creation, entity doesn't exist on server yet
        var context = CreateInMemoryContext();
        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);

        var request = new ClientSyncPushRequest
        {
            Items = new List<ClientSyncPushItem>
            {
                new ClientSyncPushItem
                {
                    EntityType = "Patient",
                    ServerId = Guid.Empty, // new record not yet on server
                    LocalId = 42,
                    OperationId = Guid.NewGuid(),
                    Operation = "Create",
                    DataJson = "{\"firstName\":\"New\",\"lastName\":\"Patient\"}",
                    LastModifiedUtc = DateTime.UtcNow
                }
            }
        };

        // Act
        var response = await syncEngine.ReceiveClientPushAsync(request);

        // Assert: accepted and assigned a server ID
        Assert.Equal(1, response.AcceptedCount);
        Assert.Equal(0, response.ConflictCount);
        Assert.Equal("Accepted", response.Items[0].Status);
        Assert.NotEqual(Guid.Empty, response.Items[0].ServerId);
        Assert.Equal(42, response.Items[0].LocalId);
    }

    [Fact]
    public async Task ReceiveClientPushAsync_CreatesClinicalNote_WhenNoteTypeIsEnumNameString()
    {
        var context = CreateInMemoryContext();
        var clinicId = Guid.NewGuid();
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Nina",
            LastName = "Newnote",
            ClinicId = clinicId,
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var dateOfService = new DateTime(2026, 4, 3, 0, 0, 0, DateTimeKind.Utc);
        var request = new ClientSyncPushRequest
        {
            Items = new List<ClientSyncPushItem>
            {
                new ClientSyncPushItem
                {
                    EntityType = "ClinicalNote",
                    ServerId = Guid.Empty,
                    LocalId = 17,
                    OperationId = Guid.NewGuid(),
                    Operation = "Create",
                    DataJson = JsonSerializer.Serialize(new
                    {
                        patientId = patient.Id,
                        noteType = "ProgressNote",
                        dateOfService,
                        contentJson = """{"subjective":"Progress sync note"}""",
                        cptCodesJson = "[]"
                    }),
                    LastModifiedUtc = DateTime.UtcNow
                }
            }
        };

        var response = await syncEngine.ReceiveClientPushAsync(request);

        Assert.Equal(1, response.AcceptedCount);
        Assert.Equal(0, response.ConflictCount);

        var storedNote = await context.ClinicalNotes.SingleAsync();
        Assert.Equal(NoteType.ProgressNote, storedNote.NoteType);
        Assert.Equal(NoteStatus.Draft, storedNote.NoteStatus);
        Assert.Equal(patient.Id, storedNote.PatientId);
        Assert.Equal(clinicId, storedNote.ClinicId);

        using var document = JsonDocument.Parse(storedNote.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, document.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Progress sync note", document.RootElement.GetProperty("subjective").GetProperty("narrativeContext").GetProperty("chiefComplaint").GetString());
    }

    [Fact]
    public async Task ReceiveClientPushAsync_AllowsPushToUnsignedNote()
    {
        // Arrange: draft note without signature should be accepted
        var context = CreateInMemoryContext();
        var noteId = Guid.NewGuid();

        var patient = new Patient
        {
            FirstName = "Eve",
            LastName = "Foster",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);

        var draftNote = new ClinicalNote
        {
            Id = noteId,
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{\"text\":\"Draft\"}",
            SignatureHash = null, // not signed
            LastModifiedUtc = DateTime.UtcNow.AddHours(-1),
            ModifiedByUserId = Guid.NewGuid()
        };
        context.ClinicalNotes.Add(draftNote);
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);

        var request = new ClientSyncPushRequest
        {
            Items = new List<ClientSyncPushItem>
            {
                new ClientSyncPushItem
                {
                    EntityType = "ClinicalNote",
                    ServerId = noteId,
                    LocalId = 1,
                    OperationId = Guid.NewGuid(),
                    Operation = "Update",
                    DataJson = "{\"text\":\"Updated draft\"}",
                    LastModifiedUtc = DateTime.UtcNow // newer than server
                }
            }
        };

        // Act
        var response = await syncEngine.ReceiveClientPushAsync(request);

        // Assert: draft note is accepted
        Assert.Equal(1, response.AcceptedCount);
        Assert.Equal(0, response.ConflictCount);
        Assert.Equal("Accepted", response.Items[0].Status);
    }

    [Fact]
    public async Task ReceiveClientPushAsync_UpdatesUnsignedClinicalNote_WithCanonicalWorkspaceContent()
    {
        var context = CreateInMemoryContext();
        var noteId = Guid.NewGuid();

        var patient = new Patient
        {
            FirstName = "Uma",
            LastName = "Updater",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);

        var draftNote = new ClinicalNote
        {
            Id = noteId,
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            DateOfService = new DateTime(2026, 4, 4, 0, 0, 0, DateTimeKind.Utc),
            ContentJson = """{"text":"Draft"}""",
            SignatureHash = null,
            LastModifiedUtc = DateTime.UtcNow.AddHours(-1),
            ModifiedByUserId = Guid.NewGuid()
        };
        context.ClinicalNotes.Add(draftNote);
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var updatedDateOfService = new DateTime(2026, 4, 5, 0, 0, 0, DateTimeKind.Utc);
        var request = new ClientSyncPushRequest
        {
            Items = new List<ClientSyncPushItem>
            {
                new ClientSyncPushItem
                {
                    EntityType = "ClinicalNote",
                    ServerId = noteId,
                    LocalId = 1,
                    OperationId = Guid.NewGuid(),
                    Operation = "Update",
                    DataJson = JsonSerializer.Serialize(new
                    {
                        contentJson = """{"subjective":"Updated offline daily note"}""",
                        dateOfService = updatedDateOfService,
                        cptCodesJson = "[]"
                    }),
                    LastModifiedUtc = DateTime.UtcNow
                }
            }
        };

        var response = await syncEngine.ReceiveClientPushAsync(request);

        Assert.Equal(1, response.AcceptedCount);
        Assert.Equal("Accepted", response.Items[0].Status);

        var storedNote = await context.ClinicalNotes.SingleAsync();
        Assert.Equal(updatedDateOfService, storedNote.DateOfService);

        using var document = JsonDocument.Parse(storedNote.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, document.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal((int)NoteType.Daily, document.RootElement.GetProperty("noteType").GetInt32());
        Assert.Equal("Updated offline daily note", document.RootElement.GetProperty("subjective").GetProperty("narrativeContext").GetProperty("chiefComplaint").GetString());
    }

    // ── Reconnect sync scenario ───────────────────────────────────────────────

    [Fact]
    public async Task ReconnectSync_PushPendingChanges_ThenPullServerDelta()
    {
        // Arrange: simulate an offline session followed by reconnection
        var context = CreateInMemoryContext();
        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);

        // Create entities in the DB so ProcessQueueItemAsync can find them
        var userId = Guid.NewGuid();
        var patient = new Patient { FirstName = "Reconnect", LastName = "User", DateOfBirth = new DateTime(1990, 1, 1), LastModifiedUtc = DateTime.UtcNow, ModifiedByUserId = userId, SyncState = SyncState.Pending };
        context.Patients.Add(patient);
        await context.SaveChangesAsync();
        var note = new ClinicalNote { PatientId = patient.Id, NoteType = NoteType.Daily, DateOfService = DateTime.UtcNow, ContentJson = "{}", LastModifiedUtc = DateTime.UtcNow, ModifiedByUserId = userId, SyncState = SyncState.Pending };
        context.ClinicalNotes.Add(note);
        await context.SaveChangesAsync();

        // Enqueue offline changes (simulating work done while offline)
        await syncEngine.EnqueueAsync("Patient", patient.Id, SyncOperation.Create);
        await syncEngine.EnqueueAsync("ClinicalNote", note.Id, SyncOperation.Update);

        // Verify offline queue has items
        var statusBefore = await syncEngine.GetQueueStatusAsync();
        Assert.Equal(2, statusBefore.PendingCount);

        // Act: reconnect and run full sync (push then pull)
        var result = await syncEngine.SyncNowAsync();

        // Assert: push succeeded
        Assert.Equal(2, result.PushResult.TotalPushed);
        Assert.Equal(2, result.PushResult.SuccessCount);
        Assert.Equal(0, result.PushResult.FailureCount);

        // Queue should be cleared after successful push
        var statusAfter = await syncEngine.GetQueueStatusAsync();
        Assert.Equal(0, statusAfter.PendingCount);
    }

    [Fact]
    public async Task MultiDeviceConflict_DraftNote_ServerWins_WhenServerIsNewer()
    {
        // Arrange: same note modified on two devices; server version is newer
        var context = CreateInMemoryContext();
        var noteId = Guid.NewGuid();

        var patient = new Patient
        {
            FirstName = "Frank",
            LastName = "Garcia",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);

        // Device A modified at 10:00, Device B (server) modified at 10:05
        var serverNote = new ClinicalNote
        {
            Id = noteId,
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{\"text\":\"Device B version at 10:05\"}",
            LastModifiedUtc = DateTime.UtcNow, // server (Device B) is newer
            ModifiedByUserId = Guid.NewGuid()
        };
        context.ClinicalNotes.Add(serverNote);
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);

        // Device A (client) tries to push its older version
        var request = new ClientSyncPushRequest
        {
            Items = new List<ClientSyncPushItem>
            {
                new ClientSyncPushItem
                {
                    EntityType = "ClinicalNote",
                    ServerId = noteId,
                    LocalId = 1,
                    OperationId = Guid.NewGuid(),
                    Operation = "Update",
                    DataJson = "{\"text\":\"Device A version at 10:00\"}",
                    LastModifiedUtc = DateTime.UtcNow.AddHours(-1) // Device A is older
                }
            }
        };

        // Act
        var response = await syncEngine.ReceiveClientPushAsync(request);

        // Assert: conflict detected, Device A's push rejected, server version preserved
        Assert.Equal(1, response.ConflictCount);
        Assert.Equal("Conflict", response.Items[0].Status);
        Assert.NotNull(response.Items[0].ServerModifiedUtc);
        // After rejection, client should pull server delta to get Device B's version
        var delta = await syncEngine.GetClientDeltaAsync(
            DateTime.UtcNow.AddHours(-2),
            new[] { "ClinicalNote" });
        Assert.Single(delta.Items);
        Assert.Equal(noteId, delta.Items[0].ServerId);
    }

    [Fact]
    public async Task MultiDeviceConflict_BatchPush_MixedAcceptedAndRejected()
    {
        // Arrange: batch push with one accepted item and one rejected signed note
        var context = CreateInMemoryContext();
        var signedNoteId = Guid.NewGuid();
        var draftNoteId = Guid.NewGuid();

        var patient = new Patient
        {
            FirstName = "Grace",
            LastName = "Hall",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);

        context.ClinicalNotes.AddRange(
            new ClinicalNote
            {
                Id = signedNoteId,
                PatientId = patient.Id,
                NoteType = NoteType.Evaluation,
                DateOfService = DateTime.UtcNow,
                ContentJson = "{\"text\":\"Signed eval\"}",
                SignatureHash = "signed123",
                SignedUtc = DateTime.UtcNow.AddHours(-2),
                SignedByUserId = Guid.NewGuid(),
                LastModifiedUtc = DateTime.UtcNow.AddHours(-2),
                ModifiedByUserId = Guid.NewGuid()
            },
            new ClinicalNote
            {
                Id = draftNoteId,
                PatientId = patient.Id,
                NoteType = NoteType.Daily,
                DateOfService = DateTime.UtcNow,
                ContentJson = "{\"text\":\"Draft daily\"}",
                SignatureHash = null,
                LastModifiedUtc = DateTime.UtcNow.AddHours(-1),
                ModifiedByUserId = Guid.NewGuid()
            }
        );
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(
            context,
            NullLogger<SyncEngine>.Instance,
            signatureService: CreateSignatureService(context));

        var request = new ClientSyncPushRequest
        {
            Items = new List<ClientSyncPushItem>
            {
                new ClientSyncPushItem
                {
                    EntityType = "ClinicalNote",
                    ServerId = signedNoteId,
                    LocalId = 1,
                    OperationId = Guid.NewGuid(),
                    Operation = "Update",
                    DataJson = "{\"text\":\"Attempt to modify signed note\"}",
                    LastModifiedUtc = DateTime.UtcNow
                },
                new ClientSyncPushItem
                {
                    EntityType = "ClinicalNote",
                    ServerId = draftNoteId,
                    LocalId = 2,
                    OperationId = Guid.NewGuid(),
                    Operation = "Update",
                    DataJson = "{\"text\":\"Updated draft daily\"}",
                    LastModifiedUtc = DateTime.UtcNow // client is newer → accepted
                }
            }
        };

        // Act
        var response = await syncEngine.ReceiveClientPushAsync(request);

        // Assert: signed note rejected, draft note accepted
        Assert.Equal(1, response.AcceptedCount);
        Assert.Equal(1, response.ConflictCount);
        Assert.Equal(2, response.Items.Count);

        var signedResult = response.Items.First(i => i.LocalId == 1);
        var draftResult = response.Items.First(i => i.LocalId == 2);

        Assert.Equal("Conflict", signedResult.Status);
        Assert.Contains("addendum", signedResult.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ConflictResolution.AddendumCreated, signedResult.Conflict!.ResolutionType);

        Assert.Equal("Accepted", draftResult.Status);
    }

    // ── Case-insensitive entity type handling tests ───────────────────────────

    [Theory]
    [InlineData("clinicalnote")]
    [InlineData("CLINICALNOTE")]
    [InlineData("ClinicalNote")]
    public async Task ReceiveClientPushAsync_RejectsSigned_WhenEntityTypeCasingVaries(string entityTypeCasing)
    {
        // Arrange: signed note should be rejected regardless of client-supplied casing
        var context = CreateInMemoryContext();
        var noteId = Guid.NewGuid();

        var patient = new Patient
        {
            FirstName = "Casing",
            LastName = "Test",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);

        context.ClinicalNotes.Add(new ClinicalNote
        {
            Id = noteId,
            PatientId = patient.Id,
            NoteType = NoteType.Evaluation,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{}",
            SignatureHash = "abc123",
            SignedUtc = DateTime.UtcNow.AddHours(-1),
            SignedByUserId = Guid.NewGuid(),
            LastModifiedUtc = DateTime.UtcNow.AddHours(-1),
            ModifiedByUserId = Guid.NewGuid()
        });
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(
            context,
            NullLogger<SyncEngine>.Instance,
            signatureService: CreateSignatureService(context));

        var request = new ClientSyncPushRequest
        {
            Items = new List<ClientSyncPushItem>
            {
                new ClientSyncPushItem
                {
                    EntityType = entityTypeCasing,
                    ServerId = noteId,
                    LocalId = 1,
                    OperationId = Guid.NewGuid(),
                    Operation = "Update",
                    DataJson = "{}",
                    LastModifiedUtc = DateTime.UtcNow
                }
            }
        };

        // Act
        var response = await syncEngine.ReceiveClientPushAsync(request);

        // Assert: signed note rejected regardless of casing
        Assert.Equal(0, response.AcceptedCount);
        Assert.Equal(1, response.ConflictCount);
        Assert.Equal("Conflict", response.Items[0].Status);
        Assert.Contains("addendum", response.Items[0].Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("intakeform")]
    [InlineData("INTAKEFORM")]
    [InlineData("IntakeForm")]
    public async Task ReceiveClientPushAsync_RejectsLockedIntake_WhenEntityTypeCasingVaries(string entityTypeCasing)
    {
        // Arrange: locked intake should be rejected regardless of client-supplied casing
        var context = CreateInMemoryContext();
        var formId = Guid.NewGuid();

        var patient = new Patient
        {
            FirstName = "Casing",
            LastName = "Test2",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);

        context.IntakeForms.Add(new IntakeForm
        {
            Id = formId,
            PatientId = patient.Id,
            TemplateVersion = "1.0",
            AccessToken = Guid.NewGuid().ToString(),
            IsLocked = true,
            LastModifiedUtc = DateTime.UtcNow.AddHours(-1),
            ModifiedByUserId = Guid.NewGuid()
        });
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);

        var request = new ClientSyncPushRequest
        {
            Items = new List<ClientSyncPushItem>
            {
                new ClientSyncPushItem
                {
                    EntityType = entityTypeCasing,
                    ServerId = formId,
                    LocalId = 1,
                    OperationId = Guid.NewGuid(),
                    Operation = "Update",
                    DataJson = "{}",
                    LastModifiedUtc = DateTime.UtcNow
                }
            }
        };

        // Act
        var response = await syncEngine.ReceiveClientPushAsync(request);

        // Assert: locked intake rejected regardless of casing
        Assert.Equal(0, response.AcceptedCount);
        Assert.Equal(1, response.ConflictCount);
        Assert.Equal("Conflict", response.Items[0].Status);
        Assert.Contains("locked", response.Items[0].Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("clinicalnote")]
    [InlineData("CLINICALNOTE")]
    public async Task ReceiveClientPushAsync_DetectsTimestampConflict_WhenEntityTypeCasingVaries(string entityTypeCasing)
    {
        // Arrange: server has a more recent draft note; client uses varied casing
        var context = CreateInMemoryContext();
        var noteId = Guid.NewGuid();

        var patient = new Patient
        {
            FirstName = "Casing",
            LastName = "Test3",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);

        context.ClinicalNotes.Add(new ClinicalNote
        {
            Id = noteId,
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{}",
            LastModifiedUtc = DateTime.UtcNow, // server is newer
            ModifiedByUserId = Guid.NewGuid()
        });
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);

        var request = new ClientSyncPushRequest
        {
            Items = new List<ClientSyncPushItem>
            {
                new ClientSyncPushItem
                {
                    EntityType = entityTypeCasing,
                    ServerId = noteId,
                    LocalId = 1,
                    OperationId = Guid.NewGuid(),
                    Operation = "Update",
                    DataJson = "{}",
                    LastModifiedUtc = DateTime.UtcNow.AddHours(-1) // client is older
                }
            }
        };

        // Act
        var response = await syncEngine.ReceiveClientPushAsync(request);

        // Assert: timestamp conflict detected regardless of casing
        Assert.Equal(1, response.ConflictCount);
        Assert.Equal("Conflict", response.Items[0].Status);
        Assert.Contains("newer", response.Items[0].Error, StringComparison.OrdinalIgnoreCase);
    }

    // ── Delete semantics tests ────────────────────────────────────────────────

    [Fact]
    public async Task ReceiveClientPushAsync_DeleteExistingPatient_IsAccepted()
    {
        // Arrange: existing patient on server, client pushes a delete
        var context = CreateInMemoryContext();

        var patient = new Patient
        {
            FirstName = "Jane",
            LastName = "Doe",
            LastModifiedUtc = DateTime.UtcNow.AddHours(-1),
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);

        var request = new ClientSyncPushRequest
        {
            Items = new List<ClientSyncPushItem>
            {
                new ClientSyncPushItem
                {
                    EntityType = "Patient",
                    ServerId = patient.Id,
                    LocalId = 1,
                    OperationId = Guid.NewGuid(),
                    Operation = "Delete",
                    DataJson = "{}",
                    LastModifiedUtc = DateTime.UtcNow
                }
            }
        };

        // Act
        var response = await syncEngine.ReceiveClientPushAsync(request);

        // Assert: delete is accepted without conflict
        Assert.Equal(1, response.AcceptedCount);
        Assert.Equal(0, response.ConflictCount);
        Assert.Equal("Accepted", response.Items[0].Status);
        Assert.Null(response.Items[0].Error);

        // Entity should be archived (soft-deleted)
        var archived = await context.Patients.FindAsync(patient.Id);
        Assert.NotNull(archived);
        Assert.True(archived.IsArchived);
    }

    [Fact]
    public async Task ReceiveClientPushAsync_DeleteMissingPatient_IsIdempotentAccepted()
    {
        // Arrange: entity does not exist on server (already deleted or never synced)
        var context = CreateInMemoryContext();
        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var missingId = Guid.NewGuid();

        var request = new ClientSyncPushRequest
        {
            Items = new List<ClientSyncPushItem>
            {
                new ClientSyncPushItem
                {
                    EntityType = "Patient",
                    ServerId = missingId,
                    LocalId = 7,
                    OperationId = Guid.NewGuid(),
                    Operation = "Delete",
                    DataJson = "{}",
                    LastModifiedUtc = DateTime.UtcNow
                }
            }
        };

        // Act
        var response = await syncEngine.ReceiveClientPushAsync(request);

        // Assert: idempotent – treated as already applied, no conflict
        Assert.Equal(1, response.AcceptedCount);
        Assert.Equal(0, response.ConflictCount);
        Assert.Equal("Accepted", response.Items[0].Status);
        Assert.Null(response.Items[0].Error);
    }

    [Fact]
    public async Task ReceiveClientPushAsync_UpdateArchivedPatient_IsDeletedConflict()
    {
        // Arrange: patient is archived/deleted on server; client tries to update it
        var context = CreateInMemoryContext();

        var patient = new Patient
        {
            FirstName = "Archived",
            LastName = "Patient",
            IsArchived = true,
            LastModifiedUtc = DateTime.UtcNow.AddHours(-1),
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);
        await context.SaveChangesAsync();

        var syncEngine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);

        var request = new ClientSyncPushRequest
        {
            Items = new List<ClientSyncPushItem>
            {
                new ClientSyncPushItem
                {
                    EntityType = "Patient",
                    ServerId = patient.Id,
                    LocalId = 3,
                    OperationId = Guid.NewGuid(),
                    Operation = "Update",
                    DataJson = "{\"firstName\":\"Updated\",\"lastName\":\"Patient\"}",
                    LastModifiedUtc = DateTime.UtcNow
                }
            }
        };

        // Act
        var response = await syncEngine.ReceiveClientPushAsync(request);

        // Assert: conflict because server-deleted beats client update
        Assert.Equal(0, response.AcceptedCount);
        Assert.Equal(1, response.ConflictCount);
        Assert.Equal("Conflict", response.Items[0].Status);
        Assert.NotNull(response.Items[0].Conflict);
    }

    private static async Task SeedClinicalNoteAsync(ApplicationDbContext context, string contentJson)
    {
        var patient = new Patient
        {
            FirstName = "Scoped",
            LastName = "Role",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = Guid.NewGuid()
        };
        context.Patients.Add(patient);
        context.ClinicalNotes.Add(new ClinicalNote
        {
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            ContentJson = contentJson,
            DateOfService = DateTime.UtcNow,
            LastModifiedUtc = DateTime.UtcNow.AddMinutes(-1),
            ModifiedByUserId = Guid.NewGuid(),
            SyncState = SyncState.Pending
        });
        await context.SaveChangesAsync();
    }
    [Fact]
    public async Task ReceiveClientPushAsync_VersionedRomUpdatesTypedRowsAndRejectsDimensionLoss()
    {
        using var context = CreateInMemoryContext(); var patient = new Patient { FirstName = "Synthetic", LastName = "Offline ROM" };
        context.Patients.Add(patient);
        var note = new ClinicalNote { PatientId = patient.Id, NoteType = NoteType.Daily, ContentJson = "{}", LastModifiedUtc = DateTime.UtcNow.AddHours(-1) };
        context.ClinicalNotes.Add(note); await context.SaveChangesAsync();
        var engine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            Objective = new()
            {
                MeasurementSchemaVersion = 1,
                Metrics = [new() { Name="Flexion", MovementId="knee:flexion", BodyPart=BodyPart.Knee, MetricType=MetricType.ROM,
                Side="Left", MotionMode=RomMotionMode.Active, Unit="degrees", Value="103", NormValue="0-135 degrees" }]
            }
        };
        ClientSyncPushRequest Request(string content, DateTime date) => new()
        {
            Items = [new() { EntityType="ClinicalNote",ServerId=note.Id,
            LocalId=1,OperationId=Guid.NewGuid(),Operation="Update",LastModifiedUtc=date,DataJson=JsonSerializer.Serialize(new {contentJson=content}) }]
        };
        const string invalid = """{"schemaVersion":2,"objective":{"measurementSchemaVersion":1,"metrics":[{"motionMode":"unknown"}]}}""";
        var rejected = await engine.ReceiveClientPushAsync(Request(invalid, DateTime.UtcNow.AddMinutes(-1)));
        Assert.Equal(0, rejected.AcceptedCount);
        Assert.Empty(await context.ObjectiveMetrics.AsNoTracking().ToListAsync());
        Assert.Equal("{}", (await context.ClinicalNotes.AsNoTracking().SingleAsync()).ContentJson);
        var first = await engine.ReceiveClientPushAsync(Request(JsonSerializer.Serialize(payload), DateTime.UtcNow)); Assert.Equal(1, first.AcceptedCount);
        var metric = await context.ObjectiveMetrics.SingleAsync(); Assert.Equal("103", metric.Value); Assert.Equal(RomMotionMode.Active, metric.MotionMode);
        var original = (await context.ClinicalNotes.AsNoTracking().SingleAsync()).ContentJson;
        var older = await engine.ReceiveClientPushAsync(Request(JsonSerializer.Serialize(new NoteWorkspaceV2Payload()), DateTime.UtcNow.AddMinutes(1)));
        Assert.Equal(0, older.AcceptedCount); Assert.Equal(1, older.ErrorCount);
        Assert.Equal(original, (await context.ClinicalNotes.AsNoTracking().SingleAsync()).ContentJson);
        Assert.Equal("103", (await context.ObjectiveMetrics.AsNoTracking().SingleAsync()).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiveClientPushAsync_MetadataOnlyUpdatePreservesMixedLegacyGrades(bool echoContent)
    {
        using var context = CreateInMemoryContext();
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            Objective = new() { Metrics = [new() { MetricType = MetricType.Other, Value = "JSON only" }] }
        };
        var original = JsonSerializer.Serialize(payload);
        await SeedClinicalNoteAsync(context, original);
        var note = await context.ClinicalNotes.SingleAsync();
        var typed = new ObjectiveMetric { NoteId = note.Id, MetricType = MetricType.Other, Value = "typed only" };
        context.ObjectiveMetrics.Add(typed);
        await context.SaveChangesAsync();

        var dateOfService = note.DateOfService.Date.AddDays(-1);
        var engine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var result = await engine.ReceiveClientPushAsync(new ClientSyncPushRequest
        {
            Items = [new()
            {
                EntityType = "ClinicalNote",
                ServerId = note.Id,
                OperationId = Guid.NewGuid(),
                Operation = "Update",
                LastModifiedUtc = DateTime.UtcNow.AddMinutes(1),
                DataJson = echoContent
                    ? JsonSerializer.Serialize(new { dateOfService, contentJson = original })
                    : JsonSerializer.Serialize(new { dateOfService })
            }]
        });
        Assert.Equal(1, result.AcceptedCount);
        Assert.Equal(0, result.ErrorCount);
        var saved = await context.ClinicalNotes.AsNoTracking().SingleAsync();
        Assert.Equal(dateOfService, saved.DateOfService);
        var stored = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(saved.ContentJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal("JSON only", Assert.Single(stored.Objective.Metrics).Value);
        var preserved = await context.ObjectiveMetrics.AsNoTracking().SingleAsync();
        Assert.Equal((typed.Id, "typed only"), (preserved.Id, preserved.Value));
    }

    [Fact]
    public async Task ReceiveClientPushAsync_UnversionedOtherRemovalKeepsOneMatchingHistoricalCopy()
    {
        using var context = CreateInMemoryContext();
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            Objective = new()
            {
                Metrics =
                [
                    new() { MetricType = MetricType.Other, Value = "shared" },
                    new() { MetricType = MetricType.Other, Value = "shared", IsAuthoredOther = true }
                ]
            }
        };
        await SeedClinicalNoteAsync(context, JsonSerializer.Serialize(payload));
        var note = await context.ClinicalNotes.SingleAsync();
        foreach (var row in payload.Objective.Metrics)
            context.ObjectiveMetrics.Add(new() { NoteId = note.Id, MetricType = row.MetricType, BodyPart = row.BodyPart, Value = row.Value });
        await context.SaveChangesAsync();

        payload.Objective.Metrics.RemoveAll(row => row.IsAuthoredOther);
        var engine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var result = await engine.ReceiveClientPushAsync(new ClientSyncPushRequest
        {
            Items = [new()
            {
                EntityType = "ClinicalNote",
                ServerId = note.Id,
                OperationId = Guid.NewGuid(),
                Operation = "Update",
                LastModifiedUtc = DateTime.UtcNow.AddMinutes(1),
                DataJson = JsonSerializer.Serialize(new { contentJson = JsonSerializer.Serialize(payload) })
            }]
        });
        Assert.Equal(1, result.AcceptedCount);
        var saved = await context.ClinicalNotes.AsNoTracking().SingleAsync();
        var stored = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(saved.ContentJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.False(Assert.Single(stored.Objective.Metrics).IsAuthoredOther);
        Assert.Equal("shared", (await context.ObjectiveMetrics.AsNoTracking().SingleAsync()).Value);
    }

    [Theory]
    [InlineData(MetricType.Other, 1)]
    [InlineData(MetricType.JointMobility, 2)]
    public async Task ReceiveClientPushAsync_MixedLegacyUpgradeRequiresTheTypedOnlyObservation(MetricType kind, int version)
    {
        using var context = CreateInMemoryContext();
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            Objective = new() { Metrics = [new() { MetricType = MetricType.ROM, BodyPart = BodyPart.Knee, Value = "100" }] }
        };
        var original = JsonSerializer.Serialize(payload);
        await SeedClinicalNoteAsync(context, original);
        var note = await context.ClinicalNotes.SingleAsync();
        var typed = new ObjectiveMetric { NoteId = note.Id, BodyPart = BodyPart.Knee, MetricType = kind, Value = "archived" };
        if (kind == MetricType.JointMobility)
        {
            typed.MovementId = "joint:1";
            typed.Side = "Right";
            typed.Unit = "grade";
            typed.Value = GradedObservations.Grades(kind)[2];
            typed.PreviousValue = GradedObservations.Grades(kind)[3];
        }
        context.ObjectiveMetrics.Add(typed);
        await context.SaveChangesAsync();
        var engine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        ClientSyncPushRequest Request() => new()
        {
            Items = [new()
            {
                EntityType = "ClinicalNote", ServerId = note.Id, OperationId = Guid.NewGuid(), Operation = "Update",
                LastModifiedUtc = DateTime.UtcNow.AddMinutes(1), DataJson = JsonSerializer.Serialize(new { contentJson = JsonSerializer.Serialize(payload) })
            }]
        };
        payload.Objective.MeasurementSchemaVersion = version;
        Assert.Equal(1, (await engine.ReceiveClientPushAsync(Request())).ErrorCount);
        Assert.Equal(original, (await context.ClinicalNotes.AsNoTracking().SingleAsync()).ContentJson);
        Assert.Equal(typed.Id, (await context.ObjectiveMetrics.AsNoTracking().SingleAsync()).Id);
        payload.Objective.Metrics.Add(ObjectiveMetricInputV2.FromMetric(typed));
        Assert.Equal(1, (await engine.ReceiveClientPushAsync(Request())).AcceptedCount);
        var saved = await context.ObjectiveMetrics.AsNoTracking().SingleAsync(m => m.MetricType == kind);
        Assert.Equal((typed.Value, typed.PreviousValue, typed.MovementId, typed.Side), (saved.Value, saved.PreviousValue, saved.MovementId, saved.Side));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("knee:flexion")]
    public async Task ReceiveClientPushAsync_PreservesJsonOnlyDailyHistoryWithRepeatedRows(string? movementId)
    {
        using var context = CreateInMemoryContext();
        var legacy = new { measureType = (int)ObjectiveMeasureType.MMT, movementId, specificity = "Original", value = "archived" };
        var original = JsonSerializer.Serialize(new { objectiveMeasures = new[] { legacy, legacy } });
        await SeedClinicalNoteAsync(context, original);
        var note = await context.ClinicalNotes.SingleAsync();
        var engine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        ClientSyncPushRequest Request(int copies) => new()
        {
            Items = [new()
            {
                EntityType = "ClinicalNote", ServerId = note.Id, OperationId = Guid.NewGuid(), Operation = "Update",
                LastModifiedUtc = DateTime.UtcNow.AddMinutes(1),
                DataJson = JsonSerializer.Serialize(new
                {
                    contentJson = JsonSerializer.Serialize(new { objectiveMeasures = Enumerable.Repeat(legacy, copies), assessmentComments = "Edited" })
                })
            }]
        };

        Assert.Equal(1, (await engine.ReceiveClientPushAsync(Request(1))).ErrorCount);
        Assert.Equal(1, (await engine.ReceiveClientPushAsync(Request(3))).ErrorCount);
        Assert.Equal(original, (await context.ClinicalNotes.AsNoTracking().SingleAsync()).ContentJson);
        Assert.Equal(1, (await engine.ReceiveClientPushAsync(Request(2))).AcceptedCount);
        var updated = (await context.ClinicalNotes.AsNoTracking().SingleAsync()).ContentJson;
        using var document = JsonDocument.Parse(updated);
        Assert.Equal(2, document.RootElement.GetProperty("objectiveMeasures").GetArrayLength());
        Assert.Equal("Edited", document.RootElement.GetProperty("assessmentComments").GetString());
    }

    [Fact]
    public async Task ReceiveClientPushAsync_SeparateGradesRejectsCrossKindReplayWithoutMutatingSnapshot()
    {
        using var context = CreateInMemoryContext();
        await SeedClinicalNoteAsync(context, "{}");
        var note = await context.ClinicalNotes.SingleAsync();
        var engine = new SyncEngine(context, NullLogger<SyncEngine>.Instance);
        var strength = GradedObservations.New(BodyPart.Knee, MetricType.MMT, "knee:flexion", "Flexion", "Left");
        var joint = GradedObservations.New(BodyPart.Knee, MetricType.JointMobility, "joint:1", "Accessory", "Right");
        strength.Value = GradedObservations.Grades(MetricType.MMT)[9];
        strength.PreviousValue = GradedObservations.Grades(MetricType.MMT)[8];
        joint.Value = GradedObservations.Grades(MetricType.JointMobility)[3];
        joint.PreviousValue = GradedObservations.Grades(MetricType.JointMobility)[2];
        var payload = new NoteWorkspaceV2Payload { NoteType = NoteType.Daily, Objective = new() { MeasurementSchemaVersion = 2, Metrics = [strength, joint] } };
        ClientSyncPushRequest Request() => new()
        {
            Items = [new()
            {
                EntityType = "ClinicalNote", ServerId = note.Id, OperationId = Guid.NewGuid(), Operation = "Update",
                LastModifiedUtc = DateTime.UtcNow.AddMinutes(1), DataJson = JsonSerializer.Serialize(new { contentJson = JsonSerializer.Serialize(payload) })
            }]
        };
        var first = await engine.ReceiveClientPushAsync(Request());
        Assert.Equal(1, first.AcceptedCount);
        var before = (await context.ClinicalNotes.AsNoTracking().SingleAsync()).ContentJson;
        var pull = await engine.GetClientDeltaAsync(DateTime.UnixEpoch, ["ObjectiveMetric"]);
        var rows = pull.Items.Select(item => JsonSerializer.Deserialize<ObjectiveMetric>(item.DataJson)!).ToList();
        Assert.Equal(2, rows.Count);
        foreach (var original in payload.Objective.Metrics)
        {
            var copy = Assert.Single(rows, row => row.MetricType == original.MetricType);
            Assert.Equal(ObjectiveMetricDimensions.Key(original), ObjectiveMetricDimensions.Key(copy));
            Assert.Equal((original.Value, original.PreviousValue, original.ReferenceDocumentPath, original.ReferenceVersion),
                (copy.Value, copy.PreviousValue, copy.ReferenceDocumentPath, copy.ReferenceVersion));
        }
        joint.MetricType = MetricType.Other;
        joint.IsAuthoredOther = true;
        joint.Unit = null;
        Assert.Equal(1, (await engine.ReceiveClientPushAsync(Request())).ErrorCount);
        joint.MetricType = MetricType.JointMobility;
        joint.IsAuthoredOther = false;
        joint.Unit = "grade";
        strength.Value = joint.Value;
        var invalidGrade = await engine.ReceiveClientPushAsync(Request());
        Assert.Equal(1, invalidGrade.ErrorCount);
        strength.MovementId = null;
        var unidentified = await engine.ReceiveClientPushAsync(Request());
        Assert.Equal(0, unidentified.AcceptedCount);
        Assert.Equal(1, unidentified.ErrorCount);
        payload.Objective.MeasurementSchemaVersion = 1;
        payload.Objective.Metrics.Clear();
        var downgrade = await engine.ReceiveClientPushAsync(Request());
        Assert.Equal(1, downgrade.ErrorCount);
        Assert.Equal(before, (await context.ClinicalNotes.AsNoTracking().SingleAsync()).ContentJson);
        Assert.Equal(GradedObservations.Grades(MetricType.MMT)[9],
            (await context.ObjectiveMetrics.AsNoTracking().SingleAsync(row => row.MetricType == MetricType.MMT)).Value);
    }

}
