using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Moq;
using System.Text.Json;
using System.Text.Json.Nodes;
using PTDoc.Api.Intake;
using PTDoc.Application.Compliance;
using PTDoc.Application.DTOs;
using PTDoc.Application.Identity;
using PTDoc.Application.Intake;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.Services;
using PTDoc.Application.Sync;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Data;
using PTDoc.Infrastructure.Outcomes;
using PTDoc.Infrastructure.ReferenceData;
using PTDoc.Infrastructure.Services;

namespace PTDoc.Tests.Intake;

[Trait("Category", "CoreCi")]
public sealed class IntakeServiceTests : IDisposable
{
    private readonly ApplicationDbContext _context;
    private readonly IntakeService _service;
    private readonly Mock<ITenantContextAccessor> _tenantContext = new();
    private readonly Mock<IIdentityContextAccessor> _identityContext = new();
    private readonly Guid _clinicId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();

    [Fact]
    public async Task WrittenRevocation_StaleDraftCannotOverwriteEvidence_ReloadCanSaveAndSubmit()
    {
        var patient = CreatePatient("Synthetic", "Revocation");
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();
        var stale = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        var intake = await _context.IntakeForms.SingleAsync();
        var packet = new IntakeConsentPacket
        {
            TreatmentConsentAccepted = true,
            HipaaAcknowledged = true,
            PhiReleaseAuthorized = true,
            AuthorizedContacts = [new() { Id = "recipient-1", Name = "Synthetic contact", PhoneNumber = "555-0101", Relationship = "Friend" }],
            PhiAuthorizedContactIds = ["recipient-1"]
        };
        var timestamp = new DateTime(2026, 8, 21, 18, 30, 0, DateTimeKind.Utc);
        Assert.True(IntakeConsentJson.ApplyWrittenRevocation(packet, ["phiReleaseAuthorized"], timestamp).IsValid);
        intake.Consents = IntakeConsentJson.Serialize(packet);
        await _context.SaveChangesAsync();

        Assert.Equal(IntakeConsentJson.StaleRevocationMessage,
            (await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SaveDraftAsync(stale))).Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SubmitAsync(stale));
        var resumed = (await _service.GetDraftByPatientIdAsync(patient.Id))!;
        resumed.RevokePhiRelease = false;
        await _service.SaveDraftAsync(resumed);
        await _service.SubmitAsync(resumed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SaveDraftAsync(resumed));

        var locked = (await _service.GetLatestByPatientIdAsync(patient.Id))!;
        Assert.True(locked.IsLocked);
        var saved = locked.ConsentPacket!;
        Assert.True(saved.WrittenRevocationReceived);
        Assert.Equal(timestamp, saved.LastRevocationAtUtc);
        Assert.Equal("phiReleaseAuthorized", Assert.Single(saved.RevokedConsentKeys));
        Assert.True(saved.PhiReleaseAuthorized);
        Assert.Equal("recipient-1", Assert.Single(saved.PhiAuthorizedContactIds));
        Assert.Equal("recipient-1", Assert.Single(saved.AuthorizedContacts).Id);
        Assert.False(IntakeConsentJson.IsPhiReleaseConsentActive(saved));
        Assert.Null(saved.CreditCardAuthorizationAccepted);
        Assert.Null(saved.DryNeedlingConsentAccepted);
        var stored = await _context.IntakeForms.AsNoTracking().SingleAsync();
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(stored.Consents), JsonNode.Parse(stored.ResponseJson)!["consentPacket"]));
    }

    [Fact]
    public async Task FirstWrittenRevocation_PreservesLegacyResponsePacketThroughReloadAndSave()
    {
        var patient = CreatePatient("Legacy", "Consent");
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();
        await _service.EnsureDraftAsync(patient.Id);
        var intake = await _context.IntakeForms.SingleAsync();
        intake.Consents = "{}";
        intake.ResponseJson = """
            {"consentPacket":{
                "hipaaAcknowledged":true,"treatmentConsentAccepted":true,"phiReleaseAuthorized":true,
                "mediaConsentAccepted":false,"evidenceRef":"legacy-form",
                "authorizedContacts":[{"id":"recipient","name":"Alex","phoneNumber":"555-0101","relationship":"Friend"}],
                "phiAuthorizedContactIds":["recipient"]
            }}
            """;
        await _context.SaveChangesAsync();

        var result = await IntakeEndpoints.RevokeIntakeConsents(intake.Id, new RevokeIntakeConsentRequest
        {
            ConsentKeys = ["phiReleaseAuthorized"],
            WrittenRevocationReceived = true
        }, _context, _identityContext.Object, Mock.Of<IAuditService>(), Mock.Of<ISyncEngine>(), CancellationToken.None);
        var revoked = Assert.IsType<Ok<IntakeResponse>>(result).Value!;
        var resumed = (await _service.GetDraftByPatientIdAsync(patient.Id))!;
        var packet = resumed.ConsentPacket!;
        Assert.True(packet.HipaaAcknowledged);
        Assert.True(packet.TreatmentConsentAccepted);
        Assert.True(packet.PhiReleaseAuthorized);
        Assert.False(IntakeConsentJson.IsPhiReleaseConsentActive(packet));
        Assert.False(packet.MediaConsentAccepted);
        Assert.Null(packet.CreditCardAuthorizationAccepted);
        Assert.Equal("legacy-form", packet.AdditionalData!["evidenceRef"].GetString());
        Assert.Equal("recipient", Assert.Single(packet.AuthorizedContacts).Id);
        Assert.Equal("recipient", Assert.Single(packet.PhiAuthorizedContactIds));
        Assert.True(packet.WrittenRevocationReceived);
        Assert.NotNull(packet.LastRevocationAtUtc);
        Assert.Equal("phiReleaseAuthorized", Assert.Single(packet.RevokedConsentKeys));

        await _service.SaveDraftAsync(resumed);
        var saved = await _context.IntakeForms.AsNoTracking().SingleAsync();
        Assert.Equal(revoked.Consents, saved.Consents);
        var snapshot = JsonSerializer.Deserialize<IntakeResponseDraft>(saved.ResponseJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(revoked.Consents, IntakeConsentJson.Serialize(snapshot.ConsentPacket!));
    }

    [Fact]
    public async Task RevokedFinalAttestation_CanSaveDraftButCannotSubmit()
    {
        var patient = CreatePatient("Synthetic", "Attestation");
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();
        var draft = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        draft.ConsentPacket = new() { TreatmentConsentAccepted = true, HipaaAcknowledged = true, FinalAttestationAccepted = true };
        var timestamp = new DateTime(2026, 8, 21, 18, 30, 0, DateTimeKind.Utc);
        Assert.True(IntakeConsentJson.ApplyWrittenRevocation(draft.ConsentPacket, ["finalAttestationAccepted"], timestamp).IsValid);
        await _service.SaveDraftAsync(draft);

        var resumed = (await _service.GetDraftByPatientIdAsync(patient.Id))!;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SubmitAsync(resumed));
        Assert.Contains("revoked", error.Message, StringComparison.OrdinalIgnoreCase);
        var saved = await _context.IntakeForms.AsNoTracking().SingleAsync();
        Assert.False(saved.IsLocked);
        Assert.Null(saved.SubmittedAt);
        Assert.True(IntakeConsentJson.TryParse(saved.Consents, out var packet, out _));
        Assert.True(packet.FinalAttestationAccepted);
        Assert.Equal(timestamp, packet.LastRevocationAtUtc);
        Assert.True(IntakeConsentJson.IsRevoked(packet, "finalAttestationAccepted"));
    }

    public IntakeServiceTests()
    {
        _tenantContext.Setup(x => x.GetCurrentClinicId()).Returns(_clinicId);
        _identityContext.Setup(x => x.GetCurrentUserId()).Returns(_userId);

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"IntakeService_{Guid.NewGuid()}")
            .Options;

        _context = new ApplicationDbContext(options);
        var intakeReferenceData = new IntakeReferenceDataCatalogService();
        var outcomeRegistry = new OutcomeMeasureRegistry();
        var intakeBodyPartMapper = new IntakeBodyPartMapper(intakeReferenceData);
        var draftCanonicalizer = new IntakeDraftCanonicalizer(outcomeRegistry, intakeBodyPartMapper, intakeReferenceData);
        _service = new IntakeService(
            _context,
            _tenantContext.Object,
            _identityContext.Object,
            intakeReferenceData,
            draftCanonicalizer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProfileAcceptance_RejectsStaleTabSaveAndSubmit(bool secondary)
    {
        var patient = CreatePatient("Two", "Tabs");
        patient.PayerInfoJson = """{"insuranceCompanyName":"Original","secondaryInsuranceCompanyName":"Original secondary"}""";
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();
        var stale = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        var accepting = (await _service.GetLatestByPatientIdAsync(patient.Id))!;
        patient.PayerInfoJson = """{"insuranceCompanyName":"Replacement","secondaryInsuranceCompanyName":"Replacement secondary"}""";
        await _context.SaveChangesAsync();
        accepting.ProfileUpdate = new IntakeProfileUpdate
        {
            Action = secondary ? IntakeProfileAction.UseSecondary : IntakeProfileAction.UsePrimary,
            ExpectedFingerprint = (await IntakeProfilePrefillReader.ReadAsync(_context, patient.Id, _clinicId))!.Fingerprint
        };
        await _service.SaveDraftAsync(accepting);
        var intake = await _context.IntakeForms.SingleAsync();
        var acceptedJson = intake.ResponseJson;
        stale.MedicalHistoryNotes = "Stale tab answer";

        var saveError = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SaveDraftAsync(stale));
        var submitError = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SubmitAsync(stale));

        Assert.Equal(IntakeProfileProvenance.StaleRevisionMessage, saveError.Message);
        Assert.Equal(IntakeProfileProvenance.StaleRevisionMessage, submitError.Message);
        Assert.Equal(acceptedJson, intake.ResponseJson);
        Assert.False(intake.IsLocked);
        var reloaded = (await _service.GetLatestByPatientIdAsync(patient.Id))!;
        Assert.NotNull(reloaded.ProfileSourceRevision);
        reloaded.MedicalHistoryNotes = "Fresh tab answer";
        await _service.SaveDraftAsync(reloaded);
        Assert.Equal("Fresh tab answer", (await _service.GetLatestByPatientIdAsync(patient.Id))!.MedicalHistoryNotes);
    }

    [Theory]
    [InlineData(false, "changed")]
    [InlineData(true, "changed")]
    [InlineData(false, "unknown")]
    [InlineData(true, "unknown")]
    [InlineData(false, "same")]
    [InlineData(true, "same")]
    public async Task ProfileAcceptance_LegacyAuthorizationRequiresSameSource(bool fillBlanks, string source)
    {
        var patient = CreatePatient("Legacy", "Authorization");
        patient.PayerInfoJson = """{"insuranceCompanyName":"Original","memberOrPolicyNumber":"OLD"}""";
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();
        var draft = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        draft.AuthorizationNumber = "OLD-AUTH";
        draft.AuthorizationType = "Visits";
        draft.NumberOfVisitsOrUnitsAuthorized = "12";
        draft.AuthorizationNotes = "Old insurer authorization";
        if (source == "unknown")
        {
            var intake = await _context.IntakeForms.SingleAsync();
            draft.PrefilledPrimaryLegacyPayerFingerprint = null;
            intake.ResponseJson = IntakeDraftPersistence.SerializePersistenceJson(draft);
        }
        if (source == "changed")
            patient.PayerInfoJson = """{"insuranceCompanyName":"Replacement","memberOrPolicyNumber":"NEW"}""";
        await _context.SaveChangesAsync();
        if (fillBlanks)
        {
            draft.InsuranceCompanyName = draft.MemberOrPolicyNumber = draft.GroupNumber = draft.PayerType = null;
        }
        draft.ProfileUpdate = new IntakeProfileUpdate
        {
            Action = fillBlanks ? IntakeProfileAction.FillBlankFields : IntakeProfileAction.UsePrimary,
            ExpectedFingerprint = (await IntakeProfilePrefillReader.ReadAsync(_context, patient.Id, _clinicId))!.Fingerprint
        };

        await _service.SaveDraftAsync(draft);

        var saved = (await _service.GetLatestByPatientIdAsync(patient.Id))!;
        Assert.Null(saved.PrefilledPrimaryPolicyId);
        Assert.Equal(source == "changed" ? "Replacement" : "Original", saved.InsuranceCompanyName);
        Assert.Equal(source == "same" ? "OLD-AUTH" : null, saved.AuthorizationNumber);
        Assert.Equal(source == "same" ? "Visits" : null, saved.AuthorizationType);
        Assert.Equal(source == "same" ? "12" : null, saved.NumberOfVisitsOrUnitsAuthorized);
        Assert.Equal(source == "same" ? "Old insurer authorization" : null, saved.AuthorizationNotes);
        await _service.SubmitAsync(saved);
        var authorizations = await _context.PatientInsuranceAuthorizations.ToListAsync();
        Assert.Equal(saved.ProfileSourceRevision, (await _service.GetLatestByPatientIdAsync(patient.Id))!.ProfileSourceRevision);
        if (source == "same") Assert.Equal("OLD-AUTH", Assert.Single(authorizations).ReferenceNumber);
        else Assert.Empty(authorizations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EncounterDraft_LegacyEvaluationSoap_IssuesOutcomesWithoutChangingNoteContent(bool reevaluation)
    {
        var patient = CreatePatient("Synthetic", "Legacy evaluation");
        const string legacyJson = """{"subjective":"Shoulder pain","objective":"Limited motion","assessment":"Improving","plan":"Continue treatment"}""";
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            ClinicId = _clinicId,
            NoteType = NoteType.Evaluation,
            IsReEvaluation = reevaluation,
            ContentJson = legacyJson
        };
        _context.Patients.Add(patient);
        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();

        var result = await _service.EnsureDraftAsync(patient.Id, new() { EncounterNoteId = note.Id });

        Assert.Equal(IntakeEnsureDraftStatus.Created, result.Status);
        var reloaded = (await _service.GetForNoteAsync(patient.Id, note.Id))!;
        Assert.Equal(note.Id, reloaded.EncounterNoteId);
        Assert.Equal(reevaluation, reloaded.EncounterIsReEvaluation);
        Assert.Equal(IntakeQuestionnaireDefinitions.EvaluationFullV1, reloaded.QuestionnaireDefinitionId);
        Assert.NotNull(reloaded.PatientOutcomes);
        Assert.Empty(reloaded.PatientOutcomes.RecordedRegions);
        Assert.Empty(reloaded.PatientOutcomes.Choices);
        Assert.Empty(reloaded.PatientOutcomes.Responses);
        Assert.Null(reloaded.MedicalHistoryNotes);
        Assert.Equal(legacyJson, (await _context.ClinicalNotes.AsNoTracking().SingleAsync(n => n.Id == note.Id)).ContentJson);
        Assert.Equal(result.Draft!.IntakeId, (await _service.EnsureDraftAsync(patient.Id, new() { EncounterNoteId = note.Id })).Draft!.IntakeId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ProfilePrefill_LegacySourceRejectsNewNormalizedPolicy(bool secondary, bool withoutProvenance)
    {
        var patient = CreatePatient("Legacy", "Source");
        patient.PayerInfoJson = """{"insuranceCompanyName":"Old primary","memberOrPolicyNumber":"OLD-P","secondaryInsuranceCompanyName":"Old secondary","secondaryMemberOrPolicyNumber":"OLD-S"}""";
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();
        var draft = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        var intake = await _context.IntakeForms.SingleAsync();
        if (withoutProvenance)
        {
            intake.ResponseJson = IntakeProfileProvenance.Preserve(null, intake.ResponseJson);
            await _context.SaveChangesAsync();
            var beforeRead = intake.ResponseJson;
            draft = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
            Assert.Null(draft.PrefilledDemographics);
            Assert.Null(draft.ProfilePrefillSourceModifiedUtc);
            Assert.NotNull(draft.ProfilePrefill);
            Assert.Equal(beforeRead, intake.ResponseJson);
        }
        var policy = new PatientInsurancePolicy
        {
            PatientId = patient.Id,
            ClinicId = _clinicId,
            CoveragePriority = secondary ? InsuranceCoveragePriority.Secondary : InsuranceCoveragePriority.Primary,
            CarrierDisplayName = "Clinician policy",
            MemberOrPolicyNumber = "CURRENT"
        };
        _context.PatientInsurancePolicies.Add(policy);
        await _context.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SubmitAsync(draft));
        Assert.Equal("CURRENT", policy.MemberOrPolicyNumber);
        Assert.False(intake.IsLocked);
        draft.ProfileUpdate = new IntakeProfileUpdate
        {
            Action = secondary ? IntakeProfileAction.UseSecondary : IntakeProfileAction.UsePrimary,
            ExpectedFingerprint = (await IntakeProfilePrefillReader.ReadAsync(_context, patient.Id, _clinicId))!.Fingerprint
        };
        await _service.SaveDraftAsync(draft);
        if (withoutProvenance)
        {
            // Both legacy priorities need acceptance when the old draft has no source metadata.
            draft = (await _service.GetLatestByPatientIdAsync(patient.Id))!;
            draft.ProfileUpdate = new IntakeProfileUpdate
            {
                Action = secondary ? IntakeProfileAction.UsePrimary : IntakeProfileAction.UseSecondary,
                ExpectedFingerprint = draft.ProfilePrefill!.Fingerprint
            };
            await _service.SaveDraftAsync(draft);
        }
        await _service.SubmitAsync((await _service.GetLatestByPatientIdAsync(patient.Id))!);
        Assert.True(intake.IsLocked);
        Assert.Equal("CURRENT", policy.MemberOrPolicyNumber);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProfilePrefill_LegacyPayerChangesRequirePerPriorityAcceptance(bool secondary)
    {
        var patient = CreatePatient("Legacy", "Correction");
        patient.PayerInfoJson = """{"insuranceCompanyName":"Original primary","secondaryInsuranceCompanyName":"Original secondary"}""";
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();
        var draft = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        var originalPrimary = draft.PrefilledPrimaryLegacyPayerFingerprint;
        var originalSecondary = draft.PrefilledSecondaryLegacyPayerFingerprint;
        // Standalone submissions update the legacy JSON without creating normalized policies.
        patient.PayerInfoJson = secondary
            ? """{"insuranceCompanyName":"Original primary","secondaryInsuranceCompanyName":"Corrected secondary"}"""
            : """{"insuranceCompanyName":"Corrected primary","secondaryInsuranceCompanyName":"Original secondary"}""";
        await _context.SaveChangesAsync();
        var current = (await IntakeProfilePrefillReader.ReadAsync(_context, patient.Id, _clinicId))!;
        Assert.Equal(secondary ? originalPrimary : originalSecondary,
            secondary ? current.PrimaryLegacyPayerFingerprint : current.SecondaryLegacyPayerFingerprint);
        // Forging the accepted fingerprint on the client must not bypass the stored source.
        draft.PrefilledPrimaryLegacyPayerFingerprint = current.PrimaryLegacyPayerFingerprint;
        draft.PrefilledSecondaryLegacyPayerFingerprint = current.SecondaryLegacyPayerFingerprint;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SubmitAsync(draft));
        Assert.Equal(IntakeDomainProjection.StalePolicySourceMessage, error.Message);
        Assert.False((await _context.IntakeForms.SingleAsync()).IsLocked);
        Assert.Empty(await _context.PatientInsurancePolicies.ToListAsync());
        draft.ProfileUpdate = new IntakeProfileUpdate
        {
            Action = secondary ? IntakeProfileAction.UseSecondary : IntakeProfileAction.UsePrimary,
            ExpectedFingerprint = current.Fingerprint
        };
        await _service.SaveDraftAsync(draft);
        var accepted = (await _service.GetLatestByPatientIdAsync(patient.Id))!;
        Assert.Equal(secondary ? "Corrected secondary" : "Corrected primary",
            secondary ? accepted.SecondaryInsuranceCompanyName : accepted.InsuranceCompanyName);
        await _service.SubmitAsync(accepted);
        Assert.True((await _context.IntakeForms.SingleAsync()).IsLocked);
        var submitted = (await _service.GetLatestByPatientIdAsync(patient.Id))!;
        Assert.Equal(current.PrimaryLegacyPayerFingerprint, submitted.PrefilledPrimaryLegacyPayerFingerprint);
        Assert.Equal(current.SecondaryLegacyPayerFingerprint, submitted.PrefilledSecondaryLegacyPayerFingerprint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProfilePrefill_MissingExactVersionRejectsDelayedCorrectionBelowAggregate(bool secondary)
    {
        var patient = CreatePatient("Legacy", "Timestamp");
        var policy = new PatientInsurancePolicy
        {
            PatientId = patient.Id,
            ClinicId = _clinicId,
            CoveragePriority = secondary ? InsuranceCoveragePriority.Secondary : InsuranceCoveragePriority.Primary,
            CarrierDisplayName = "Original",
            LastModifiedUtc = patient.LastModifiedUtc.AddHours(-1)
        };
        _context.AddRange(patient, policy);
        await _context.SaveChangesAsync();
        var draft = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        if (secondary) draft.PrefilledSecondaryPolicyModifiedUtc = null;
        else draft.PrefilledPrimaryPolicyModifiedUtc = null;
        var intake = await _context.IntakeForms.SingleAsync();
        intake.ResponseJson = IntakeDraftPersistence.SerializePersistenceJson(draft);
        policy.MemberOrPolicyNumber = "DELAYED-CORRECTION";
        policy.LastModifiedUtc = policy.LastModifiedUtc.AddMinutes(30);
        await _context.SaveChangesAsync();
        Assert.True(policy.LastModifiedUtc < draft.ProfilePrefillSourceModifiedUtc);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SubmitAsync(draft));
        Assert.Equal("DELAYED-CORRECTION", policy.MemberOrPolicyNumber);
        Assert.False(intake.IsLocked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProfilePrefill_ServiceSaveAndSubmitPreserveSourceAndNewerDemographics(bool withoutProvenance)
    {
        var patient = CreatePatient("Mary Jane", "Smith");
        patient.Phone = "OLD";
        patient.AddressLine1 = "OLD ADDRESS";
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();
        var draft = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        if (withoutProvenance)
        {
            var legacy = await _context.IntakeForms.SingleAsync();
            legacy.ResponseJson = IntakeProfileProvenance.Preserve(null, legacy.ResponseJson);
        }
        patient.FirstName = "Corrected Compound";
        patient.Phone = "CURRENT";
        patient.AddressLine1 = "CURRENT ADDRESS";
        // Offline corrections need not have a timestamp newer than the prefill.
        patient.LastModifiedUtc = patient.LastModifiedUtc.AddMinutes(-1);
        await _context.SaveChangesAsync();
        draft.PrefilledDemographics = null;
        draft.ProfilePrefillSourceModifiedUtc = null;
        draft.MedicalHistoryNotes = "Keep this answer";
        await _service.SaveDraftAsync(draft);
        Assert.Equal(withoutProvenance, (await _service.GetLatestByPatientIdAsync(patient.Id))!.PrefilledDemographics is null);
        await _service.SubmitAsync(draft);
        Assert.Equal("Corrected Compound", patient.FirstName);
        Assert.Equal("CURRENT", patient.Phone);
        Assert.Equal("CURRENT ADDRESS", patient.AddressLine1);
        var submitted = (await _service.GetLatestByPatientIdAsync(patient.Id))!;
        Assert.Equal("Mary Jane Smith", submitted.FullName);
        Assert.Equal("OLD", submitted.PhoneNumber);
        Assert.Equal("Keep this answer", submitted.MedicalHistoryNotes);
    }

    [Fact]
    public async Task ProfilePrefill_ReconciliationRejectsStaleOfferAndPreservesOtherAnswers()
    {
        var patient = CreatePatient("Saved", "Patient");
        var policy = new PatientInsurancePolicy { PatientId = patient.Id, ClinicId = _clinicId, CarrierDisplayName = "Original" };
        _context.AddRange(patient, policy);
        await _context.SaveChangesAsync();
        var draft = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        draft.MedicalHistoryNotes = "Keep this answer";
        draft.ProfileUpdate = new IntakeProfileUpdate { Action = IntakeProfileAction.UsePrimary, ExpectedFingerprint = draft.ProfilePrefill!.Fingerprint };
        policy.MemberOrPolicyNumber = "CURRENT";
        policy.LastModifiedUtc = policy.LastModifiedUtc.AddMinutes(1);
        await _context.SaveChangesAsync();
        var before = (await _context.IntakeForms.SingleAsync()).ResponseJson;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SaveDraftAsync(draft));
        Assert.Equal(before, (await _context.IntakeForms.SingleAsync()).ResponseJson);
        draft.ProfileUpdate.ExpectedFingerprint = (await IntakeProfilePrefillReader.ReadAsync(_context, patient.Id, _clinicId))!.Fingerprint;
        await _service.SaveDraftAsync(draft);
        var saved = (await _service.GetLatestByPatientIdAsync(patient.Id))!;
        Assert.Equal("CURRENT", saved.MemberOrPolicyNumber);
        Assert.Equal("Keep this answer", saved.MedicalHistoryNotes);
        Assert.Null(saved.ProfileUpdate);
        await _service.SubmitAsync(saved);
        Assert.True((await _context.IntakeForms.SingleAsync()).IsLocked);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("{\"fullName\":\"Legacy patient\"}")]
    public void ProfilePrefill_NoStoredProvenanceRemovesAllIncomingProtectedKeys(string? stored)
    {
        var incoming = new System.Text.Json.Nodes.JsonObject { ["customAnswer"] = "keep" };
        string[] fields =
        [
            "profileSourceRevision", "primaryVisitLimitCleared", "prefilledPrimaryVisitLimitType",
            "prefilledPrimaryPolicyId", "prefilledSecondaryPolicyId",
            "prefilledPrimaryPolicyModifiedUtc", "prefilledSecondaryPolicyModifiedUtc",
            "profilePrefillSourceModifiedUtc", "prefilledDemographics", "omitPrimaryPolicy", "omitSecondaryPolicy"
        ];
        foreach (var field in fields)
        {
            incoming[field] = "forged";
            incoming[field.ToUpperInvariant()] = "also forged";
        }
        var saved = IntakeProfileProvenance.Parse(IntakeProfileProvenance.Preserve(stored, incoming.ToJsonString()));
        Assert.Single(saved);
        Assert.Equal("keep", saved["customAnswer"]!.GetValue<string>());
    }

    [Fact]
    public void ProfilePrefill_NewJsonPreservesUnknownFieldsAndExplicitBlanks()
    {
        var profile = new IntakeProfilePrefill { PhoneNumber = "555-0107", AddressLine1 = "Saved address" };
        var json = profile.ApplyToNewResponseJson("""{"PhoneNumber":"","customExtension":{"value":"preserved"}}""");
        using var parsed = JsonDocument.Parse(json);
        Assert.Equal("", parsed.RootElement.GetProperty("PhoneNumber").GetString());
        Assert.Equal("Saved address", parsed.RootElement.GetProperty("addressLine1").GetString());
        Assert.Equal("preserved", parsed.RootElement.GetProperty("customExtension").GetProperty("value").GetString());
    }

    [Fact]
    public async Task ProfilePrefill_NewDraftCopiesDemographicsAndOrderedPolicies_AndReloadPreservesClearedAnswers()
    {
        var patient = CreatePatient("Synthetic", "Prefill");
        patient.Phone = "555-0107";
        patient.AddressLine1 = "100 Fixture Lane";
        patient.EmergencyContactName = "Fixture Contact";
        patient.EmergencyContactPhone = "555-0108";
        var primary = new PatientInsurancePolicy { PatientId = patient.Id, ClinicId = _clinicId, CarrierDisplayName = "Primary Fixture", MemberOrPolicyNumber = "PRIMARY-7", TotalVisitLimit = 12.5m, VisitLimitType = "units", CoveragePriority = InsuranceCoveragePriority.Primary };
        var secondary = new PatientInsurancePolicy { PatientId = patient.Id, ClinicId = _clinicId, CarrierDisplayName = "Secondary Fixture", MemberOrPolicyNumber = "SECONDARY-7", CoveragePriority = InsuranceCoveragePriority.Secondary };
        _context.Patients.Add(patient);
        _context.PatientInsurancePolicies.AddRange(secondary, primary);
        await _context.SaveChangesAsync();

        var created = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        Assert.Equal(patient.Phone, created.PhoneNumber);
        Assert.Equal(patient.AddressLine1, created.AddressLine1);
        Assert.Equal(primary.MemberOrPolicyNumber, created.MemberOrPolicyNumber);
        Assert.Equal("12.5", created.TotalVisitLimit);
        Assert.Equal("units", created.PrefilledPrimaryVisitLimitType);
        Assert.Equal(secondary.MemberOrPolicyNumber, created.SecondaryMemberOrPolicyNumber);
        Assert.Equal(primary.Id, created.PrefilledPrimaryPolicyId);
        Assert.Equal(secondary.Id, created.PrefilledSecondaryPolicyId);
        created.PhoneNumber = ""; // Intentionally cleared, not an uninitialized field.
        created.AddressLine1 = "Patient correction";
        await _service.SaveDraftAsync(created);
        var storedBefore = (await _context.IntakeForms.SingleAsync()).ResponseJson;
        var reopened = (await _service.GetLatestByPatientIdAsync(patient.Id))!;
        Assert.Equal("", reopened.PhoneNumber);
        Assert.Equal("12.5", reopened.TotalVisitLimit);
        Assert.Equal("units", reopened.PrefilledPrimaryVisitLimitType);
        Assert.Equal("Patient correction", reopened.AddressLine1);
        Assert.Equal(patient.Phone, reopened.ProfilePrefill!.PhoneNumber);
        Assert.Equal(storedBefore, (await _context.IntakeForms.SingleAsync()).ResponseJson);
        reopened.ProfilePrefill.ApplyTo(reopened, confirmedBlankFields: true);
        Assert.Equal(patient.Phone, reopened.PhoneNumber);
        Assert.Equal("Patient correction", reopened.AddressLine1);
    }

    [Fact]
    public async Task ProfilePrefill_RejectsOtherClinic_AndDoesNotOfferLockedAnswers()
    {
        var patient = CreatePatient("Synthetic", "OtherClinic");
        patient.ClinicId = Guid.NewGuid();
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();
        Assert.Equal(IntakeEnsureDraftStatus.PatientNotFound, (await _service.EnsureDraftAsync(patient.Id)).Status);
        Assert.Null(await IntakeProfilePrefillReader.ReadAsync(_context, patient.Id, _clinicId));

        patient.ClinicId = _clinicId;
        await _context.SaveChangesAsync();
        var draft = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        var intake = await _context.IntakeForms.SingleAsync();
        intake.IsLocked = true;
        intake.SubmittedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        Assert.Null((await _service.GetLatestByPatientIdAsync(patient.Id))!.ProfilePrefill);
        var locked = new IntakeResponseDraft { IsLocked = true };
        new IntakeProfilePrefill { PhoneNumber = "555-0101" }.ApplyTo(locked, true);
        Assert.Null(locked.PhoneNumber);
    }

    [Fact]
    public async Task ProfilePrefill_SkipsAmbiguousAndArchivedPolicies_AndDoesNotMixPolicyAnswers()
    {
        var patient = CreatePatient("Synthetic", "Ambiguous");
        patient.PayerInfoJson = """{"insuranceCompanyName":"Stale legacy"}""";
        _context.Patients.Add(patient);
        _context.PatientInsurancePolicies.AddRange(
            new PatientInsurancePolicy { PatientId = patient.Id, ClinicId = _clinicId, CoveragePriority = InsuranceCoveragePriority.Primary, CarrierDisplayName = "One" },
            new PatientInsurancePolicy { PatientId = patient.Id, ClinicId = _clinicId, CoveragePriority = InsuranceCoveragePriority.Primary, CarrierDisplayName = "Two" },
            new PatientInsurancePolicy { PatientId = patient.Id, ClinicId = _clinicId, CoveragePriority = InsuranceCoveragePriority.Secondary, CarrierDisplayName = "Archived", IsArchived = true });
        await _context.SaveChangesAsync();
        var profile = (await IntakeProfilePrefillReader.ReadAsync(_context, patient.Id, _clinicId))!;
        Assert.Null(profile.InsuranceCompanyName);
        Assert.Null(profile.SecondaryInsuranceCompanyName);
        var edited = new IntakeResponseDraft { InsuranceCompanyName = "Patient's other policy", PhoneNumber = "" };
        new IntakeProfilePrefill { InsuranceCompanyName = "Saved carrier", MemberOrPolicyNumber = "DO-NOT-MIX", PhoneNumber = "555-0101" }.ApplyTo(edited);
        Assert.Null(edited.MemberOrPolicyNumber);
        Assert.Equal("", edited.PhoneNumber);
    }

    [Fact]
    public async Task ProfilePrefill_LegacyAliasesRemainReadable_WithoutImportingClinicalHistory()
    {
        var patient = CreatePatient("Synthetic", "Legacy");
        patient.PayerInfoJson = """{"InsuranceCompanyName":"Legacy primary","MemberIdPolicyNumber":"P7","SecondaryInsuranceCompanyName":"Legacy secondary","SecondaryMemberIdPolicyNumber":"S7","MedicalHistoryNotes":"Do not copy"}""";
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();
        var created = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        Assert.Equal("P7", created.MemberOrPolicyNumber);
        Assert.Equal("S7", created.SecondaryMemberOrPolicyNumber);
        Assert.Null(created.MedicalHistoryNotes);
    }

    [Theory]
    [InlineData(" commercial ", "Commercial", InsurancePayerType.Commercial)]
    [InlineData("MEDICARE", "Medicare", InsurancePayerType.Medicare)]
    [InlineData("medicaid", "Medicaid", InsurancePayerType.Medicaid)]
    [InlineData("tricare", "TRICARE", InsurancePayerType.Tricare)]
    [InlineData(" WORKERS_COMP ", "Workers' Compensation", InsurancePayerType.WorkersCompensation)]
    [InlineData("motor_vehicle", "Motor Vehicle", InsurancePayerType.MotorVehicle)]
    [InlineData("liability", "Liability", InsurancePayerType.Liability)]
    [InlineData("self_pay", "Self Pay", InsurancePayerType.SelfPay)]
    public async Task ProfilePrefill_CanonicalAliasesSurviveReadAndSubmission(string canonical, string label, InsurancePayerType expected)
    {
        var patient = CreatePatient("Canonical", "Alias");
        patient.PayerInfoJson = JsonSerializer.Serialize(new
        {
            payerType = canonical,
            providerType = "motor_vehicle",
            insuranceCompanyName = "Canonical Carrier",
            memberOrPolicyNumber = "CANONICAL-001"
        });
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();
        var draft = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        Assert.Equal(label, draft.PayerType);
        // A previously stored intake can submit the alias directly, without passing through the reader again.
        draft.PayerType = canonical;
        await _service.SubmitAsync(draft);
        var policy = await _context.PatientInsurancePolicies.AsNoTracking().SingleAsync();
        Assert.Equal(expected, policy.PayerType);
        Assert.Equal("CANONICAL-001", policy.MemberOrPolicyNumber);
        Assert.Equal(label, (await IntakeProfilePrefillReader.ReadAsync(_context, patient.Id, _clinicId))!.PayerType);
    }

    [Fact]
    public async Task ProfilePrefill_LegacyCanonicalTricareTakesPrecedenceOverAlias()
    {
        var patient = CreatePatient("Legacy", "Tricare");
        patient.PayerInfoJson = """{"payerType":" tricare ","providerType":"medicare","insuranceCompanyName":"Military Plan"}""";
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();
        var draft = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        Assert.Equal("TRICARE", draft.PayerType);
        Assert.Equal("Military Plan", draft.InsuranceCompanyName);
    }

    [Theory]
    [InlineData("commercial", "Commercial")]
    [InlineData("medicare", "Medicare")]
    [InlineData("medicaid", "Medicaid")]
    [InlineData(" TRICARE ", "TRICARE")]
    [InlineData(" WORKERS_COMP ", "Workers' Compensation")]
    [InlineData("motor_vehicle", "Motor Vehicle")]
    [InlineData("liability", "Liability")]
    [InlineData("self_pay", "Self Pay")]
    public async Task ProfilePrefill_LegacyProviderTypeUsesIntakeLabels(string providerType, string expected)
    {
        var patient = CreatePatient("Synthetic", "Legacy");
        patient.PayerInfoJson = JsonSerializer.Serialize(new { ProviderType = providerType, AdjusterName = "Saved adjuster" });
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();

        var draft = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        Assert.Equal(expected, draft.PayerType);
        Assert.Equal("Saved adjuster", draft.AdjusterName);

        patient.PayerInfoJson = """{"payerType":"Medicare","providerType":"workers_comp"}""";
        await _context.SaveChangesAsync();
        var profile = await IntakeProfilePrefillReader.ReadAsync(_context, patient.Id, _clinicId);
        Assert.Equal("Medicare", profile!.PayerType);
    }

    [Theory]
    [InlineData(nameof(IntakeProfilePrefill.PayerType), "Self Pay")]
    [InlineData(nameof(IntakeProfilePrefill.GroupNumber), "GROUP-7")]
    [InlineData(nameof(IntakeProfilePrefill.AdjusterName), "Saved adjuster")]
    [InlineData(nameof(IntakeProfilePrefill.AdjusterPhone), "555-0107")]
    [InlineData(nameof(IntakeProfilePrefill.AdjusterEmail), "adjuster@example.test")]
    [InlineData(nameof(IntakeProfilePrefill.AdjusterFax), "555-0108")]
    [InlineData(nameof(IntakeProfilePrefill.SecondaryGroupNumber), "SECONDARY-GROUP-7")]
    public void ProfilePrefill_OffersEverySupportedPolicyField_WithoutMixingExistingPolicies(string field, string value)
    {
        var profile = new IntakeProfilePrefill();
        typeof(IntakeProfilePrefill).GetProperty(field)!.SetValue(profile, value);
        var draft = new IntakeResponseDraft { FullName = "Already populated" };

        Assert.True(profile.HasValuesForBlankFields(draft));
        profile.ApplyTo(draft, confirmedBlankFields: true);
        Assert.Equal(value, typeof(IntakeResponseDraft).GetProperty(field)!.GetValue(draft));
        Assert.False(profile.HasValuesForBlankFields(draft));

        var answered = new IntakeResponseDraft
        {
            InsuranceCompanyName = "Patient's primary",
            SecondaryInsuranceCompanyName = "Patient's secondary"
        };
        Assert.False(profile.HasValuesForBlankFields(answered));
        profile.ApplyTo(answered, confirmedBlankFields: true);
        Assert.Null(typeof(IntakeResponseDraft).GetProperty(field)!.GetValue(answered));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProfilePrefill_SubmitPreservesCompoundNameAndPolicyIdentity(bool editName)
    {
        var patient = CreatePatient("Mary Jane", "Smith");
        var policy = new PatientInsurancePolicy
        {
            PatientId = patient.Id,
            ClinicId = _clinicId,
            CoveragePriority = InsuranceCoveragePriority.Primary,
            CarrierDisplayName = "Saved carrier",
            MemberOrPolicyNumber = "MEMBER-7",
            LastModifiedUtc = DateTime.UtcNow
        };
        _context.Patients.Add(patient);
        _context.PatientInsurancePolicies.Add(policy);
        await _context.SaveChangesAsync();
        var draft = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        Assert.Equal(policy.LastModifiedUtc, draft.PrefilledPrimaryPolicyModifiedUtc);
        if (editName) draft.FullName = "Janet Jones";

        await _service.SubmitAsync(draft);
        _context.ChangeTracker.Clear();
        var savedPatient = await _context.Patients.SingleAsync();
        Assert.Equal(editName ? "Janet" : "Mary Jane", savedPatient.FirstName);
        Assert.Equal(editName ? "Jones" : "Smith", savedPatient.LastName);
        Assert.Equal(policy.Id, (await _context.PatientInsurancePolicies.SingleAsync()).Id);
        var submitted = (await _service.GetLatestByPatientIdAsync(patient.Id))!;
        Assert.True(submitted.IsLocked);
        Assert.Equal(draft.PrefilledPrimaryPolicyModifiedUtc, submitted.PrefilledPrimaryPolicyModifiedUtc);
    }

    [Fact]
    public async Task Submit_AfterClearingAcceptedLimit_PreservesTheUnitAndClearedSnapshot()
    {
        var patient = CreatePatient("Original", "Patient");
        var policy = new PatientInsurancePolicy
        {
            PatientId = patient.Id,
            ClinicId = _clinicId,
            CoveragePriority = InsuranceCoveragePriority.Primary,
            CarrierDisplayName = "Primary",
            TotalVisitLimit = 12,
            VisitLimitType = "units",
            LastModifiedUtc = patient.LastModifiedUtc
        };
        _context.Patients.Add(patient);
        _context.PatientInsurancePolicies.Add(policy);
        await _context.SaveChangesAsync();

        var draft = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        draft.TotalVisitLimit = null;
        await _service.SaveDraftAsync(draft);
        var reopened = (await _service.GetLatestByPatientIdAsync(patient.Id))!;
        Assert.True(reopened.PrimaryVisitLimitCleared);
        await _service.SubmitAsync(reopened);

        var saved = await _context.PatientInsurancePolicies.AsNoTracking().SingleAsync();
        Assert.Null(saved.TotalVisitLimit);
        Assert.Equal("units", saved.VisitLimitType);
        var savedChart = await _context.Patients.AsNoTracking().SingleAsync();
        using var payer = JsonDocument.Parse(savedChart.PayerInfoJson);
        Assert.Equal("units", payer.RootElement.GetProperty("visitLimitType").GetString());
        var submitted = (await _service.GetLatestByPatientIdAsync(patient.Id))!;
        Assert.True(submitted.IsLocked);
        Assert.True(submitted.PrimaryVisitLimitCleared);
    }

    [Theory]
    [InlineData("-1", "zero or greater")]
    [InlineData("invalid", "valid number")]
    public async Task Submit_InvalidVisitLimitRejectsBeforeTrackingChangesAndAllowsCorrection(string value, string expectedError)
    {
        var patient = CreatePatient("Original", "Patient");
        var policy = new PatientInsurancePolicy
        {
            PatientId = patient.Id,
            ClinicId = _clinicId,
            CoveragePriority = InsuranceCoveragePriority.Primary,
            CarrierDisplayName = "Saved carrier",
            TotalVisitLimit = 12,
            LastModifiedUtc = patient.LastModifiedUtc
        };
        _context.Patients.Add(patient);
        _context.PatientInsurancePolicies.Add(policy);
        await _context.SaveChangesAsync();
        var draft = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        draft.TotalVisitLimit = value;
        draft.FullName = "Edited Name";
        draft.ReferringDoctorName = "New provider";

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SubmitAsync(draft));
        Assert.Contains(expectedError, error.Message);
        var intake = await _context.IntakeForms.SingleAsync();
        Assert.False(intake.IsLocked);
        Assert.Null(intake.SubmittedAt);
        Assert.Equal(12m, policy.TotalVisitLimit);
        Assert.False(_context.ChangeTracker.HasChanges());

        var projectionError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            IntakeDomainProjection.UpsertAsync(_context, patient, draft, _userId, default));
        Assert.Equal(error.Message, projectionError.Message);
        Assert.False(_context.ChangeTracker.HasChanges());

        draft.TotalVisitLimit = "0";
        await _service.SubmitAsync(draft);
        Assert.True(intake.IsLocked);
        Assert.Equal(0m, (await _context.PatientInsurancePolicies.AsNoTracking().SingleAsync()).TotalVisitLimit);
    }

    [Theory]
    [InlineData(false, "replaced")]
    [InlineData(true, "replaced")]
    [InlineData(false, "reordered")]
    [InlineData(true, "reordered")]
    [InlineData(false, "changed")]
    [InlineData(true, "changed")]
    [InlineData(false, "changed-below-profile-timestamp")]
    [InlineData(true, "changed-below-profile-timestamp")]
    [InlineData(false, "archived")]
    [InlineData(true, "archived")]
    [InlineData(false, "inactive")]
    [InlineData(true, "inactive")]
    [InlineData(false, "ambiguous")]
    [InlineData(true, "ambiguous")]
    [InlineData(false, "other-patient")]
    [InlineData(true, "other-clinic")]
    [InlineData(false, "legacy-changed")]
    [InlineData(true, "missing-timestamp")]
    public async Task ProfilePrefill_RejectsStalePolicyBeforeMutatingSubmission(bool secondary, string change)
    {
        var patient = CreatePatient("Mary Jane", "Smith");
        var priority = secondary ? InsuranceCoveragePriority.Secondary : InsuranceCoveragePriority.Primary;
        var policy = new PatientInsurancePolicy
        {
            PatientId = patient.Id,
            ClinicId = _clinicId,
            CoveragePriority = priority,
            CarrierDisplayName = "Original",
            MemberOrPolicyNumber = "ORIGINAL",
            LastModifiedUtc = patient.LastModifiedUtc
        };
        var authorization = new PatientInsuranceAuthorization
        {
            PatientId = patient.Id,
            ClinicId = _clinicId,
            PatientInsurancePolicyId = policy.Id,
            ReferenceNumber = "KEEP-AUTH"
        };
        if (change == "changed-below-profile-timestamp") policy.LastModifiedUtc = patient.LastModifiedUtc.AddHours(-1);
        _context.Patients.Add(patient);
        _context.PatientInsurancePolicies.Add(policy);
        _context.PatientInsuranceAuthorizations.Add(authorization);
        await _context.SaveChangesAsync();
        var draft = (await _service.EnsureDraftAsync(patient.Id)).Draft!;
        var intake = await _context.IntakeForms.SingleAsync();
        var originalJson = intake.ResponseJson;
        var originalPatientVersion = patient.LastModifiedUtc;
        draft.FullName = "Must Not Change";
        draft.ReferringDoctorName = "Must Not Create Provider";
        switch (change)
        {
            case "replaced":
            case "ambiguous":
                policy.IsArchived = change == "replaced";
                _context.PatientInsurancePolicies.Add(new PatientInsurancePolicy
                {
                    PatientId = patient.Id,
                    ClinicId = _clinicId,
                    CoveragePriority = priority,
                    CarrierDisplayName = "Replacement",
                    MemberOrPolicyNumber = "REPLACEMENT"
                });
                break;
            case "reordered":
                policy.CoveragePriority = secondary ? InsuranceCoveragePriority.Primary : InsuranceCoveragePriority.Secondary;
                break;
            case "changed":
            case "legacy-changed":
                policy.MemberOrPolicyNumber = "CLINICIAN-CORRECTION";
                policy.LastModifiedUtc = patient.LastModifiedUtc.AddMinutes(1);
                if (change == "legacy-changed") draft.PrefilledPrimaryPolicyModifiedUtc = null;
                break;
            case "archived": policy.IsArchived = true; break;
            case "inactive": policy.Status = InsurancePolicyStatus.Inactive; break;
            case "changed-below-profile-timestamp": policy.LastModifiedUtc = policy.LastModifiedUtc.AddMinutes(1); break;
            case "other-patient": policy.PatientId = Guid.NewGuid(); break;
            case "other-clinic": policy.ClinicId = Guid.NewGuid(); break;
            case "missing-timestamp":
                draft.PrefilledSecondaryPolicyModifiedUtc = null;
                draft.ProfilePrefillSourceModifiedUtc = null;
                break;
        }
        if (change is "legacy-changed" or "missing-timestamp")
        {
            // Model a previously stored legacy draft; client metadata can no longer replace it.
            var legacy = JsonSerializer.Deserialize<IntakeResponseDraft>(originalJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            legacy.PrefilledPrimaryPolicyModifiedUtc = draft.PrefilledPrimaryPolicyModifiedUtc;
            legacy.PrefilledSecondaryPolicyModifiedUtc = draft.PrefilledSecondaryPolicyModifiedUtc;
            legacy.ProfilePrefillSourceModifiedUtc = draft.ProfilePrefillSourceModifiedUtc;
            intake.ResponseJson = originalJson = IntakeDraftPersistence.SerializePersistenceJson(legacy);
        }
        await _context.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SubmitAsync(draft));
        Assert.Equal(IntakeDomainProjection.StalePolicySourceMessage, error.Message);
        Assert.False(intake.IsLocked);
        Assert.Null(intake.SubmittedAt);
        Assert.Equal(originalJson, intake.ResponseJson);
        Assert.Equal("Mary Jane", patient.FirstName);
        Assert.Equal(originalPatientVersion, patient.LastModifiedUtc);
        Assert.False(_context.ChangeTracker.HasChanges());
        Assert.Equal("KEEP-AUTH", authorization.ReferenceNumber);
        Assert.Equal(policy.Id, authorization.PatientInsurancePolicyId);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            IntakeDomainProjection.UpsertAsync(_context, patient, draft, _userId, default));
        Assert.False(_context.ChangeTracker.HasChanges());
    }

    [Fact]
    public void ProfilePrefill_FillingDemographicsDoesNotRefreshAcceptedPolicyVersions()
    {
        var original = DateTime.UtcNow.AddHours(-1);
        var draft = new IntakeResponseDraft
        {
            InsuranceCompanyName = "Old primary",
            SecondaryInsuranceCompanyName = "Old secondary",
            PrefilledPrimaryPolicyModifiedUtc = original,
            PrefilledSecondaryPolicyModifiedUtc = original,
            ProfilePrefillSourceModifiedUtc = original
        };
        var profile = new IntakeProfilePrefill
        {
            PhoneNumber = "555-0107",
            SourceModifiedUtc = DateTime.UtcNow,
            PrimaryPolicyModifiedUtc = DateTime.UtcNow,
            SecondaryPolicyModifiedUtc = DateTime.UtcNow
        };

        profile.ApplyTo(draft, confirmedBlankFields: true);
        Assert.Equal("555-0107", draft.PhoneNumber);
        Assert.Equal(original, draft.PrefilledPrimaryPolicyModifiedUtc);
        Assert.Equal(original, draft.PrefilledSecondaryPolicyModifiedUtc);
        Assert.Equal(original, draft.ProfilePrefillSourceModifiedUtc);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(FunctionalLimitationDisplayText.DifficultyV1)]
    public async Task OtherDetailsAndMultipleSelectionsSurviveSaveSubmitAndDatabaseReload(string? wordingVersion)
    {
        var patient = CreatePatient("Synthetic", "OtherDetails");
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();
        var catalog = new IntakeReferenceDataCatalogService();
        var medicationIds = catalog.GetMedications().Take(2).Select(x => x.Id).ToList();
        var historyIds = catalog.GetComorbidities().Take(2).Select(x => x.Id).ToList();
        await _service.EnsureDraftAsync(patient.Id, new IntakeResponseDraft
        {
            PatientId = patient.Id,
            MedicalHistoryNotes = "Existing surgery evidence",
            StructuredData = new IntakeStructuredDataDto
            {
                MedicationIds = medicationIds,
                ComorbidityIds = historyIds,
                OtherMedications = "Unlisted medication",
                OtherMedicalHistory = "Unlisted history",
                FunctionalLimitations = [new() { Id = "stable-chair-id", BodyPart = "Knee", Category = "Mobility & Transfers", Activity = "Unable to rise from chair without pushing off with hands", WordingVersion = wordingVersion }]
            }
        });
        _context.ChangeTracker.Clear();
        var loaded = await _service.GetLatestByPatientIdAsync(patient.Id);
        Assert.NotNull(loaded);
        loaded.StructuredData!.OtherMedications = "Saved unlisted medication";
        await _service.SaveDraftAsync(loaded);
        _context.ChangeTracker.Clear();
        loaded = (await _service.GetLatestByPatientIdAsync(patient.Id))!;
        await _service.SubmitAsync(loaded);
        _context.ChangeTracker.Clear();
        loaded = (await _service.GetLatestByPatientIdAsync(patient.Id))!;
        Assert.True(loaded.IsLocked);
        Assert.True(loaded.IsSubmitted);
        Assert.Equal(medicationIds.OrderBy(x => x), loaded.StructuredData!.MedicationIds.OrderBy(x => x));
        Assert.Equal(historyIds.OrderBy(x => x), loaded.StructuredData.ComorbidityIds.OrderBy(x => x));
        Assert.Equal("Saved unlisted medication", loaded.StructuredData.OtherMedications);
        Assert.Equal("Unlisted history", loaded.StructuredData.OtherMedicalHistory);
        Assert.Equal("Existing surgery evidence", loaded.MedicalHistoryNotes);
        var selection = Assert.Single(loaded.StructuredData.FunctionalLimitations);
        Assert.Equal("stable-chair-id", selection.Id);
        Assert.Equal("Unable to rise from chair without pushing off with hands", selection.Activity);
        Assert.Equal(wordingVersion, selection.WordingVersion);
    }

    [Fact]
    public async Task EnsureDraftAsync_ReturnsExistingUnlockedDraft_WhenPresent()
    {
        var patient = CreatePatient("Avery", "Existing");
        var intake = new IntakeForm
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ResponseJson = """{"fullName":"Avery Existing"}""",
            PainMapData = "{}",
            Consents = "{}",
            TemplateVersion = "1.0",
            IsLocked = false,
            AccessToken = "token",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = _userId,
            ClinicId = _clinicId
        };

        _context.Patients.Add(patient);
        _context.IntakeForms.Add(intake);
        await _context.SaveChangesAsync();

        var result = await _service.EnsureDraftAsync(patient.Id);

        Assert.Equal(IntakeEnsureDraftStatus.Existing, result.Status);
        Assert.NotNull(result.Draft);
        Assert.Equal(intake.Id, result.Draft!.IntakeId);
        Assert.Equal(patient.Id, result.Draft.PatientId);
    }

    [Fact]
    public async Task EnsureDraftAsync_CreatesDraft_WhenPatientIsEligible()
    {
        var patient = CreatePatient("Casey", "Create");
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();

        var result = await _service.EnsureDraftAsync(patient.Id, new IntakeResponseDraft
        {
            PatientId = patient.Id,
            FullName = "Casey Create",
            HipaaAcknowledged = true
        });

        Assert.Equal(IntakeEnsureDraftStatus.Created, result.Status);
        Assert.NotNull(result.Draft);
        Assert.True(result.Draft!.IntakeId.HasValue);

        var storedDraft = await _context.IntakeForms.SingleAsync(form => form.PatientId == patient.Id);
        Assert.Equal(result.Draft.IntakeId, storedDraft.Id);
        Assert.False(storedDraft.IsLocked);
    }

    [Fact]
    public async Task EnsureDraftAsync_CreatesDraft_WhenSeedIsEmpty()
    {
        var patient = CreatePatient("Emery", "EmptySeed");
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();

        var result = await _service.EnsureDraftAsync(patient.Id, new IntakeResponseDraft
        {
            PatientId = patient.Id
        });

        Assert.Equal(IntakeEnsureDraftStatus.Created, result.Status);
        Assert.NotNull(result.Draft);

        var storedDraft = await _context.IntakeForms.SingleAsync(form => form.PatientId == patient.Id);
        Assert.False(storedDraft.IsLocked);
        Assert.False(string.IsNullOrWhiteSpace(storedDraft.Consents));
    }

    [Fact]
    public async Task EnsureDraftAsync_PersistsStructuredDataJson_WhenStructuredDataExists()
    {
        var patient = CreatePatient("Jordan", "Structured");
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();

        var structuredData = new IntakeStructuredDataDto
        {
            BodyPartSelections =
            [
                new IntakeBodyPartSelectionDto
                {
                    BodyPartId = "knee",
                    Lateralities = ["left"]
                }
            ],
            ComorbidityIds = ["hypertension"]
        };

        await _service.EnsureDraftAsync(patient.Id, new IntakeResponseDraft
        {
            PatientId = patient.Id,
            FullName = "Jordan Structured",
            StructuredData = structuredData
        });

        var storedDraft = await _context.IntakeForms.SingleAsync(form => form.PatientId == patient.Id);

        Assert.False(string.IsNullOrWhiteSpace(storedDraft.StructuredDataJson));
        Assert.Contains("bodyPartSelections", storedDraft.StructuredDataJson, StringComparison.Ordinal);
        Assert.Contains("selectedBodyPartIds", storedDraft.PainMapData, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnsureDraftAsync_ClearsLegacySupplementalSelectionsFromPersistedResponseJson_WhenStructuredIdsExist()
    {
        var patient = CreatePatient("Morgan", "Canonical");
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();

        await _service.EnsureDraftAsync(patient.Id, new IntakeResponseDraft
        {
            PatientId = patient.Id,
            FullName = "Morgan Canonical",
            StructuredData = new IntakeStructuredDataDto
            {
                ComorbidityIds = ["hypertension"],
                AssistiveDeviceIds = ["cane"],
                LivingSituationIds = ["lives-alone"],
                HouseLayoutOptionIds = ["single-story-main-floor-bed-bath"]
            },
            SelectedComorbidities = ["Hypertension (High Blood Pressure)"],
            SelectedAssistiveDevices = ["Cane"],
            SelectedLivingSituations = ["Lives alone"],
            SelectedHouseLayoutOptions = ["Single-Story Home: Bedroom and bathroom on main floor"]
        });

        var storedDraft = await _context.IntakeForms.SingleAsync(form => form.PatientId == patient.Id);

        using var responseJson = JsonDocument.Parse(storedDraft.ResponseJson);
        Assert.Equal(0, responseJson.RootElement.GetProperty("selectedComorbidities").GetArrayLength());
        Assert.Equal(0, responseJson.RootElement.GetProperty("selectedAssistiveDevices").GetArrayLength());
        Assert.Equal(0, responseJson.RootElement.GetProperty("selectedLivingSituations").GetArrayLength());
        Assert.Equal(0, responseJson.RootElement.GetProperty("selectedHouseLayoutOptions").GetArrayLength());
    }

    [Fact]
    public async Task EnsureDraftAsync_PersistsCanonicalConsentPacketInResponseJson_WhenLegacyConsentFlagsSeedDraft()
    {
        var patient = CreatePatient("Quinn", "Consent");
        _context.Patients.Add(patient);
        await _context.SaveChangesAsync();

        await _service.EnsureDraftAsync(patient.Id, new IntakeResponseDraft
        {
            PatientId = patient.Id,
            FullName = "Quinn Consent",
            PhoneNumber = "555-0123",
            EmailAddress = "quinn@example.com",
            HipaaAcknowledged = true,
            ConsentToTreatAcknowledged = true,
            AllowPhoneCalls = true,
            AllowEmailMessages = true
        });

        var storedDraft = await _context.IntakeForms.SingleAsync(form => form.PatientId == patient.Id);

        using var responseJson = JsonDocument.Parse(storedDraft.ResponseJson);
        var consentPacket = responseJson.RootElement.GetProperty("consentPacket");
        Assert.True(consentPacket.GetProperty("hipaaAcknowledged").GetBoolean());
        Assert.True(consentPacket.GetProperty("treatmentConsentAccepted").GetBoolean());
        Assert.Equal("555-0123", consentPacket.GetProperty("communicationPhoneNumber").GetString());
        Assert.Equal("quinn@example.com", consentPacket.GetProperty("communicationEmail").GetString());
        Assert.False(responseJson.RootElement.TryGetProperty("hipaaAcknowledged", out _));
        Assert.False(responseJson.RootElement.TryGetProperty("consentToTreatAcknowledged", out _));

        using var consentsJson = JsonDocument.Parse(storedDraft.Consents);
        Assert.True(consentsJson.RootElement.GetProperty("hipaaAcknowledged").GetBoolean());
        Assert.True(consentsJson.RootElement.GetProperty("treatmentConsentAccepted").GetBoolean());
    }

    [Fact]
    public async Task GetDraftByPatientIdAsync_RehydratesStructuredDataFromCanonicalJson()
    {
        var patient = CreatePatient("Taylor", "Rehydrate");
        var structuredDataJson = IntakeStructuredDataJson.Serialize(new IntakeStructuredDataDto
        {
            BodyPartSelections =
            [
                new IntakeBodyPartSelectionDto
                {
                    BodyPartId = "shoulder",
                    Lateralities = ["right"]
                }
            ],
            MedicationIds = ["ibuprofen-advil-motrin"]
        });

        _context.Patients.Add(patient);
        _context.IntakeForms.Add(new IntakeForm
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ResponseJson = """{"fullName":"Taylor Rehydrate"}""",
            StructuredDataJson = structuredDataJson,
            PainMapData = "{}",
            Consents = "{}",
            TemplateVersion = "1.0",
            IsLocked = false,
            AccessToken = "token",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = _userId,
            ClinicId = _clinicId
        });
        await _context.SaveChangesAsync();

        var draft = await _service.GetDraftByPatientIdAsync(patient.Id);

        Assert.NotNull(draft);
        Assert.NotNull(draft!.StructuredData);
        Assert.Equal("shoulder", draft.StructuredData!.BodyPartSelections[0].BodyPartId);
        Assert.Equal(["right"], draft.StructuredData.BodyPartSelections[0].Lateralities);
        Assert.Equal(["ibuprofen-advil-motrin"], draft.StructuredData.MedicationIds);
    }

    [Fact]
    public async Task GetDraftByPatientIdAsync_ClearsLegacySupplementalSelections_WhenStructuredDataExists()
    {
        var patient = CreatePatient("Skyler", "Normalize");
        var structuredDataJson = IntakeStructuredDataJson.Serialize(new IntakeStructuredDataDto
        {
            ComorbidityIds = ["hypertension"],
            AssistiveDeviceIds = ["cane"]
        });

        _context.Patients.Add(patient);
        _context.IntakeForms.Add(new IntakeForm
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ResponseJson = """
                           {"selectedComorbidities":["Hypertension (High Blood Pressure)"],"selectedAssistiveDevices":["Cane"]}
                           """,
            StructuredDataJson = structuredDataJson,
            PainMapData = "{}",
            Consents = "{}",
            TemplateVersion = "1.0",
            IsLocked = false,
            AccessToken = "token",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = _userId,
            ClinicId = _clinicId
        });
        await _context.SaveChangesAsync();

        var draft = await _service.GetDraftByPatientIdAsync(patient.Id);

        Assert.NotNull(draft);
        Assert.Empty(draft!.SelectedComorbidities);
        Assert.Empty(draft.SelectedAssistiveDevices);
        Assert.Equal(["hypertension"], draft.StructuredData!.ComorbidityIds);
        Assert.Equal(["cane"], draft.StructuredData.AssistiveDeviceIds);
    }

    [Fact]
    public async Task GetDraftByPatientIdAsync_RebuildsCanonicalOutcomeRecommendationsFromStructuredBodyParts()
    {
        var patient = CreatePatient("Riley", "Recommendations");
        var structuredData = new IntakeStructuredDataDto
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
        };

        _context.Patients.Add(patient);
        _context.IntakeForms.Add(new IntakeForm
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ResponseJson = """
                           {"recommendedOutcomeMeasures":["LEFS","KOOS"]}
                           """,
            StructuredDataJson = IntakeStructuredDataJson.Serialize(structuredData),
            PainMapData = "{}",
            Consents = "{}",
            TemplateVersion = "1.0",
            IsLocked = false,
            AccessToken = "token",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = _userId,
            ClinicId = _clinicId
        });
        await _context.SaveChangesAsync();

        var draft = await _service.GetDraftByPatientIdAsync(patient.Id);

        Assert.NotNull(draft);
        Assert.Equal(["LEFS", "NPRS", "PSFS"], draft!.RecommendedOutcomeMeasures.OrderBy(value => value).ToArray());
    }

    [Fact]
    public async Task GetDraftByPatientIdAsync_HydratesLegacyConsentFlagsFromCanonicalConsentPacket()
    {
        var patient = CreatePatient("Dakota", "ConsentHydrate");

        _context.Patients.Add(patient);
        _context.IntakeForms.Add(new IntakeForm
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ResponseJson = """
                           {"consentPacket":{"hipaaAcknowledged":true,"treatmentConsentAccepted":true,"communicationCallConsent":true,"communicationPhoneNumber":"555-0142","communicationEmailConsent":true,"communicationEmail":"dakota@example.com"}}
                           """,
            PainMapData = "{}",
            Consents = "{}",
            TemplateVersion = "1.0",
            IsLocked = false,
            AccessToken = "token",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = _userId,
            ClinicId = _clinicId
        });
        await _context.SaveChangesAsync();

        var draft = await _service.GetDraftByPatientIdAsync(patient.Id);

        Assert.NotNull(draft);
        Assert.True(draft!.HipaaAcknowledged);
        Assert.True(draft.ConsentToTreatAcknowledged);
        Assert.True(draft.AllowPhoneCalls);
        Assert.True(draft.AllowEmailMessages);
        Assert.NotNull(draft.ConsentPacket);
        Assert.Equal("555-0142", draft.ConsentPacket!.CommunicationPhoneNumber);
        Assert.Equal("dakota@example.com", draft.ConsentPacket.CommunicationEmail);
    }

    [Fact]
    public async Task GetDraftByPatientIdAsync_ReturnsNull_WhenOnlyLockedIntakeExists()
    {
        var patient = CreatePatient("Locke", "DraftOnly");
        _context.Patients.Add(patient);
        _context.IntakeForms.Add(new IntakeForm
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ResponseJson = """{"fullName":"Locke DraftOnly"}""",
            PainMapData = "{}",
            Consents = "{}",
            TemplateVersion = "1.0",
            IsLocked = true,
            SubmittedAt = new DateTime(2026, 5, 1, 14, 0, 0, DateTimeKind.Utc),
            AccessToken = "token",
            LastModifiedUtc = new DateTime(2026, 5, 1, 14, 0, 0, DateTimeKind.Utc),
            ModifiedByUserId = _userId,
            ClinicId = _clinicId
        });
        await _context.SaveChangesAsync();

        var draft = await _service.GetDraftByPatientIdAsync(patient.Id);

        Assert.Null(draft);
    }

    [Fact]
    public async Task GetLatestByPatientIdAsync_ReturnsLockedSubmittedLatestIntake()
    {
        var patient = CreatePatient("Latest", "Locked");
        var olderDraftId = Guid.NewGuid();
        var submittedId = Guid.NewGuid();

        _context.Patients.Add(patient);
        _context.IntakeForms.AddRange(
            new IntakeForm
            {
                Id = olderDraftId,
                PatientId = patient.Id,
                ResponseJson = """{"fullName":"Older Draft"}""",
                PainMapData = "{}",
                Consents = "{}",
                TemplateVersion = "1.0",
                IsLocked = false,
                AccessToken = "older-token",
                LastModifiedUtc = new DateTime(2026, 4, 1, 10, 0, 0, DateTimeKind.Utc),
                ModifiedByUserId = _userId,
                ClinicId = _clinicId
            },
            new IntakeForm
            {
                Id = submittedId,
                PatientId = patient.Id,
                ResponseJson = """{"fullName":"Latest Locked","painSeverityProvided":true,"painSeverityScore":0}""",
                PainMapData = "{}",
                Consents = "{}",
                TemplateVersion = "1.0",
                IsLocked = true,
                SubmittedAt = new DateTime(2026, 5, 1, 14, 0, 0, DateTimeKind.Utc),
                AccessToken = "submitted-token",
                LastModifiedUtc = new DateTime(2026, 5, 1, 14, 0, 0, DateTimeKind.Utc),
                ModifiedByUserId = _userId,
                ClinicId = _clinicId
            });
        await _context.SaveChangesAsync();

        var latest = await _service.GetLatestByPatientIdAsync(patient.Id);

        Assert.NotNull(latest);
        Assert.Equal(submittedId, latest!.IntakeId);
        Assert.True(latest.IsLocked);
        Assert.True(latest.IsSubmitted);
        Assert.True(latest.PainSeverityProvided);
        Assert.Equal(0, latest.PainSeverityScore);
        Assert.Equal(new DateTime(2026, 5, 1, 14, 0, 0, DateTimeKind.Utc), latest.SubmittedAt);
    }

    [Fact]
    public async Task EnsureDraftAsync_ReturnsLocked_WhenOnlyLockedIntakeExists()
    {
        var patient = CreatePatient("Jordan", "Locked");
        _context.Patients.Add(patient);
        _context.IntakeForms.Add(new IntakeForm
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ResponseJson = "{}",
            PainMapData = "{}",
            Consents = "{}",
            TemplateVersion = "1.0",
            IsLocked = true,
            AccessToken = "token",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = _userId,
            ClinicId = _clinicId
        });
        await _context.SaveChangesAsync();

        var result = await _service.EnsureDraftAsync(patient.Id);

        Assert.Equal(IntakeEnsureDraftStatus.Locked, result.Status);
        Assert.Null(result.Draft);
        Assert.Contains("locked", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SubmitAsync_LocksDraftAndStampsSubmittedAt()
    {
        var patient = CreatePatient("Sam", "Submit");
        var intakeId = Guid.NewGuid();
        _context.Patients.Add(patient);
        _context.IntakeForms.Add(new IntakeForm
        {
            Id = intakeId,
            PatientId = patient.Id,
            ResponseJson = new IntakeProfilePrefill { FullName = "Sam Submit", DateOfBirth = patient.DateOfBirth }
                .ApplyToNewResponseJson("""{"fullName":"Sam Submit"}"""),
            PainMapData = "{}",
            Consents = "{}",
            TemplateVersion = "1.0",
            IsLocked = false,
            AccessToken = "token",
            LastModifiedUtc = new DateTime(2026, 4, 1, 10, 0, 0, DateTimeKind.Utc),
            ModifiedByUserId = _userId,
            ClinicId = _clinicId
        });
        await _context.SaveChangesAsync();

        await _service.SubmitAsync(new IntakeResponseDraft
        {
            PatientId = patient.Id,
            FullName = "Sam Submit",
            SexAtBirth = "Male",
            AddressLine1 = "400 Beta Street",
            City = "San Diego",
            StateOrProvince = "CA",
            PostalCode = "92101",
            EmergencyContactName = "Emergency Contact",
            EmergencyContactPhone = "555-0110",
            ReferringDoctorName = "Dr. Referral",
            ReferringDoctorNpi = "1234567890",
            InsuranceCompanyName = "PFPT Beta PPO",
            MemberOrPolicyNumber = "BETA001",
            PayerType = "Commercial",
            InsuranceCoverageType = "Primary",
            SecondaryInsuranceCompanyName = "Secondary Health",
            SecondaryMemberOrPolicyNumber = "SEC-123",
            SecondaryGroupNumber = "SEC-GRP",
            AdjusterName = "Alex Adjuster",
            AdjusterPhone = "555-0200",
            AdjusterEmail = "adjuster@example.com",
            AdjusterFax = "555-0201",
            CurrentLevelOfFunction = "Independent in home, limited in community walking endurance.",
            FunctionalLimitations = "Difficulty walking longer than 10 minutes.",
            PainSeverityProvided = false
        });

        var storedDraft = await _context.IntakeForms.SingleAsync(form => form.Id == intakeId);
        Assert.True(storedDraft.IsLocked);
        Assert.NotNull(storedDraft.SubmittedAt);
        Assert.True(storedDraft.LastModifiedUtc >= storedDraft.SubmittedAt.Value);

        using var responseJson = JsonDocument.Parse(storedDraft.ResponseJson);
        Assert.Equal(intakeId, responseJson.RootElement.GetProperty("intakeId").GetGuid());
        Assert.Equal(patient.Id, responseJson.RootElement.GetProperty("patientId").GetGuid());
        Assert.True(responseJson.RootElement.GetProperty("isLocked").GetBoolean());
        Assert.True(responseJson.RootElement.GetProperty("isSubmitted").GetBoolean());
        Assert.Equal(storedDraft.SubmittedAt.Value, responseJson.RootElement.GetProperty("submittedAt").GetDateTime());
        Assert.True(responseJson.RootElement.TryGetProperty("lastModifiedUtc", out var lastModifiedUtc));
        Assert.Equal(JsonValueKind.String, lastModifiedUtc.ValueKind);
        Assert.Equal("Male", responseJson.RootElement.GetProperty("sexAtBirth").GetString());
        Assert.Equal(
            "Independent in home, limited in community walking endurance.",
            responseJson.RootElement.GetProperty("currentLevelOfFunction").GetString());
        Assert.Equal("Difficulty walking longer than 10 minutes.", responseJson.RootElement.GetProperty("functionalLimitations").GetString());

        var submittedPatient = await _context.Patients.SingleAsync(record => record.Id == patient.Id);
        Assert.Equal("400 Beta Street", submittedPatient.AddressLine1);
        Assert.Equal("Dr. Referral", submittedPatient.ReferringPhysician);
        Assert.Equal("1234567890", submittedPatient.PhysicianNpi);
        Assert.Contains("PFPT Beta PPO", submittedPatient.PayerInfoJson, StringComparison.Ordinal);
        using var payerInfoJson = JsonDocument.Parse(submittedPatient.PayerInfoJson);
        Assert.Equal("Commercial", payerInfoJson.RootElement.GetProperty("providerType").GetString());
        Assert.Equal("BETA001", payerInfoJson.RootElement.GetProperty("memberIdPolicyNumber").GetString());
        Assert.Equal("Primary", payerInfoJson.RootElement.GetProperty("insurancePriority").GetString());
        Assert.Equal("Secondary Health", payerInfoJson.RootElement.GetProperty("secondaryInsuranceCompanyName").GetString());
        Assert.Equal("SEC-123", payerInfoJson.RootElement.GetProperty("secondaryMemberIdPolicyNumber").GetString());
        Assert.Equal("SEC-GRP", payerInfoJson.RootElement.GetProperty("secondaryGroupNumber").GetString());
        Assert.Equal("Alex Adjuster", payerInfoJson.RootElement.GetProperty("adjusterName").GetString());
        Assert.Equal("555-0200", payerInfoJson.RootElement.GetProperty("adjusterPhone").GetString());
        Assert.Equal("adjuster@example.com", payerInfoJson.RootElement.GetProperty("adjusterEmail").GetString());
        Assert.Equal("555-0201", payerInfoJson.RootElement.GetProperty("adjusterFax").GetString());
    }

    [Fact]
    public async Task SubmitAsync_PreservesExistingPayerInfo_WhenSubmittedDraftHasNoPayerFields()
    {
        var existingPayerInfo = JsonSerializer.Serialize(new
        {
            PayerType = "Medicare",
            InsuranceCompanyName = "Existing Plan",
            MemberOrPolicyNumber = "EXISTING-001"
        });
        var patient = CreatePatient("Pat", "Payer");
        patient.PayerInfoJson = existingPayerInfo;
        var intakeId = Guid.NewGuid();
        _context.Patients.Add(patient);
        _context.IntakeForms.Add(new IntakeForm
        {
            Id = intakeId,
            PatientId = patient.Id,
            ResponseJson = new IntakeProfilePrefill { FullName = "Pat Payer", DateOfBirth = patient.DateOfBirth }
                .ApplyToNewResponseJson("""{"fullName":"Pat Payer"}"""),
            PainMapData = "{}",
            Consents = "{}",
            TemplateVersion = "1.0",
            IsLocked = false,
            AccessToken = "token",
            LastModifiedUtc = new DateTime(2026, 4, 1, 10, 0, 0, DateTimeKind.Utc),
            ModifiedByUserId = _userId,
            ClinicId = _clinicId
        });
        await _context.SaveChangesAsync();
        var stored = await _context.IntakeForms.SingleAsync();
        var profile = (await IntakeProfilePrefillReader.ReadAsync(_context, patient.Id, _clinicId))!;
        var accepted = JsonSerializer.Deserialize<IntakeResponseDraft>(stored.ResponseJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        profile.InitializeSource(accepted);
        stored.ResponseJson = IntakeDraftPersistence.SerializePersistenceJson(accepted);
        await _context.SaveChangesAsync();

        await _service.SubmitAsync(new IntakeResponseDraft
        {
            PatientId = patient.Id,
            FullName = "Pat Payer",
            EmailAddress = "pat.payer@example.com",
            PhoneNumber = "555-0113",
            PainSeverityProvided = false
        });

        var submittedPatient = await _context.Patients.SingleAsync(record => record.Id == patient.Id);
        Assert.Equal(existingPayerInfo, submittedPatient.PayerInfoJson);
        Assert.Equal("pat.payer@example.com", submittedPatient.Email);
        Assert.Equal("555-0113", submittedPatient.Phone);
        Assert.Equal(SyncState.Pending, submittedPatient.SyncState);
    }

    [Fact]
    public async Task SubmitAsync_MergesSubmittedPayerInfo_WhenSubmittedDraftHasPartialPayerFields()
    {
        var existingPayerInfo = JsonSerializer.Serialize(new
        {
            PayerType = "Medicare",
            InsuranceCompanyName = "Existing Plan",
            MemberOrPolicyNumber = "EXISTING-001",
            GroupNumber = "GROUP-42",
            SecondaryInsuranceCompanyName = "Existing Secondary",
            SecondaryMemberOrPolicyNumber = "EXISTING-SEC",
            SecondaryGroupNumber = "SEC-GROUP-42",
            AdjusterName = "Existing Adjuster",
            AdjusterPhone = "555-4444",
            CoverageType = "Secondary",
            YearType = "Calendar",
            EffectiveStartDate = "2026-01-01",
            AuthorizationNumber = "AUTH-123",
            VisitsRemaining = "6"
        });
        var patient = CreatePatient("Pat", "Merge");
        patient.PayerInfoJson = existingPayerInfo;
        var intakeId = Guid.NewGuid();
        _context.Patients.Add(patient);
        _context.IntakeForms.Add(new IntakeForm
        {
            Id = intakeId,
            PatientId = patient.Id,
            ResponseJson = """{"fullName":"Pat Merge"}""",
            PainMapData = "{}",
            Consents = "{}",
            TemplateVersion = "1.0",
            IsLocked = false,
            AccessToken = "token",
            LastModifiedUtc = new DateTime(2026, 4, 1, 10, 0, 0, DateTimeKind.Utc),
            ModifiedByUserId = _userId,
            ClinicId = _clinicId
        });
        await _context.SaveChangesAsync();
        var stored = await _context.IntakeForms.SingleAsync();
        var profile = (await IntakeProfilePrefillReader.ReadAsync(_context, patient.Id, _clinicId))!;
        var accepted = JsonSerializer.Deserialize<IntakeResponseDraft>(stored.ResponseJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        profile.InitializeSource(accepted);
        stored.ResponseJson = IntakeDraftPersistence.SerializePersistenceJson(accepted);
        await _context.SaveChangesAsync();

        await _service.SubmitAsync(new IntakeResponseDraft
        {
            PatientId = patient.Id,
            FullName = "Pat Merge",
            PayerType = "Commercial",
            PainSeverityProvided = false
        });

        var submittedPatient = await _context.Patients.SingleAsync(record => record.Id == patient.Id);
        using var payerJson = JsonDocument.Parse(submittedPatient.PayerInfoJson);
        Assert.Equal("Commercial", GetJsonPropertyString(payerJson.RootElement, "payerType", "PayerType"));
        Assert.Equal("Commercial", GetJsonPropertyString(payerJson.RootElement, "providerType", "ProviderType"));
        Assert.Equal("Existing Plan", GetJsonPropertyString(payerJson.RootElement, "insuranceCompanyName", "InsuranceCompanyName"));
        Assert.Equal("EXISTING-001", GetJsonPropertyString(payerJson.RootElement, "memberOrPolicyNumber", "MemberOrPolicyNumber"));
        Assert.Equal("EXISTING-001", GetJsonPropertyString(payerJson.RootElement, "memberIdPolicyNumber", "MemberIdPolicyNumber"));
        Assert.Equal("GROUP-42", GetJsonPropertyString(payerJson.RootElement, "groupNumber", "GroupNumber"));
        Assert.Equal("Secondary", GetJsonPropertyString(payerJson.RootElement, "coverageType", "CoverageType"));
        Assert.Equal("Secondary", GetJsonPropertyString(payerJson.RootElement, "insurancePriority", "InsurancePriority"));
        Assert.Equal("Existing Secondary", GetJsonPropertyString(payerJson.RootElement, "secondaryInsuranceCompanyName", "SecondaryInsuranceCompanyName"));
        Assert.Equal("EXISTING-SEC", GetJsonPropertyString(payerJson.RootElement, "secondaryMemberOrPolicyNumber", "SecondaryMemberOrPolicyNumber"));
        Assert.Equal("EXISTING-SEC", GetJsonPropertyString(payerJson.RootElement, "secondaryMemberIdPolicyNumber", "SecondaryMemberIdPolicyNumber"));
        Assert.Equal("SEC-GROUP-42", GetJsonPropertyString(payerJson.RootElement, "secondaryGroupNumber", "SecondaryGroupNumber"));
        Assert.Equal("Existing Adjuster", GetJsonPropertyString(payerJson.RootElement, "adjusterName", "AdjusterName"));
        Assert.Equal("555-4444", GetJsonPropertyString(payerJson.RootElement, "adjusterPhone", "AdjusterPhone"));
        Assert.Equal("Calendar", GetJsonPropertyString(payerJson.RootElement, "YearType"));
        Assert.Equal("2026-01-01", GetJsonPropertyString(payerJson.RootElement, "EffectiveStartDate"));
        Assert.Equal("AUTH-123", GetJsonPropertyString(payerJson.RootElement, "AuthorizationNumber"));
        Assert.Equal("6", GetJsonPropertyString(payerJson.RootElement, "VisitsRemaining"));
    }

    private static string? GetJsonPropertyString(JsonElement element, params string[] propertyNames)
    {
        foreach (var property in element.EnumerateObject())
        {
            foreach (var propertyName in propertyNames)
            {
                if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    return property.Value.GetString();
                }
            }
        }

        return null;
    }

    [Fact]
    public async Task SubmitAsync_DoesNotOverwriteExistingPhysicianNpi_WhenSubmittedNpiIsInvalid()
    {
        var patient = CreatePatient("Pat", "Npi");
        patient.PhysicianNpi = "1234567890";
        var intakeId = Guid.NewGuid();
        _context.Patients.Add(patient);
        _context.IntakeForms.Add(new IntakeForm
        {
            Id = intakeId,
            PatientId = patient.Id,
            ResponseJson = """{"fullName":"Pat Npi"}""",
            PainMapData = "{}",
            Consents = "{}",
            TemplateVersion = "1.0",
            IsLocked = false,
            AccessToken = "token",
            LastModifiedUtc = new DateTime(2026, 4, 1, 10, 0, 0, DateTimeKind.Utc),
            ModifiedByUserId = _userId,
            ClinicId = _clinicId
        });
        await _context.SaveChangesAsync();

        await _service.SubmitAsync(new IntakeResponseDraft
        {
            PatientId = patient.Id,
            FullName = "Pat Npi",
            ReferringDoctorNpi = "12ab",
            PainSeverityProvided = false
        });

        var submittedPatient = await _context.Patients.SingleAsync(record => record.Id == patient.Id);
        Assert.Equal("1234567890", submittedPatient.PhysicianNpi);
    }

    [Fact]
    public async Task MarkReviewedAsync_StampsReviewState_AndIsIdempotent()
    {
        var patient = CreatePatient("Rita", "Review");
        var intakeId = Guid.NewGuid();
        var submittedAt = new DateTime(2026, 5, 1, 14, 0, 0, DateTimeKind.Utc);
        _context.Patients.Add(patient);
        _context.IntakeForms.Add(new IntakeForm
        {
            Id = intakeId,
            PatientId = patient.Id,
            ResponseJson = """{"fullName":"Rita Review"}""",
            PainMapData = "{}",
            Consents = "{}",
            TemplateVersion = "1.0",
            IsLocked = true,
            SubmittedAt = submittedAt,
            AccessToken = "review-token",
            LastModifiedUtc = submittedAt,
            ModifiedByUserId = _userId,
            ClinicId = _clinicId
        });
        await _context.SaveChangesAsync();

        var reviewed = await _service.MarkReviewedAsync(intakeId);
        var reviewedAgain = await _service.MarkReviewedAsync(intakeId);

        Assert.True(reviewed.IsLocked);
        Assert.True(reviewed.IsSubmitted);
        Assert.NotNull(reviewed.ReviewedAtUtc);
        Assert.Equal(_userId, reviewed.ReviewedByUserId);
        Assert.Equal(reviewed.ReviewedAtUtc, reviewedAgain.ReviewedAtUtc);

        var stored = await _context.IntakeForms.AsNoTracking().SingleAsync(form => form.Id == intakeId);
        Assert.NotNull(stored.ReviewedAtUtc);
        Assert.Equal(_userId, stored.ReviewedByUserId);
    }

    [Fact]
    public async Task SearchEligiblePatientsAsync_ExcludesLockedOnlyPatients()
    {
        var unlockedPatient = CreatePatient("Una", "Unlocked");
        var newPatient = CreatePatient("Nico", "New");
        var lockedPatient = CreatePatient("Lara", "Locked");

        _context.Patients.AddRange(unlockedPatient, newPatient, lockedPatient);
        _context.IntakeForms.AddRange(
            new IntakeForm
            {
                Id = Guid.NewGuid(),
                PatientId = unlockedPatient.Id,
                ResponseJson = "{}",
                PainMapData = "{}",
                Consents = "{}",
                TemplateVersion = "1.0",
                IsLocked = false,
                AccessToken = "token",
                LastModifiedUtc = DateTime.UtcNow,
                ModifiedByUserId = _userId,
                ClinicId = _clinicId
            },
            new IntakeForm
            {
                Id = Guid.NewGuid(),
                PatientId = lockedPatient.Id,
                ResponseJson = "{}",
                PainMapData = "{}",
                Consents = "{}",
                TemplateVersion = "1.0",
                IsLocked = true,
                AccessToken = "token",
                LastModifiedUtc = DateTime.UtcNow,
                ModifiedByUserId = _userId,
                ClinicId = _clinicId
            });
        await _context.SaveChangesAsync();

        var patients = await _service.SearchEligiblePatientsAsync();

        Assert.Contains(patients, patient => patient.Id == unlockedPatient.Id);
        Assert.Contains(patients, patient => patient.Id == newPatient.Id);
        Assert.DoesNotContain(patients, patient => patient.Id == lockedPatient.Id);
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EncounterDraft_IsDistinctFromLockedHistory_AndIdempotentForTheNote(bool reevaluation)
    {
        var patient = CreatePatient("Synthetic", "Repeat");
        _context.Patients.Add(patient);
        var first = new ClinicalNote { PatientId = patient.Id, ClinicId = _clinicId, NoteType = NoteType.Evaluation };
        var second = new ClinicalNote { PatientId = patient.Id, ClinicId = _clinicId, NoteType = NoteType.Evaluation, IsReEvaluation = reevaluation };
        _context.ClinicalNotes.AddRange(first, second);
        await _context.SaveChangesAsync();
        var initial = (await _service.EnsureDraftAsync(patient.Id, new() { EncounterNoteId = first.Id })).Draft!;
        initial.MedicalHistoryNotes = "Earlier visit history";
        initial.ConsentPacket = new IntakeConsentPacket { TreatmentConsentAccepted = true };
        await _service.SubmitAsync(initial);
        var before = (await _context.IntakeForms.AsNoTracking().SingleAsync(form => form.Id == initial.IntakeId)).ResponseJson;

        var next = (await _service.EnsureDraftAsync(patient.Id, new() { EncounterNoteId = second.Id, MedicalHistoryNotes = "Untrusted seed" })).Draft!;
        Assert.NotEqual(initial.IntakeId, next.IntakeId);
        Assert.Equal(second.Id, next.EncounterNoteId);
        Assert.Equal(reevaluation, next.EncounterIsReEvaluation);
        Assert.Equal(IntakeQuestionnaireDefinitions.EvaluationFullV1, next.QuestionnaireDefinitionId);
        Assert.Equal(2, next.IntakeFlowVersion);
        Assert.Null(next.MedicalHistoryNotes);
        Assert.NotEqual(true, next.ConsentPacket?.TreatmentConsentAccepted);
        Assert.Equal("Synthetic Repeat", next.FullName);
        Assert.Equal(next.IntakeId, (await _service.EnsureDraftAsync(patient.Id, new() { EncounterNoteId = second.Id })).Draft!.IntakeId);
        Assert.Equal(before, (await _context.IntakeForms.AsNoTracking().SingleAsync(form => form.Id == initial.IntakeId)).ResponseJson);
        Assert.Null(await _service.GetLatestByPatientIdAsync(patient.Id));
        Assert.Contains(await _service.SearchEligiblePatientsAsync(), row => row.Id == patient.Id);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ProgressEncounterDraft_MergesRecordedHistoryWithoutMutatingSource(bool nullBaseline, bool nullNewlyDifficult)
    {
        var patient = CreatePatient("Synthetic", "Progress");
        _context.Patients.Add(patient);
        var priorNoteId = Guid.NewGuid();
        var baseline = ProgressActivityTracking.RecordedActivity(BodyPart.Knee, "Walking", "Function", priorNoteId);
        var newlyDifficult = ProgressActivityTracking.RecordedActivity(BodyPart.Shoulder, "Reaching", "Function", priorNoteId);
        var source = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.ProgressNote,
            ProgressQuestionnaire = new()
            {
                Activities = new()
                {
                    Baseline = nullBaseline ? null! : [baseline],
                    NewlyDifficult = nullNewlyDifficult ? null! : [newlyDifficult, newlyDifficult]
                }
            },
            Subjective = new()
            {
                FunctionalLimitations = [new() { BodyPart = BodyPart.Knee, Description = "Standing", Category = "Function" }]
            }
        };
        var originalJson = JsonSerializer.Serialize(source);
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            ClinicId = _clinicId,
            NoteType = NoteType.ProgressNote,
            ContentJson = originalJson
        };
        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();
        var result = await _service.EnsureDraftAsync(patient.Id, new() { EncounterNoteId = note.Id });
        Assert.Equal(IntakeEnsureDraftStatus.Created, result.Status);
        var reloaded = (await _service.GetForNoteAsync(patient.Id, note.Id))!;
        var activities = reloaded.VisitQuestionnaire!.Progress!.Activities!;
        Assert.Equal(1 + (nullBaseline ? 0 : 1) + (nullNewlyDifficult ? 0 : 1), activities.Baseline.Count);
        if (!nullBaseline) Assert.Contains(baseline, activities.Baseline);
        if (!nullNewlyDifficult) Assert.Contains(newlyDifficult, activities.Baseline);
        var standing = Assert.Single(activities.Baseline.Where(a => a.Description == "Standing"));
        Assert.Equal(note.Id, standing.SourceNoteId);
        Assert.Empty(activities.NewlyDifficult);
        Assert.Empty(activities.ImprovedIds);
        Assert.Empty(activities.SameIds);
        Assert.Empty(activities.WorseIds);
        Assert.Equal(originalJson, (await _context.ClinicalNotes.AsNoTracking().SingleAsync(n => n.Id == note.Id)).ContentJson);
        Assert.Equal(result.Draft!.IntakeId, (await _service.EnsureDraftAsync(patient.Id, new() { EncounterNoteId = note.Id })).Draft!.IntakeId);
    }

    [Theory]
    [InlineData((NoteType)999, NoteStatus.Draft, false, false)]
    [InlineData(NoteType.Evaluation, NoteStatus.Signed, false, false)]
    [InlineData(NoteType.Evaluation, NoteStatus.Draft, true, false)]
    [InlineData(NoteType.Evaluation, NoteStatus.Draft, false, true)]
    public async Task EncounterDraft_RejectsUnsupportedOrFinalizedNotes(NoteType type, NoteStatus status, bool addendum, bool signature)
    {
        var patient = CreatePatient("Synthetic", "Unsupported");
        _context.Patients.Add(patient);
        var note = new ClinicalNote { PatientId = patient.Id, ClinicId = _clinicId, NoteType = type, NoteStatus = status, IsAddendum = addendum, SignatureHash = signature ? "fixture" : null };
        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();
        Assert.Equal(IntakeEnsureDraftStatus.Locked, (await _service.EnsureDraftAsync(patient.Id, new() { EncounterNoteId = note.Id })).Status);
        Assert.Empty(_context.IntakeForms);
    }

    [Fact]
    public async Task EncounterDraft_RejectsAnotherPatientOrClinicNote()
    {
        var patient = CreatePatient("Synthetic", "Scope");
        _context.Patients.Add(patient);
        var otherPatientNote = new ClinicalNote { PatientId = Guid.NewGuid(), ClinicId = _clinicId, NoteType = NoteType.Evaluation };
        var otherClinicNote = new ClinicalNote { PatientId = patient.Id, ClinicId = Guid.NewGuid(), NoteType = NoteType.Evaluation };
        _context.ClinicalNotes.AddRange(otherPatientNote, otherClinicNote);
        await _context.SaveChangesAsync();
        foreach (var note in new[] { otherPatientNote, otherClinicNote })
            Assert.Equal(IntakeEnsureDraftStatus.PatientNotFound, (await _service.EnsureDraftAsync(patient.Id, new() { EncounterNoteId = note.Id })).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EncounterSubmit_AppliesDemographicCorrectionsOnlyToUnchangedChartFields(bool chartChanged)
    {
        var patient = CreatePatient("Synthetic", "Demographics");
        patient.Phone = "555-0100";
        patient.AddressLine1 = "Original address";
        _context.Patients.Add(patient);
        var note = new ClinicalNote { PatientId = patient.Id, ClinicId = _clinicId, NoteType = NoteType.Evaluation };
        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();
        var created = (await _service.EnsureDraftAsync(patient.Id, new() { EncounterNoteId = note.Id })).Draft!;
        Assert.NotNull(created.PrefilledDemographics);
        var draft = (await _service.GetForNoteAsync(patient.Id, note.Id))!;
        Assert.Equal("555-0100", draft.PrefilledDemographics!.PhoneNumber);
        draft.PhoneNumber = "555-0101";
        draft.AddressLine1 = "Corrected address";
        if (chartChanged)
        {
            patient.Phone = "555-0102";
            await _context.SaveChangesAsync();
        }
        await _service.SaveDraftAsync(draft);
        draft = (await _service.GetForNoteAsync(patient.Id, note.Id))!;
        await _service.SubmitAsync(draft);
        _context.ChangeTracker.Clear();
        var storedPatient = await _context.Patients.SingleAsync(value => value.Id == patient.Id);
        Assert.Equal(chartChanged ? "555-0102" : "555-0101", storedPatient.Phone);
        Assert.Equal("Corrected address", storedPatient.AddressLine1);
        var submitted = (await _service.GetForNoteAsync(patient.Id, note.Id))!;
        Assert.True(submitted.IsSubmitted);
        Assert.Equal("555-0101", submitted.PhoneNumber);
        Assert.Equal("555-0100", submitted.PrefilledDemographics!.PhoneNumber);
    }

    [Fact]
    public async Task EncounterSave_RequiresCurrentVersionAndExplicitId_AndRejectsFinalizedDestination()
    {
        var patient = CreatePatient("Synthetic", "Version");
        _context.Patients.Add(patient);
        var note = new ClinicalNote { PatientId = patient.Id, ClinicId = _clinicId, NoteType = NoteType.Evaluation };
        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();
        var draft = (await _service.EnsureDraftAsync(patient.Id, new() { EncounterNoteId = note.Id })).Draft!;
        var stale = (await _service.GetForNoteAsync(patient.Id, note.Id))!;
        draft.MedicalHistoryNotes = "Saved current answer";
        await _service.SaveDraftAsync(draft);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SaveDraftAsync(stale));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SubmitAsync(stale));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SaveDraftAsync(new() { PatientId = patient.Id, EncounterNoteId = note.Id }));
        draft.IntakeFlowVersion = 1;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SaveDraftAsync(draft));
        draft.IntakeFlowVersion = 2;
        note.SignedUtc = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SaveDraftAsync(draft));
        Assert.Equal("Saved current answer", (await _service.GetForNoteAsync(patient.Id, note.Id))!.MedicalHistoryNotes);
    }

    public void Dispose()
    {
        _context.Database.EnsureDeleted();
        _context.Dispose();
    }

    private Patient CreatePatient(string firstName, string lastName) => new()
    {
        Id = Guid.NewGuid(),
        FirstName = firstName,
        LastName = lastName,
        DateOfBirth = new DateTime(1990, 1, 1),
        ClinicId = _clinicId,
        LastModifiedUtc = DateTime.UtcNow,
        ModifiedByUserId = _userId
    };
}
