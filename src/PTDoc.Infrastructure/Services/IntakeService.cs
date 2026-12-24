using Microsoft.EntityFrameworkCore;
using PTDoc.Application.DTOs;
using PTDoc.Application.Identity;
using PTDoc.Application.Intake;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.ReferenceData;
using PTDoc.Application.Services;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PTDoc.Infrastructure.Services;

/// <summary>
/// Database-backed implementation of IIntakeService.
/// Replaces MockIntakeService for production use.
/// Creates Patient and IntakeForm records in ApplicationDbContext.
/// </summary>
public sealed class IntakeService : IIntakeService
{
    private readonly ApplicationDbContext _context;
    private readonly ITenantContextAccessor _tenantContext;
    private readonly IIdentityContextAccessor _identityContext;
    private readonly IIntakeReferenceDataCatalogService _intakeReferenceData;
    private readonly IIntakeDraftCanonicalizer _draftCanonicalizer;
    private readonly IWorkspaceReferenceCatalogService? _workspaceCatalogs;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public IntakeService(
        ApplicationDbContext context,
        ITenantContextAccessor tenantContext,
        IIdentityContextAccessor identityContext,
        IIntakeReferenceDataCatalogService intakeReferenceData,
        IIntakeDraftCanonicalizer draftCanonicalizer,
        IWorkspaceReferenceCatalogService? workspaceCatalogs = null)
    {
        _context = context;
        _tenantContext = tenantContext;
        _identityContext = identityContext;
        _intakeReferenceData = intakeReferenceData;
        _draftCanonicalizer = draftCanonicalizer;
        _workspaceCatalogs = workspaceCatalogs;
    }

    public async Task<IntakeResponseDraft?> GetDraftByPatientIdAsync(Guid patientId, CancellationToken cancellationToken = default)
    {
        var intake = await _context.IntakeForms
            .AsNoTracking()
            .Where(f => f.PatientId == patientId && f.EncounterNoteId == null && !f.IsLocked)
            .OrderByDescending(f => f.LastModifiedUtc)
            .FirstOrDefaultAsync(cancellationToken);

        if (intake is null)
            return null;

        return await WithProfilePrefillAsync(intake, cancellationToken);
    }

    public async Task<IntakeResponseDraft?> GetLatestByPatientIdAsync(Guid patientId, CancellationToken cancellationToken = default)
    {
        var intake = await _context.IntakeForms
            .AsNoTracking()
            .Where(f => f.PatientId == patientId && f.EncounterNoteId == null)
            .OrderByDescending(f => f.SubmittedAt ?? f.LastModifiedUtc)
            .ThenByDescending(f => f.LastModifiedUtc)
            .ThenByDescending(f => f.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (intake is null)
            return null;

        return await WithProfilePrefillAsync(intake, cancellationToken);
    }

    public async Task<IntakeResponseDraft?> GetForNoteAsync(Guid patientId, Guid noteId, CancellationToken cancellationToken = default)
    {
        var intake = await _context.IntakeForms.AsNoTracking()
            .FirstOrDefaultAsync(form => form.PatientId == patientId && form.EncounterNoteId == noteId && form.ClinicId == _tenantContext.GetCurrentClinicId(), cancellationToken);
        return intake is null ? null : await WithProfilePrefillAsync(intake, cancellationToken);
    }

    private async Task<IntakeEnsureDraftResult> EnsureEncounterDraftAsync(Guid patientId, Guid noteId, CancellationToken cancellationToken)
    {
        var note = await _context.ClinicalNotes
            .FirstOrDefaultAsync(note => note.Id == noteId && note.PatientId == patientId && note.ClinicId == _tenantContext.GetCurrentClinicId(), cancellationToken);
        if (note is null) return IntakeEnsureDraftResult.NotFound("The associated note was not found.");
        var existing = await _context.IntakeForms.AsNoTracking()
            .FirstOrDefaultAsync(form => form.EncounterNoteId == noteId && form.PatientId == patientId && form.ClinicId == note.ClinicId, cancellationToken);
        if (existing is not null) return IntakeEnsureDraftResult.Existing(await WithProfilePrefillAsync(existing, cancellationToken));
        if (IntakeQuestionnaireDefinitions.ForNoteType(note.NoteType) is null || note.NoteStatus != NoteStatus.Draft || note.IsFinalized || note.IsAddendum)
            return IntakeEnsureDraftResult.Locked("Encounter intake is available only for editable draft visits.");

        // A new encounter starts with profile facts only, never earlier symptom answers or consents.
        var draft = new IntakeResponseDraft
        {
            PatientId = patientId,
            EncounterNoteId = note.Id,
            QuestionnaireDefinitionId = IntakeQuestionnaireDefinitions.ForNoteType(note.NoteType),
            EncounterIsReEvaluation = note.IsReEvaluation,
            IntakeFlowVersion = 2,
            AllowPhoneCalls = false,
            AllowTextMessages = false,
            AllowEmailMessages = false,
            DryNeedlingEligible = false,
            PelvicFloorTherapyEligible = false,
            PhiReleaseAuthorized = false,
            BillingConsentAuthorized = false
        };
        var normalizedContent = NoteWriteService.NormalizeContentJson(
            note.NoteType, note.IsReEvaluation, note.DateOfService, note.ContentJson);
        var source = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(normalizedContent, SerializerOptions) ?? new();
        draft.PatientOutcomes = IntakeOutcomePersistence.Issue(source, note.NoteType);
        if (IntakeQuestionnaireDefinitions.IsShort(draft.QuestionnaireDefinitionId))
        {
            if (source.DryNeedling is not null)
                return IntakeEnsureDraftResult.Locked("Dry needling uses its separate clinical workflow.");
            draft.VisitQuestionnaire = new IntakeVisitQuestionnaire
            {
                Daily = note.NoteType == NoteType.Daily ? new DailyQuestionnaireV1() : null,
                Progress = note.NoteType == NoteType.ProgressNote ? new WorkspaceProgressNoteQuestionnaireV2
                {
                    Activities = ProgressActivityTracking.ForCurrentVisit(source, note.Id)
                } : null,
                Discharge = note.NoteType == NoteType.Discharge ? new WorkspaceDischargeV2() : null
            };
            if (draft.VisitQuestionnaire.Progress?.Activities is { } activities)
            {
                var regions = activities.Baseline.Select(a => a.BodyPart)
                    .Concat(source.ProgressQuestionnaire?.Activities?.NewlyDifficult?.Select(a => a.BodyPart) ?? [])
                    .Concat(source.Subjective.FunctionalLimitations.Select(a => a.BodyPart))
                    .Append(source.Objective.PrimaryBodyPart)
                    .Where(region => region != BodyPart.Other).Distinct();
                if (_workspaceCatalogs is not null)
                    draft.VisitQuestionnaire.ActivityOptions = regions.SelectMany(region =>
                        ProgressActivityTracking.CatalogOptions(_workspaceCatalogs.GetBodyRegionCatalog(region))).DistinctBy(a => a.Id).ToList();
            }
        }
        var profile = await IntakeProfilePrefillReader.ReadAsync(_context, patientId, note.ClinicId, cancellationToken);
        profile?.InitializeSource(draft);
        profile?.ApplyTo(draft);
        var intake = new IntakeForm
        {
            PatientId = patientId,
            ClinicId = note.ClinicId,
            EncounterNoteId = note.Id,
            QuestionnaireDefinitionId = IntakeQuestionnaireDefinitions.ForNoteType(note.NoteType),
            EncounterIsReEvaluation = note.IsReEvaluation,
            TemplateVersion = "1.0",
            AccessToken = GenerateAccessTokenPlaceholderHash(),
            ResponseJson = SerializeDraft(draft),
            StructuredDataJson = SerializeStructuredData(draft.StructuredData),
            PainMapData = BuildPainMapJson(draft),
            Consents = BuildConsentsJson(draft),
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = _identityContext.GetCurrentUserId(),
            SyncState = SyncState.Pending
        };
        _context.IntakeForms.Add(intake);
        // Atomically advance the note's concurrency token with issuance. A type change
        // racing this insert must reload instead of leaving an incompatible intake.
        var issuanceTime = DateTime.UtcNow;
        note.LastModifiedUtc = issuanceTime > note.LastModifiedUtc ? issuanceTime : note.LastModifiedUtc.AddTicks(1);
        try { await _context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException ex)
        {
            _context.Entry(intake).State = EntityState.Detached;
            await _context.Entry(note).ReloadAsync(cancellationToken);
            var winner = await GetForNoteAsync(patientId, noteId, cancellationToken);
            if (winner is null && ex is DbUpdateConcurrencyException)
                return IntakeEnsureDraftResult.Locked("The associated visit changed while its intake was being issued. Reload the visit and try again.");
            if (winner is null) throw;
            return IntakeEnsureDraftResult.Existing(winner);
        }
        return IntakeEnsureDraftResult.Created(DeserializeDraft(intake));
    }

    public async Task<IntakeEnsureDraftResult> EnsureDraftAsync(
        Guid patientId,
        IntakeResponseDraft? seedState = null,
        CancellationToken cancellationToken = default)
    {
        var patientExists = await _context.Patients
            .AsNoTracking()
            .AnyAsync(patient => patient.Id == patientId && patient.ClinicId == _tenantContext.GetCurrentClinicId() && !patient.IsArchived, cancellationToken);

        if (!patientExists)
        {
            return IntakeEnsureDraftResult.NotFound($"Patient {patientId} not found.");
        }

        if (seedState?.EncounterNoteId is { } noteId)
            return await EnsureEncounterDraftAsync(patientId, noteId, cancellationToken);

        var existingDraft = await _context.IntakeForms
            .AsNoTracking()
            .Where(form => form.PatientId == patientId && form.EncounterNoteId == null && !form.IsLocked)
            .OrderByDescending(form => form.LastModifiedUtc)
            .FirstOrDefaultAsync(cancellationToken);

        if (existingDraft is not null)
        {
            return IntakeEnsureDraftResult.Existing(await WithProfilePrefillAsync(existingDraft, cancellationToken));
        }

        var hasLockedIntake = await _context.IntakeForms
            .AsNoTracking()
            .AnyAsync(form => form.PatientId == patientId && form.EncounterNoteId == null && form.IsLocked, cancellationToken);

        if (hasLockedIntake)
        {
            return IntakeEnsureDraftResult.Locked("Intake is locked for this patient and a new draft cannot be created.");
        }

        var userId = _identityContext.GetCurrentUserId();
        var clinicId = _tenantContext.GetCurrentClinicId();
        var draft = Clone(seedState ?? new IntakeResponseDraft());
        IntakeOutcomePersistence.InitializeEvaluation(draft);
        var profile = await IntakeProfilePrefillReader.ReadAsync(_context, patientId, clinicId, cancellationToken);
        draft.PatientId = patientId;
        draft.IsLocked = false;
        draft.IsSubmitted = false;
        profile?.InitializeSource(draft);
        profile?.ApplyTo(draft);

        var intake = new IntakeForm
        {
            PatientId = patientId,
            TemplateVersion = "1.0",
            AccessToken = GenerateAccessTokenPlaceholderHash(),
            ResponseJson = SerializeDraft(draft),
            StructuredDataJson = SerializeStructuredData(draft.StructuredData),
            PainMapData = BuildPainMapJson(draft),
            Consents = BuildConsentsJson(draft),
            IsLocked = false,
            ClinicId = clinicId,
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = userId,
            SyncState = SyncState.Pending
        };

        _context.IntakeForms.Add(intake);
        await _context.SaveChangesAsync(cancellationToken);

        draft.IntakeId = intake.Id;
        draft.LastModifiedUtc = intake.LastModifiedUtc;
        draft.ProfilePrefill = profile;
        return IntakeEnsureDraftResult.Created(draft);
    }

    public async Task<IReadOnlyList<PatientListItemResponse>> SearchEligiblePatientsAsync(
        string? query = null,
        int take = 100,
        CancellationToken cancellationToken = default)
    {
        var normalizedTake = take <= 0 ? 100 : Math.Min(take, 250);
        var normalizedQuery = query?.Trim();

        var patientQuery = _context.Patients
            .AsNoTracking()
            .Where(patient => !patient.IsArchived)
            .Select(patient => new
            {
                Patient = patient,
                HasUnlockedDraft = _context.IntakeForms.Any(form => form.PatientId == patient.Id && form.EncounterNoteId == null && !form.IsLocked),
                HasLockedIntake = _context.IntakeForms.Any(form => form.PatientId == patient.Id && form.EncounterNoteId == null && form.IsLocked)
            })
            .Where(row => row.HasUnlockedDraft || !row.HasLockedIntake);

        if (!string.IsNullOrWhiteSpace(normalizedQuery))
        {
            var likePattern = $"%{normalizedQuery}%";
            patientQuery = patientQuery.Where(row =>
                EF.Functions.Like(row.Patient.FirstName + " " + row.Patient.LastName, likePattern) ||
                (row.Patient.MedicalRecordNumber != null && EF.Functions.Like(row.Patient.MedicalRecordNumber, likePattern)) ||
                (row.Patient.Email != null && EF.Functions.Like(row.Patient.Email, likePattern)));
        }

        return await patientQuery
            .OrderBy(row => row.Patient.LastName)
            .ThenBy(row => row.Patient.FirstName)
            .Take(normalizedTake)
            .Select(row => new PatientListItemResponse
            {
                Id = row.Patient.Id,
                DisplayName = row.Patient.FirstName + " " + row.Patient.LastName,
                FirstName = row.Patient.FirstName,
                LastName = row.Patient.LastName,
                MedicalRecordNumber = row.Patient.MedicalRecordNumber,
                Email = row.Patient.Email,
                Phone = row.Patient.Phone,
                DateOfBirth = row.Patient.DateOfBirth,
                IsArchived = row.Patient.IsArchived
            })
            .ToListAsync(cancellationToken);
    }

    public async Task<Guid> CreateTemporaryPatientAndDraftIntakeAsync(IntakeResponseDraft state, CancellationToken cancellationToken = default)
    {
        var canonicalState = _draftCanonicalizer.CreateCanonicalCopy(state);
        var clinicId = _tenantContext.GetCurrentClinicId();
        var userId = _identityContext.GetCurrentUserId();

        // Parse name into first/last — split on first space only
        var name = canonicalState.FullName?.Trim() ?? string.Empty;
        var spaceIndex = name.IndexOf(' ');
        // Use everything before first space as first name, rest as last name
        var firstName = spaceIndex > 0 ? name[..spaceIndex].Trim() : name;
        var lastName = spaceIndex > 0 ? name[(spaceIndex + 1)..].Trim() : string.Empty;

        var canonicalConsent = IntakeDraftPersistence.BuildCanonicalConsentPacket(canonicalState);
        var hipaaAcknowledged = canonicalConsent.HipaaAcknowledged == true && !IntakeConsentJson.IsRevoked(canonicalConsent, "hipaaAcknowledged");
        var patient = new Patient
        {
            FirstName = string.IsNullOrWhiteSpace(firstName) ? "Unknown" : firstName,
            LastName = string.IsNullOrWhiteSpace(lastName) ? "Patient" : lastName,
            DateOfBirth = canonicalState.DateOfBirth ?? DateTime.UtcNow.AddYears(-30),
            Email = canonicalState.EmailAddress?.Trim(),
            Phone = canonicalState.PhoneNumber?.Trim(),
            AddressLine1 = canonicalState.AddressLine1?.Trim(),
            AddressLine2 = canonicalState.AddressLine2?.Trim(),
            City = canonicalState.City?.Trim(),
            State = canonicalState.StateOrProvince?.Trim(),
            ZipCode = canonicalState.PostalCode?.Trim(),
            EmergencyContactName = canonicalState.EmergencyContactName?.Trim(),
            EmergencyContactPhone = canonicalState.EmergencyContactPhone?.Trim(),
            PayerInfoJson = BuildPayerInfoJson(canonicalState),
            ConsentSigned = hipaaAcknowledged,
            ConsentSignedDate = hipaaAcknowledged ? DateTime.UtcNow : null,
            ClinicId = clinicId,
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = userId,
            SyncState = SyncState.Pending
        };

        _context.Patients.Add(patient);

        var draft = new IntakeResponseDraft();
        // Copy state properties
        CopyDraftProperties(canonicalState, draft);
        IntakeOutcomePersistence.InitializeEvaluation(draft);
        var initialProfile = await IntakeProfilePrefillReader.ReadAsync(_context, patient, cancellationToken);
        initialProfile.InitializeSource(draft);
        draft.PatientId = patient.Id;

        var intake = new IntakeForm
        {
            PatientId = patient.Id,
            TemplateVersion = "1.0",
            // Canonical invite links are minted separately; store a non-shareable placeholder hash.
            AccessToken = GenerateAccessTokenPlaceholderHash(),
            ResponseJson = SerializeDraft(draft),
            StructuredDataJson = SerializeStructuredData(draft.StructuredData),
            PainMapData = BuildPainMapJson(draft),
            Consents = BuildConsentsJson(canonicalState),
            IsLocked = false,
            ClinicId = clinicId,
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = userId,
            SyncState = SyncState.Pending
        };

        _context.IntakeForms.Add(intake);
        await _context.SaveChangesAsync(cancellationToken);

        return patient.Id;
    }

    public async Task SaveDraftAsync(IntakeResponseDraft state, CancellationToken cancellationToken = default)
    {
        if (state.PatientId is null)
            return;

        if (state.EncounterNoteId.HasValue && !state.IntakeId.HasValue)
            throw new InvalidOperationException("Open the intake associated with this note before saving.");

        var canonicalState = _draftCanonicalizer.CreateCanonicalCopy(state);
        var patientId = canonicalState.PatientId ?? state.PatientId.Value;
        var userId = _identityContext.GetCurrentUserId();

        var intake = await _context.IntakeForms
            .Where(f => f.PatientId == patientId && !f.IsLocked &&
                (state.IntakeId.HasValue ? f.Id == state.IntakeId.Value : f.EncounterNoteId == null))
            .OrderByDescending(f => f.LastModifiedUtc)
            .FirstOrDefaultAsync(cancellationToken);

        if (state.IntakeId.HasValue && intake is null)
            throw new InvalidOperationException("The selected intake is unavailable or locked.");
        if (intake is not null && await IntakeEncounterRules.ValidateWriteAsync(_context, intake, state.LastModifiedUtc, cancellationToken) is { } problem)
            throw new InvalidOperationException(problem);
        if (intake is not null && !IntakeEncounterRules.HasSupportedResponseVersion(intake, SerializeDraft(canonicalState)))
            throw new InvalidOperationException("The issued questionnaire version must be preserved.");

        if (intake is null)
        {
            // Before creating a new draft, check if a locked intake already exists for this patient.
            // A locked intake (created after Eval) must not be silently replaced with a new unlocked draft.
            var hasLockedIntake = await _context.IntakeForms
                .AnyAsync(f => f.PatientId == patientId && f.EncounterNoteId == null && f.IsLocked, cancellationToken);

            if (hasLockedIntake)
                return;
            var clinicId = _tenantContext.GetCurrentClinicId();
            var profile = await IntakeProfilePrefillReader.ReadAsync(_context, patientId, clinicId, cancellationToken);
            profile?.InitializeSource(canonicalState);
            IntakeOutcomePersistence.InitializeEvaluation(canonicalState);
            intake = new IntakeForm
            {
                PatientId = patientId,
                TemplateVersion = "1.0",
                // Canonical invite links are minted separately; store a non-shareable placeholder hash.
                AccessToken = GenerateAccessTokenPlaceholderHash(),
                ResponseJson = SerializeDraft(canonicalState),
                StructuredDataJson = SerializeStructuredData(canonicalState.StructuredData),
                PainMapData = BuildPainMapJson(canonicalState),
                Consents = BuildConsentsJson(canonicalState),
                IsLocked = false,
                ClinicId = clinicId,
                LastModifiedUtc = DateTime.UtcNow,
                ModifiedByUserId = userId,
                SyncState = SyncState.Pending
            };
            _context.IntakeForms.Add(intake);
        }
        else
        {
            if (!IntakeConsentJson.RetainsRecordedRevocations(intake.Consents, BuildConsentsJson(canonicalState)))
                throw new InvalidOperationException(IntakeConsentJson.StaleRevocationMessage);
            var responseJson = await IntakeProfileUpdates.PrepareAsync(
                _context, intake, SerializeDraft(canonicalState), cancellationToken);
            intake.ResponseJson = IntakeEncounterRules.NormalizeResponseIdentity(intake, responseJson);
            if (!IntakeEncounterRules.IsShort(intake))
            {
                intake.StructuredDataJson = SerializeStructuredData(canonicalState.StructuredData);
                intake.PainMapData = BuildPainMapJson(canonicalState);
            }
            intake.Consents = BuildConsentsJson(canonicalState);
            intake.LastModifiedUtc = DateTime.UtcNow;
            intake.ModifiedByUserId = userId;
            intake.SyncState = SyncState.Pending;
        }

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            _context.Entry(intake).State = EntityState.Detached;
            throw new InvalidOperationException(IntakeProfileProvenance.StaleRevisionMessage, ex);
        }
        state.IntakeId = intake.Id;
        state.LastModifiedUtc = intake.LastModifiedUtc;
        state.PatientOutcomes = DeserializeDraft(intake).PatientOutcomes;
    }

    public async Task SubmitAsync(IntakeResponseDraft state, CancellationToken cancellationToken = default)
    {
        if (state.PatientId is null)
            return;

        if (state.EncounterNoteId.HasValue && !state.IntakeId.HasValue)
            throw new InvalidOperationException("Open the intake associated with this note before saving.");

        var canonicalState = _draftCanonicalizer.CreateCanonicalCopy(state);
        var patientId = canonicalState.PatientId ?? state.PatientId.Value;
        var userId = _identityContext.GetCurrentUserId();

        var intake = await _context.IntakeForms
            .Where(f => f.PatientId == patientId && !f.IsLocked &&
                (state.IntakeId.HasValue ? f.Id == state.IntakeId.Value : f.EncounterNoteId == null))
            .OrderByDescending(f => f.LastModifiedUtc)
            .FirstOrDefaultAsync(cancellationToken);

        if (intake is null)
            throw new InvalidOperationException("The selected intake is unavailable or locked.");
        if (await IntakeEncounterRules.ValidateWriteAsync(_context, intake, state.LastModifiedUtc, cancellationToken) is { } problem)
            throw new InvalidOperationException(problem);
        if (!IntakeEncounterRules.HasSupportedResponseVersion(intake, SerializeDraft(canonicalState)))
            throw new InvalidOperationException("The issued questionnaire version must be preserved.");

        var agreements = IntakeDraftPersistence.BuildCanonicalConsentPacket(canonicalState);
        var consentsJson = IntakeConsentJson.Serialize(agreements);
        if (!IntakeConsentJson.RetainsRecordedRevocations(intake.Consents, consentsJson))
            throw new InvalidOperationException(IntakeConsentJson.StaleRevocationMessage);
        if (IntakeConsentJson.IsRevoked(agreements, "hipaaAcknowledged")
            || IntakeConsentJson.IsRevoked(agreements, "treatmentConsentAccepted")
            || IntakeConsentJson.IsRevoked(agreements, "finalAttestationAccepted"))
            throw new InvalidOperationException("A required consent has been revoked. This intake cannot be submitted.");

        canonicalState = JsonSerializer.Deserialize<IntakeResponseDraft>(await IntakeProfileUpdates.PrepareAsync(
            _context, intake, SerializeDraft(canonicalState), cancellationToken), SerializerOptions)!;
        if (!IntakeEncounterRules.IsShort(intake) && !await IntakeDomainProjection.HasCurrentPolicySourcesAsync(
                _context, patientId, intake.ClinicId, canonicalState, cancellationToken))
        {
            throw new InvalidOperationException(IntakeDomainProjection.StalePolicySourceMessage);
        }

        if (IntakeEncounterRules.ValidateSubmission(intake, canonicalState) is { } submissionProblem)
            throw new InvalidOperationException(submissionProblem);

        var nowUtc = DateTime.UtcNow;
        var submittedAtUtc = intake.SubmittedAt ?? nowUtc;

        // Update intake with final submitted state
        var submittedState = new IntakeResponseDraft();
        CopyDraftProperties(canonicalState, submittedState);
        intake.ResponseJson = IntakeDraftPersistence.SerializeSubmittedPersistenceJson(
            submittedState,
            intake.Id,
            patientId,
            submittedAtUtc,
            nowUtc,
            agreements);
        intake.ResponseJson = IntakeEncounterRules.NormalizeResponseIdentity(intake, intake.ResponseJson);
        intake.StructuredDataJson = SerializeStructuredData(submittedState.StructuredData);
        intake.PainMapData = BuildPainMapJson(submittedState);
        intake.Consents = consentsJson;
        intake.SubmittedAt = submittedAtUtc;
        intake.IsLocked = true;
        intake.LastModifiedUtc = nowUtc;
        intake.ModifiedByUserId = userId;
        intake.SyncState = SyncState.Pending;

        // Flush all demographic data back to the Patient record.
        var patient = await _context.Patients
            .FirstOrDefaultAsync(p => p.Id == patientId, cancellationToken);

        if (patient is not null && !IntakeEncounterRules.IsShort(intake))
        {
            canonicalState = IntakeProfileUpdates.ForPatientWrite(canonicalState, patient);
            var name = canonicalState.FullName?.Trim() ?? string.Empty;
            var spaceIndex = name.IndexOf(' ');
            if (!string.IsNullOrWhiteSpace(name)
                && !string.Equals(name, $"{patient.FirstName} {patient.LastName}".Trim(), StringComparison.Ordinal))
            {
                patient.FirstName = spaceIndex > 0 ? name[..spaceIndex].Trim() : name;
                patient.LastName = spaceIndex > 0 ? name[(spaceIndex + 1)..].Trim() : string.Empty;
            }

            if (canonicalState.DateOfBirth.HasValue)
                patient.DateOfBirth = canonicalState.DateOfBirth.Value;

            patient.Email = canonicalState.EmailAddress?.Trim() ?? patient.Email;
            patient.Phone = canonicalState.PhoneNumber?.Trim() ?? patient.Phone;
            patient.AddressLine1 = canonicalState.AddressLine1?.Trim() ?? patient.AddressLine1;
            patient.AddressLine2 = canonicalState.AddressLine2?.Trim() ?? patient.AddressLine2;
            patient.City = canonicalState.City?.Trim() ?? patient.City;
            patient.State = canonicalState.StateOrProvince?.Trim() ?? patient.State;
            patient.ZipCode = canonicalState.PostalCode?.Trim() ?? patient.ZipCode;
            patient.EmergencyContactName = canonicalState.EmergencyContactName?.Trim() ?? patient.EmergencyContactName;
            patient.EmergencyContactPhone = canonicalState.EmergencyContactPhone?.Trim() ?? patient.EmergencyContactPhone;
            patient.ReferringPhysician = canonicalState.ReferringDoctorName?.Trim() ?? patient.ReferringPhysician;
            var npi = canonicalState.ReferringDoctorNpi?.Trim();
            if (!string.IsNullOrWhiteSpace(npi) && npi.Length == 10 && npi.All(char.IsDigit))
            {
                patient.PhysicianNpi = npi;
            }

            if (HasSubmittedPayerInfo(canonicalState))
            {
                patient.PayerInfoJson = BuildMergedPayerInfoJson(patient.PayerInfoJson, canonicalState);
            }
            var canonicalConsent = IntakeDraftPersistence.BuildCanonicalConsentPacket(canonicalState);
            patient.ConsentSigned = canonicalConsent.HipaaAcknowledged == true;
            if (canonicalConsent.HipaaAcknowledged == true && patient.ConsentSignedDate is null)
                patient.ConsentSignedDate = DateTime.UtcNow;
            patient.LastModifiedUtc = DateTime.UtcNow;
            patient.ModifiedByUserId = userId;
            patient.SyncState = SyncState.Pending;
            await IntakeDomainProjection.UpsertAsync(_context, patient, canonicalState, userId, cancellationToken);
        }

        try { await _context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new InvalidOperationException(IntakeProfileUpdates.RefreshMessage, ex);
        }
        state.IntakeId = intake.Id;
        state.LastModifiedUtc = intake.LastModifiedUtc;
    }

    public async Task<IntakeResponseDraft> MarkReviewedAsync(Guid intakeId, CancellationToken cancellationToken = default)
    {
        var intake = await _context.IntakeForms
            .FirstOrDefaultAsync(form => form.Id == intakeId, cancellationToken)
            ?? throw new InvalidOperationException($"Intake {intakeId} not found.");

        if (!intake.IsLocked || !intake.SubmittedAt.HasValue)
        {
            throw new InvalidOperationException("Intake must be submitted and locked before it can be reviewed.");
        }

        if (!intake.ReviewedAtUtc.HasValue)
        {
            var nowUtc = DateTime.UtcNow;
            intake.ReviewedAtUtc = nowUtc;
            intake.ReviewedByUserId = _identityContext.GetCurrentUserId();
            intake.LastModifiedUtc = nowUtc;
            intake.ModifiedByUserId = intake.ReviewedByUserId.Value;
            intake.SyncState = SyncState.Pending;
            await _context.SaveChangesAsync(cancellationToken);
        }

        return DeserializeDraft(intake);
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    private static void CopyDraftProperties(IntakeResponseDraft source, IntakeResponseDraft target)
    {
        target.IntakeId = source.IntakeId;
        target.PatientId = source.PatientId;
        target.EncounterNoteId = source.EncounterNoteId;
        target.QuestionnaireDefinitionId = source.QuestionnaireDefinitionId;
        target.VisitQuestionnaire = source.VisitQuestionnaire;
        target.PatientOutcomes = source.PatientOutcomes;
        target.EncounterIsReEvaluation = source.EncounterIsReEvaluation;
        target.IntakeFlowVersion = source.IntakeFlowVersion;
        target.PrefilledPrimaryPolicyId = source.PrefilledPrimaryPolicyId;
        target.PrefilledPrimaryVisitLimitType = source.PrefilledPrimaryVisitLimitType;
        target.PrimaryVisitLimitCleared = source.PrimaryVisitLimitCleared;
        target.ProfileSourceRevision = source.ProfileSourceRevision;
        target.PrefilledSecondaryPolicyId = source.PrefilledSecondaryPolicyId;
        target.PrefilledPrimaryPolicyModifiedUtc = source.PrefilledPrimaryPolicyModifiedUtc;
        target.PrefilledSecondaryPolicyModifiedUtc = source.PrefilledSecondaryPolicyModifiedUtc;
        target.PrefilledPrimaryLegacyPayerFingerprint = source.PrefilledPrimaryLegacyPayerFingerprint;
        target.PrefilledSecondaryLegacyPayerFingerprint = source.PrefilledSecondaryLegacyPayerFingerprint;
        target.ProfilePrefillSourceModifiedUtc = source.ProfilePrefillSourceModifiedUtc;
        target.PrefilledDemographics = source.PrefilledDemographics;
        target.OmitPrimaryPolicy = source.OmitPrimaryPolicy;
        target.OmitSecondaryPolicy = source.OmitSecondaryPolicy;
        target.CurrentStep = source.CurrentStep;
        target.ConsentPacket = IntakeDraftPersistence.CloneConsentPacket(source.ConsentPacket);
        target.HipaaAcknowledged = source.HipaaAcknowledged;
        target.ConsentToTreatAcknowledged = source.ConsentToTreatAcknowledged;
        target.TermsOfServiceAccepted = source.TermsOfServiceAccepted;
        target.AccuracyConfirmed = source.AccuracyConfirmed;
        target.RevokeHipaaPrivacyNotice = source.RevokeHipaaPrivacyNotice;
        target.RevokeTreatmentConsent = source.RevokeTreatmentConsent;
        target.RevokeMarketingCommunications = source.RevokeMarketingCommunications;
        target.RevokePhiRelease = source.RevokePhiRelease;
        target.AllowPhoneCalls = source.AllowPhoneCalls;
        target.AllowTextMessages = source.AllowTextMessages;
        target.AllowEmailMessages = source.AllowEmailMessages;
        target.DryNeedlingEligible = source.DryNeedlingEligible;
        target.PelvicFloorTherapyEligible = source.PelvicFloorTherapyEligible;
        target.PhiReleaseAuthorized = source.PhiReleaseAuthorized;
        target.BillingConsentAuthorized = source.BillingConsentAuthorized;
        target.FullName = source.FullName;
        target.DateOfBirth = source.DateOfBirth;
        target.SexAtBirth = source.SexAtBirth;
        target.EmailAddress = source.EmailAddress;
        target.PhoneNumber = source.PhoneNumber;
        target.AddressLine1 = source.AddressLine1;
        target.AddressLine2 = source.AddressLine2;
        target.City = source.City;
        target.StateOrProvince = source.StateOrProvince;
        target.PostalCode = source.PostalCode;
        target.EmergencyContactName = source.EmergencyContactName;
        target.EmergencyContactPhone = source.EmergencyContactPhone;
        target.PrimaryDoctorName = source.PrimaryDoctorName;
        target.PrimaryDoctorPhone = source.PrimaryDoctorPhone;
        target.ReferringDoctorName = source.ReferringDoctorName;
        target.ReferringDoctorNpi = source.ReferringDoctorNpi;
        target.ReferringDoctorPhone = source.ReferringDoctorPhone;
        target.InsuranceCompanyName = source.InsuranceCompanyName;
        target.MemberOrPolicyNumber = source.MemberOrPolicyNumber;
        target.GroupNumber = source.GroupNumber;
        target.TotalVisitLimit = source.TotalVisitLimit;
        target.PayerType = source.PayerType;
        target.InsuranceCoverageType = source.InsuranceCoverageType;
        target.SecondaryInsuranceCompanyName = source.SecondaryInsuranceCompanyName;
        target.SecondaryMemberOrPolicyNumber = source.SecondaryMemberOrPolicyNumber;
        target.SecondaryGroupNumber = source.SecondaryGroupNumber;
        target.AdjusterName = source.AdjusterName;
        target.AdjusterPhone = source.AdjusterPhone;
        target.AdjusterEmail = source.AdjusterEmail;
        target.AdjusterFax = source.AdjusterFax;
        target.HasCurrentMedications = source.HasCurrentMedications;
        target.HasOtherMedicalConditions = source.HasOtherMedicalConditions;
        target.UsesAssistiveDevices = source.UsesAssistiveDevices;
        target.HasPreviousSurgeriesOrInjuries = source.HasPreviousSurgeriesOrInjuries;
        target.MedicalHistoryNotes = source.MedicalHistoryNotes;
        target.CurrentLevelOfFunction = source.CurrentLevelOfFunction;
        target.FunctionalLimitations = source.FunctionalLimitations;
        target.SelectedBodyRegion = source.SelectedBodyRegion;
        target.PainSeverityScore = source.PainSeverityScore;
        target.PainDetailDrafts = source.PainDetailDrafts
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        target.StructuredData = CloneStructuredData(source.StructuredData);
        target.SelectedComorbidities = source.SelectedComorbidities.ToHashSet(StringComparer.OrdinalIgnoreCase);
        target.SelectedAssistiveDevices = source.SelectedAssistiveDevices.ToHashSet(StringComparer.OrdinalIgnoreCase);
        target.SelectedLivingSituations = source.SelectedLivingSituations.ToHashSet(StringComparer.OrdinalIgnoreCase);
        target.SelectedHouseLayoutOptions = source.SelectedHouseLayoutOptions.ToHashSet(StringComparer.OrdinalIgnoreCase);
        target.RecommendedOutcomeMeasures = source.RecommendedOutcomeMeasures.ToHashSet(StringComparer.OrdinalIgnoreCase);
        target.AssignedOutcomeMeasures = source.AssignedOutcomeMeasures.Select(CloneAssignedOutcomeMeasure).ToList();
        target.InitialOutcomeMeasureReports = source.InitialOutcomeMeasureReports.Select(CloneInitialOutcomeMeasureReport).ToList();
        target.PainSeverityProvided = source.PainSeverityProvided;
        target.IsSubmitted = source.IsSubmitted;
        target.IsLocked = source.IsLocked;
        target.SubmittedAt = source.SubmittedAt;
        target.ReviewedAtUtc = source.ReviewedAtUtc;
        target.ReviewedByUserId = source.ReviewedByUserId;
        target.LastModifiedUtc = source.LastModifiedUtc;
    }

    private async Task<IntakeResponseDraft> WithProfilePrefillAsync(IntakeForm intake, CancellationToken cancellationToken)
    {
        var draft = DeserializeDraft(intake);
        if (!draft.IsLocked && !draft.IsSubmitted)
        {
            draft.ProfilePrefill = await IntakeProfilePrefillReader.ReadAsync(_context, intake.PatientId, intake.ClinicId, cancellationToken);
        }
        return draft;
    }

    private IntakeResponseDraft DeserializeDraft(IntakeForm intake)
    {
        var draft = DeserializeDraft(intake.ResponseJson, intake.StructuredDataJson, intake.PatientId);
        // The written-revocation endpoint updates Consents independently of the response snapshot.
        if (IntakeConsentJson.TryParse(intake.Consents, out var recorded, out _) && recorded.HasRevocationHistory)
        {
            draft.ConsentPacket = recorded;
            IntakeDraftPersistence.HydrateConsentConvenienceFields(draft);
        }
        draft.IntakeId = intake.Id;
        draft.EncounterNoteId = intake.EncounterNoteId;
        draft.QuestionnaireDefinitionId = intake.QuestionnaireDefinitionId;
        draft.EncounterIsReEvaluation = intake.EncounterIsReEvaluation;
        draft.IsLocked = intake.IsLocked;
        draft.IsSubmitted = intake.SubmittedAt.HasValue;
        draft.SubmittedAt = intake.SubmittedAt;
        draft.ReviewedAtUtc = intake.ReviewedAtUtc;
        draft.ReviewedByUserId = intake.ReviewedByUserId;
        draft.LastModifiedUtc = intake.LastModifiedUtc;
        return draft;
    }

    private IntakeResponseDraft DeserializeDraft(string json, string? structuredDataJson, Guid patientId)
    {
        try
        {
            var draft = JsonSerializer.Deserialize<IntakeResponseDraft>(json, SerializerOptions);
            if (draft is not null)
            {
                draft.PatientId = patientId;
                IntakeDraftPersistence.HydratePainSeverityDocumentationFlag(draft, json);
                if (IntakeStructuredDataJson.TryParse(structuredDataJson, out var structuredData, out _))
                {
                    draft.StructuredData = structuredData;
                }

                return _draftCanonicalizer.CreateCanonicalCopy(draft);
            }
        }
        catch { /* fall through */ }

        var fallback = new IntakeResponseDraft { PatientId = patientId };
        if (IntakeStructuredDataJson.TryParse(structuredDataJson, out var fallbackStructuredData, out _))
        {
            fallback.StructuredData = fallbackStructuredData;
        }

        return _draftCanonicalizer.CreateCanonicalCopy(fallback);
    }

    private static string SerializeDraft(IntakeResponseDraft state)
        => IntakeDraftPersistence.SerializePersistenceJson(state);

    private static string? SerializeStructuredData(IntakeStructuredDataDto? structuredData)
        => structuredData is null ? null : IntakeStructuredDataJson.Serialize(structuredData);

    private IntakeResponseDraft Clone(IntakeResponseDraft state)
    {
        var draft = new IntakeResponseDraft();
        CopyDraftProperties(state, draft);
        draft.IntakeId = state.IntakeId;
        draft.PatientId = state.PatientId;
        return _draftCanonicalizer.CreateCanonicalCopy(draft);
    }

    private string BuildPainMapJson(IntakeResponseDraft state)
    {
        if (state.StructuredData is not null)
        {
            return IntakeStructuredDataJson.BuildPainMapProjectionJson(state.StructuredData, _intakeReferenceData);
        }

        var payload = new
        {
            selectedBodyRegion = state.SelectedBodyRegion,
            selectedRegions = state.PainDetailDrafts.Keys.ToArray()
        };

        return JsonSerializer.Serialize(payload, SerializerOptions);
    }

    private static IntakeStructuredDataDto? CloneStructuredData(IntakeStructuredDataDto? structuredData)
    {
        if (structuredData is null)
        {
            return null;
        }

        var json = IntakeStructuredDataJson.Serialize(structuredData);
        return IntakeStructuredDataJson.TryParse(json, out var clone, out _)
            ? clone
            : new IntakeStructuredDataDto();
    }

    private static AssignedOutcomeMeasureDraft CloneAssignedOutcomeMeasure(AssignedOutcomeMeasureDraft source)
    {
        return new AssignedOutcomeMeasureDraft
        {
            BodyPartId = source.BodyPartId,
            BodyPartLabel = source.BodyPartLabel,
            CanonicalBodyPart = source.CanonicalBodyPart,
            Laterality = source.Laterality,
            MeasureAbbreviation = source.MeasureAbbreviation,
            MeasureFullName = source.MeasureFullName,
            ReferenceVersion = source.ReferenceVersion,
            IsPrimary = source.IsPrimary,
            RequiresClinicalConfirmation = source.RequiresClinicalConfirmation
        };
    }

    private static InitialOutcomeMeasureReportDraft CloneInitialOutcomeMeasureReport(InitialOutcomeMeasureReportDraft source)
    {
        return new InitialOutcomeMeasureReportDraft
        {
            AssignedMeasureAbbreviation = source.AssignedMeasureAbbreviation,
            PatientEnteredMeasureName = source.PatientEnteredMeasureName,
            ScoreText = source.ScoreText,
            CompletedDate = source.CompletedDate,
            Notes = source.Notes,
            Skipped = source.Skipped
        };
    }

    private static string BuildPayerInfoJson(IntakeResponseDraft state)
    {
        var payerInfo = new
        {
            PayerType = state.PayerType,
            ProviderType = state.PayerType,
            InsuranceCompanyName = state.InsuranceCompanyName,
            MemberOrPolicyNumber = state.MemberOrPolicyNumber,
            MemberIdPolicyNumber = state.MemberOrPolicyNumber,
            GroupNumber = state.GroupNumber,
            CoverageType = state.InsuranceCoverageType,
            InsurancePriority = state.InsuranceCoverageType,
            SecondaryInsuranceCompanyName = state.SecondaryInsuranceCompanyName,
            SecondaryMemberOrPolicyNumber = state.SecondaryMemberOrPolicyNumber,
            SecondaryMemberIdPolicyNumber = state.SecondaryMemberOrPolicyNumber,
            SecondaryGroupNumber = state.SecondaryGroupNumber,
            AdjusterName = state.AdjusterName,
            AdjusterPhone = state.AdjusterPhone,
            AdjusterEmail = state.AdjusterEmail,
            AdjusterFax = state.AdjusterFax
        };
        return JsonSerializer.Serialize(payerInfo, SerializerOptions);
    }

    private static string BuildMergedPayerInfoJson(string? existingPayerInfoJson, IntakeResponseDraft state)
    {
        var merged = ParsePayerInfoObject(existingPayerInfoJson);
        var payerType = TrimOrNull(state.PayerType) ?? GetPayerInfoValue(merged, "payerType", "providerType");
        var insuranceCompanyName = TrimOrNull(state.InsuranceCompanyName) ?? GetPayerInfoValue(merged, "insuranceCompanyName");
        var memberOrPolicyNumber = TrimOrNull(state.MemberOrPolicyNumber) ?? GetPayerInfoValue(merged, "memberOrPolicyNumber", "memberIdPolicyNumber");
        var groupNumber = TrimOrNull(state.GroupNumber) ?? GetPayerInfoValue(merged, "groupNumber");
        var coverageType = TrimOrNull(state.InsuranceCoverageType) ?? GetPayerInfoValue(merged, "coverageType", "insurancePriority");
        var secondaryInsuranceCompanyName = TrimOrNull(state.SecondaryInsuranceCompanyName) ?? GetPayerInfoValue(merged, "secondaryInsuranceCompanyName");
        var secondaryMemberOrPolicyNumber = TrimOrNull(state.SecondaryMemberOrPolicyNumber) ?? GetPayerInfoValue(merged, "secondaryMemberOrPolicyNumber", "secondaryMemberIdPolicyNumber");
        var secondaryGroupNumber = TrimOrNull(state.SecondaryGroupNumber) ?? GetPayerInfoValue(merged, "secondaryGroupNumber");
        var adjusterName = TrimOrNull(state.AdjusterName) ?? GetPayerInfoValue(merged, "adjusterName");
        var adjusterPhone = TrimOrNull(state.AdjusterPhone) ?? GetPayerInfoValue(merged, "adjusterPhone");
        var adjusterEmail = TrimOrNull(state.AdjusterEmail) ?? GetPayerInfoValue(merged, "adjusterEmail");
        var adjusterFax = TrimOrNull(state.AdjusterFax) ?? GetPayerInfoValue(merged, "adjusterFax");

        SetPayerInfoValue(merged, "payerType", payerType);
        SetPayerInfoValue(merged, "providerType", payerType);
        SetPayerInfoValue(merged, "insuranceCompanyName", insuranceCompanyName);
        SetPayerInfoValue(merged, "memberOrPolicyNumber", memberOrPolicyNumber);
        SetPayerInfoValue(merged, "memberIdPolicyNumber", memberOrPolicyNumber);
        SetPayerInfoValue(merged, "groupNumber", groupNumber);
        if (state.PrimaryVisitLimitCleared || !string.IsNullOrWhiteSpace(state.TotalVisitLimit))
        {
            SetPayerInfoValue(merged, "totalVisitLimit", TrimOrNull(state.TotalVisitLimit));
            if (state.PrefilledPrimaryVisitLimitType is { } limitType)
                SetPayerInfoValue(merged, "visitLimitType", limitType);
        }
        SetPayerInfoValue(merged, "coverageType", coverageType);
        SetPayerInfoValue(merged, "insurancePriority", coverageType);
        SetPayerInfoValue(merged, "secondaryInsuranceCompanyName", secondaryInsuranceCompanyName);
        SetPayerInfoValue(merged, "secondaryMemberOrPolicyNumber", secondaryMemberOrPolicyNumber);
        SetPayerInfoValue(merged, "secondaryMemberIdPolicyNumber", secondaryMemberOrPolicyNumber);
        SetPayerInfoValue(merged, "secondaryGroupNumber", secondaryGroupNumber);
        SetPayerInfoValue(merged, "adjusterName", adjusterName);
        SetPayerInfoValue(merged, "adjusterPhone", adjusterPhone);
        SetPayerInfoValue(merged, "adjusterEmail", adjusterEmail);
        SetPayerInfoValue(merged, "adjusterFax", adjusterFax);

        return merged.ToJsonString(SerializerOptions);
    }

    private static JsonObject ParsePayerInfoObject(string? payerInfoJson)
    {
        if (string.IsNullOrWhiteSpace(payerInfoJson))
        {
            return new JsonObject();
        }

        try
        {
            return JsonNode.Parse(payerInfoJson) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    private static string? GetPayerInfoValue(JsonObject payerInfo, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            var existingPropertyName = FindPayerInfoPropertyName(payerInfo, propertyName);
            if (existingPropertyName is null || !payerInfo.TryGetPropertyValue(existingPropertyName, out var node) || node is null)
            {
                continue;
            }

            if (node is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var stringValue))
            {
                var normalized = TrimOrNull(stringValue);
                if (normalized is not null)
                {
                    return normalized;
                }
                continue;
            }

            var fallbackValue = TrimOrNull(node.ToString());
            if (fallbackValue is not null)
            {
                return fallbackValue;
            }
        }

        return null;
    }

    private static void SetPayerInfoValue(JsonObject payerInfo, string propertyName, string? value)
    {
        var existingPropertyName = FindPayerInfoPropertyName(payerInfo, propertyName);
        var targetPropertyName = existingPropertyName ?? propertyName;

        foreach (var candidatePropertyName in payerInfo.Select(property => property.Key).Where(key => !string.Equals(key, targetPropertyName, StringComparison.Ordinal) && string.Equals(key, propertyName, StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            payerInfo.Remove(candidatePropertyName);
        }

        payerInfo[targetPropertyName] = value is null ? null : JsonValue.Create(value);
    }

    private static string? FindPayerInfoPropertyName(JsonObject payerInfo, string propertyName)
    {
        return payerInfo.Select(property => property.Key)
            .FirstOrDefault(key => string.Equals(key, propertyName, StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasSubmittedPayerInfo(IntakeResponseDraft state) =>
        state.PrimaryVisitLimitCleared
        || !string.IsNullOrWhiteSpace(state.TotalVisitLimit)
        || !string.IsNullOrWhiteSpace(state.PayerType)
        || !string.IsNullOrWhiteSpace(state.InsuranceCompanyName)
        || !string.IsNullOrWhiteSpace(state.MemberOrPolicyNumber)
        || !string.IsNullOrWhiteSpace(state.GroupNumber)
        || !string.IsNullOrWhiteSpace(state.InsuranceCoverageType)
        || !string.IsNullOrWhiteSpace(state.SecondaryInsuranceCompanyName)
        || !string.IsNullOrWhiteSpace(state.SecondaryMemberOrPolicyNumber)
        || !string.IsNullOrWhiteSpace(state.SecondaryGroupNumber)
        || !string.IsNullOrWhiteSpace(state.AdjusterName)
        || !string.IsNullOrWhiteSpace(state.AdjusterPhone)
        || !string.IsNullOrWhiteSpace(state.AdjusterEmail)
        || !string.IsNullOrWhiteSpace(state.AdjusterFax);

    private static string? TrimOrNull(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string BuildConsentsJson(IntakeResponseDraft state)
    {
        var canonicalConsent = IntakeDraftPersistence.BuildCanonicalConsentPacket(state);
        return IntakeConsentJson.Serialize(canonicalConsent);
    }

    private static string GenerateAccessTokenPlaceholderHash()
    {
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

}
