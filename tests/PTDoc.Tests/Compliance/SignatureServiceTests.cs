using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Moq;
using PTDoc.Application.Compliance;
using PTDoc.Application.Intake;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.Services;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Compliance;
using PTDoc.Infrastructure.Data;
using System.Text.Json;
using Xunit;

namespace PTDoc.Tests.Compliance;

[Trait("Category", "Compliance")]
public sealed class SignatureServiceTests : IDisposable
{
    private readonly ApplicationDbContext _context;
    private readonly Mock<IAuditService> _mockAuditService;
    private readonly Mock<IClinicalRulesEngine> _mockClinicalRulesEngine;
    private readonly SignatureService _signatureService;

    public SignatureServiceTests()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName: $"SignatureServiceTests_{Guid.NewGuid()}")
            .Options;

        _context = new ApplicationDbContext(options);
        _mockAuditService = new Mock<IAuditService>();
        _mockClinicalRulesEngine = new Mock<IClinicalRulesEngine>();
        _mockClinicalRulesEngine
            .Setup(engine => engine.RunClinicalValidationAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RuleEvaluationResult>());

        var addendumService = new AddendumService(
            _context,
            _mockAuditService.Object);

        _signatureService = new SignatureService(
            _context,
            _mockAuditService.Object,
            _mockClinicalRulesEngine.Object,
            new HashService(),
            addendumService);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignNote_RejectsUnsupportedOrPartialProgressHistoryWithoutMutatingContent(bool partial)
    {
        var signer = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync();
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.ProgressNote,
            ProgressQuestionnaire = new()
            {
                PercentImproved = 37.5m,
                Activities = partial ? new() { Baseline = null! } : new() { Version = 99 }
            }
        };
        var json = JsonSerializer.Serialize(payload);
        var note = await CreateNoteAsync(patient.Id, NoteType.ProgressNote, json, "[]");
        var result = await _signatureService.SignNoteAsync(note.Id, signer.Id, Roles.PT, true, true);
        Assert.False(result.Success);
        Assert.Contains(partial ? "incomplete" : "compatible client", result.ErrorMessage);
        Assert.Equal(json, note.ContentJson);
        Assert.Equal(NoteStatus.Draft, note.NoteStatus);
        Assert.Empty(await _context.Signatures.ToListAsync());
    }

    [Theory]
    [InlineData("version")]
    [InlineData("answer")]
    [InlineData("normalization-loss")]
    public async Task SignNote_RejectsInvalidDailyQuestionnaireWithoutMutation(string change)
    {
        var signer = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync();
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            DailyTreatment = new() { Questionnaire = new() { HepAdherence = "Daily" } }
        };
        if (change == "version") payload.DailyTreatment.Questionnaire.Version = 99;
        if (change == "answer") payload.DailyTreatment.Questionnaire.HepAdherence = "invented";
        var json = change == "normalization-loss"
            ? "{\"subjective\":\"Legacy\",\"dailyTreatment\":{\"questionnaire\":{\"version\":1,\"hepAdherence\":\"Daily\"}}}"
            : JsonSerializer.Serialize(payload);
        var note = await CreateNoteAsync(patient.Id, NoteType.Daily, json, "[]");
        var result = await _signatureService.SignNoteAsync(note.Id, signer.Id, Roles.PT, true, true);
        Assert.False(result.Success);
        Assert.Equal(json, note.ContentJson);
        Assert.Equal(NoteStatus.Draft, note.NoteStatus);
        Assert.Empty(await _context.Signatures.ToListAsync());
    }

    [Theory]
    [InlineData(Roles.PT)]
    [InlineData(Roles.PTA)]
    public async Task SignNote_PreservesSavedDailyOutcomeHistoryWithoutResultRows(string role)
    {
        var signer = await CreateUserAsync(role);
        var patient = await CreatePatientAsync();
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var payload = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(
            CreateWorkspaceNoteContentWithDiagnosis(noteType: NoteType.Daily), options)!;
        var recordedAt = new DateTime(2026, 1, 2, 14, 30, 0, DateTimeKind.Utc).AddTicks(1234);
        payload.Objective.OutcomeMeasures =
        [
            new()
            {
                MeasureType = OutcomeMeasureType.VAS,
                Score = 3,
                RecordedAtUtc = recordedAt,
                MinimumDetectableChange = 2
            },
            new()
            {
                MeasureType = OutcomeMeasureType.LEFS,
                Score = 42,
                RecordedAtUtc = recordedAt.AddDays(-1),
                MinimumDetectableChange = null
            },
            new()
            {
                MeasureType = OutcomeMeasureType.VAS,
                Score = 3,
                RecordedAtUtc = recordedAt,
                MinimumDetectableChange = 2
            }
        ];
        var expectedOutcomes = JsonSerializer.Serialize(payload.Objective.OutcomeMeasures, options);
        // Legacy evidence may exist only in saved JSON. Signing must neither require
        // result rows nor deduplicate or recalculate that historical evidence.
        var note = await CreateNoteAsync(patient.Id, NoteType.Daily, JsonSerializer.Serialize(payload, options));
        _context.ChangeTracker.Clear();
        Assert.Empty(await _context.OutcomeMeasureResults.ToListAsync());

        var result = await _signatureService.SignNoteAsync(note.Id, signer.Id, role, true, true);

        Assert.True(result.Success, result.ErrorMessage);
        await AssertSavedHistoryAsync(role == Roles.PTA ? NoteStatus.PendingCoSign : NoteStatus.Signed);
        Assert.Equal(role, (await _context.Signatures.SingleAsync(s => s.NoteId == note.Id)).Role);

        if (role == Roles.PTA)
        {
            var coSigner = await CreateUserAsync(Roles.PT);
            _context.ChangeTracker.Clear();
            var coSign = await _signatureService.CoSignNoteAsync(note.Id, coSigner.Id, true, true);

            Assert.True(coSign.Success, coSign.ErrorMessage);
            await AssertSavedHistoryAsync(NoteStatus.Signed);
            Assert.Equal(2, await _context.Signatures.CountAsync(s => s.NoteId == note.Id));
        }

        async Task AssertSavedHistoryAsync(NoteStatus expectedStatus)
        {
            var saved = await _context.ClinicalNotes.AsNoTracking().SingleAsync(n => n.Id == note.Id);
            Assert.Equal(expectedStatus, saved.NoteStatus);
            var savedPayload = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(saved.ContentJson, options)!;
            Assert.Equal(expectedOutcomes, JsonSerializer.Serialize(savedPayload.Objective.OutcomeMeasures, options));
            Assert.Empty(await _context.OutcomeMeasureResults.ToListAsync());
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("standalone")]
    [InlineData("other-note")]
    [InlineData("other-patient")]
    [InlineData("other-clinic")]
    [InlineData("initial-evaluation")]
    [InlineData("wrong-definition")]
    [InlineData("wrong-version")]
    [InlineData("unlocked")]
    [InlineData("unsubmitted")]
    [InlineData("invalid-consents")]
    [InlineData("missing-hipaa")]
    [InlineData("missing-treatment")]
    [InlineData("missing-attestation")]
    [InlineData("hipaaAcknowledged")]
    [InlineData("treatmentConsentAccepted")]
    [InlineData("finalAttestationAccepted")]
    [InlineData("phiReleaseAuthorized")]
    [InlineData("valid")]
    public async Task SignNote_ReEvaluationRequiresCurrentEncounterConsent(string scenario)
    {
        var signer = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync();
        var note = await CreateNoteAsync(patient.Id, NoteType.Evaluation, CreateWorkspaceNoteContentWithDiagnosis());
        note.IsReEvaluation = true;
        var consent = new IntakeConsentPacket
        {
            HipaaAcknowledged = scenario != "missing-hipaa",
            TreatmentConsentAccepted = scenario != "missing-treatment",
            FinalAttestationAccepted = scenario != "missing-attestation",
            PhiReleaseAuthorized = true
        };
        var response = JsonSerializer.Serialize(new IntakeResponseDraft
        {
            IntakeFlowVersion = scenario == "wrong-version" ? 99 : IntakeQuestionnaireDefinitions.EvaluationFlowVersion,
            ConsentPacket = consent
        });
        // The locked response still shows acceptance after a later written revocation.
        if (scenario is "hipaaAcknowledged" or "treatmentConsentAccepted" or "finalAttestationAccepted" or "phiReleaseAuthorized")
            Assert.True(IntakeConsentJson.ApplyWrittenRevocation(consent, [scenario], DateTime.UtcNow).IsValid);

        if (scenario != "missing")
        {
            _context.IntakeForms.Add(new IntakeForm
            {
                PatientId = scenario == "other-patient" ? Guid.NewGuid() : patient.Id,
                ClinicId = scenario == "other-clinic" ? Guid.NewGuid() : note.ClinicId,
                EncounterNoteId = scenario == "standalone" ? null : scenario == "other-note" ? Guid.NewGuid() : note.Id,
                EncounterIsReEvaluation = scenario != "initial-evaluation",
                QuestionnaireDefinitionId = IntakeQuestionnaireDefinitions.ForNoteType(
                    scenario == "wrong-definition" ? NoteType.ProgressNote : NoteType.Evaluation),
                IsLocked = scenario != "unlocked",
                SubmittedAt = scenario == "unsubmitted" ? null : DateTime.UtcNow,
                ResponseJson = response,
                Consents = scenario == "invalid-consents" ? "{" : IntakeConsentJson.Serialize(consent)
            });
        }
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var result = await _signatureService.SignNoteAsync(note.Id, signer.Id, Roles.PT, true, true);
        var saved = await _context.ClinicalNotes.AsNoTracking().SingleAsync();
        if (scenario is "valid" or "phiReleaseAuthorized")
        {
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(NoteStatus.Signed, saved.NoteStatus);
            Assert.Single(await _context.Signatures.ToListAsync());
            return;
        }

        Assert.False(result.Success);
        Assert.Contains("submitted full intake", result.ErrorMessage);
        Assert.Equal(NoteStatus.Draft, saved.NoteStatus);
        Assert.Equal(note.ContentJson, saved.ContentJson);
        Assert.Empty(await _context.Signatures.ToListAsync());
        _mockAuditService.Verify(a => a.LogSignatureEventAsync(It.IsAny<AuditEvent>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SignNote_ValidPtSignature_PersistsSignatureAndFinalizesNote()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync();
        var note = await CreateNoteAsync(patient.Id, NoteType.Evaluation, CreateWorkspaceNoteContentWithDiagnosis("M62.89", "Pelvic floor dysfunction"), "[{\"code\":\"97110\",\"units\":2}]");

        var result = await _signatureService.SignNoteAsync(
            note.Id,
            signer.Id,
            Roles.PT,
            consentAccepted: true,
            intentConfirmed: true);

        Assert.True(result.Success);
        Assert.Equal(NoteStatus.Signed, result.Status);
        Assert.NotNull(result.SignatureHash);

        var updatedNote = await _context.ClinicalNotes.FindAsync(note.Id);
        Assert.NotNull(updatedNote);
        Assert.Equal(NoteStatus.Signed, updatedNote!.NoteStatus);
        Assert.Equal(result.SignatureHash, updatedNote.SignatureHash);
        Assert.Equal(signer.Id, updatedNote.SignedByUserId);

        var savedSignature = await _context.Signatures.SingleAsync(s => s.NoteId == note.Id);
        Assert.Equal(Roles.PT, savedSignature.Role);
        Assert.True(savedSignature.ConsentAccepted);
        Assert.True(savedSignature.IntentConfirmed);
        Assert.Equal(result.SignatureHash, savedSignature.SignatureHash);
        Assert.False(string.IsNullOrWhiteSpace(savedSignature.AttestationText));
    }

    [Theory]
    [InlineData(Roles.PT, Roles.PTA)]
    [InlineData(Roles.PTA, Roles.PT)]
    public async Task SignNote_UsesNoteClinicRoleInsteadOfHomeRole(string homeRole, string clinicRole)
    {
        var (signer, note) = await CreateClinicScopedNoteAsync(homeRole, clinicRole);

        var result = await _signatureService.SignNoteAsync(note.Id, signer.Id, clinicRole, true, true);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(clinicRole == Roles.PTA ? NoteStatus.PendingCoSign : NoteStatus.Signed, note.NoteStatus);
        Assert.Equal(clinicRole, Assert.Single(_context.Signatures).Role);
        Assert.Equal(homeRole, signer.Role);
    }

    [Theory]
    [InlineData("wrong-role")]
    [InlineData("revoked-grant")]
    [InlineData("inactive-user")]
    [InlineData("inactive-organization-membership")]
    public async Task SignNote_InvalidLiveClinicAuthority_DoesNotWriteSignature(string reason)
    {
        var (signer, note) = await CreateClinicScopedNoteAsync(Roles.PT, Roles.PT);
        var grant = await _context.ClinicMemberships.SingleAsync(item => item.UserId == signer.Id && item.ClinicId == note.ClinicId);
        if (reason == "wrong-role") grant.Role = Roles.PTA;
        if (reason == "revoked-grant") grant.IsActive = false;
        if (reason == "inactive-user") signer.IsActive = false;
        if (reason == "inactive-organization-membership")
            (await _context.OrganizationMemberships.SingleAsync(item => item.UserId == signer.Id)).IsActive = false;
        await _context.SaveChangesAsync();

        var result = await _signatureService.SignNoteAsync(note.Id, signer.Id, Roles.PT, true, true);

        Assert.False(result.Success);
        Assert.Equal("User role mismatch", result.ErrorMessage);
        Assert.Equal(NoteStatus.Draft, note.NoteStatus);
        Assert.Null(note.SignatureHash);
        Assert.Empty(_context.Signatures);
        _mockAuditService.Verify(service => service.LogSignatureEventAsync(It.IsAny<AuditEvent>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(Roles.PTA, Roles.PT, true)]
    [InlineData(Roles.PT, Roles.PTA, false)]
    public async Task CoSignNote_RequiresLivePtRoleInNoteClinic(string homeRole, string clinicRole, bool allowed)
    {
        var (signer, note) = await CreateClinicScopedNoteAsync(homeRole, clinicRole);
        var pta = await CreateUserAsync(Roles.PTA);
        pta.ClinicId = signer.ClinicId;
        _context.ClinicMemberships.Add(new ClinicMembership { ClinicId = note.ClinicId!.Value, UserId = pta.Id, Role = Roles.PTA });
        await _context.SaveChangesAsync();
        Assert.True((await _signatureService.SignNoteAsync(note.Id, pta.Id, Roles.PTA, true, true)).Success);
        _mockAuditService.Invocations.Clear();

        var result = await _signatureService.CoSignNoteAsync(note.Id, signer.Id, true, true);

        Assert.Equal(allowed, result.Success);
        Assert.Equal(allowed ? NoteStatus.Signed : NoteStatus.PendingCoSign, note.NoteStatus);
        Assert.Equal(allowed ? signer.Id : (Guid?)null, note.CoSignedByUserId);
        Assert.Equal(allowed ? 2 : 1, await _context.Signatures.CountAsync());
        if (allowed)
            Assert.Equal(Roles.PT, (await _context.Signatures.SingleAsync(item => item.SignedByUserId == signer.Id)).Role);
        else
            _mockAuditService.Verify(service => service.LogSignatureEventAsync(It.IsAny<AuditEvent>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private async Task<(User Signer, ClinicalNote Note)> CreateClinicScopedNoteAsync(string homeRole, string clinicRole)
    {
        var home = new Clinic { Name = "Home clinic", Slug = $"home-{Guid.NewGuid():N}" };
        var target = new Clinic { Name = "Note clinic", Slug = $"note-{Guid.NewGuid():N}", OrganizationId = home.Id };
        _context.Clinics.AddRange(home, target);
        await _context.SaveChangesAsync();
        var signer = await CreateUserAsync(homeRole);
        signer.ClinicId = home.Id;
        await _context.SaveChangesAsync();
        _context.ClinicMemberships.Add(new ClinicMembership { ClinicId = target.Id, UserId = signer.Id, Role = clinicRole });
        var patient = await CreatePatientAsync();
        patient.ClinicId = target.Id;
        var note = await CreateNoteAsync(patient.Id, NoteType.Daily, CreateWorkspaceNoteContentWithDiagnosis(noteType: NoteType.Daily));
        note.ClinicId = target.Id;
        await _context.SaveChangesAsync();
        return (signer, note);
    }

    [Fact]
    public async Task SignNote_RelationalWrite_DoesNotLeaveSignatureFieldsDirtyBeforeAuditLogging()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var context = new ApplicationDbContext(options);
        await context.Database.EnsureCreatedAsync();

        var signer = new User
        {
            Id = Guid.NewGuid(),
            Username = $"pt-{Guid.NewGuid():N}",
            PinHash = "hash",
            FirstName = "PT",
            LastName = "Signer",
            Role = Roles.PT,
            CreatedAt = DateTime.UtcNow,
            IsActive = true
        };
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Jane",
            LastName = "Doe",
            DateOfBirth = new DateTime(1980, 1, 1),
            DiagnosisCodesJson = "[]",
            LastModifiedUtc = DateTime.UtcNow
        };
        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            NoteType = NoteType.Evaluation,
            DateOfService = DateTime.UtcNow,
            ContentJson = CreateWorkspaceNoteContentWithDiagnosis(),
            LastModifiedUtc = DateTime.UtcNow,
            NoteStatus = NoteStatus.Draft
        };
        context.AddRange(signer, patient, note);
        await context.SaveChangesAsync();

        EntityState? noteStateWhenAuditStarts = null;
        var auditService = new Mock<IAuditService>();
        auditService
            .Setup(service => service.LogSignatureEventAsync(It.IsAny<AuditEvent>(), It.IsAny<CancellationToken>()))
            .Callback(() => noteStateWhenAuditStarts = context.Entry(note).State)
            .Returns(Task.CompletedTask);
        var clinicalRules = new Mock<IClinicalRulesEngine>();
        clinicalRules
            .Setup(engine => engine.RunClinicalValidationAsync(note.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RuleEvaluationResult>());
        var signatureService = new SignatureService(
            context,
            auditService.Object,
            clinicalRules.Object,
            new HashService(),
            new AddendumService(context, auditService.Object));

        var result = await signatureService.SignNoteAsync(note.Id, signer.Id, Roles.PT, true, true);

        Assert.True(result.Success);
        Assert.Equal(EntityState.Unchanged, noteStateWhenAuditStarts);
        Assert.Equal(result.SignatureHash, note.SignatureHash);
    }

    [Fact]
    public async Task SignNote_ConsentRequired_ReturnsError()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync();
        var note = await CreateNoteAsync(patient.Id, NoteType.Evaluation);

        var result = await _signatureService.SignNoteAsync(
            note.Id,
            signer.Id,
            Roles.PT,
            consentAccepted: false,
            intentConfirmed: true);

        Assert.False(result.Success);
        Assert.Equal("Electronic signature consent required", result.ErrorMessage);
        Assert.Empty(_context.Signatures);
    }

    [Fact]
    public async Task SignNote_IntentRequired_ReturnsError()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync();
        var note = await CreateNoteAsync(patient.Id, NoteType.Evaluation);

        var result = await _signatureService.SignNoteAsync(
            note.Id,
            signer.Id,
            Roles.PT,
            consentAccepted: true,
            intentConfirmed: false);

        Assert.False(result.Success);
        Assert.Equal("User must confirm intent to sign", result.ErrorMessage);
        Assert.Empty(_context.Signatures);
    }

    [Fact]
    public async Task SignNote_AlreadySigned_ReturnsError()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = Guid.NewGuid(),
            NoteType = NoteType.Evaluation,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{}",
            LastModifiedUtc = DateTime.UtcNow,
            SignatureHash = "EXISTING_HASH",
            SignedUtc = DateTime.UtcNow.AddHours(-1),
            SignedByUserId = signer.Id,
            NoteStatus = NoteStatus.Signed
        };

        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();

        var result = await _signatureService.SignNoteAsync(
            note.Id,
            signer.Id,
            Roles.PT,
            consentAccepted: true,
            intentConfirmed: true);

        Assert.False(result.Success);
        Assert.Contains("already signed", result.ErrorMessage);
    }

    [Fact]
    public async Task SignNote_SameContent_GeneratesSameHash()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync();
        var lastModifiedUtc = new DateTime(2026, 4, 3, 12, 0, 0, DateTimeKind.Utc);
        var dateOfService = new DateTime(2026, 4, 3, 9, 0, 0, DateTimeKind.Utc);
        var noteContent = CreateWorkspaceNoteContentWithDiagnosis(noteType: NoteType.Daily);

        var note1 = await CreateNoteAsync(
            patient.Id,
            NoteType.Daily,
            noteContent,
            "[{\"code\":\"97110\",\"units\":2}]",
            dateOfService,
            lastModifiedUtc);

        var note2 = await CreateNoteAsync(
            patient.Id,
            NoteType.Daily,
            noteContent,
            "[{\"code\":\"97110\",\"units\":2}]",
            dateOfService,
            lastModifiedUtc);

        var result1 = await _signatureService.SignNoteAsync(note1.Id, signer.Id, Roles.PT, true, true);
        var result2 = await _signatureService.SignNoteAsync(note2.Id, signer.Id, Roles.PT, true, true);

        Assert.True(result1.Success);
        Assert.True(result2.Success);
        Assert.Equal(result1.SignatureHash, result2.SignatureHash);
    }

    [Fact]
    public async Task SignNote_PtaDailyNote_CreatesLegalSignatureWithoutFinalizingNote()
    {
        var signer = await CreateUserAsync(Roles.PTA);
        var patient = await CreatePatientAsync();
        var note = await CreateNoteAsync(patient.Id, NoteType.Daily, CreateWorkspaceNoteContentWithDiagnosis(noteType: NoteType.Daily));

        var result = await _signatureService.SignNoteAsync(
            note.Id,
            signer.Id,
            Roles.PTA,
            consentAccepted: true,
            intentConfirmed: true,
            ipAddress: "203.0.113.10",
            deviceInfo: "Unit Test Browser");

        Assert.True(result.Success);
        Assert.Equal(NoteStatus.PendingCoSign, result.Status);
        Assert.True(result.RequiresCoSign);

        var updatedNote = await _context.ClinicalNotes.FindAsync(note.Id);
        Assert.NotNull(updatedNote);
        Assert.Equal(NoteStatus.PendingCoSign, updatedNote!.NoteStatus);
        Assert.True(updatedNote.RequiresCoSign);
        Assert.Null(updatedNote.SignatureHash);
        Assert.Null(updatedNote.SignedUtc);
        Assert.Null(updatedNote.SignedByUserId);

        var savedSignature = await _context.Signatures.SingleAsync(s => s.NoteId == note.Id);
        Assert.Equal(Roles.PTA, savedSignature.Role);
        Assert.Equal("203.0.113.10", savedSignature.IPAddress);
        Assert.Equal("Unit Test Browser", savedSignature.DeviceInfo);
    }

    [Fact]
    public async Task CoSignNote_PtaDailyNote_PT_CanCoSign()
    {
        var ptaSigner = await CreateUserAsync(Roles.PTA);
        var ptSigner = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync();
        var note = await CreateNoteAsync(patient.Id, NoteType.Daily, CreateWorkspaceNoteContentWithDiagnosis(noteType: NoteType.Daily));

        var signResult = await _signatureService.SignNoteAsync(note.Id, ptaSigner.Id, Roles.PTA, true, true);
        Assert.True(signResult.Success);
        Assert.True(signResult.RequiresCoSign);

        var coSignResult = await _signatureService.CoSignNoteAsync(note.Id, ptSigner.Id, true, true);

        Assert.True(coSignResult.Success);
        Assert.NotNull(coSignResult.CoSignedUtc);

        var updatedNote = await _context.ClinicalNotes.FindAsync(note.Id);
        Assert.NotNull(updatedNote);
        Assert.Equal(NoteStatus.Signed, updatedNote!.NoteStatus);
        Assert.Equal(ptSigner.Id, updatedNote.CoSignedByUserId);
        Assert.NotNull(updatedNote.SignatureHash);
        Assert.Equal(2, await _context.Signatures.CountAsync(s => s.NoteId == note.Id));
    }

    [Fact]
    public async Task CoSignNote_NoteWithoutPendingCoSign_ReturnsError()
    {
        var ptSigner = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync();
        var note = await CreateNoteAsync(patient.Id, NoteType.Evaluation, CreateWorkspaceNoteContentWithDiagnosis());

        var signResult = await _signatureService.SignNoteAsync(note.Id, ptSigner.Id, Roles.PT, true, true);
        Assert.True(signResult.Success);
        Assert.False(signResult.RequiresCoSign);

        var coSignResult = await _signatureService.CoSignNoteAsync(note.Id, ptSigner.Id, true, true);

        Assert.False(coSignResult.Success);
        Assert.Contains("does not require a co-sign", coSignResult.ErrorMessage);
    }

    [Fact]
    public async Task SignNote_WhenPatientHasNoDiagnoses_ReturnsError()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync("[]");
        var note = await CreateNoteAsync(patient.Id, NoteType.Daily);

        var result = await _signatureService.SignNoteAsync(note.Id, signer.Id, Roles.PT, true, true);

        Assert.False(result.Success);
        Assert.Contains("ICD-10 diagnosis", result.ErrorMessage);
    }

    [Fact]
    public async Task SignNote_WhenPatientDiagnosisJsonIsWhitespace_ReturnsError()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync("   ");
        var note = await CreateNoteAsync(patient.Id, NoteType.Daily);

        var result = await _signatureService.SignNoteAsync(note.Id, signer.Id, Roles.PT, true, true);

        Assert.False(result.Success);
        Assert.Contains("ICD-10 diagnosis", result.ErrorMessage);
    }

    [Fact]
    public async Task SignNote_WhenPatientDiagnosisJsonIsInvalid_ReturnsError()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync("not-valid-json");
        var note = await CreateNoteAsync(patient.Id, NoteType.Daily);

        var result = await _signatureService.SignNoteAsync(note.Id, signer.Id, Roles.PT, true, true);

        Assert.False(result.Success);
        Assert.Contains("ICD-10 diagnosis", result.ErrorMessage);
    }

    [Fact]
    public async Task SignNote_WhenPatientHasNoDiagnoses_ButNoteHasWorkspaceDiagnosisCodes_Succeeds()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync("[]");
        var noteContent = CreateWorkspaceNoteContentWithDiagnosis("M62.89", "Other specified disorders of muscle");
        var note = await CreateNoteAsync(patient.Id, NoteType.Evaluation, noteContent);

        var result = await _signatureService.SignNoteAsync(note.Id, signer.Id, Roles.PT, true, true);

        Assert.True(result.Success);
        Assert.Equal(NoteStatus.Signed, result.Status);
    }

    [Fact]
    public async Task SignNote_WhenPatientHasDiagnoses_ButNoteDiagnosisCodesAreEmpty_ReturnsError()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync();
        var note = await CreateNoteAsync(patient.Id, NoteType.Evaluation, "{}");

        var result = await _signatureService.SignNoteAsync(note.Id, signer.Id, Roles.PT, true, true);

        Assert.False(result.Success);
        Assert.Contains("ICD-10 diagnosis", result.ErrorMessage);
    }

    [Fact]
    public async Task SignNote_LegacyWorkspacePayloadWithDiagnosisCodes_PersistsCanonicalWorkspaceV2Content()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync("[]");
        var note = await CreateNoteAsync(
            patient.Id,
            NoteType.Evaluation,
            """
            {
              "subjective": {
                "functionalLimitations": ["Unable to sit longer than 20 minutes"],
                "currentPainScore": 6
              },
              "assessment": {
                "assessmentNarrative": "Legacy workspace assessment",
                "diagnosisCodes": [
                  {
                    "code": "M62.89",
                    "description": "Other specified disorders of muscle"
                  }
                ],
                "goals": [
                  {
                    "description": "Sit for 45 minutes without pain"
                  }
                ]
              },
              "plan": {
                "selectedCptCodes": [
                  {
                    "code": "97110",
                    "description": "Therapeutic exercise",
                    "units": 2
                  }
                ]
              }
            }
            """);

        var result = await _signatureService.SignNoteAsync(
            note.Id,
            signer.Id,
            Roles.PT,
            consentAccepted: true,
            intentConfirmed: true);

        Assert.True(result.Success);
        Assert.Equal(NoteStatus.Signed, result.Status);

        var updatedNote = await _context.ClinicalNotes.FindAsync(note.Id);
        Assert.NotNull(updatedNote);
        using var content = JsonDocument.Parse(updatedNote!.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, content.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(
            "M62.89",
            content.RootElement
                .GetProperty("assessment")
                .GetProperty("diagnosisCodes")[0]
                .GetProperty("code")
                .GetString());
        Assert.Equal(
            "Sit for 45 minutes without pain",
            content.RootElement
                .GetProperty("assessment")
                .GetProperty("goals")[0]
                .GetProperty("description")
                .GetString());
        Assert.Equal(
            "97110",
            content.RootElement
                .GetProperty("plan")
                .GetProperty("selectedCptCodes")[0]
                .GetProperty("code")
                .GetString());
    }

    [Fact]
    public async Task CreateAddendum_SignedNote_CreatesLinkedDraftAddendumSuccessfully()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = Guid.NewGuid(),
            NoteType = NoteType.Evaluation,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{}",
            LastModifiedUtc = DateTime.UtcNow,
            SignatureHash = "HASH123",
            SignedUtc = DateTime.UtcNow,
            SignedByUserId = signer.Id,
            NoteStatus = NoteStatus.Signed
        };

        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();

        var result = await _signatureService.CreateAddendumAsync(note.Id, "Additional assessment findings", signer.Id);

        Assert.True(result.Success);
        Assert.NotNull(result.AddendumId);

        var addendum = await _context.ClinicalNotes.FindAsync(result.AddendumId);
        Assert.NotNull(addendum);
        Assert.Equal(note.Id, addendum!.ParentNoteId);
        Assert.True(addendum.IsAddendum);
        Assert.Equal(NoteStatus.Draft, addendum.NoteStatus);
        Assert.Equal(note.PatientId, addendum.PatientId);
        Assert.Equal(note.NoteType, addendum.NoteType);
        Assert.Equal(note.DateOfService, addendum.DateOfService);
        Assert.Equal("[]", addendum.CptCodesJson);
        Assert.Equal(signer.Id, addendum.ModifiedByUserId);
        Assert.Equal("\"Additional assessment findings\"", addendum.ContentJson);

        var queued = await _context.SyncQueueItems
            .SingleOrDefaultAsync(q => q.EntityType == "ClinicalNote" && q.EntityId == addendum.Id);
        Assert.NotNull(queued);
        Assert.Equal(SyncOperation.Create, queued!.Operation);
        Assert.Equal(SyncQueueStatus.Pending, queued.Status);

        _mockAuditService.Verify(
            audit => audit.LogAddendumCreatedAsync(
                It.Is<AuditEvent>(evt =>
                    evt.EventType == "ADDENDUM_CREATE" &&
                    evt.EntityType == "ClinicalNote" &&
                    evt.EntityId == note.Id &&
                    evt.UserId == signer.Id),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CreateAddendum_UnsignedNote_ReturnsError()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var note = await CreateNoteAsync(Guid.NewGuid(), NoteType.Evaluation);

        var result = await _signatureService.CreateAddendumAsync(note.Id, "Additional notes", signer.Id);

        Assert.False(result.Success);
        Assert.Equal("Addendums can only be created for signed notes", result.ErrorMessage);
    }

    [Fact]
    public async Task CreateAddendum_WorkspaceWithoutOutcomeEvidence_CanBeSigned()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var note = await CreateNoteAsync(Guid.NewGuid(), NoteType.Evaluation);
        note.NoteStatus = NoteStatus.Signed;
        note.SignatureHash = "original-signature";
        await _context.SaveChangesAsync();
        var payload = new NoteWorkspaceV2Payload();
        payload.Assessment.AssessmentNarrative = "Additional assessment findings";
        var content = JsonSerializer.SerializeToElement(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var service = new AddendumService(_context, _mockAuditService.Object);

        var result = await service.CreateAddendumAsync(note.Id, content, signer.Id);

        Assert.True(result.Success, result.ErrorMessage);
        var addendum = await _context.ClinicalNotes.FindAsync(result.AddendumId);
        var saved = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(addendum!.ContentJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Null(saved.IntakeOutcomes);
        Assert.Equal("Additional assessment findings", saved.Assessment.AssessmentNarrative);
        var signed = await _signatureService.SignNoteAsync(addendum.Id, signer.Id, Roles.PT, true, true);
        Assert.True(signed.Success, signed.ErrorMessage);
        Assert.Equal("original-signature", note.SignatureHash);
    }

    [Fact]
    public async Task CreateAddendum_PreservesOriginalSignature()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = Guid.NewGuid(),
            NoteType = NoteType.Evaluation,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{}",
            LastModifiedUtc = DateTime.UtcNow,
            SignatureHash = "ORIGINAL_HASH",
            SignedUtc = DateTime.UtcNow,
            SignedByUserId = signer.Id,
            NoteStatus = NoteStatus.Signed
        };

        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();

        var result = await _signatureService.CreateAddendumAsync(note.Id, "Addendum content", signer.Id);

        Assert.True(result.Success);

        var updatedNote = await _context.ClinicalNotes.FindAsync(note.Id);
        Assert.Equal("ORIGINAL_HASH", updatedNote!.SignatureHash);
    }

    [Fact]
    public async Task CreateAddendum_AddendumOfAddendum_ReturnsError()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var addendum = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = Guid.NewGuid(),
            ParentNoteId = Guid.NewGuid(),
            IsAddendum = true,
            NoteType = NoteType.Evaluation,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{}",
            LastModifiedUtc = DateTime.UtcNow,
            SignatureHash = "SIGNED_ADDENDUM_HASH",
            SignedUtc = DateTime.UtcNow,
            SignedByUserId = signer.Id,
            NoteStatus = NoteStatus.Signed
        };

        _context.ClinicalNotes.Add(addendum);
        await _context.SaveChangesAsync();

        var result = await _signatureService.CreateAddendumAsync(addendum.Id, "Nested", signer.Id);

        Assert.False(result.Success);
        Assert.Equal("Cannot create addendum of addendum", result.ErrorMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignNote_Addendum_SignsIndependentlyWithoutAlteringOriginal(bool reEvaluation)
    {
        var signer = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync();
        var original = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            NoteType = NoteType.Evaluation,
            IsReEvaluation = reEvaluation,
            DateOfService = DateTime.UtcNow.Date,
            ContentJson = "{\"assessment\":\"original\"}",
            LastModifiedUtc = DateTime.UtcNow,
            SignatureHash = "ORIGINAL_HASH",
            SignedUtc = DateTime.UtcNow.AddMinutes(-10),
            SignedByUserId = signer.Id,
            NoteStatus = NoteStatus.Signed
        };

        _context.ClinicalNotes.Add(original);
        await _context.SaveChangesAsync();

        _mockClinicalRulesEngine
            .Setup(engine => engine.RunClinicalValidationAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new RuleEvaluationResult
                {
                    RuleId = "DOC_BLOCK",
                    Category = RuleCategory.DocCompleteness,
                    Severity = ValidationSeverity.Error,
                    Message = "Blocking clinical rule",
                    Blocking = true
                }
            });

        var addendumResult = await _signatureService.CreateAddendumAsync(original.Id, "Addendum text", signer.Id);
        Assert.True(addendumResult.Success);

        var signResult = await _signatureService.SignNoteAsync(addendumResult.AddendumId!.Value, signer.Id, Roles.PT, true, true);

        Assert.True(signResult.Success);
        Assert.NotNull(signResult.SignatureHash);

        var signedAddendum = await _context.ClinicalNotes.FindAsync(addendumResult.AddendumId.Value);
        Assert.NotNull(signedAddendum);
        Assert.True(signedAddendum!.IsAddendum);
        Assert.Equal(reEvaluation, signedAddendum.IsReEvaluation);
        Assert.Equal(NoteStatus.Signed, signedAddendum.NoteStatus);
        Assert.Equal(signResult.SignatureHash, signedAddendum.SignatureHash);

        var unchangedOriginal = await _context.ClinicalNotes.FindAsync(original.Id);
        Assert.NotNull(unchangedOriginal);
        Assert.Equal("ORIGINAL_HASH", unchangedOriginal!.SignatureHash);
    }

    [Fact]
    public async Task VerifySignature_ValidSignature_ReturnsVerified()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync();
        var note = await CreateNoteAsync(patient.Id, NoteType.Evaluation, CreateWorkspaceNoteContentWithDiagnosis());

        await _signatureService.SignNoteAsync(note.Id, signer.Id, Roles.PT, true, true);

        var verification = await _signatureService.VerifySignatureAsync(note.Id);

        Assert.True(verification.Exists);
        Assert.True(verification.IsValid);
        Assert.Equal("Verified", verification.Message);
    }

    [Fact]
    public async Task VerifySignature_ModifiedObjectiveMetric_ReturnsTampered()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync();
        var note = await CreateNoteAsync(patient.Id, NoteType.Evaluation, CreateWorkspaceNoteContentWithDiagnosis());
        var metric = new ObjectiveMetric
        {
            NoteId = note.Id,
            BodyPart = BodyPart.Knee,
            MetricType = MetricType.ROM,
            Value = "110",
            Unit = "degrees",
            Side = "Right",
            LastModifiedUtc = note.LastModifiedUtc
        };

        _context.ObjectiveMetrics.Add(metric);
        note.ObjectiveMetrics.Add(metric);
        await _context.SaveChangesAsync();

        await _signatureService.SignNoteAsync(note.Id, signer.Id, Roles.PT, true, true);

        metric.Value = "115";
        await _context.SaveChangesAsync();

        var verification = await _signatureService.VerifySignatureAsync(note.Id);

        Assert.True(verification.Exists);
        Assert.False(verification.IsValid);
        Assert.Equal("Document has been altered", verification.Message);
    }

    [Theory]
    [InlineData(nameof(ObjectiveMetric.Name))]
    [InlineData(nameof(ObjectiveMetric.MovementId))]
    [InlineData(nameof(ObjectiveMetric.MotionMode))]
    [InlineData(nameof(ObjectiveMetric.PreviousValue))]
    [InlineData(nameof(ObjectiveMetric.NormValue))]
    [InlineData(nameof(ObjectiveMetric.ReferenceDocumentPath))]
    [InlineData(nameof(ObjectiveMetric.ReferenceVersion))]
    public async Task VerifySignature_DetectsChangeToEachTypedClinicalField(string field)
    {
        var signer = await CreateUserAsync(Roles.PT);
        var patient = await CreatePatientAsync();
        var note = await CreateNoteAsync(patient.Id, NoteType.Evaluation, CreateWorkspaceNoteContentWithDiagnosis());
        var metric = new ObjectiveMetric
        {
            NoteId = note.Id,
            BodyPart = BodyPart.Knee,
            MetricType = MetricType.ROM,
            Value = "110",
            Side = "Right",
            Unit = "degrees",
            Name = "Flexion",
            MovementId = "knee:flexion",
            MotionMode = RomMotionMode.Active,
            PreviousValue = "105",
            NormValue = "recorded reference",
            ReferenceDocumentPath = "catalog.md",
            ReferenceVersion = "v1"
        };
        _context.ObjectiveMetrics.Add(metric);
        await _context.SaveChangesAsync();
        Assert.True((await _signatureService.SignNoteAsync(note.Id, signer.Id, Roles.PT, true, true)).Success);
        var signedJson = note.ContentJson;
        _context.ChangeTracker.Clear();
        Assert.True((await _signatureService.VerifySignatureAsync(note.Id)).IsValid);

        var stored = await _context.ObjectiveMetrics.SingleAsync(m => m.Id == metric.Id);
        typeof(ObjectiveMetric).GetProperty(field)!.SetValue(stored, null);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        Assert.False((await _signatureService.VerifySignatureAsync(note.Id)).IsValid);
        Assert.Equal(signedJson, (await _context.ClinicalNotes.SingleAsync(n => n.Id == note.Id)).ContentJson);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifySignature_ReportsUnverifiableHistoricalMeasurementMetadata(bool useSignatureTable)
    {
        // Original six-field digest of the signed document with two Knee observations.
        const string digest = "3C33C3497AE2E5530465511CFF56FD2E3A7346AEB1F02E5A1F6B5F80DCFC74F2";
        var note = await CreateNoteAsync(Guid.Parse("00000000-0000-0000-0000-000000000111"), NoteType.Daily,
            """{"schemaVersion":2,"objective":{"metrics":[{"bodyPart":0,"metricType":0,"value":"44","name":"Flexion","previousValue":"40"},{"bodyPart":0,"metricType":0,"value":"44","name":"Extension"}]}}""",
            """[{"code":"97110","units":2}]""", new DateTime(2026, 4, 3, 9, 0, 0, DateTimeKind.Utc));
        note.TherapistNpi = "1234567890";
        note.TotalTreatmentMinutes = 38;
        note.NoteStatus = NoteStatus.Signed;
        _context.ObjectiveMetrics.AddRange(
            new ObjectiveMetric { NoteId = note.Id, BodyPart = BodyPart.Knee, MetricType = MetricType.ROM, Value = "44" },
            new ObjectiveMetric { NoteId = note.Id, BodyPart = BodyPart.Knee, MetricType = MetricType.ROM, Value = "44" });
        if (useSignatureTable) _context.Signatures.Add(new Signature { NoteId = note.Id, SignatureHash = digest });
        else note.SignatureHash = digest;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var verification = await _signatureService.VerifySignatureAsync(note.Id);
        Assert.True(verification.Exists);
        Assert.False(verification.IsValid);
        Assert.Contains("metadata cannot be verified", verification.Message);
    }

    [Fact]
    public async Task VerifySignature_NoSignature_ReturnsInvalid()
    {
        var patient = await CreatePatientAsync();
        var note = await CreateNoteAsync(patient.Id, NoteType.Daily);

        var verification = await _signatureService.VerifySignatureAsync(note.Id);

        Assert.True(verification.Exists);
        Assert.False(verification.IsValid);
        Assert.Equal("No signature found", verification.Message);
    }

    [Fact]
    public async Task SignNote_BlockingClinicalViolations_ReturnsFailureWithViolations()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var noteId = Guid.NewGuid();
        var blockingViolation = new RuleEvaluationResult
        {
            RuleId = "DOC_GOALS",
            Category = RuleCategory.DocCompleteness,
            Severity = ValidationSeverity.Error,
            Message = "Treatment goals are required.",
            Blocking = true
        };

        _mockClinicalRulesEngine
            .Setup(engine => engine.RunClinicalValidationAsync(noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { blockingViolation });

        var note = new ClinicalNote
        {
            Id = noteId,
            PatientId = Guid.NewGuid(),
            NoteType = NoteType.Evaluation,
            ContentJson = "{}",
            DateOfService = DateTime.UtcNow,
            LastModifiedUtc = DateTime.UtcNow
        };

        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();

        var result = await _signatureService.SignNoteAsync(noteId, signer.Id, Roles.PT, true, true);

        Assert.False(result.Success);
        Assert.NotNull(result.ValidationFailures);
        Assert.Single(result.ValidationFailures!);
        Assert.Equal("DOC_GOALS", result.ValidationFailures[0].RuleId);
        Assert.True(result.ValidationFailures[0].Blocking);

        var noteInDb = await _context.ClinicalNotes.FindAsync(noteId);
        Assert.Null(noteInDb!.SignatureHash);
        Assert.Empty(_context.Signatures);
    }

    [Fact]
    public async Task SignNote_NonBlockingWarningsOnly_SigningSucceeds()
    {
        var signer = await CreateUserAsync(Roles.PT);
        var noteId = Guid.NewGuid();
        var warning = new RuleEvaluationResult
        {
            RuleId = "DOC_GOALS",
            Category = RuleCategory.DocCompleteness,
            Severity = ValidationSeverity.Warning,
            Message = "No goals found.",
            Blocking = false
        };

        _mockClinicalRulesEngine
            .Setup(engine => engine.RunClinicalValidationAsync(noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { warning });

        var patient = await CreatePatientAsync();
        var note = new ClinicalNote
        {
            Id = noteId,
            PatientId = patient.Id,
            NoteType = NoteType.Daily,
            ContentJson = CreateWorkspaceNoteContentWithDiagnosis(noteType: NoteType.Daily),
            DateOfService = DateTime.UtcNow,
            LastModifiedUtc = DateTime.UtcNow
        };

        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();

        var result = await _signatureService.SignNoteAsync(noteId, signer.Id, Roles.PT, true, true);

        Assert.True(result.Success);
        Assert.NotNull(result.SignatureHash);
        Assert.Null(result.ValidationFailures);
        Assert.Single(_context.Signatures);
    }

    public void Dispose()
    {
        _context.Database.EnsureDeleted();
        _context.Dispose();
    }

    private async Task<User> CreateUserAsync(string role)
    {
        var user = new User
        {
            Id = Guid.NewGuid(),
            Username = $"{role.ToLowerInvariant()}-{Guid.NewGuid():N}",
            PinHash = "hash",
            FirstName = role,
            LastName = "Signer",
            Role = role,
            CreatedAt = DateTime.UtcNow,
            IsActive = true
        };

        _context.Users.Add(user);
        await _context.SaveChangesAsync();
        return user;
    }

    private async Task<Patient> CreatePatientAsync(string? diagnosisCodesJson = "[{\"code\":\"M54.5\",\"description\":\"Low back pain\"}]")
    {
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Jane",
            LastName = "Doe",
            DateOfBirth = new DateTime(1980, 1, 1),
            DiagnosisCodesJson = diagnosisCodesJson!,
            LastModifiedUtc = DateTime.UtcNow
        };

        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();
        return patient;
    }

    private async Task<ClinicalNote> CreateNoteAsync(
        Guid patientId,
        NoteType noteType,
        string contentJson = "{}",
        string cptCodesJson = "[]",
        DateTime? dateOfService = null,
        DateTime? lastModifiedUtc = null)
    {
        var note = new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = patientId,
            NoteType = noteType,
            DateOfService = dateOfService ?? DateTime.UtcNow,
            ContentJson = contentJson,
            CptCodesJson = cptCodesJson,
            LastModifiedUtc = lastModifiedUtc ?? DateTime.UtcNow,
            NoteStatus = NoteStatus.Draft
        };

        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();
        return note;
    }

    private static string CreateWorkspaceNoteContentWithDiagnosis(
        string code = "M54.5",
        string description = "Low back pain",
        NoteType noteType = NoteType.Evaluation)
    {
        return JsonSerializer.Serialize(new NoteWorkspaceV2Payload
        {
            NoteType = noteType,
            Assessment = new WorkspaceAssessmentV2
            {
                DiagnosisCodes =
                [
                    new DiagnosisCodeV2
                    {
                        Code = code,
                        Description = description
                    }
                ]
            }
        });
    }
}
