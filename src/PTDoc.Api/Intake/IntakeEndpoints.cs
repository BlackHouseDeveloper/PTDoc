using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PTDoc.Api.RequestParsing;
using PTDoc.Application.Compliance;
using PTDoc.Application.DTOs;
using PTDoc.Application.Identity;
using PTDoc.Application.Intake;
using PTDoc.Application.ReferenceData;
using PTDoc.Application.Services;
using PTDoc.Application.Sync;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Data;
using PTDoc.Infrastructure.Services;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PTDoc.Api.Intake;

/// <summary>
/// Endpoints for patient intake responses.
/// Supports tenant scoping and locking after evaluation.
/// Sprint O: TDD §6.2 Intake APIs
/// Sprint P: RBAC enforcement — separate read/write policies.
/// </summary>
public static class IntakeEndpoints
{
    private static readonly JsonSerializerOptions DraftSerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static void MapIntakeEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/intake")
            .WithTags("Intake");

        group.MapPost("/", CreateIntake)
            .WithName("CreateIntake")
            .WithSummary("Create an intake response for a patient")
            .RequireAuthorization(AuthorizationPolicies.IntakeWrite);

        group.MapPost("/drafts/{patientId:guid}", EnsureDraft)
            .WithName("EnsureIntakeDraft")
            .WithSummary("Ensure an unlocked intake draft exists for a patient")
            .RequireAuthorization(AuthorizationPolicies.IntakeWrite);

        group.MapGet("/patient/{patientId:guid}/note/{noteId:guid}", GetForNote)
            .WithName("GetEncounterIntake")
            .RequireAuthorization(AuthorizationPolicies.IntakeRead);

        group.MapGet("/patients/eligible", ListEligiblePatients)
            .WithName("ListEligibleIntakePatients")
            .WithSummary("List patients that can be used in intake and send-intake workflows")
            .RequireAuthorization(AuthorizationPolicies.IntakeRead);

        group.MapGet("/{id:guid}", GetIntake)
            .WithName("GetIntake")
            .WithSummary("Get an intake response by ID")
            .RequireAuthorization(AuthorizationPolicies.IntakeRead);

        group.MapGet("/patient/{patientId:guid}/draft", GetDraftByPatient)
            .WithName("GetPatientDraftIntake")
            .WithSummary("Get most recent intake draft for a patient")
            .RequireAuthorization(AuthorizationPolicies.IntakeRead);

        group.MapGet("/patient/{patientId:guid}/latest", GetLatestByPatient)
            .WithName("GetPatientLatestIntake")
            .WithSummary("Get latest intake record for a patient, including submitted or locked records")
            .RequireAuthorization(AuthorizationPolicies.IntakeRead);

        group.MapPut("/{id:guid}", UpdateIntake)
            .WithName("UpdateIntake")
            .WithSummary("Update an existing intake draft")
            .RequireAuthorization(AuthorizationPolicies.IntakeWrite);

        group.MapPost("/{id:guid}/submit", SubmitIntake)
            .WithName("SubmitIntake")
            .WithSummary("Submit and lock an intake response")
            .RequireAuthorization(AuthorizationPolicies.IntakeRead);

        group.MapPost("/{id:guid}/lock", LockIntake)
            .WithName("LockIntake")
            .WithSummary("Lock an intake response")
            .RequireAuthorization(AuthorizationPolicies.IntakeWrite);

        group.MapPost("/{id:guid}/review", ReviewIntake)
            .WithName("ReviewIntake")
            .WithSummary("Record a clinician review event for a submitted intake response")
            .RequireAuthorization(AuthorizationPolicies.ClinicalStaff);

        group.MapPost("/{id:guid}/consents/revoke", RevokeIntakeConsents)
            .WithName("RevokeIntakeConsents")
            .WithSummary("Apply one or more written consent revocations to an intake response")
            .RequireAuthorization(AuthorizationPolicies.IntakeWrite);

        group.MapGet("/{id:guid}/consents/revocations", GetIntakeConsentRevocations)
            .WithName("GetIntakeConsentRevocations")
            .WithSummary("Get intake consent revocation state and recent revocation audit entries")
            .RequireAuthorization(AuthorizationPolicies.IntakeRead);

        group.MapGet("/{id:guid}/consents/revocations/timeline", GetIntakeConsentRevocationTimeline)
            .WithName("GetIntakeConsentRevocationTimeline")
            .WithSummary("Get paged intake consent revocation audit timeline")
            .RequireAuthorization(AuthorizationPolicies.IntakeRead);

        group.MapGet("/{id:guid}/communications/eligibility", GetIntakeCommunicationConsentEligibility)
            .WithName("GetIntakeCommunicationConsentEligibility")
            .WithSummary("Get current communication channel eligibility derived from intake consents")
            .RequireAuthorization(AuthorizationPolicies.IntakeRead);

        group.MapGet("/{id:guid}/specialty-consents/eligibility", GetIntakeSpecialtyConsentEligibility)
            .WithName("GetIntakeSpecialtyConsentEligibility")
            .WithSummary("Get current specialty treatment eligibility derived from intake consents")
            .RequireAuthorization(AuthorizationPolicies.IntakeRead);

        group.MapGet("/{id:guid}/phi-release/eligibility", GetIntakePhiReleaseEligibility)
            .WithName("GetIntakePhiReleaseEligibility")
            .WithSummary("Get PHI release authorization eligibility derived from intake consents")
            .RequireAuthorization(AuthorizationPolicies.IntakeRead);

        group.MapGet("/{id:guid}/credit-card-authorization/eligibility", GetIntakeCreditCardAuthorizationEligibility)
            .WithName("GetIntakeCreditCardAuthorizationEligibility")
            .WithSummary("Get credit card authorization eligibility derived from intake consents")
            .RequireAuthorization(AuthorizationPolicies.IntakeRead);

        group.MapGet("/{id:guid}/consents/completeness", GetIntakeConsentCompleteness)
            .WithName("GetIntakeConsentCompleteness")
            .WithSummary("Evaluate whether all required consents are present and not revoked")
            .RequireAuthorization(AuthorizationPolicies.IntakeRead);
    }

    // POST /api/v1/intake
    private static async Task<IResult> CreateIntake(
        [FromBody] CreateIntakeRequest request,
        [FromServices] ApplicationDbContext db,
        [FromServices] ITenantContextAccessor tenantContext,
        [FromServices] IIdentityContextAccessor identityContext,
        [FromServices] IIntakeReferenceDataCatalogService intakeReferenceData,
        [FromServices] ISyncEngine syncEngine,
        CancellationToken cancellationToken)
    {
        if (request.PatientId == Guid.Empty)
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                { nameof(request.PatientId), ["PatientId is required."] }
            });

        if (!TryResolveStructuredData(
                request.StructuredData,
                request.PainMapData,
                existingStructuredDataJson: null,
                intakeReferenceData,
                out var painMapData,
                out var structuredDataJson,
                out var createStructuredDataProblem))
        {
            return createStructuredDataProblem!;
        }

        if (!TryNormalizeConsents(
                ResolveConsentJson(request.Consents, request.ConsentPacket),
                requireHipaaAcknowledgement: false,
                out var consents,
                out _,
                out var createValidationProblem))
            return createValidationProblem!;

        // Verify the patient exists and is visible to this tenant
        var patientExists = await db.Patients
            .AsNoTracking()
            .AnyAsync(p => p.Id == request.PatientId, cancellationToken);

        if (!patientExists)
            return Results.NotFound(new { error = $"Patient {request.PatientId} not found." });

        var clinicId = tenantContext.GetCurrentClinicId();
        var profile = await IntakeProfilePrefillReader.ReadAsync(db, request.PatientId, clinicId, cancellationToken);
        if (profile is null) return Results.NotFound();
        string responseJson;
        try
        {
            responseJson = profile.ApplyToNewResponseJson(request.ResponseJson);
            responseJson = IntakeOutcomePersistence.InitializeEvaluationJson(responseJson,
                string.IsNullOrWhiteSpace(structuredDataJson) ? null
                    : JsonSerializer.Deserialize<IntakeStructuredDataDto>(structuredDataJson, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }
        catch (JsonException)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                [nameof(request.ResponseJson)] = ["Intake response must be a valid JSON object."]
            });
        }
        var userId = identityContext.GetCurrentUserId();

        // Generate a cryptographically secure token and store its SHA-256 hash.
        // The raw token can be shared with the patient to access the self-completion form.
        var rawTokenBytes = RandomNumberGenerator.GetBytes(32);
        var rawToken = Convert.ToHexString(rawTokenBytes).ToLowerInvariant(); // 64-char hex
        var tokenHash = HashToken(rawToken);

        var intake = new IntakeForm
        {
            PatientId = request.PatientId,
            PainMapData = painMapData,
            Consents = consents,
            ResponseJson = responseJson,
            StructuredDataJson = structuredDataJson,
            TemplateVersion = request.TemplateVersion,
            IsLocked = false,
            AccessToken = tokenHash, // SHA-256 hash of the raw token
            ClinicId = clinicId,
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = userId,
            SyncState = SyncState.Pending
        };

        db.IntakeForms.Add(intake);
        await db.SaveChangesAsync(cancellationToken);
        await syncEngine.EnqueueAsync("IntakeForm", intake.Id, SyncOperation.Create, cancellationToken);

        return Results.Created($"/api/v1/intake/{intake.Id}", ToResponse(intake));
    }

    // GET /api/v1/intake/{id}
    private static async Task<IResult> GetIntake(
        Guid id,
        [FromServices] ApplicationDbContext db,
        CancellationToken cancellationToken)
    {
        var intake = await db.IntakeForms
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.Id == id, cancellationToken);

        if (intake is null)
            return Results.NotFound(new { error = $"Intake {id} not found." });

        return Results.Ok(await ToResponseWithProfileAsync(intake, db, cancellationToken));
    }

    // GET /api/v1/intake/patient/{patientId}/draft
    private static async Task<IResult> GetDraftByPatient(
        Guid patientId,
        [FromServices] ApplicationDbContext db,
        CancellationToken cancellationToken)
    {
        var intake = await db.IntakeForms
            .AsNoTracking()
            .Where(f => f.PatientId == patientId && f.EncounterNoteId == null && !f.IsLocked)
            .OrderByDescending(f => f.LastModifiedUtc)
            .FirstOrDefaultAsync(cancellationToken);

        if (intake is null)
            return Results.NotFound(new { error = $"No intake draft found for patient {patientId}." });

        return Results.Ok(await ToResponseWithProfileAsync(intake, db, cancellationToken));
    }

    // GET /api/v1/intake/patient/{patientId}/latest
    private static async Task<IResult> GetLatestByPatient(
        Guid patientId,
        [FromServices] ApplicationDbContext db,
        CancellationToken cancellationToken)
    {
        var intake = await db.IntakeForms
            .AsNoTracking()
            .Where(f => f.PatientId == patientId && f.EncounterNoteId == null)
            .OrderByDescending(f => f.SubmittedAt ?? f.LastModifiedUtc)
            .ThenByDescending(f => f.LastModifiedUtc)
            .ThenByDescending(f => f.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (intake is null)
            return Results.NotFound(new { error = $"No intake record found for patient {patientId}." });

        return Results.Ok(await ToResponseWithProfileAsync(intake, db, cancellationToken));
    }

    private static async Task<IResult> GetForNote(
        Guid patientId, Guid noteId, ApplicationDbContext db,
        IIdentityContextAccessor identityContext, IPatientContextAccessor patientContext,
        CancellationToken cancellationToken)
    {
        if (string.Equals(identityContext.GetCurrentUserRole(), Roles.Patient, StringComparison.Ordinal)
            && patientContext.GetCurrentPatientId() != patientId)
        {
            return Results.Forbid();
        }

        var intake = await db.IntakeForms.AsNoTracking()
            .FirstOrDefaultAsync(form => form.PatientId == patientId && form.EncounterNoteId == noteId, cancellationToken);
        return intake is null ? Results.NotFound() : Results.Ok(await ToResponseWithProfileAsync(intake, db, cancellationToken));
    }

    // POST /api/v1/intake/drafts/{patientId}
    private static async Task<IResult> EnsureDraft(
        Guid patientId,
        [FromBody] EnsureIntakeDraftRequest? request,
        [FromServices] IIntakeService intakeService,
        [FromServices] ApplicationDbContext db,
        [FromServices] IIntakeReferenceDataCatalogService intakeReferenceData,
        CancellationToken cancellationToken)
    {
        // Validate override fields upfront so callers get a 400 before a draft is created,
        // consistent with CreateIntake/UpdateIntake, and to avoid orphaned drafts with partial data.
        string? resolvedPainMapData = null;
        string? resolvedStructuredDataJson = null;
        string? resolvedConsents = null;

        if (request is not null)
        {
            if (!TryResolveStructuredData(
                    request.StructuredData,
                    request.PainMapData,
                    existingStructuredDataJson: null,
                    intakeReferenceData,
                    out var painMapData,
                    out var structuredDataJson,
                    out var structuredDataValidationProblem))
            {
                return structuredDataValidationProblem!;
            }

            resolvedPainMapData = painMapData;
            resolvedStructuredDataJson = structuredDataJson;

            if (!TryNormalizeConsents(
                    ResolveConsentJson(request.Consents, request.ConsentPacket),
                    requireHipaaAcknowledgement: false,
                    out var consents,
                    out _,
                    out var consentsValidationProblem))
            {
                return consentsValidationProblem!;
            }

            resolvedConsents = consents;
        }

        var seedDraft = ToSeedDraft(request, patientId);
        var result = await intakeService.EnsureDraftAsync(patientId, seedDraft, cancellationToken);

        if (result.Status == IntakeEnsureDraftStatus.PatientNotFound)
        {
            return Results.NotFound(new { error = result.ErrorMessage ?? $"Patient {patientId} not found." });
        }

        if (result.Status == IntakeEnsureDraftStatus.Locked)
        {
            return Results.Conflict(new { error = result.ErrorMessage ?? "Intake is locked for this patient and a new draft cannot be created." });
        }

        var intakeId = result.Draft?.IntakeId;
        if (!intakeId.HasValue)
        {
            return Results.Problem("Intake draft was ensured but no intake identifier was returned.", statusCode: 500);
        }

        // For a newly created draft, apply the pre-validated override fields.
        if (result.Status == IntakeEnsureDraftStatus.Created && request is not null && request.EncounterNoteId is null)
        {
            var newIntake = await db.IntakeForms
                .FirstOrDefaultAsync(form => form.Id == intakeId.Value, cancellationToken);

            if (newIntake is not null)
            {
                if (resolvedPainMapData is not null)
                    newIntake.PainMapData = resolvedPainMapData;

                if (resolvedStructuredDataJson is not null)
                    newIntake.StructuredDataJson = resolvedStructuredDataJson;

                if (resolvedConsents is not null)
                    newIntake.Consents = resolvedConsents;

                if (!string.IsNullOrWhiteSpace(request.TemplateVersion))
                    newIntake.TemplateVersion = request.TemplateVersion;

                newIntake.LastModifiedUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
            }
        }

        var intake = await db.IntakeForms
            .AsNoTracking()
            .FirstOrDefaultAsync(form => form.Id == intakeId.Value, cancellationToken);

        if (intake is null)
        {
            return Results.NotFound(new { error = $"Intake {intakeId.Value} not found." });
        }

        var response = await ToResponseWithProfileAsync(intake, db, cancellationToken);
        return result.Status == IntakeEnsureDraftStatus.Created
            ? Results.Created($"/api/v1/intake/{response.Id}", response)
            : Results.Ok(response);
    }

    // GET /api/v1/intake/patients/eligible
    private static async Task<IResult> ListEligiblePatients(
        [FromQuery] string? query,
        [FromQuery] string? take,
        [FromServices] IIntakeService intakeService,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        if (!ListQueryParameterParser.TryNormalizeTake(take, 100, 250, httpContext, out var normalizedTake, out var failure))
        {
            return failure!;
        }

        var patients = await intakeService.SearchEligiblePatientsAsync(query, normalizedTake, cancellationToken);
        return Results.Ok(patients);
    }

    // PUT /api/v1/intake/{id}
    private static async Task<IResult> UpdateIntake(
        Guid id,
        [FromBody] UpdateIntakeRequest request,
        [FromServices] ApplicationDbContext db,
        [FromServices] IIdentityContextAccessor identityContext,
        [FromServices] IIntakeReferenceDataCatalogService intakeReferenceData,
        [FromServices] ISyncEngine syncEngine,
        CancellationToken cancellationToken)
    {
        var intake = await db.IntakeForms
            .FirstOrDefaultAsync(f => f.Id == id, cancellationToken);

        if (intake is null)
            return Results.NotFound(new { error = $"Intake {id} not found." });

        if (intake.IsLocked)
            return Results.Conflict(new { error = "Intake is locked and cannot be modified." });

        if (await IntakeEncounterRules.ValidateWriteAsync(db, intake, request.ExpectedLastModifiedUtc, cancellationToken) is { } encounterProblem)
            return Results.Conflict(new { error = encounterProblem });
        if (!IntakeEncounterRules.HasSupportedResponseVersion(intake, request.ResponseJson))
            return Results.UnprocessableEntity(new { error = "The issued questionnaire version must be preserved." });

        if (!TryResolveStructuredData(
                request.StructuredData,
                request.PainMapData,
                intake.StructuredDataJson,
                intakeReferenceData,
                out var painMapData,
                out var structuredDataJson,
                out var updateStructuredDataProblem))
        {
            return updateStructuredDataProblem!;
        }

        if (!TryNormalizeConsents(
                ResolveConsentJson(request.Consents, request.ConsentPacket),
                requireHipaaAcknowledgement: false,
                out var normalizedConsents,
                out _,
                out var updateValidationProblem, intake.Consents))
            return updateValidationProblem!;

        string responseJson;
        try
        {
            responseJson = await IntakeProfileUpdates.PrepareAsync(db, intake, request.ResponseJson, cancellationToken,
                string.IsNullOrWhiteSpace(structuredDataJson) ? new IntakeStructuredDataDto()
                    : JsonSerializer.Deserialize<IntakeStructuredDataDto>(structuredDataJson, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "Intake response must be a valid JSON object." });
        }
        catch (InvalidOperationException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }
        if (!IntakeEncounterRules.IsShort(intake)) intake.PainMapData = painMapData;
        intake.Consents = normalizedConsents;
        intake.ResponseJson = IntakeEncounterRules.NormalizeResponseIdentity(intake, responseJson);
        if (request.StructuredData is not null && !IntakeEncounterRules.IsShort(intake))
        {
            intake.StructuredDataJson = structuredDataJson;
        }

        var templateVersion = string.IsNullOrWhiteSpace(request.TemplateVersion) ? "1.0" : request.TemplateVersion;
        if (templateVersion.Length > 50)
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                { nameof(request.TemplateVersion), ["TemplateVersion must not exceed 50 characters."] }
            });

        // Preserve the issued template version; ordinary answer updates are not a schema migration.
        intake.LastModifiedUtc = DateTime.UtcNow;
        intake.ModifiedByUserId = identityContext.GetCurrentUserId();
        intake.SyncState = SyncState.Pending;

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Results.Conflict(new { error = IntakeProfileProvenance.StaleRevisionMessage });
        }
        await syncEngine.EnqueueAsync("IntakeForm", intake.Id, SyncOperation.Update, cancellationToken);
        return Results.Ok(ToResponse(intake));
    }

    // POST /api/v1/intake/{id}/submit
    internal static async Task<IResult> SubmitIntake(
        Guid id,
        [FromServices] ApplicationDbContext db,
        [FromServices] IIdentityContextAccessor identityContext,
        [FromServices] IAuditService auditService,
        [FromServices] IPatientContextAccessor patientContext,
        [FromServices] ISyncEngine syncEngine,
        CancellationToken cancellationToken,
        [FromBody] SubmitIntakeRequest? request = null)
    {
        var intake = await db.IntakeForms
            .Include(f => f.Patient)
            .FirstOrDefaultAsync(f => f.Id == id, cancellationToken);

        if (intake is null)
            return Results.NotFound(new { error = $"Intake {id} not found." });

        // When the caller is a Patient, verify they own this intake form.
        // Staff roles (PT, PTA, Admin, FrontDesk) may submit on behalf of any patient.
        if (string.Equals(identityContext.GetCurrentUserRole(), Roles.Patient, StringComparison.Ordinal))
        {
            var callerPatientId = patientContext.GetCurrentPatientId();
            if (callerPatientId is null || callerPatientId.Value != intake.PatientId)
                return Results.Forbid();
        }

        if (intake.IsLocked)
            return Results.Conflict(new { error = "Intake is already locked." });

        if (await IntakeEncounterRules.ValidateWriteAsync(db, intake, request?.ExpectedLastModifiedUtc, cancellationToken) is { } encounterProblem)
            return Results.Conflict(new { error = encounterProblem });

        if (!TryNormalizeConsents(intake.Consents, requireHipaaAcknowledgement: true, out var normalizedConsents, out var consentPacket, out var submitValidationProblem))
            return submitValidationProblem!;

        if (!IntakeEncounterRules.IsShort(intake) && !await IntakeDomainProjection.HasCurrentPolicySourcesAsync(db, intake.PatientId, intake.ClinicId, intake.ResponseJson, cancellationToken))
            return Results.Conflict(new { error = IntakeDomainProjection.StalePolicySourceMessage });

        if (IntakeEncounterRules.ValidateSubmission(intake) is { } submissionProblem)
            return Results.UnprocessableEntity(new { error = submissionProblem });

        var nowUtc = DateTime.UtcNow;
        intake.Consents = normalizedConsents;
        intake.SubmittedAt = intake.SubmittedAt ?? nowUtc;
        intake.IsLocked = true;
        intake.LastModifiedUtc = nowUtc;
        intake.ModifiedByUserId = identityContext.GetCurrentUserId();
        intake.SyncState = SyncState.Pending;
        intake.ResponseJson = IntakeDraftPersistence.NormalizeSubmittedPersistenceJson(
            intake.ResponseJson,
            intake.Id,
            intake.PatientId,
            intake.SubmittedAt.Value,
            intake.LastModifiedUtc,
            consentPacket);
        intake.ResponseJson = IntakeEncounterRules.NormalizeResponseIdentity(intake, intake.ResponseJson);
        try
        {
            ApplySubmittedIntakePatientFields(intake);
            if (intake.Patient is not null && !IntakeEncounterRules.IsShort(intake))
            {
                await IntakeDomainProjection.UpsertAsync(db, intake.Patient, intake.ResponseJson, intake.ModifiedByUserId, cancellationToken);
            }
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Results.Conflict(new { error = IntakeProfileUpdates.RefreshMessage });
        }
        catch (InvalidOperationException ex) when (ex.Message == IntakeDomainProjection.StalePolicySourceMessage)
        {
            return Results.Conflict(new { error = ex.Message });
        }
        await syncEngine.EnqueueAsync("IntakeForm", intake.Id, SyncOperation.Update, cancellationToken);

        await auditService.LogIntakeEventAsync(
            AuditEvent.IntakeSubmitted(
                intake.Id,
                intake.ModifiedByUserId,
                IntakeConsentJson.CreateAuditSummary(consentPacket)),
            cancellationToken);

        return Results.Ok(ToResponse(intake));
    }

    // POST /api/v1/intake/{id}/lock
    private static async Task<IResult> LockIntake(
        Guid id,
        [FromServices] ApplicationDbContext db,
        [FromServices] IIdentityContextAccessor identityContext,
        [FromServices] IAuditService auditService,
        [FromServices] ISyncEngine syncEngine,
        CancellationToken cancellationToken)
    {
        var intake = await db.IntakeForms
            .FirstOrDefaultAsync(f => f.Id == id, cancellationToken);

        if (intake is null)
            return Results.NotFound(new { error = $"Intake {id} not found." });

        if (intake.IsLocked)
            return Results.Ok(ToResponse(intake));

        intake.IsLocked = true;
        intake.LastModifiedUtc = DateTime.UtcNow;
        intake.ModifiedByUserId = identityContext.GetCurrentUserId();
        intake.SyncState = SyncState.Pending;

        await db.SaveChangesAsync(cancellationToken);
        await syncEngine.EnqueueAsync("IntakeForm", intake.Id, SyncOperation.Update, cancellationToken);

        await auditService.LogIntakeEventAsync(
            AuditEvent.IntakeLocked(intake.Id, intake.ModifiedByUserId), cancellationToken);

        return Results.Ok(ToResponse(intake));
    }

    // POST /api/v1/intake/{id}/review
    internal static async Task<IResult> ReviewIntake(
        Guid id,
        [FromServices] ApplicationDbContext db,
        [FromServices] IIdentityContextAccessor identityContext,
        [FromServices] IAuditService auditService,
        [FromServices] ISyncEngine syncEngine,
        CancellationToken cancellationToken)
    {
        var intake = await db.IntakeForms
            .FirstOrDefaultAsync(f => f.Id == id, cancellationToken);

        if (intake is null)
            return Results.NotFound(new { error = $"Intake {id} not found." });

        var isProperlySubmitted = intake.IsLocked && intake.SubmittedAt is not null;
        if (!isProperlySubmitted)
            return Results.Conflict(new { error = "Intake must be submitted and locked before it can be reviewed." });

        if (intake.ReviewedAtUtc.HasValue)
            return Results.Ok(ToResponse(intake));

        var reviewerId = identityContext.GetCurrentUserId();
        var nowUtc = DateTime.UtcNow;

        intake.ReviewedAtUtc = nowUtc;
        intake.ReviewedByUserId = reviewerId;
        intake.LastModifiedUtc = nowUtc;
        intake.ModifiedByUserId = reviewerId;
        intake.SyncState = SyncState.Pending;

        await db.SaveChangesAsync(cancellationToken);
        await syncEngine.EnqueueAsync("IntakeForm", intake.Id, SyncOperation.Update, cancellationToken);

        await auditService.LogIntakeEventAsync(
            AuditEvent.IntakeReviewed(intake.Id, reviewerId), cancellationToken);

        return Results.Ok(ToResponse(intake));
    }

    // POST /api/v1/intake/{id}/consents/revoke
    internal static async Task<IResult> RevokeIntakeConsents(
        Guid id,
        [FromBody] RevokeIntakeConsentRequest request,
        [FromServices] ApplicationDbContext db,
        [FromServices] IIdentityContextAccessor identityContext,
        [FromServices] IAuditService auditService,
        [FromServices] ISyncEngine syncEngine,
        CancellationToken cancellationToken)
    {
        if (request.ConsentKeys is null || request.ConsentKeys.Count == 0)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                { nameof(request.ConsentKeys), ["At least one consent key is required for revocation."] }
            });
        }

        if (!request.WrittenRevocationReceived)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                { nameof(request.WrittenRevocationReceived), ["Written revocation confirmation is required before applying consent revocations."] }
            });
        }

        var intake = await db.IntakeForms
            .FirstOrDefaultAsync(f => f.Id == id, cancellationToken);

        if (intake is null)
            return Results.NotFound(new { error = $"Intake {id} not found." });

        if (!IntakeConsentJson.TryParse(intake.Consents, out var consentPacket, out var parseError, legacyResponseJson: intake.ResponseJson))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                { nameof(IntakeForm.Consents), [parseError ?? "Consents data is not valid JSON."] }
            });
        }

        var nowUtc = DateTime.UtcNow;
        var revocationValidation = IntakeConsentJson.ApplyWrittenRevocation(consentPacket, request.ConsentKeys, nowUtc);
        if (!revocationValidation.IsValid)
            return Results.ValidationProblem(revocationValidation.Errors);

        intake.Consents = IntakeConsentJson.Serialize(consentPacket);
        intake.LastModifiedUtc = nowUtc;
        intake.ModifiedByUserId = identityContext.GetCurrentUserId();
        intake.SyncState = SyncState.Pending;

        await db.SaveChangesAsync(cancellationToken);
        await syncEngine.EnqueueAsync("IntakeForm", intake.Id, SyncOperation.Update, cancellationToken);

        var normalizedKeys = IntakeConsentJson.NormalizeConsentKeys(request.ConsentKeys);
        await auditService.LogIntakeEventAsync(
            AuditEvent.IntakeConsentRevoked(
                intake.Id,
                intake.ModifiedByUserId,
                normalizedKeys,
                !string.IsNullOrWhiteSpace(request.WrittenRequestReference)),
            cancellationToken);

        return Results.Ok(ToResponse(intake));
    }

    // GET /api/v1/intake/{id}/consents/revocations
    internal static async Task<IResult> GetIntakeConsentRevocations(
        Guid id,
        [FromServices] ApplicationDbContext db,
        CancellationToken cancellationToken)
    {
        var intake = await db.IntakeForms
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.Id == id, cancellationToken);

        if (intake is null)
            return Results.NotFound(new { error = $"Intake {id} not found." });

        if (!IntakeConsentJson.TryParse(intake.Consents, out var consentPacket, out var parseError))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                { nameof(IntakeForm.Consents), [parseError ?? "Consents data is not valid JSON."] }
            });
        }

        var auditEntries = await db.AuditLogs
            .AsNoTracking()
            .Where(a =>
                a.EventType == "IntakeConsentRevoked" &&
                a.EntityType == "IntakeForm" &&
                a.EntityId == id)
            .OrderByDescending(a => a.TimestampUtc)
            .Take(50)
            .ToListAsync(cancellationToken);

        var response = new IntakeConsentRevocationHistoryResponse
        {
            IntakeId = intake.Id,
            WrittenRevocationReceived = consentPacket.WrittenRevocationReceived == true,
            LastRevocationAtUtc = consentPacket.LastRevocationAtUtc,
            RevokedConsentKeys = consentPacket.RevokedConsentKeys
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(key => key, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            AuditEntries = auditEntries.Select(MapRevocationAuditEntry).ToList()
        };

        return Results.Ok(response);
    }

    // GET /api/v1/intake/{id}/consents/revocations/timeline
    internal static async Task<IResult> GetIntakeConsentRevocationTimeline(
        Guid id,
        [FromQuery] int page,
        [FromQuery] int pageSize,
        [FromQuery] string? correlationId,
        [FromServices] ApplicationDbContext db,
        CancellationToken cancellationToken)
    {
        page = page <= 0 ? 1 : page;
        pageSize = pageSize <= 0 ? 25 : pageSize;
        if (pageSize > 200)
            pageSize = 200;

        var intakeExists = await db.IntakeForms
            .AsNoTracking()
            .AnyAsync(f => f.Id == id, cancellationToken);

        if (!intakeExists)
            return Results.NotFound(new { error = $"Intake {id} not found." });

        var query = db.AuditLogs
            .AsNoTracking()
            .Where(a =>
                a.EventType == "IntakeConsentRevoked" &&
                a.EntityType == "IntakeForm" &&
                a.EntityId == id);

        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            var normalizedCorrelationId = correlationId.Trim();
            query = query.Where(a => a.CorrelationId == normalizedCorrelationId);
        }

        var totalCount = await query.CountAsync(cancellationToken);
        var entries = await query
            .OrderByDescending(a => a.TimestampUtc)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var response = new IntakeConsentRevocationTimelineResponse
        {
            IntakeId = id,
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount,
            CorrelationId = string.IsNullOrWhiteSpace(correlationId) ? null : correlationId.Trim(),
            Entries = entries.Select(MapRevocationAuditEntry).ToList()
        };

        return Results.Ok(response);
    }

    // GET /api/v1/intake/{id}/communications/eligibility
    internal static async Task<IResult> GetIntakeCommunicationConsentEligibility(
        Guid id,
        [FromServices] ApplicationDbContext db,
        CancellationToken cancellationToken)
    {
        var intake = await db.IntakeForms
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.Id == id, cancellationToken);

        if (intake is null)
            return Results.NotFound(new { error = $"Intake {id} not found." });

        if (!IntakeConsentJson.TryParse(intake.Consents, out var consentPacket, out var parseError))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                { nameof(IntakeForm.Consents), [parseError ?? "Consents data is not valid JSON."] }
            });
        }

        var callAllowed = IntakeConsentJson.IsCallConsentActive(consentPacket);
        var textAllowed = IntakeConsentJson.IsTextConsentActive(consentPacket);
        var emailAllowed = IntakeConsentJson.IsEmailConsentActive(consentPacket);

        var response = new IntakeCommunicationConsentEligibilityResponse
        {
            IntakeId = intake.Id,
            CallAllowed = callAllowed,
            TextAllowed = textAllowed,
            EmailAllowed = emailAllowed,
            AnyChannelAllowed = callAllowed || textAllowed || emailAllowed,
            CommunicationPhoneNumber = string.IsNullOrWhiteSpace(consentPacket.CommunicationPhoneNumber)
                ? null
                : consentPacket.CommunicationPhoneNumber,
            CommunicationEmail = string.IsNullOrWhiteSpace(consentPacket.CommunicationEmail)
                ? null
                : consentPacket.CommunicationEmail,
            LastRevocationAtUtc = consentPacket.LastRevocationAtUtc,
            RevokedConsentKeys = consentPacket.RevokedConsentKeys
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(key => key, StringComparer.OrdinalIgnoreCase)
                .ToList()
        };

        return Results.Ok(response);
    }

    // GET /api/v1/intake/{id}/specialty-consents/eligibility
    internal static async Task<IResult> GetIntakeSpecialtyConsentEligibility(
        Guid id,
        [FromServices] ApplicationDbContext db,
        CancellationToken cancellationToken)
    {
        var intake = await db.IntakeForms
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.Id == id, cancellationToken);

        if (intake is null)
            return Results.NotFound(new { error = $"Intake {id} not found." });

        if (!IntakeConsentJson.TryParse(intake.Consents, out var consentPacket, out var parseError))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                { nameof(IntakeForm.Consents), [parseError ?? "Consents data is not valid JSON."] }
            });
        }

        var dryNeedlingAllowed = IntakeConsentJson.IsDryNeedlingConsentActive(consentPacket);
        var pelvicFloorAllowed = IntakeConsentJson.IsPelvicFloorConsentActive(consentPacket);

        var response = new IntakeSpecialtyConsentEligibilityResponse
        {
            IntakeId = intake.Id,
            DryNeedlingAllowed = dryNeedlingAllowed,
            PelvicFloorAllowed = pelvicFloorAllowed,
            AnySpecialtyAllowed = dryNeedlingAllowed || pelvicFloorAllowed,
            LastRevocationAtUtc = consentPacket.LastRevocationAtUtc,
            RevokedConsentKeys = consentPacket.RevokedConsentKeys
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(key => key, StringComparer.OrdinalIgnoreCase)
                .ToList()
        };

        return Results.Ok(response);
    }

    // ─── Mapping helpers ──────────────────────────────────────────────────────

    internal static async Task<IntakeResponse> ToResponseWithProfileAsync(
        IntakeForm intake, ApplicationDbContext db, CancellationToken cancellationToken)
    {
        var response = ToResponse(intake);
        if (!intake.IsLocked && !intake.SubmittedAt.HasValue)
        {
            response.ProfilePrefill = await IntakeProfilePrefillReader.ReadAsync(db, intake.PatientId, intake.ClinicId, cancellationToken);
        }
        return response;
    }

    internal static IntakeResponse ToResponse(IntakeForm f) => new()
    {
        Id = f.Id,
        EncounterNoteId = f.EncounterNoteId,
        QuestionnaireDefinitionId = f.QuestionnaireDefinitionId,
        EncounterIsReEvaluation = f.EncounterIsReEvaluation,
        PatientId = f.PatientId,
        PainMapData = f.PainMapData,
        Consents = f.Consents,
        ConsentPacket = TryParseConsentPacket(f.Consents),
        ResponseJson = f.ResponseJson,
        StructuredData = TryParseStructuredData(f.StructuredDataJson),
        Locked = f.IsLocked,
        TemplateVersion = f.TemplateVersion,
        SubmittedAt = f.SubmittedAt,
        ReviewedAtUtc = f.ReviewedAtUtc,
        ReviewedByUserId = f.ReviewedByUserId,
        ClinicId = f.ClinicId,
        LastModifiedUtc = f.LastModifiedUtc
    };

    internal static void ApplySubmittedIntakePatientFields(IntakeForm intake)
    {
        if (IntakeEncounterRules.IsShort(intake)) return;
        if (intake.Patient is null)
        {
            return;
        }

        var patient = intake.Patient;
        var draft = IntakeProfileUpdates.ForPatientWrite(DeserializeResponseDraft(intake.ResponseJson), patient);

        var name = TrimOrNull(draft.FullName);
        if (!string.IsNullOrWhiteSpace(name)
            && !string.Equals(name, $"{patient.FirstName} {patient.LastName}".Trim(), StringComparison.Ordinal))
        {
            var spaceIndex = name.IndexOf(' ');
            patient.FirstName = spaceIndex > 0 ? name[..spaceIndex].Trim() : name;
            patient.LastName = spaceIndex > 0 ? name[(spaceIndex + 1)..].Trim() : string.Empty;
        }

        if (draft.DateOfBirth.HasValue)
        {
            patient.DateOfBirth = draft.DateOfBirth.Value;
        }

        patient.Email = TrimOrFallback(draft.EmailAddress, patient.Email);
        patient.Phone = TrimOrFallback(draft.PhoneNumber, patient.Phone);
        patient.AddressLine1 = TrimOrFallback(draft.AddressLine1, patient.AddressLine1);
        patient.AddressLine2 = TrimOrFallback(draft.AddressLine2, patient.AddressLine2);
        patient.City = TrimOrFallback(draft.City, patient.City);
        patient.State = TrimOrFallback(draft.StateOrProvince, patient.State);
        patient.ZipCode = TrimOrFallback(draft.PostalCode, patient.ZipCode);
        patient.EmergencyContactName = TrimOrFallback(draft.EmergencyContactName, patient.EmergencyContactName);
        patient.EmergencyContactPhone = TrimOrFallback(draft.EmergencyContactPhone, patient.EmergencyContactPhone);
        patient.ReferringPhysician = TrimOrFallback(draft.ReferringDoctorName, patient.ReferringPhysician);

        var npi = TrimOrNull(draft.ReferringDoctorNpi);
        if (npi is { Length: 10 } && npi.All(char.IsDigit))
        {
            patient.PhysicianNpi = npi;
        }

        if (HasSubmittedPayerInfo(draft))
        {
            patient.PayerInfoJson = BuildMergedPayerInfoJson(patient.PayerInfoJson, draft);
        }
        patient.LastModifiedUtc = DateTime.UtcNow;
        patient.ModifiedByUserId = intake.ModifiedByUserId;
        patient.SyncState = SyncState.Pending;
    }

    private static IntakeResponseDraft DeserializeResponseDraft(string? responseJson)
    {
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            return new IntakeResponseDraft();
        }

        try
        {
            return JsonSerializer.Deserialize<IntakeResponseDraft>(responseJson, DraftSerializerOptions)
                   ?? new IntakeResponseDraft();
        }
        catch (JsonException)
        {
            return new IntakeResponseDraft();
        }
    }

    private static IntakeResponseDraft ToSeedDraft(EnsureIntakeDraftRequest? request, Guid patientId)
    {
        if (request is null)
        {
            return new IntakeResponseDraft { PatientId = patientId };
        }

        IntakeResponseDraft draft;
        if (string.IsNullOrWhiteSpace(request.ResponseJson))
        {
            draft = new IntakeResponseDraft();
        }
        else
        {
            try
            {
                draft = JsonSerializer.Deserialize<IntakeResponseDraft>(
                    request.ResponseJson,
                    DraftSerializerOptions) ?? new IntakeResponseDraft();
            }
            catch (JsonException)
            {
                draft = new IntakeResponseDraft();
            }
        }

        draft.PatientId = patientId;
        draft.EncounterNoteId = request.EncounterNoteId;
        return draft;
    }

    private static string BuildPayerInfoJson(IntakeResponseDraft draft)
    {
        return JsonSerializer.Serialize(new
        {
            PayerType = draft.PayerType,
            ProviderType = draft.PayerType,
            InsuranceCompanyName = draft.InsuranceCompanyName,
            MemberOrPolicyNumber = draft.MemberOrPolicyNumber,
            MemberIdPolicyNumber = draft.MemberOrPolicyNumber,
            GroupNumber = draft.GroupNumber,
            CoverageType = draft.InsuranceCoverageType,
            InsurancePriority = draft.InsuranceCoverageType,
            SecondaryInsuranceCompanyName = draft.SecondaryInsuranceCompanyName,
            SecondaryMemberOrPolicyNumber = draft.SecondaryMemberOrPolicyNumber,
            SecondaryMemberIdPolicyNumber = draft.SecondaryMemberOrPolicyNumber,
            SecondaryGroupNumber = draft.SecondaryGroupNumber,
            AdjusterName = draft.AdjusterName,
            AdjusterPhone = draft.AdjusterPhone,
            AdjusterEmail = draft.AdjusterEmail,
            AdjusterFax = draft.AdjusterFax
        }, DraftSerializerOptions);
    }

    private static string BuildMergedPayerInfoJson(string? existingPayerInfoJson, IntakeResponseDraft draft)
    {
        var merged = ParsePayerInfoObject(existingPayerInfoJson);
        var payerType = TrimOrNull(draft.PayerType) ?? GetPayerInfoValue(merged, "payerType", "providerType");
        var insuranceCompanyName = TrimOrNull(draft.InsuranceCompanyName) ?? GetPayerInfoValue(merged, "insuranceCompanyName");
        var memberOrPolicyNumber = TrimOrNull(draft.MemberOrPolicyNumber) ?? GetPayerInfoValue(merged, "memberOrPolicyNumber", "memberIdPolicyNumber");
        var groupNumber = TrimOrNull(draft.GroupNumber) ?? GetPayerInfoValue(merged, "groupNumber");
        var coverageType = TrimOrNull(draft.InsuranceCoverageType) ?? GetPayerInfoValue(merged, "coverageType", "insurancePriority");
        var secondaryInsuranceCompanyName = TrimOrNull(draft.SecondaryInsuranceCompanyName) ?? GetPayerInfoValue(merged, "secondaryInsuranceCompanyName");
        var secondaryMemberOrPolicyNumber = TrimOrNull(draft.SecondaryMemberOrPolicyNumber) ?? GetPayerInfoValue(merged, "secondaryMemberOrPolicyNumber", "secondaryMemberIdPolicyNumber");
        var secondaryGroupNumber = TrimOrNull(draft.SecondaryGroupNumber) ?? GetPayerInfoValue(merged, "secondaryGroupNumber");
        var adjusterName = TrimOrNull(draft.AdjusterName) ?? GetPayerInfoValue(merged, "adjusterName");
        var adjusterPhone = TrimOrNull(draft.AdjusterPhone) ?? GetPayerInfoValue(merged, "adjusterPhone");
        var adjusterEmail = TrimOrNull(draft.AdjusterEmail) ?? GetPayerInfoValue(merged, "adjusterEmail");
        var adjusterFax = TrimOrNull(draft.AdjusterFax) ?? GetPayerInfoValue(merged, "adjusterFax");

        SetPayerInfoValue(merged, "payerType", payerType);
        SetPayerInfoValue(merged, "providerType", payerType);
        SetPayerInfoValue(merged, "insuranceCompanyName", insuranceCompanyName);
        SetPayerInfoValue(merged, "memberOrPolicyNumber", memberOrPolicyNumber);
        SetPayerInfoValue(merged, "memberIdPolicyNumber", memberOrPolicyNumber);
        SetPayerInfoValue(merged, "groupNumber", groupNumber);
        if (draft.PrimaryVisitLimitCleared || !string.IsNullOrWhiteSpace(draft.TotalVisitLimit))
        {
            SetPayerInfoValue(merged, "totalVisitLimit", TrimOrNull(draft.TotalVisitLimit));
            if (draft.PrefilledPrimaryVisitLimitType is { } limitType)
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

        return merged.ToJsonString(DraftSerializerOptions);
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

    private static bool HasSubmittedPayerInfo(IntakeResponseDraft draft) =>
        draft.PrimaryVisitLimitCleared
        || !string.IsNullOrWhiteSpace(draft.TotalVisitLimit)
        || !string.IsNullOrWhiteSpace(draft.PayerType)
        || !string.IsNullOrWhiteSpace(draft.InsuranceCompanyName)
        || !string.IsNullOrWhiteSpace(draft.MemberOrPolicyNumber)
        || !string.IsNullOrWhiteSpace(draft.GroupNumber)
        || !string.IsNullOrWhiteSpace(draft.InsuranceCoverageType)
        || !string.IsNullOrWhiteSpace(draft.SecondaryInsuranceCompanyName)
        || !string.IsNullOrWhiteSpace(draft.SecondaryMemberOrPolicyNumber)
        || !string.IsNullOrWhiteSpace(draft.SecondaryGroupNumber)
        || !string.IsNullOrWhiteSpace(draft.AdjusterName)
        || !string.IsNullOrWhiteSpace(draft.AdjusterPhone)
        || !string.IsNullOrWhiteSpace(draft.AdjusterEmail)
        || !string.IsNullOrWhiteSpace(draft.AdjusterFax);

    private static string? TrimOrFallback(string? value, string? fallback)
    {
        return TrimOrNull(value) ?? fallback;
    }

    private static string? TrimOrNull(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>
    /// Produces a lowercase hex SHA-256 hash of the given token, consistent with the Session.TokenHash pattern.
    /// </summary>
    private static string HashToken(string token)
    {
        using var sha256 = SHA256.Create();
        var hashBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    internal static bool TryNormalizeConsents(
        string? consentsJson,
        bool requireHipaaAcknowledgement,
        out string normalizedConsents,
        out IntakeConsentPacket consentPacket,
        out IResult? validationProblem,
        string? recordedConsents = null)
    {
        if (!IntakeConsentJson.TryParse(consentsJson, out consentPacket, out var parseError))
        {
            normalizedConsents = "{}";
            validationProblem = Results.ValidationProblem(new Dictionary<string, string[]>
            {
                { nameof(IntakeForm.Consents), [parseError ?? "Consents data is not valid JSON."] }
            });
            return false;
        }

        if (recordedConsents is not null && !IntakeConsentJson.RetainsRecordedRevocations(recordedConsents, consentsJson))
        {
            normalizedConsents = recordedConsents;
            validationProblem = Results.Conflict(new { error = IntakeConsentJson.StaleRevocationMessage });
            return false;
        }

        var validation = IntakeConsentJson.Validate(consentPacket, requireHipaaAcknowledgement);
        if (!validation.IsValid)
        {
            normalizedConsents = IntakeConsentJson.Serialize(consentPacket);
            validationProblem = Results.ValidationProblem(validation.Errors);
            return false;
        }

        normalizedConsents = IntakeConsentJson.Serialize(consentPacket);
        validationProblem = null;
        return true;
    }

    internal static IntakeStructuredDataDto? TryParseStructuredData(string? structuredDataJson)
    {
        if (!IntakeStructuredDataJson.TryParse(structuredDataJson, out var structuredData, out _))
        {
            return null;
        }

        var hasContent = (!string.IsNullOrWhiteSpace(structuredDataJson)
                && !string.Equals(structuredDataJson.Trim(), "{}", StringComparison.Ordinal))
            || structuredData.BodyPartSelections.Count > 0
            || structuredData.MedicationIds.Count > 0
            || structuredData.PainDescriptorIds.Count > 0
            || structuredData.ComorbidityIds.Count > 0
            || structuredData.AssistiveDeviceIds.Count > 0
            || structuredData.LivingSituationIds.Count > 0
            || structuredData.HouseLayoutOptionIds.Count > 0;

        return hasContent ? structuredData : null;
    }

    internal static IntakeConsentPacket? TryParseConsentPacket(string? consentsJson)
    {
        if (!IntakeConsentJson.TryParse(consentsJson, out var packet, out _))
        {
            return null;
        }

        var hasContent = !string.IsNullOrWhiteSpace(consentsJson)
            && !string.Equals(consentsJson.Trim(), "{}", StringComparison.Ordinal);

        return hasContent ? packet : null;
    }

    internal static string ResolveConsentJson(string? consentsJson, IntakeConsentPacket? consentPacket)
    {
        if (consentPacket is not null)
        {
            return IntakeConsentJson.Serialize(consentPacket);
        }

        return string.IsNullOrWhiteSpace(consentsJson) ? "{}" : consentsJson;
    }

    internal static bool TryResolveStructuredData(
        IntakeStructuredDataDto? requestStructuredData,
        string? legacyPainMapData,
        string? existingStructuredDataJson,
        IIntakeReferenceDataCatalogService intakeReferenceData,
        out string painMapData,
        out string? structuredDataJson,
        out IResult? validationProblem)
    {
        validationProblem = null;

        if (requestStructuredData is not null)
        {
            if (!IntakeStructuredDataJson.TryNormalize(
                    requestStructuredData,
                    intakeReferenceData,
                    out var normalizationResult,
                    out var structuredDataValidation))
            {
                painMapData = "{}";
                structuredDataJson = existingStructuredDataJson;
                validationProblem = Results.ValidationProblem(structuredDataValidation.Errors);
                return false;
            }

            painMapData = normalizationResult.PainMapDataJson;
            structuredDataJson = normalizationResult.StructuredDataJson;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(existingStructuredDataJson) &&
            IntakeStructuredDataJson.TryParse(existingStructuredDataJson, out var existingStructuredData, out _))
        {
            painMapData = IntakeStructuredDataJson.BuildPainMapProjectionJson(existingStructuredData, intakeReferenceData);
            structuredDataJson = existingStructuredDataJson;
            return true;
        }

        painMapData = string.IsNullOrWhiteSpace(legacyPainMapData) ? "{}" : legacyPainMapData;
        structuredDataJson = existingStructuredDataJson;
        return true;
    }

    private static List<string> ReadConsentKeys(string metadataJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(metadataJson);
            if (!doc.RootElement.TryGetProperty("ConsentKeys", out var keysElement) || keysElement.ValueKind != JsonValueKind.Array)
                return new List<string>();

            return keysElement
                .EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString())
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (JsonException)
        {
            return new List<string>();
        }
    }

    private static bool TryReadHasWrittenReference(string metadataJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(metadataJson);
            return doc.RootElement.TryGetProperty("HasWrittenReference", out var value) && value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static IntakeConsentRevocationAuditEntryResponse MapRevocationAuditEntry(AuditLog entry)
    {
        return new IntakeConsentRevocationAuditEntryResponse
        {
            TimestampUtc = entry.TimestampUtc,
            UserId = entry.UserId,
            CorrelationId = entry.CorrelationId,
            HasWrittenReference = TryReadHasWrittenReference(entry.MetadataJson),
            ConsentKeys = ReadConsentKeys(entry.MetadataJson)
        };
    }

    internal static async Task<IResult> GetIntakePhiReleaseEligibility(
        Guid id,
        [FromServices] ApplicationDbContext db,
        CancellationToken cancellationToken)
    {
        var intake = await db.IntakeForms
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.Id == id, cancellationToken);

        if (intake is null)
            return Results.NotFound(new { error = $"Intake {id} not found." });

        if (!IntakeConsentJson.TryParse(intake.Consents, out var consentPacket, out var parseError))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                { nameof(IntakeForm.Consents), [parseError ?? "Consents data is not valid JSON."] }
            });
        }

        var phiReleaseAllowed = IntakeConsentJson.IsPhiReleaseConsentActive(consentPacket);

        var response = new IntakePhiReleaseEligibilityResponse
        {
            IntakeId = intake.Id,
            PhiReleaseAllowed = phiReleaseAllowed,
            LastRevocationAtUtc = consentPacket.LastRevocationAtUtc,
            RevokedConsentKeys = consentPacket.RevokedConsentKeys
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(key => key, StringComparer.OrdinalIgnoreCase)
                .ToList()
        };

        return Results.Ok(response);
    }

    internal static async Task<IResult> GetIntakeCreditCardAuthorizationEligibility(
        Guid id,
        [FromServices] ApplicationDbContext db,
        CancellationToken cancellationToken)
    {
        var intake = await db.IntakeForms
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.Id == id, cancellationToken);

        if (intake is null)
            return Results.NotFound(new { error = $"Intake {id} not found." });

        if (!IntakeConsentJson.TryParse(intake.Consents, out var consentPacket, out var parseError))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                { nameof(IntakeForm.Consents), [parseError ?? "Consents data is not valid JSON."] }
            });
        }

        var creditCardAuthorizationAllowed = IntakeConsentJson.IsCreditCardAuthorizationConsentActive(consentPacket);

        var response = new IntakeCreditCardAuthorizationEligibilityResponse
        {
            IntakeId = intake.Id,
            CreditCardAuthorizationAllowed = creditCardAuthorizationAllowed,
            LastRevocationAtUtc = consentPacket.LastRevocationAtUtc,
            RevokedConsentKeys = consentPacket.RevokedConsentKeys
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(key => key, StringComparer.OrdinalIgnoreCase)
                .ToList()
        };

        return Results.Ok(response);
    }

    internal static async Task<IResult> GetIntakeConsentCompleteness(
        Guid id,
        [FromServices] ApplicationDbContext db,
        CancellationToken cancellationToken)
    {
        var intake = await db.IntakeForms
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.Id == id, cancellationToken);

        if (intake is null)
            return Results.NotFound(new { error = $"Intake {id} not found." });

        if (!IntakeConsentJson.TryParse(intake.Consents, out var consentPacket, out var parseError))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                { nameof(IntakeForm.Consents), [parseError ?? "Consents data is not valid JSON."] }
            });
        }

        var (isComplete, missing, revoked) = IntakeConsentJson.EvaluateConsentCompleteness(consentPacket);

        // Build per-consent item list for the two required keys
        var requiredKeys = new[]
        {
            ("hipaaAcknowledged", consentPacket.HipaaAcknowledged == true),
            ("treatmentConsentAccepted", consentPacket.TreatmentConsentAccepted == true)
        };

        var items = requiredKeys.Select(entry => new IntakeConsentCompletenessItemResponse
        {
            ConsentKey = entry.Item1,
            Accepted = entry.Item2,
            Revoked = revoked.Contains(entry.Item1, StringComparer.OrdinalIgnoreCase)
        }).ToList();

        var response = new IntakeConsentCompletenessResponse
        {
            IntakeId = intake.Id,
            IsComplete = isComplete,
            MissingConsentKeys = missing,
            RevokedConsentKeys = revoked,
            Items = items
        };

        return Results.Ok(response);
    }
}
