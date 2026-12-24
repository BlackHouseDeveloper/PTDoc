using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PTDoc.Application.Appointments;
using PTDoc.Application.Compliance;
using PTDoc.Application.Intake;
using PTDoc.Application.Identity;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.NoteTemplates;
using PTDoc.Application.Outcomes;
using PTDoc.Application.ReferenceData;
using PTDoc.Application.Services;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Compliance;
using PTDoc.Infrastructure.Data;
using PTDoc.Infrastructure.Services;

namespace PTDoc.Infrastructure.Notes.Workspace;

public sealed class NoteWorkspaceV2Service(
    ApplicationDbContext db,
    IIdentityContextAccessor identityContext,
    ITenantContextAccessor tenantContext,
    INoteSaveValidationService validationService,
    IPlanOfCareCalculator planOfCareCalculator,
    IAssessmentCompositionService assessmentCompositionService,
    IGoalManagementService goalManagementService,
    IOutcomeMeasureRegistry outcomeMeasureRegistry,
    IIntakeReferenceDataCatalogService intakeReferenceData,
    IIntakeBodyPartMapper intakeBodyPartMapper,
    IIntakeDraftCanonicalizer intakeDraftCanonicalizer,
    ICarryForwardService carryForwardService,
    IWorkspaceReferenceCatalogService workspaceCatalogs,
    IAuditService auditService,
    IOverrideService? overrideService = null,
    INoteTemplateAdministrationService? noteTemplates = null) : INoteWorkspaceV2Service
{
    private static readonly HashSet<string> AllowedAssistanceLevels = new(StringComparer.OrdinalIgnoreCase)
    {
        "Min Assist", "Mod Assist", "Max Assist", "Contact Guard", "Standby Assist", "Independent"
    };

    private static readonly HashSet<string> AllowedCueingValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "Verbal", "Visual", "Tactile", "Demonstration", "None", "Verbal cueing", "Visual cueing", "Tactile cueing"
    };

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public async Task<NoteWorkspaceV2LoadResponse?> LoadAsync(Guid patientId, Guid noteId, CancellationToken cancellationToken = default)
    {
        var note = await db.ClinicalNotes
            .Include(n => n.ObjectiveMetrics)
            .FirstOrDefaultAsync(n => n.Id == noteId && n.PatientId == patientId, cancellationToken);

        if (note is null)
        {
            return null;
        }

        return await BuildLoadResponseAsync(note, cancellationToken);
    }

    public async Task<NoteWorkspaceV2EvaluationSeedResponse?> GetEncounterEvaluationSeedAsync(
        Guid patientId, Guid noteId, CancellationToken cancellationToken = default)
    {
        var note = await db.ClinicalNotes.AsNoTracking()
            .FirstOrDefaultAsync(note => note.Id == noteId && note.PatientId == patientId &&
                note.NoteStatus == NoteStatus.Draft && !note.IsAddendum &&
                note.SignedUtc == null && string.IsNullOrEmpty(note.SignatureHash), cancellationToken);
        if (note is null) return null;
        var definition = IntakeQuestionnaireDefinitions.ForNoteType(note.NoteType);
        if (definition is null) return null;
        var intake = await db.IntakeForms.AsNoTracking().FirstOrDefaultAsync(form =>
            form.PatientId == patientId && form.ClinicId == note.ClinicId && form.EncounterNoteId == noteId &&
            form.EncounterIsReEvaluation == note.IsReEvaluation && form.IsLocked && form.SubmittedAt.HasValue &&
            form.QuestionnaireDefinitionId == definition, cancellationToken);
        if (intake is null || !IntakeEncounterRules.HasSupportedResponseVersion(intake, intake.ResponseJson)) return null;
        NoteWorkspaceV2Payload payload;
        if (!IntakeEncounterRules.IsShort(intake)) payload = BuildEvaluationSeedPayload(intake, true);
        else
        {
            if (IntakeEncounterRules.ValidateSubmission(intake) is not null) return null;
            var answers = DeserializeIntakeDraft(intake).VisitQuestionnaire!;
            payload = (await DeserializePayloadAsync(note, cancellationToken)).Payload;
            if (payload.DryNeedling is not null) return null;
            // Start from the destination, preserving chart context and clinician-authored content.
            payload.Subjective.CurrentPainScore = answers.CurrentPain ?? 0;
            payload.Subjective.BestPainScore = answers.BestPain ?? 0;
            payload.Subjective.WorstPainScore = answers.WorstPain ?? 0;
            payload.Subjective.IsPainScoreDocumented = answers.CurrentPain.HasValue;
            payload.Subjective.PainFrequency = answers.PainFrequency;
            if (note.NoteType == NoteType.Daily)
            {
                payload.Subjective.Locations = answers.Locations;
                payload.Subjective.OtherLocation = answers.LocationDetails;
                payload.Subjective.KnownCause = answers.PainDescription;
                payload.DailyTreatment.Questionnaire = answers.Daily;
                payload.DailyTreatment.AssociatedSymptoms = answers.AssociatedSymptoms;
            }
            if (note.NoteType == NoteType.ProgressNote)
            {
                var destination = payload.ProgressQuestionnaire;
                var reviewed = answers.Progress!;
                reviewed.Activities = ProgressActivityTracking.MergeReviewed(payload, note.Id, reviewed, intake.Id);
                reviewed.SetbackDetails = destination?.SetbackDetails;
                reviewed.PercentImproved ??= destination?.PercentImproved;
                payload.ProgressQuestionnaire = reviewed;
                // Check the catalog and history before displaying a replacement.
                var conflicts = await ProgressActivityWriteValidator.PrepareAsync(db, workspaceCatalogs,
                    payload, note, patientId, noteId, cancellationToken);
                if (conflicts.Count > 0) throw new ProgressIntakeConflictException();
                payload.ProgressQuestionnaire.CurrentPainLevel = answers.CurrentPain ?? 0;
                payload.ProgressQuestionnaire.BestPainLevel = answers.BestPain ?? 0;
                payload.ProgressQuestionnaire.WorstPainLevel = answers.WorstPain ?? 0;
                payload.ProgressQuestionnaire.PainFrequency = answers.PainFrequency;
            }
            if (note.NoteType == NoteType.Discharge) payload.Discharge = answers.Discharge!;
            payload.SeedContext = new WorkspaceSeedContextV2
            {
                Kind = WorkspaceSeedKind.IntakePrefill,
                SourceIntakeId = intake.Id,
                FromLockedSubmittedIntake = true,
                SourceReferenceDateUtc = intake.SubmittedAt
            };
        }
        payload.SeedContext.SourceIntakeDefinitionId = intake.QuestionnaireDefinitionId;
        payload.IntakeOutcomes = IntakeOutcomeProjection.From(intake);
        payload.SeedContext.SourceIntakeVersionUtc = intake.SubmittedAt;
        return new NoteWorkspaceV2EvaluationSeedResponse
        {
            PatientId = patientId,
            SourceIntakeId = intake.Id,
            FromLockedSubmittedIntake = true,
            Payload = payload
        };
    }

    public async Task<NoteWorkspaceV2EvaluationSeedResponse?> GetEvaluationSeedAsync(
        Guid patientId,
        CancellationToken cancellationToken = default)
    {
        var intake = await db.IntakeForms
            .AsNoTracking()
            .Where(form => form.PatientId == patientId && form.EncounterNoteId == null && (form.IsLocked || form.SubmittedAt.HasValue))
            .OrderByDescending(form => form.SubmittedAt ?? form.LastModifiedUtc)
            .ThenByDescending(form => form.LastModifiedUtc)
            .FirstOrDefaultAsync(cancellationToken);

        var fromLockedSubmittedIntake = true;

        if (intake is null)
        {
            intake = await db.IntakeForms
                .AsNoTracking()
                .Where(form => form.PatientId == patientId && form.EncounterNoteId == null && !form.IsLocked)
                .OrderByDescending(form => form.LastModifiedUtc)
                .FirstOrDefaultAsync(cancellationToken);

            fromLockedSubmittedIntake = false;
        }

        if (intake is null)
        {
            return null;
        }

        var intakeReferenceUtc = intake.SubmittedAt ?? intake.LastModifiedUtc;
        var hasSubsequentEvaluation = await db.ClinicalNotes
            .AsNoTracking()
            .AnyAsync(note =>
                    note.PatientId == patientId &&
                    note.NoteType == NoteType.Evaluation &&
                    !note.IsAddendum &&
                    note.CreatedUtc >= intakeReferenceUtc,
                cancellationToken);

        if (hasSubsequentEvaluation)
        {
            return null;
        }

        return new NoteWorkspaceV2EvaluationSeedResponse
        {
            PatientId = patientId,
            SourceIntakeId = intake.Id,
            FromLockedSubmittedIntake = fromLockedSubmittedIntake,
            Payload = BuildEvaluationSeedPayload(intake, fromLockedSubmittedIntake)
        };
    }

    public async Task<ReEvaluationComparison?> GetReEvaluationComparisonAsync(
        Guid patientId, DateOnly serviceDate, CancellationToken cancellationToken = default)
    {
        var patient = await db.Patients.AsNoTracking()
            .Where(p => p.Id == patientId)
            .Select(p => new { p.ClinicId })
            .SingleOrDefaultAsync(cancellationToken);
        if (patient is null) return null;

        var endOfVisit = serviceDate.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc);
        var signed = db.ClinicalNotes.AsNoTracking().Include(n => n.ObjectiveMetrics)
            .Where(n => n.PatientId == patientId && n.ClinicId == patient.ClinicId &&
                !n.IsAddendum && n.DateOfService <= endOfVisit &&
                (n.NoteStatus == NoteStatus.Signed || n.SignedUtc != null ||
                    (n.SignatureHash != null && n.SignatureHash.Trim() != "")))
            .OrderByDescending(n => n.DateOfService)
            .ThenByDescending(n => n.LastModifiedUtc)
            .ThenByDescending(n => n.Id);
        var baseline = await signed.FirstOrDefaultAsync(n =>
            n.NoteType == NoteType.Evaluation && !n.IsReEvaluation, cancellationToken);
        var start = DateTime.SpecifyKind(baseline?.DateOfService.Date ?? DateTime.MinValue, DateTimeKind.Utc);
        var prior = await signed.FirstOrDefaultAsync(n => n.DateOfService >= start &&
            (n.NoteType == NoteType.Daily || n.NoteType == NoteType.ProgressNote), cancellationToken);
        var comparison = new ReEvaluationComparison(
            await SummarizeAsync(baseline, cancellationToken),
            await SummarizeAsync(prior, cancellationToken));
        var access = new AuditEvent
        {
            EventType = "ReEvaluationComparisonViewed",
            UserId = identityContext.GetCurrentUserId(),
            EntityType = nameof(Patient),
            EntityId = patientId,
            Metadata = new()
            {
                ["NoteIds"] = new[] { baseline, prior }.OfType<ClinicalNote>().Select(note => note.Id).ToArray()
            }
        };
        if ((patient.ClinicId ?? tenantContext.GetCurrentClinicId()) is Guid clinicId)
            access.Metadata["ClinicId"] = clinicId;
        await auditService.LogRuleEvaluationAsync(access, cancellationToken);
        return comparison;
    }

    private async Task<SignedVisitSummary?> SummarizeAsync(ClinicalNote? note, CancellationToken cancellationToken)
    {
        if (note is null) return null;
        var payload = (await DeserializePayloadAsync(note, cancellationToken)).Payload;
        var assessment = payload.Assessment ?? new WorkspaceAssessmentV2();
        var objective = payload.Objective ?? new WorkspaceObjectiveV2();
        var metrics = objective.MeasurementSchemaVersion is null
            ? ObjectiveMetricDimensions.SavedMeasurements(objective,
                note.ObjectiveMetrics.OrderBy(m => m.Id).Select(ObjectiveMetricInputV2.FromMetric))
            : objective.Metrics ?? [];
        return new SignedVisitSummary(
            note.Id, note.NoteType, note.DateOfService,
            string.IsNullOrWhiteSpace(assessment.AssessmentNarrative) ? assessment.FindingsSummary : assessment.AssessmentNarrative,
            note.NoteType == NoteType.Daily ? payload.DailyTreatment?.ResponseToTreatment : null,
            payload.Plan?.PlanOfCareNarrative,
            (assessment.DiagnosisCodes ?? []).Select(d => $"{d.Code} {d.Description}".Trim()).ToArray(),
            (assessment.Goals ?? []).Select(g => $"{g.Description} ({g.Status})").ToArray(),
            metrics.Where(m => m.IsWithinNormalLimits || !string.IsNullOrWhiteSpace(m.Value))
                .Select(FormatComparisonMeasurement).ToArray());
    }

    private static string FormatComparisonMeasurement(ObjectiveMetricInputV2 metric)
    {
        string?[] parts =
        [
            metric.BodyPart.ToString(), metric.Side, metric.MotionMode?.ToString(), metric.MetricType.ToString(),
            metric.Name, metric.IsWithinNormalLimits ? "WNL" : metric.Value, metric.IsWithinNormalLimits ? null : metric.Unit
        ];
        return string.Join(" ", parts.Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    public async Task<NoteWorkspaceV2CarryForwardResponse?> GetCarryForwardSeedAsync(
        Guid patientId,
        NoteType targetNoteType,
        CancellationToken cancellationToken = default)
    {
        var carryForwardData = await carryForwardService.GetCarryForwardDataAsync(patientId, targetNoteType, cancellationToken);
        if (carryForwardData is null)
        {
            return null;
        }

        var sourceNote = await db.ClinicalNotes
            .Include(note => note.ObjectiveMetrics)
            .FirstOrDefaultAsync(note => note.Id == carryForwardData.SourceNoteId && note.PatientId == patientId, cancellationToken);

        if (sourceNote is null)
        {
            return null;
        }

        var sourceWorkspace = await BuildLoadResponseAsync(sourceNote, cancellationToken);
        return new NoteWorkspaceV2CarryForwardResponse
        {
            PatientId = patientId,
            SourceNoteId = carryForwardData.SourceNoteId,
            SourceNoteType = carryForwardData.SourceNoteType,
            SourceNoteDateOfService = carryForwardData.SourceNoteDateOfService,
            TargetNoteType = targetNoteType,
            Payload = BuildCarryForwardSeedPayload(
                sourceWorkspace.Payload,
                targetNoteType,
                carryForwardData.SourceNoteId,
                carryForwardData.SourceNoteType,
                carryForwardData.SourceNoteDateOfService)
        };
    }

    public async Task<NoteWorkspaceV2SaveResponse> SaveAsync(NoteWorkspaceV2SaveRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var patient = await db.Patients
            .FirstOrDefaultAsync(p => p.Id == request.PatientId, cancellationToken)
            ?? throw new KeyNotFoundException($"Patient {request.PatientId} was not found.");

        var note = request.NoteId.HasValue
            ? await db.ClinicalNotes.Include(n => n.ObjectiveMetrics)
                .FirstOrDefaultAsync(n => n.Id == request.NoteId.Value, cancellationToken)
            : null;

        if (identityContext.GetCurrentUserRole() == Roles.PTA &&
            (request.NoteType != NoteType.Daily || request.IsReEvaluation ||
             note is not null && note.NoteType != NoteType.Daily))
            throw new UnauthorizedAccessException("PTAs can only author Daily notes.");

        if (note is not null && note.PatientId != request.PatientId)
        {
            throw new InvalidOperationException("The requested note does not belong to the supplied patient.");
        }

        if (note is not null &&
            request.ExpectedLastModifiedUtc.HasValue &&
            note.LastModifiedUtc != request.ExpectedLastModifiedUtc.Value)
        {
            throw new DbUpdateConcurrencyException("The note workspace changed while it was being edited.");
        }

        if (note is not null && note.IsFinalized)
        {
            await auditService.LogRuleEvaluationAsync(
                AuditEvent.EditBlockedSignedNote(note.Id, identityContext.TryGetCurrentUserId(), "NoteWorkspaceV2Service.SaveAsync"),
                cancellationToken);

            throw new InvalidOperationException("Signed notes cannot be modified. Create addendum.");
        }

        if (note is not null)
            await IntakeEncounterRules.ValidateNoteTypeChangeAsync(db, note, request.NoteType,
                request.IsReEvaluation, request.Payload?.DryNeedling is not null, cancellationToken);

        var intentChanged = note is null || note.NoteType != request.NoteType || note.IsReEvaluation != request.IsReEvaluation;
        if (intentChanged && request.IsReEvaluation && request.NoteType != NoteType.Evaluation)
            throw new InvalidOperationException("A Re-evaluation requires an Evaluation note.");

        if ((request.AppointmentId ?? note?.AppointmentId) is { } appointmentId &&
            (intentChanged || note?.AppointmentId != appointmentId))
        {
            var appointment = await db.Appointments.AsNoTracking().FirstOrDefaultAsync(a =>
                a.Id == appointmentId && a.PatientId == request.PatientId && a.ClinicId == patient.ClinicId, cancellationToken);
            if (appointment is null)
                throw new InvalidOperationException("The requested appointment does not belong to the supplied patient.");

            // Previously linked notes keep their recorded type. Validate new links
            // and intent changes against the appointment, never the query alone.
            if (!AppointmentTypeCatalog.MatchesReEvaluationIntent(appointment.AppointmentType, request.NoteType, request.IsReEvaluation))
                throw new InvalidOperationException("The note type does not match the appointment. Open the visit again from Appointments.");
        }

        var currentUserId = identityContext.GetCurrentUserId();
        var clinicId = tenantContext.GetCurrentClinicId() ?? patient.ClinicId;
        var noteId = note?.Id ?? request.NoteId ?? Guid.NewGuid();
        var payload = request.Payload ?? new NoteWorkspaceV2Payload();
        payload.SchemaVersion = WorkspaceSchemaVersions.EvalReevalProgressV2;
        payload.NoteType = request.NoteType;
        payload.Objective ??= new WorkspaceObjectiveV2();
        payload.Plan ??= new WorkspacePlanV2();
        payload.DailyTreatment ??= new WorkspaceDailyTreatmentV2();
        DryNeedlingBillingPolicy.Enforce(payload);
        NormalizeCptModifierSources(payload.Plan.SelectedCptCodes);

        Guid? standaloneSeedIntakeId = null;
        IntakeForm? standaloneSource = null;
        var isAppointmentReEvaluation = request.IsReEvaluation && request.AppointmentId.HasValue;
        if (note is null && request.NoteType == NoteType.Evaluation && !isAppointmentReEvaluation &&
            payload.DryNeedling is null && payload.IntakeOutcomes is not null)
        {
            // Capture the concurrency token BEFORE checking whether this source is still available.
            // Advancing it with the note insert makes competing first saves conflict atomically.
            standaloneSource = await db.IntakeForms.FirstOrDefaultAsync(form =>
                form.Id == payload.IntakeOutcomes.IntakeId && form.PatientId == request.PatientId
                && form.ClinicId == clinicId && form.EncounterNoteId == null && form.IsLocked && form.SubmittedAt != null, cancellationToken);
            var seed = await GetEvaluationSeedAsync(request.PatientId, cancellationToken);
            standaloneSeedIntakeId = standaloneSource is not null ? seed?.Payload.IntakeOutcomes?.IntakeId : null;
        }
        try { await IntakeOutcomeProjection.ValidateAsync(db, note, request.PatientId, noteId, clinicId, payload, cancellationToken, standaloneSeedIntakeId); }
        catch (InvalidOperationException ex) { return new NoteWorkspaceV2SaveResponse { IsValid = false, Errors = [ex.Message] }; }

        payload.ProgressQuestionnaire ??= new WorkspaceProgressNoteQuestionnaireV2();
        var progressErrors = await ProgressActivityWriteValidator.PrepareAsync(db, workspaceCatalogs, payload, note, request.PatientId, noteId, cancellationToken);
        if (progressErrors.Count > 0)
            return new NoteWorkspaceV2SaveResponse { IsValid = false, Errors = progressErrors };

        var interventionErrors = NormalizeAndValidateInterventions(payload);
        var proposedJson = JsonSerializer.Serialize(payload, SerializerOptions);
        try
        {
            DailyQuestionnaireDefinition.ValidateJsonWrite(note?.ContentJson, proposedJson);
        }
        catch (InvalidOperationException ex)
        {
            interventionErrors.Add(ex.Message);
        }
        interventionErrors.AddRange(ObjectiveMetricDimensions.ValidateJsonRevision(note?.ContentJson, proposedJson,
            note?.ObjectiveMetrics.Select(ObjectiveMetricInputV2.FromMetric), replacesAllMetrics: true));
        if (interventionErrors.Count > 0)
        {
            return new NoteWorkspaceV2SaveResponse
            {
                IsValid = false,
                Errors = interventionErrors
            };
        }

        NoteTemplateVersionDto? resolvedTemplateVersion = null;
        if (note?.TemplateVersionId is { } pinnedTemplateVersionId && noteTemplates is not null)
        {
            resolvedTemplateVersion = await noteTemplates.GetVersionAsync(pinnedTemplateVersionId, cancellationToken);
        }
        else if (note is null && noteTemplates is not null)
        {
            var templateVariant = request.IsReEvaluation
                ? NoteTemplateVariant.ReEvaluation
                : payload.DryNeedling is not null
                    ? NoteTemplateVariant.DryNeedling
                    : NoteTemplateVariant.Standard;
            resolvedTemplateVersion = await noteTemplates.ResolveAsync(request.NoteType, templateVariant, cancellationToken);
        }

        if (note is null)
        {
            ApplyTemplateDefaults(resolvedTemplateVersion, payload);
        }

        var scheduledVisits = await db.Appointments
            .Where(appointment => appointment.PatientId == request.PatientId && appointment.StartTimeUtc >= request.DateOfService.Date)
            .Select(appointment => appointment.StartTimeUtc)
            .ToListAsync(cancellationToken);

        payload.Plan.ComputedPlanOfCare = planOfCareCalculator.Compute(new PlanOfCareComputationRequest
        {
            NoteDate = request.DateOfService.Date,
            FrequencyDaysPerWeek = payload.Plan.TreatmentFrequencyDaysPerWeek,
            DurationWeeks = payload.Plan.TreatmentDurationWeeks,
            ScheduledVisits = scheduledVisits
        });

        if (string.IsNullOrWhiteSpace(payload.Plan.PlanOfCareNarrative))
        {
            payload.Plan.PlanOfCareNarrative = BuildPlanOfCareNarrative(payload.Plan);
        }

        var assessment = assessmentCompositionService.Compose(payload, patient);
        if (string.IsNullOrWhiteSpace(payload.Assessment.AssessmentNarrative))
        {
            payload.Assessment.AssessmentNarrative = assessment.Narrative;
        }

        payload.Assessment.SkilledPtJustification = assessment.SkilledPtJustification;
        if (payload.Assessment.DeficitCategories.Count == 0)
        {
            payload.Assessment.DeficitCategories = assessment.ContributingDeficits
                .Select(deficit => deficit.Split(':', 2)[0].Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var activeGoals = await db.PatientGoals
            .Where(goal => goal.PatientId == request.PatientId && goal.Status == GoalStatus.Active)
            .ToListAsync(cancellationToken);

        payload.Assessment.GoalSuggestions = goalManagementService
            .SuggestGoals(payload, patient)
            .Concat(goalManagementService.ReconcileGoals(payload, activeGoals)
                .Where(transition => transition.SuccessorGoal is not null)
                .Select(transition => transition.SuccessorGoal!))
            .GroupBy(goal => goal.Description, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

        var cptEntries = payload.Plan.SelectedCptCodes
            .Where(code => !string.IsNullOrWhiteSpace(code.Code))
            .Select(code =>
            {
                var normalizedCode = code.Code.Trim();

                return new CptCodeEntry
                {
                    Code = normalizedCode,
                    Units = Math.Max(0, code.Units),
                    Minutes = code.Minutes,
                    IsTimed = KnownTimedCptCodes.Codes.Contains(normalizedCode),
                    Modifiers = code.Modifiers
                        .Where(value => !string.IsNullOrWhiteSpace(value))
                        .Select(value => value.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    ModifierOptions = code.ModifierOptions
                        .Where(value => !string.IsNullOrWhiteSpace(value))
                        .Select(value => value.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    SuggestedModifiers = code.SuggestedModifiers
                        .Where(value => !string.IsNullOrWhiteSpace(value))
                        .Select(value => value.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    ModifierSource = ReferenceDataProvenanceNormalizer.NormalizeDocumentPath(code.ModifierSource)
                };
            })
            .ToList();

        var validation = await validationService.ValidateAsync(new NoteSaveComplianceRequest
        {
            PatientId = request.PatientId,
            ExistingNoteId = note?.Id,
            NoteType = request.NoteType,
            DateOfService = request.DateOfService,
            CptEntries = cptEntries,
            DiagnosisCodes = payload.Assessment.DiagnosisCodes
                .Where(code => !string.IsNullOrWhiteSpace(code.Code))
                .Select(code => code.Code.Trim())
                .ToList()
        }, cancellationToken);

        var saveResponse = new NoteWorkspaceV2SaveResponse();
        saveResponse.ApplyValidation(validation);

        if (OverrideWorkflow.RequiresHardStopAudit(validation) && validation.RuleType.HasValue)
        {
            await auditService.LogRuleEvaluationAsync(
                AuditEvent.HardStopTriggered(noteId, validation.RuleType.Value, currentUserId),
                cancellationToken);

            return saveResponse;
        }

        var templateErrors = ValidateTemplateRequirements(resolvedTemplateVersion, payload);
        if (templateErrors.Count > 0)
        {
            saveResponse.IsValid = false;
            saveResponse.Errors = saveResponse.Errors.Concat(templateErrors).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return saveResponse;
        }

        var overrideError = OverrideWorkflow.ValidateSubmission(validation, request.Override);
        if (!string.IsNullOrWhiteSpace(overrideError))
        {
            saveResponse.IsValid = false;
            saveResponse.Errors = saveResponse.Errors
                .Append(overrideError)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            return saveResponse;
        }

        if (!validation.IsValid && !validation.RequiresOverride)
        {
            return saveResponse;
        }

        List<OutcomeMeasureResult> existingOutcomeResults = note is null
            ? []
            : await db.OutcomeMeasureResults
                .Where(result => result.NoteId == note.Id)
                .ToListAsync(cancellationToken);

        var nonSelectableOutcomeErrors = GetNonSelectableOutcomeMeasureErrors(payload.Objective.OutcomeMeasures, existingOutcomeResults);
        // Guard the saved type too: changing the requested type must not bypass history retention.
        var preserveDailyOutcomes = note?.NoteType == NoteType.Daily || request.NoteType == NoteType.Daily;
        if (preserveDailyOutcomes && !HaveSameOutcomeMeasures(payload.Objective.OutcomeMeasures, existingOutcomeResults))
            nonSelectableOutcomeErrors.Add("Daily outcome measures are historical and read-only. Reload the saved results before saving.");
        if (nonSelectableOutcomeErrors.Count > 0)
        {
            saveResponse.IsValid = false;
            saveResponse.Errors = saveResponse.Errors
                .Concat(nonSelectableOutcomeErrors)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            return saveResponse;
        }

        if (preserveDailyOutcomes)
        {
            // UI round trips omit this PDF metadata; always restore the authoritative catalog value.
            foreach (var entry in payload.Objective.OutcomeMeasures)
                entry.MinimumDetectableChange = outcomeMeasureRegistry.GetDefinition(entry.MeasureType).MinimumClinicallyImportantDifference;
        }

        var now = DateTime.UtcNow;
        if (standaloneSource is not null)
        {
            standaloneSource.LastModifiedUtc = now > standaloneSource.LastModifiedUtc
                ? now : standaloneSource.LastModifiedUtc.AddTicks(TimeSpan.TicksPerMicrosecond);
            standaloneSource.ModifiedByUserId = currentUserId;
            standaloneSource.SyncState = SyncState.Pending;
        }
        note ??= new ClinicalNote
        {
            Id = noteId,
            PatientId = request.PatientId,
            ClinicId = clinicId,
            CreatedUtc = now
        };

        if (!note.TemplateVersionId.HasValue && resolvedTemplateVersion is not null)
        {
            note.TemplateVersionId = resolvedTemplateVersion.Id == Guid.Empty ? null : resolvedTemplateVersion.Id;
        }

        note.PatientId = request.PatientId;
        if (request.AppointmentId.HasValue)
        {
            if (note.AppointmentId is not null && note.AppointmentId != request.AppointmentId)
            {
                throw new InvalidOperationException("Appointment association cannot be changed once set.");
            }

            note.AppointmentId = request.AppointmentId;
        }
        note.NoteType = request.NoteType;
        note.IsReEvaluation = request.IsReEvaluation;
        note.DateOfService = request.DateOfService.Date;
        await ObjectiveMetricPersistence.FillComparisonsAsync(db, note, payload.Objective.Metrics, cancellationToken);
        note.ContentJson = JsonSerializer.Serialize(payload, SerializerOptions);
        note.CptCodesJson = JsonSerializer.Serialize(cptEntries, SerializerOptions);
        note.TotalTreatmentMinutes = payload.DryNeedling is not null
            ? 0
            : ResolveTotalTreatmentMinutes(cptEntries);
        note.LastModifiedUtc = now;
        note.ModifiedByUserId = currentUserId;
        note.SyncState = SyncState.Pending;
        note.ClinicId = clinicId;

        if (db.Entry(note).State == EntityState.Detached)
        {
            db.ClinicalNotes.Add(note);
        }

        await ObjectiveMetricPersistence.ReplaceAsync(db, note, payload.Objective.Metrics, cancellationToken);
        if (!preserveDailyOutcomes)
            await SyncOutcomeMeasuresAsync(note, clinicId, currentUserId, payload, existingOutcomeResults);
        await SyncPatientGoalsAsync(note, clinicId, payload, cancellationToken);

        if (request.Override is not null)
        {
            if (overrideService is null)
            {
                throw new InvalidOperationException("Override service is not configured.");
            }

            await overrideService.ApplyOverrideAsync(
                OverrideWorkflow.BuildRequest(note.Id, request.Override, currentUserId),
                cancellationToken);
        }
        else
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        if (request.Override is not null)
        {
            saveResponse.IsValid = true;
            saveResponse.RequiresOverride = false;
            saveResponse.RuleType = null;
            saveResponse.IsOverridable = false;
            saveResponse.OverrideRequirements = [];
        }

        saveResponse.Workspace = await BuildLoadResponseAsync(note, cancellationToken);
        return saveResponse;
    }

    private NoteWorkspaceV2Payload BuildEvaluationSeedPayload(IntakeForm intake, bool fromLockedSubmittedIntake)
    {
        var draft = DeserializeIntakeDraft(intake);
        var structuredData = ResolveStructuredIntakeData(intake, draft);
        draft = intakeDraftCanonicalizer.CreateCanonicalCopy(draft, structuredData);
        structuredData = draft.StructuredData ?? structuredData;
        var (locations, otherLocation) = MapIntakeLocations(draft, structuredData);
        var medicationEntries = structuredData.MedicationIds
            .Select(id => intakeReferenceData.GetMedication(id)?.DisplayLabel ?? id)
            .Where(label => !string.IsNullOrWhiteSpace(label))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(label => label, StringComparer.OrdinalIgnoreCase)
            .Select(label => new MedicationEntryV2 { Name = label })
            .ToList();
        if (!structuredData.NoMedications && !string.IsNullOrWhiteSpace(structuredData.OtherMedications))
        {
            medicationEntries.Add(new MedicationEntryV2 { Name = structuredData.OtherMedications.Trim() });
        }

        var livingSituationSelections = ResolveStructuredLabels(
            structuredData.LivingSituationIds,
            draft.SelectedLivingSituations,
            intakeReferenceData.GetLivingSituation);
        var houseLayoutSelections = ResolveStructuredLabels(
            structuredData.HouseLayoutOptionIds,
            draft.SelectedHouseLayoutOptions,
            intakeReferenceData.GetHouseLayoutOption);
        var comorbiditySelections = ResolveStructuredLabels(
            structuredData.ComorbidityIds,
            draft.SelectedComorbidities,
            intakeReferenceData.GetComorbidity);
        if (!structuredData.NoComorbidities && !string.IsNullOrWhiteSpace(structuredData.OtherMedicalHistory))
        {
            comorbiditySelections = comorbiditySelections.Append(structuredData.OtherMedicalHistory.Trim()).ToList();
        }

        var assistiveDeviceSelections = ResolveStructuredLabels(
            structuredData.AssistiveDeviceIds,
            draft.SelectedAssistiveDevices,
            intakeReferenceData.GetAssistiveDevice);
        var recommendedOutcomeMeasures = draft.RecommendedOutcomeMeasures
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var painDescriptorLabels = structuredData.PainDescriptorIds
            .Select(id => intakeReferenceData.GetPainDescriptor(id)?.Label ?? id)
            .Where(label => !string.IsNullOrWhiteSpace(label))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(label => label, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var bodyPartLabels = structuredData.BodyPartSelections
            .Select(selection => intakeReferenceData.GetBodyPart(selection.BodyPartId)?.Label)
            .Where(label => !string.IsNullOrWhiteSpace(label))
            .Select(label => label!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(label => label, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var functionalLimitations = string.IsNullOrWhiteSpace(draft.FunctionalLimitations)
            ? null
            : draft.FunctionalLimitations.Trim();
        var currentLevelOfFunction = string.IsNullOrWhiteSpace(draft.CurrentLevelOfFunction)
            ? null
            : draft.CurrentLevelOfFunction.Trim();
        var initialOutcomeMeasureSummary = BuildInitialOutcomeMeasureSummary(draft.InitialOutcomeMeasureReports);
        var structuredFunctionalLimitations = structuredData.FunctionalLimitations
            .Select(selection => new
            {
                Selection = selection,
                BodyPart = Enum.TryParse<BodyPart>(selection.BodyPart, ignoreCase: true, out var parsed)
                    ? parsed
                    : BodyPart.Other
            })
            .Where(entry => entry.BodyPart != BodyPart.Other
                && !string.IsNullOrWhiteSpace(entry.Selection.Category)
                && !string.IsNullOrWhiteSpace(entry.Selection.Activity))
            .Select(entry => new FunctionalLimitationEntryV2
            {
                Id = string.IsNullOrWhiteSpace(entry.Selection.Id)
                    ? $"{entry.BodyPart}:{entry.Selection.Category.Trim()}:{entry.Selection.Activity.Trim()}"
                    : entry.Selection.Id.Trim(),
                BodyPart = entry.BodyPart,
                Category = entry.Selection.Category.Trim(),
                Description = entry.Selection.Activity.Trim(),
                WordingVersion = entry.Selection.WordingVersion,
                IsSourceBacked = true
            })
            .ToList();
        var subjectiveIntake = structuredData.Subjective;

        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Evaluation,
            SeedContext = new WorkspaceSeedContextV2
            {
                Kind = WorkspaceSeedKind.IntakePrefill,
                SourceIntakeId = intake.Id,
                SourceIntakeDefinitionId = intake.QuestionnaireDefinitionId ?? IntakeQuestionnaireDefinitions.EvaluationFullV1,
                SourceIntakeVersionUtc = intake.SubmittedAt ?? intake.LastModifiedUtc,
                FromLockedSubmittedIntake = fromLockedSubmittedIntake,
                SourceReferenceDateUtc = intake.SubmittedAt ?? intake.LastModifiedUtc
            },
            IntakeOutcomes = fromLockedSubmittedIntake ? IntakeOutcomeProjection.From(intake) : null,
            Subjective = new WorkspaceSubjectiveV2
            {
                Problems = (draft.PainSeverityProvided && draft.PainSeverityScore.HasValue) || bodyPartLabels.Count > 0 || painDescriptorLabels.Count > 0
                    ? ["Pain"]
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                Locations = locations,
                OtherLocation = otherLocation,
                CurrentPainScore = Math.Clamp(draft.PainSeverityScore ?? 0, 0, 10),
                IsPainScoreDocumented = draft.PainSeverityProvided && draft.PainSeverityScore.HasValue,
                LivingSituation = livingSituationSelections.ToHashSet(StringComparer.OrdinalIgnoreCase),
                OtherLivingSituation = houseLayoutSelections.Count == 0
                    ? null
                    : string.Join("; ", houseLayoutSelections.OrderBy(value => value, StringComparer.OrdinalIgnoreCase)),
                Comorbidities = comorbiditySelections.ToHashSet(StringComparer.OrdinalIgnoreCase),
                AssistiveDevice = new AssistiveDeviceDetailsV2
                {
                    UsesAssistiveDevice = structuredData.NoAssistiveDevices
                        ? false
                        : draft.UsesAssistiveDevices || assistiveDeviceSelections.Count > 0,
                    Devices = assistiveDeviceSelections.ToHashSet(StringComparer.OrdinalIgnoreCase)
                },
                TakingMedications = structuredData.NoMedications
                    ? false
                    : medicationEntries.Count > 0 ? true : null,
                Medications = medicationEntries,
                OnsetDate = subjectiveIntake.OnsetDate,
                OnsetOverAYearAgo = subjectiveIntake.OnsetOverAYearAgo,
                CauseUnknown = subjectiveIntake.CauseUnknown,
                KnownCause = subjectiveIntake.CauseUnknown ? null : subjectiveIntake.KnownCause,
                PriorFunctionalLevel = subjectiveIntake.PriorFunctionalLevel.ToHashSet(StringComparer.OrdinalIgnoreCase),
                CurrentLevelOfFunction = currentLevelOfFunction,
                FunctionalLimitations = structuredFunctionalLimitations,
                AdditionalFunctionalLimitations = functionalLimitations,
                Imaging = new ImagingDetailsV2
                {
                    HasImaging = subjectiveIntake.HasImaging,
                    Modalities = subjectiveIntake.ImagingModalities.ToHashSet(StringComparer.OrdinalIgnoreCase),
                    OtherModality = subjectiveIntake.OtherImagingModality,
                    PositiveFindings = null,
                    Findings = subjectiveIntake.ImagingFindings
                },
                NarrativeContext = new SubjectNarrativeContextV2
                {
                    ChiefComplaint = bodyPartLabels.Count == 0
                        ? null
                        : $"Intake concern areas: {string.Join(", ", bodyPartLabels)}",
                    HistoryOfPresentIllness = painDescriptorLabels.Count == 0
                        ? null
                        : $"Intake pain descriptors: {string.Join(", ", painDescriptorLabels)}",
                    DifficultyExperienced = currentLevelOfFunction,
                    MechanismOfInjury = subjectiveIntake.CauseUnknown ? "Patient reports cause is unknown." : subjectiveIntake.KnownCause,
                    PatientHistorySummary = string.IsNullOrWhiteSpace(draft.MedicalHistoryNotes)
                        ? null
                        : draft.MedicalHistoryNotes.Trim()
                }
            },
            Objective = new WorkspaceObjectiveV2
            {
                PrimaryBodyPart = ResolvePrimaryBodyPart(draft, structuredData),
                RecommendedOutcomeMeasures = recommendedOutcomeMeasures,
                ClinicalObservationNotes = initialOutcomeMeasureSummary
            },
            Assessment = new WorkspaceAssessmentV2
            {
                FunctionalLimitationsSummary = functionalLimitations ?? string.Empty
            }
        };

        return payload;
    }

    private static string? BuildInitialOutcomeMeasureSummary(IEnumerable<InitialOutcomeMeasureReportDraft>? reports)
    {
        var values = reports?
            .Where(report => !report.Skipped)
            .Select(FormatInitialOutcomeMeasureReport)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return values is { Count: > 0 }
            ? $"Patient-reported prior functional score: {string.Join("; ", values)}"
            : null;
    }

    private static string? FormatInitialOutcomeMeasureReport(InitialOutcomeMeasureReportDraft report)
    {
        var parts = new List<string>();
        AddIfPresent(parts, report.AssignedMeasureAbbreviation);
        AddIfPresent(parts, report.PatientEnteredMeasureName);
        AddIfPresent(parts, report.ScoreText, "score");
        if (report.CompletedDate.HasValue)
        {
            parts.Add($"completed {report.CompletedDate.Value:yyyy-MM-dd}");
        }

        AddIfPresent(parts, report.Notes);
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    private static void AddIfPresent(List<string> values, string? value, string? label = null)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        values.Add(label is null ? value.Trim() : $"{label}: {value.Trim()}");
    }

    private static IntakeResponseDraft DeserializeIntakeDraft(IntakeForm intake)
    {
        try
        {
            var draft = JsonSerializer.Deserialize<IntakeResponseDraft>(intake.ResponseJson, SerializerOptions);
            if (draft is not null)
            {
                IntakeDraftPersistence.HydratePainSeverityDocumentationFlag(draft, intake.ResponseJson);
                draft.PatientId = intake.PatientId;
                draft.IntakeId = intake.Id;
                draft.IsLocked = intake.IsLocked;
                draft.IsSubmitted = intake.SubmittedAt.HasValue;
                return draft;
            }
        }
        catch (JsonException)
        {
        }

        return new IntakeResponseDraft
        {
            PatientId = intake.PatientId,
            IntakeId = intake.Id,
            IsLocked = intake.IsLocked,
            IsSubmitted = intake.SubmittedAt.HasValue
        };
    }

    private static void NormalizeCptModifierSources(IEnumerable<PlannedCptCodeV2>? codes)
    {
        if (codes is null)
        {
            return;
        }

        foreach (var code in codes)
        {
            code.ModifierSource = ReferenceDataProvenanceNormalizer.NormalizeDocumentPath(code.ModifierSource);
        }
    }

    private List<string> NormalizeAndValidateInterventions(NoteWorkspaceV2Payload payload)
    {
        var errors = new List<string>();
        var catalog = workspaceCatalogs.GetInterventionLibraryCatalog();

        foreach (var row in payload.Objective.ExerciseRows ?? [])
        {
            row.SuggestedExercise = row.SuggestedExercise?.Trim() ?? string.Empty;
            row.ActualExercisePerformed = row.ActualExercisePerformed?.Trim() ?? string.Empty;
            row.Notes = NormalizeOptional(row.Notes);
            row.Category = NormalizeOptional(row.Category);
            row.AssistanceLevel = NormalizeOptional(row.AssistanceLevel);
            row.Cueing = NormalizeOptional(row.Cueing);

            if (!string.IsNullOrWhiteSpace(row.SourceItemId))
            {
                var source = workspaceCatalogs.GetInterventionLibraryItem(row.SourceItemId ?? string.Empty);
                if (source is null || source.Kind != InterventionKind.Exercise)
                {
                    errors.Add("A source-backed exercise references an unknown intervention-library item.");
                    continue;
                }

                row.SourceItemId = source.Id;
                row.SourceCatalogVersion = catalog.Version;
                row.SuggestedExercise = source.Name;
                row.ActualExercisePerformed = source.Name;
                row.Category = source.Category;
                row.InterventionRegion = source.Region;
                row.IsSourceBacked = true;
            }
            else
            {
                row.SourceItemId = null;
                row.SourceCatalogVersion = null;
                row.IsSourceBacked = false;
            }

            var name = string.IsNullOrWhiteSpace(row.ActualExercisePerformed)
                ? row.SuggestedExercise
                : row.ActualExercisePerformed;
            if (string.IsNullOrWhiteSpace(name))
            {
                errors.Add("Exercise name is required.");
            }
            else if (name.Length > 200)
            {
                errors.Add("Exercise name cannot exceed 200 characters.");
            }

            ValidateLength(row.Notes, 2000, "Exercise notes", errors);
            ValidatePrescription(row, errors);
            ValidateClinicalOption(row.AssistanceLevel, AllowedAssistanceLevels, "Exercise assistance", errors);
            ValidateClinicalOption(row.Cueing, AllowedCueingValues, "Exercise cueing", errors);

            row.SetsRepsDuration = BuildLegacyDosage(row.Prescription, row.SetsRepsDuration);
        }

        foreach (var entry in payload.Plan.GeneralInterventions ?? [])
        {
            var isLegacyManualCategory = entry.Kind == InterventionKind.General &&
                (string.Equals(entry.Category, "Manual", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(entry.Category, "Manual Work Technique", StringComparison.OrdinalIgnoreCase));
            entry.Name = entry.Name?.Trim() ?? string.Empty;
            entry.Category = NormalizeOptional(entry.Category);
            entry.Notes = NormalizeOptional(entry.Notes);
            entry.Response = NormalizeOptional(entry.Response);
            entry.AssistanceLevel = NormalizeOptional(entry.AssistanceLevel);
            entry.Cueing = NormalizeOptional(entry.Cueing);
            entry.Kind = ResolveInterventionKind(entry.Kind, entry.Category);

            if (!string.IsNullOrWhiteSpace(entry.SourceItemId))
            {
                var source = workspaceCatalogs.GetInterventionLibraryItem(entry.SourceItemId ?? string.Empty);
                if (source is null || source.Kind != InterventionKind.ManualTechnique)
                {
                    errors.Add("A source-backed manual technique references an unknown intervention-library item.");
                    continue;
                }

                entry.Kind = InterventionKind.ManualTechnique;
                entry.SourceItemId = source.Id;
                entry.SourceCatalogVersion = catalog.Version;
                entry.Name = source.Name;
                entry.Category = source.Category;
                entry.InterventionRegion = source.Region;
                entry.IsSourceBacked = true;
            }
            else
            {
                entry.SourceItemId = null;
                entry.SourceCatalogVersion = null;
                entry.IsSourceBacked = false;
                if (entry.Kind == InterventionKind.ManualTechnique && !entry.InterventionRegion.HasValue)
                {
                    if (isLegacyManualCategory)
                    {
                        entry.InterventionRegion = InterventionRegion.General;
                    }
                    else
                    {
                        errors.Add("Body region is required for a custom manual technique.");
                    }
                }
            }

            if (entry.Kind == InterventionKind.ManualTechnique && string.IsNullOrWhiteSpace(entry.Name))
            {
                errors.Add("Technique name is required.");
            }
            else if (entry.Name.Length > 200)
            {
                errors.Add("Technique name cannot exceed 200 characters.");
            }
            ValidateLength(entry.Notes, 2000, "Technique notes", errors);
            ValidateLength(entry.Response, 2000, "Technique response", errors);
            if (entry.Kind == InterventionKind.ManualTechnique && entry.TimeMinutes is < 1 or > 1440)
            {
                errors.Add("Technique minutes must be between 1 and 1440.");
            }
            ValidateClinicalOption(entry.AssistanceLevel, AllowedAssistanceLevels, "Technique assistance", errors);
            ValidateClinicalOption(entry.Cueing, AllowedCueingValues, "Technique cueing", errors);

            if (!string.IsNullOrWhiteSpace(entry.CptCode) &&
                !workspaceCatalogs.SearchCpt(entry.CptCode, 100).Any(item =>
                    string.Equals(item.Code, entry.CptCode.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add($"Technique CPT code '{entry.CptCode}' is not available in the current catalog.");
            }
        }

        return errors.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void ValidatePrescription(ExerciseRowV2 row, List<string> errors)
    {
        if (row.Prescription is null)
        {
            return;
        }

        if (row.Prescription.Sets is < 1 or > 999)
        {
            errors.Add("Exercise sets must be between 1 and 999.");
        }
        if (row.Prescription.Repetitions is < 1 or > 999)
        {
            errors.Add("Exercise repetitions must be between 1 and 999.");
        }

        row.Prescription.Frequency = NormalizeOptional(row.Prescription.Frequency);
        if (row.Prescription.Frequency is { Length: > 50 })
        {
            errors.Add("Exercise frequency cannot exceed 50 characters.");
        }
        else if (!string.IsNullOrWhiteSpace(row.Prescription.Frequency) &&
                 !row.Prescription.Frequency.Any(char.IsLetterOrDigit))
        {
            errors.Add("Exercise frequency must contain at least one letter or number.");
        }
    }

    private static string? BuildLegacyDosage(ExercisePrescriptionV2? prescription, string? existing)
    {
        if (prescription is null ||
            (!prescription.Sets.HasValue && !prescription.Repetitions.HasValue && string.IsNullOrWhiteSpace(prescription.Frequency)))
        {
            return NormalizeOptional(existing);
        }

        var values = new List<string>();
        if (prescription.Sets.HasValue) values.Add($"{prescription.Sets.Value} sets");
        if (prescription.Repetitions.HasValue) values.Add($"{prescription.Repetitions.Value} reps");
        if (!string.IsNullOrWhiteSpace(prescription.Frequency)) values.Add(prescription.Frequency.Trim());
        return string.Join("; ", values);
    }

    private static InterventionKind ResolveInterventionKind(InterventionKind kind, string? category) =>
        kind != InterventionKind.General
            ? kind
            : string.Equals(category, "Manual", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(category, "Manual Work Technique", StringComparison.OrdinalIgnoreCase)
                ? InterventionKind.ManualTechnique
                : InterventionKind.General;

    private static void NormalizeLegacyInterventionKinds(NoteWorkspaceV2Payload payload)
    {
        foreach (var entry in payload.Plan?.GeneralInterventions ?? [])
        {
            entry.Kind = ResolveInterventionKind(entry.Kind, entry.Category);
        }
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static void ValidateLength(string? value, int maximum, string label, List<string> errors)
    {
        if (value is { Length: > 0 } && value.Length > maximum)
        {
            errors.Add($"{label} cannot exceed {maximum} characters.");
        }
    }

    private static void ValidateClinicalOption(
        string? value,
        IReadOnlySet<string> allowedValues,
        string label,
        List<string> errors)
    {
        if (!string.IsNullOrWhiteSpace(value) && !allowedValues.Contains(value.Trim()))
        {
            errors.Add($"{label} must use an approved option.");
        }
    }

    private static IntakeStructuredDataDto ResolveStructuredIntakeData(IntakeForm intake, IntakeResponseDraft draft)
    {
        if (!string.IsNullOrWhiteSpace(intake.StructuredDataJson)
            && !string.Equals(intake.StructuredDataJson.Trim(), "{}", StringComparison.Ordinal)
            && IntakeStructuredDataJson.TryParse(intake.StructuredDataJson, out var structuredData, out _))
        {
            return structuredData;
        }

        return draft.StructuredData ?? new IntakeStructuredDataDto();
    }

    private static IReadOnlyList<string> ResolveStructuredLabels(
        IEnumerable<string> canonicalIds,
        IEnumerable<string> fallbackValues,
        Func<string, PTDoc.Application.ReferenceData.IntakeCatalogOptionDto?> resolver)
    {
        var mappedValues = canonicalIds
            .Select(id => resolver(id)?.Label)
            .Where(label => !string.IsNullOrWhiteSpace(label))
            .Select(label => label!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(label => label, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (mappedValues.Count > 0)
        {
            return mappedValues;
        }

        return fallbackValues
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static (HashSet<string> Locations, string? OtherLocation) MapIntakeLocations(
        IntakeResponseDraft draft,
        IntakeStructuredDataDto structuredData)
    {
        var locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var otherLocations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var region in (draft.SelectedBodyRegion ?? string.Empty)
                     .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            MapRegionKey(region, locations, otherLocations);
        }

        foreach (var selection in structuredData.BodyPartSelections)
        {
            MapBodyPartSelection(selection, locations, otherLocations);
        }

        return (locations, otherLocations.Count == 0 ? null : string.Join(", ", otherLocations.OrderBy(value => value, StringComparer.OrdinalIgnoreCase)));
    }

    private static void MapRegionKey(string regionKey, HashSet<string> locations, HashSet<string> otherLocations)
    {
        if (regionKey.Contains("Neck", StringComparison.OrdinalIgnoreCase) || regionKey.Contains("Head", StringComparison.OrdinalIgnoreCase))
        {
            locations.Add("Neck");
            return;
        }

        if (regionKey.Contains("Back", StringComparison.OrdinalIgnoreCase) || regionKey.Contains("Torso", StringComparison.OrdinalIgnoreCase))
        {
            locations.Add("Back");
            return;
        }

        if (regionKey.Contains("Shoulder", StringComparison.OrdinalIgnoreCase))
        {
            if (regionKey.Contains("Right", StringComparison.OrdinalIgnoreCase))
            {
                locations.Add("Right shoulder");
                return;
            }

            if (regionKey.Contains("Left", StringComparison.OrdinalIgnoreCase))
            {
                locations.Add("Left shoulder");
                return;
            }
        }

        if (regionKey.Contains("Arm", StringComparison.OrdinalIgnoreCase)
            || regionKey.Contains("Hand", StringComparison.OrdinalIgnoreCase)
            || regionKey.Contains("Elbow", StringComparison.OrdinalIgnoreCase)
            || regionKey.Contains("Forearm", StringComparison.OrdinalIgnoreCase))
        {
            if (regionKey.Contains("Right", StringComparison.OrdinalIgnoreCase))
            {
                locations.Add("Right arm");
                return;
            }

            if (regionKey.Contains("Left", StringComparison.OrdinalIgnoreCase))
            {
                locations.Add("Left arm");
                return;
            }
        }

        if (regionKey.Contains("Leg", StringComparison.OrdinalIgnoreCase)
            || regionKey.Contains("Thigh", StringComparison.OrdinalIgnoreCase)
            || regionKey.Contains("Knee", StringComparison.OrdinalIgnoreCase)
            || regionKey.Contains("Calf", StringComparison.OrdinalIgnoreCase)
            || regionKey.Contains("Foot", StringComparison.OrdinalIgnoreCase))
        {
            if (regionKey.Contains("Right", StringComparison.OrdinalIgnoreCase))
            {
                locations.Add("Right leg");
                return;
            }

            if (regionKey.Contains("Left", StringComparison.OrdinalIgnoreCase))
            {
                locations.Add("Left leg");
                return;
            }
        }

        otherLocations.Add(HumanizeRegion(regionKey));
    }

    private static void MapBodyPartSelection(
        IntakeBodyPartSelectionDto selection,
        HashSet<string> locations,
        HashSet<string> otherLocations)
    {
        var bodyPartId = selection.BodyPartId?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(bodyPartId))
        {
            return;
        }

        var lateralities = selection.Lateralities ?? [];

        if (bodyPartId.Contains("neck", StringComparison.OrdinalIgnoreCase)
            || bodyPartId.Contains("cervical", StringComparison.OrdinalIgnoreCase))
        {
            locations.Add("Neck");
            return;
        }

        if (bodyPartId.Contains("lumbar", StringComparison.OrdinalIgnoreCase)
            || bodyPartId.Contains("thoracic", StringComparison.OrdinalIgnoreCase)
            || bodyPartId.Contains("sacrum", StringComparison.OrdinalIgnoreCase)
            || bodyPartId.Contains("coccyx", StringComparison.OrdinalIgnoreCase))
        {
            locations.Add("Back");
            return;
        }

        if (bodyPartId.Contains("shoulder", StringComparison.OrdinalIgnoreCase))
        {
            AddLateralityScopedLocation(locations, lateralities, "shoulder");
            return;
        }

        if (bodyPartId.Contains("elbow", StringComparison.OrdinalIgnoreCase)
            || bodyPartId.Contains("wrist", StringComparison.OrdinalIgnoreCase)
            || bodyPartId.Contains("hand", StringComparison.OrdinalIgnoreCase)
            || bodyPartId.Contains("finger", StringComparison.OrdinalIgnoreCase)
            || bodyPartId.Contains("thumb", StringComparison.OrdinalIgnoreCase)
            || bodyPartId.Contains("forearm", StringComparison.OrdinalIgnoreCase))
        {
            AddLateralityScopedLocation(locations, lateralities, "arm");
            return;
        }

        if (bodyPartId.Contains("hip", StringComparison.OrdinalIgnoreCase)
            || bodyPartId.Contains("knee", StringComparison.OrdinalIgnoreCase)
            || bodyPartId.Contains("ankle", StringComparison.OrdinalIgnoreCase)
            || bodyPartId.Contains("foot", StringComparison.OrdinalIgnoreCase)
            || bodyPartId.Contains("toe", StringComparison.OrdinalIgnoreCase)
            || bodyPartId.Contains("heel", StringComparison.OrdinalIgnoreCase)
            || bodyPartId.Contains("arch", StringComparison.OrdinalIgnoreCase)
            || bodyPartId.Contains("achilles", StringComparison.OrdinalIgnoreCase))
        {
            AddLateralityScopedLocation(locations, lateralities, "leg");
            return;
        }

        if (bodyPartId.Contains("pelvic", StringComparison.OrdinalIgnoreCase))
        {
            otherLocations.Add("Pelvic floor");
            return;
        }

        otherLocations.Add(bodyPartId.Replace('-', ' '));
    }

    private static void AddLateralityScopedLocation(HashSet<string> locations, IReadOnlyCollection<string> lateralities, string suffix)
    {
        if (lateralities.Any(value => string.Equals(value, "right", StringComparison.OrdinalIgnoreCase)))
        {
            locations.Add($"Right {suffix}");
        }

        if (lateralities.Any(value => string.Equals(value, "left", StringComparison.OrdinalIgnoreCase)))
        {
            locations.Add($"Left {suffix}");
        }

        if (lateralities.Count == 0)
        {
            locations.Add(suffix.Equals("shoulder", StringComparison.OrdinalIgnoreCase) ? "Right shoulder" : $"Right {suffix}");
            locations.Add(suffix.Equals("shoulder", StringComparison.OrdinalIgnoreCase) ? "Left shoulder" : $"Left {suffix}");
        }
    }

    private BodyPart ResolvePrimaryBodyPart(IntakeResponseDraft draft, IntakeStructuredDataDto structuredData)
    {
        foreach (var selection in structuredData.BodyPartSelections)
        {
            var mapped = intakeBodyPartMapper.MapBodyPartId(selection.BodyPartId);
            if (mapped != BodyPart.Other)
            {
                return mapped;
            }
        }

        foreach (var region in (draft.SelectedBodyRegion ?? string.Empty)
                     .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var mapped = IntakeBodyRegionMapper.Map(region);
            if (mapped != BodyPart.Other)
            {
                return mapped;
            }
        }

        return BodyPart.Other;
    }

    private static string HumanizeRegion(string rawValue)
    {
        return rawValue
            .Replace("Left", " Left ", StringComparison.Ordinal)
            .Replace("Right", " Right ", StringComparison.Ordinal)
            .Replace("Front", " Front", StringComparison.Ordinal)
            .Replace("Back", " Back", StringComparison.Ordinal)
            .Replace("Upperback", "Upper Back", StringComparison.OrdinalIgnoreCase)
            .Replace("Lowerback", "Lower Back", StringComparison.OrdinalIgnoreCase)
            .Replace("Midback", "Mid Back", StringComparison.OrdinalIgnoreCase)
            .Replace("Lowercalf", "Lower Calf", StringComparison.OrdinalIgnoreCase)
            .Replace("Midtorso", "Mid Torso", StringComparison.OrdinalIgnoreCase)
            .Trim();
    }

    private static NoteWorkspaceV2Payload BuildCarryForwardSeedPayload(
        NoteWorkspaceV2Payload sourcePayload,
        NoteType targetNoteType,
        Guid sourceNoteId,
        NoteType sourceNoteType,
        DateTime sourceNoteDateOfService)
    {
        var payload = ClonePayload(sourcePayload);
        payload.NoteType = targetNoteType;
        payload.SeedContext = new WorkspaceSeedContextV2
        {
            Kind = WorkspaceSeedKind.SignedCarryForward,
            SourceNoteId = sourceNoteId,
            SourceNoteType = sourceNoteType,
            SourceReferenceDateUtc = sourceNoteDateOfService
        };

        // Carry forward stable structured context, but clear prior visit measurements,
        // scored outcomes, AI/narrative artifacts, and billing selections.
        payload.Objective.Metrics = [];
        payload.Objective.OutcomeMeasures = [];
        payload.Objective.SpecialTests = [];
        payload.Objective.GaitObservation = new GaitObservationV2();
        payload.Objective.PostureObservation = new PostureObservationV2();
        payload.Objective.PalpationObservation = new PalpationObservationV2();
        payload.Objective.ClinicalObservationNotes = null;

        payload.Assessment.AssessmentNarrative = string.Empty;
        payload.Assessment.FunctionalLimitationsSummary = string.Empty;
        payload.Assessment.DeficitsSummary = string.Empty;
        payload.Assessment.SkilledPtJustification = null;
        payload.Assessment.GoalSuggestions = [];

        payload.Plan.SelectedCptCodes = [];
        payload.Plan.ClinicalSummary = null;
        payload.Plan.ComputedPlanOfCare = new ComputedPlanOfCareV2();
        payload.DailyTreatment = new WorkspaceDailyTreatmentV2();
        payload.IntakeOutcomes = null; // A new encounter must not relabel prior patient answers as current.
        if (targetNoteType == NoteType.Daily)
        {
            // Preserve stable diagnoses and activity context, but never present a prior complaint
            // or prior visit's pain ratings as today's Daily patient report.
            payload.Subjective.Problems = [];
            payload.Subjective.OtherProblem = null;
            payload.Subjective.CurrentPainScore = 0;
            payload.Subjective.BestPainScore = 0;
            payload.Subjective.WorstPainScore = 0;
            payload.Subjective.IsPainScoreDocumented = false;
            payload.Subjective.PainFrequency = string.Empty;
            payload.Subjective.NarrativeContext ??= new();
            payload.Subjective.NarrativeContext.ChiefComplaint = null;
        }
        if (targetNoteType == NoteType.ProgressNote)
            payload.ProgressQuestionnaire = new WorkspaceProgressNoteQuestionnaireV2
            { Activities = ProgressActivityTracking.BaselineFrom(sourcePayload, sourceNoteId) };

        return payload;
    }

    private async Task<NoteWorkspaceV2LoadResponse> BuildLoadResponseAsync(
        ClinicalNote note,
        CancellationToken cancellationToken)
    {
        var deserialization = await DeserializePayloadAsync(note, cancellationToken);
        var payload = deserialization.Payload;
        NormalizeLegacyInterventionKinds(payload);
        var dryNeedlingNormalized = DryNeedlingBillingPolicy.Enforce(payload);
        var hasPersistedDryNeedlingBilling = payload.DryNeedling is not null
            && (note.TotalTreatmentMinutes.GetValueOrDefault() != 0
                || !string.Equals(note.CptCodesJson?.Trim(), "[]", StringComparison.Ordinal));
        payload.DailyTreatment ??= new WorkspaceDailyTreatmentV2();

        // JSON preserves deliberately blank/unfinished rows. Relational fallback has
        // the same dimensions; never duplicate unknown legacy mode into active/passive.
        if (payload.Objective.MeasurementSchemaVersion is null)
            payload.Objective.Metrics = ObjectiveMetricDimensions.SavedMeasurements(payload.Objective,
                note.ObjectiveMetrics.OrderBy(m => m.Id).Select(ObjectiveMetricInputV2.FromMetric));
        // Historical ROM comparisons are evidence from the saved note.
        // Keep the existing draft preview for other measurement types.
        if (!note.IsFinalized)
            await ObjectiveMetricPersistence.FillComparisonsAsync(db, note,
                payload.Objective.Metrics.Where(metric => metric.MetricType != MetricType.ROM), cancellationToken);

        var persistedOutcomeResults = await db.OutcomeMeasureResults
            .Where(result => result.NoteId == note.Id)
            .OrderBy(result => result.DateRecorded)
            .ToListAsync(cancellationToken);

        if (persistedOutcomeResults.Count > 0)
        {
            payload.Objective.OutcomeMeasures = persistedOutcomeResults
                .Select(result => new OutcomeMeasureEntryV2
                {
                    MeasureType = result.MeasureType,
                    Score = result.Score,
                    RecordedAtUtc = result.DateRecorded,
                    MinimumDetectableChange = outcomeMeasureRegistry.GetDefinition(result.MeasureType).MinimumClinicallyImportantDifference
                })
                .ToList();
        }

        var persistedGoals = await db.PatientGoals
            .Where(goal => goal.PatientId == note.PatientId)
            .OrderBy(goal => goal.Status)
            .ThenBy(goal => goal.CreatedUtc)
            .Select(goal => new WorkspaceGoalEntryV2
            {
                PatientGoalId = goal.Id,
                Description = goal.Description,
                Category = goal.Category,
                Timeframe = goal.Timeframe,
                Status = goal.Status,
                Source = goal.Source,
                MatchedFunctionalLimitationId = goal.MatchedFunctionalLimitationId
            })
            .ToListAsync(cancellationToken);

        if (persistedGoals.Count > 0)
        {
            payload.Assessment.Goals = persistedGoals;
        }

        var patient = await db.Patients.FirstAsync(p => p.Id == note.PatientId, cancellationToken);
        payload.Assessment.GoalSuggestions = goalManagementService
            .SuggestGoals(payload, patient)
            .Concat(goalManagementService.ReconcileGoals(
                payload,
                await db.PatientGoals
                    .Where(goal => goal.PatientId == note.PatientId && goal.Status == GoalStatus.Active)
                    .ToListAsync(cancellationToken))
                .Where(transition => transition.SuccessorGoal is not null)
                .Select(transition => transition.SuccessorGoal!))
            .GroupBy(goal => goal.Description, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

        payload.Plan.ComputedPlanOfCare = planOfCareCalculator.Compute(new PlanOfCareComputationRequest
        {
            NoteDate = note.DateOfService.Date,
            FrequencyDaysPerWeek = payload.Plan.TreatmentFrequencyDaysPerWeek,
            DurationWeeks = payload.Plan.TreatmentDurationWeeks,
            ScheduledVisits = await db.Appointments
                .Where(appointment => appointment.PatientId == note.PatientId && appointment.StartTimeUtc >= note.DateOfService.Date)
                .Select(appointment => appointment.StartTimeUtc)
                .ToListAsync(cancellationToken)
        });

        if (string.IsNullOrWhiteSpace(payload.Plan.PlanOfCareNarrative))
        {
            payload.Plan.PlanOfCareNarrative = BuildPlanOfCareNarrative(payload.Plan);
        }

        if ((deserialization.CanBackfill || dryNeedlingNormalized || hasPersistedDryNeedlingBilling)
            && ShouldBackfillCanonicalWorkspacePayload(note))
        {
            note.ContentJson = JsonSerializer.Serialize(payload, SerializerOptions);
            if (dryNeedlingNormalized || hasPersistedDryNeedlingBilling)
            {
                note.CptCodesJson = "[]";
                note.TotalTreatmentMinutes = 0;
            }
            await db.SaveChangesAsync(cancellationToken);
        }

        NoteTemplateVersionDto? templateVersion = null;
        if (note.TemplateVersionId.HasValue && noteTemplates is not null)
        {
            templateVersion = await noteTemplates.GetVersionAsync(note.TemplateVersionId.Value, cancellationToken);
        }

        return new NoteWorkspaceV2LoadResponse
        {
            NoteId = note.Id,
            LastModifiedUtc = note.LastModifiedUtc,
            PatientId = note.PatientId,
            DateOfService = note.DateOfService,
            NoteType = note.NoteType,
            IsReEvaluation = note.IsReEvaluation,
            HasEncounterIntake = await IntakeEncounterRules.HasEncounterIntakeAsync(db, note, cancellationToken),
            NoteStatus = note.NoteStatus,
            IsSigned = note.SignatureHash is not null,
            TemplateVersion = templateVersion,
            Payload = payload
        };
    }

    private static int? ResolveTotalTreatmentMinutes(IReadOnlyCollection<CptCodeEntry> entries)
    {
        var totalMinutes = entries
            .Where(entry => entry.Minutes.GetValueOrDefault() > 0)
            .Sum(entry => entry.Minutes!.Value);

        return totalMinutes > 0 ? totalMinutes : null;
    }

    private static List<string> ValidateTemplateRequirements(NoteTemplateVersionDto? templateVersion, NoteWorkspaceV2Payload payload)
    {
        if (templateVersion is null || templateVersion.Id == Guid.Empty) return [];
        var payloadJson = JsonSerializer.SerializeToElement(payload, SerializerOptions);
        var errors = new List<string>();
        foreach (var field in templateVersion.Schema.Sections.Where(section => section.IsVisible).SelectMany(section => section.Fields)
                     .Where(field => field.IsVisible && field.IsRequired && ConditionsMatch(field.VisibilityConditions, payloadJson)))
        {
            if (!TryResolveJsonPath(payloadJson, field.BindingKey, out var value) || IsMissingTemplateValue(value))
                errors.Add($"{field.Label} is required by the published documentation template.");
        }
        return errors;
    }

    private static void ApplyTemplateDefaults(NoteTemplateVersionDto? templateVersion, NoteWorkspaceV2Payload payload)
    {
        if (templateVersion is null || templateVersion.Id == Guid.Empty) return;
        foreach (var field in templateVersion.Schema.Sections
                     .Where(section => section.IsVisible)
                     .SelectMany(section => section.Fields)
                     .Where(field => field.IsVisible && !string.IsNullOrWhiteSpace(field.DefaultValue)))
        {
            TrySetDefaultValue(payload, field.BindingKey, field.DefaultValue!);
        }
    }

    private static void TrySetDefaultValue(object root, string path, string defaultValue)
    {
        object current = root;
        var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < segments.Length; index++)
        {
            var property = current.GetType().GetProperties()
                .FirstOrDefault(candidate => string.Equals(
                    JsonNamingPolicy.CamelCase.ConvertName(candidate.Name),
                    segments[index],
                    StringComparison.OrdinalIgnoreCase));
            if (property is null || !property.CanRead) return;

            if (index < segments.Length - 1)
            {
                var nested = property.GetValue(current);
                if (nested is null && property.CanWrite && property.PropertyType.GetConstructor(Type.EmptyTypes) is not null)
                {
                    nested = Activator.CreateInstance(property.PropertyType);
                    property.SetValue(current, nested);
                }
                if (nested is null) return;
                current = nested;
                continue;
            }

            if (!property.CanWrite || !IsUnsetTemplateValue(property.GetValue(current))) return;
            var targetType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            try
            {
                object? converted = targetType == typeof(string)
                    ? defaultValue
                    : targetType == typeof(Guid)
                        ? Guid.Parse(defaultValue)
                        : targetType == typeof(DateTime)
                            ? DateTime.Parse(defaultValue, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                            : targetType.IsEnum
                                ? Enum.Parse(targetType, defaultValue, ignoreCase: true)
                                : typeof(System.Collections.IEnumerable).IsAssignableFrom(targetType)
                                    ? JsonSerializer.Deserialize(defaultValue, targetType, SerializerOptions)
                                    : Convert.ChangeType(defaultValue, targetType, CultureInfo.InvariantCulture);
                property.SetValue(current, converted);
            }
            catch (FormatException) { }
            catch (InvalidCastException) { }
            catch (OverflowException) { }
            catch (ArgumentException) { }
            catch (JsonException) { }
            return;
        }
    }

    private static bool IsUnsetTemplateValue(object? value) => value switch
    {
        null => true,
        string text => string.IsNullOrWhiteSpace(text),
        System.Collections.ICollection collection => collection.Count == 0,
        _ => value.Equals(Activator.CreateInstance(value.GetType()))
    };

    private static bool ConditionsMatch(IReadOnlyCollection<NoteTemplateConditionDefinition> conditions, JsonElement payload)
    {
        foreach (var condition in conditions)
        {
            if (!TryResolveJsonPath(payload, condition.SourceBindingKey, out var value)) return false;
            var actual = value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
            var expected = condition.ExpectedValue;
            var matches = condition.Operator switch
            {
                NoteTemplateConditionOperator.Equals => string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase),
                NoteTemplateConditionOperator.NotEquals => !string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase),
                NoteTemplateConditionOperator.IsEmpty => IsMissingTemplateValue(value),
                NoteTemplateConditionOperator.IsNotEmpty => !IsMissingTemplateValue(value),
                NoteTemplateConditionOperator.Contains => actual?.Contains(expected ?? string.Empty, StringComparison.OrdinalIgnoreCase) == true,
                _ => false
            };
            if (!matches) return false;
        }
        return true;
    }

    private static bool TryResolveJsonPath(JsonElement root, string path, out JsonElement value)
    {
        value = root;
        foreach (var segment in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(segment, out var next)) return false;
            value = next;
        }
        return true;
    }

    private static bool IsMissingTemplateValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => true,
        JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString()),
        JsonValueKind.Array => value.GetArrayLength() == 0,
        JsonValueKind.False => true,
        _ => false
    };

    private Task SyncOutcomeMeasuresAsync(
        ClinicalNote note,
        Guid? clinicId,
        Guid clinicianId,
        NoteWorkspaceV2Payload payload,
        IReadOnlyCollection<OutcomeMeasureResult> existingResults)
    {
        var nonSelectableOutcomeErrors = GetNonSelectableOutcomeMeasureErrors(payload.Objective.OutcomeMeasures, existingResults);
        if (nonSelectableOutcomeErrors.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", nonSelectableOutcomeErrors));
        }

        db.OutcomeMeasureResults.RemoveRange(existingResults);

        foreach (var entry in payload.Objective.OutcomeMeasures)
        {
            db.OutcomeMeasureResults.Add(new OutcomeMeasureResult
            {
                PatientId = note.PatientId,
                NoteId = note.Id,
                MeasureType = entry.MeasureType,
                Score = entry.Score,
                ClinicianId = clinicianId,
                DateRecorded = entry.RecordedAtUtc == default ? DateTime.UtcNow : entry.RecordedAtUtc,
                ClinicId = clinicId
            });
        }

        return Task.CompletedTask;
    }

    private static bool HaveSameOutcomeMeasures(
        IReadOnlyCollection<OutcomeMeasureEntryV2> entries,
        IReadOnlyCollection<OutcomeMeasureResult> existingResults)
    {
        if (entries.Count != existingResults.Count) return false;
        var remaining = existingResults.ToList();
        return entries.All(entry => ConsumeMatchingHistoricalResult(remaining, entry));
    }

    private List<string> GetNonSelectableOutcomeMeasureErrors(
        IEnumerable<OutcomeMeasureEntryV2> entries,
        IReadOnlyCollection<OutcomeMeasureResult> existingResults)
    {
        var remainingHistoricalResults = existingResults
            .Where(result => !outcomeMeasureRegistry.IsSelectableForNewEntry(result.MeasureType))
            .ToList();

        return entries
            .Where(entry => !outcomeMeasureRegistry.IsSelectableForNewEntry(entry.MeasureType))
            .Where(entry => !ConsumeMatchingHistoricalResult(remainingHistoricalResults, entry))
            .Select(entry => entry.MeasureType)
            .Distinct()
            .Select(GetOutcomeMeasureValidationError)
            .ToList();
    }

    private string GetOutcomeMeasureValidationError(OutcomeMeasureType measureType)
    {
        if (!TryGetOutcomeMeasureDefinition(measureType, out var definition))
        {
            return $"Outcome measure type '{FormatOutcomeMeasureTypeForError(measureType)}' is not recognized.";
        }

        return $"Outcome measure '{definition.Abbreviation}' is historical-only and cannot be newly recorded.";
    }

    private static bool ConsumeMatchingHistoricalResult(
        List<OutcomeMeasureResult> existingResults,
        OutcomeMeasureEntryV2 entry)
    {
        var index = existingResults.FindIndex(result =>
            result.MeasureType == entry.MeasureType &&
            result.Score == entry.Score &&
            HaveSameRecordedTimestamp(result.DateRecorded, entry.RecordedAtUtc));

        if (index < 0)
        {
            return false;
        }

        existingResults.RemoveAt(index);
        return true;
    }

    private static bool HaveSameRecordedTimestamp(DateTime left, DateTime right)
        => left.Ticks == right.Ticks;

    private bool TryGetOutcomeMeasureDefinition(OutcomeMeasureType measureType, out OutcomeMeasureDefinition definition)
    {
        try
        {
            definition = outcomeMeasureRegistry.GetDefinition(measureType);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            definition = null!;
            return false;
        }
    }

    private static string FormatOutcomeMeasureTypeForError(OutcomeMeasureType measureType)
        => Enum.IsDefined(typeof(OutcomeMeasureType), measureType)
            ? measureType.ToString()
            : $"{measureType} ({(int)measureType})";

    private async Task SyncPatientGoalsAsync(
        ClinicalNote note,
        Guid? clinicId,
        NoteWorkspaceV2Payload payload,
        CancellationToken cancellationToken)
    {
        var requestedGoals = payload.Assessment.Goals;
        var existingGoals = await db.PatientGoals
            .Where(goal => goal.PatientId == note.PatientId)
            .ToListAsync(cancellationToken);

        foreach (var workspaceGoal in requestedGoals)
        {
            PatientGoal goal;
            if (workspaceGoal.PatientGoalId.HasValue)
            {
                goal = existingGoals.FirstOrDefault(existing => existing.Id == workspaceGoal.PatientGoalId.Value)
                    ?? new PatientGoal
                    {
                        Id = workspaceGoal.PatientGoalId.Value,
                        PatientId = note.PatientId,
                        CreatedUtc = DateTime.UtcNow
                    };
            }
            else
            {
                goal = new PatientGoal
                {
                    PatientId = note.PatientId,
                    OriginatingNoteId = note.Id,
                    ClinicId = clinicId,
                    CreatedUtc = DateTime.UtcNow
                };
            }

            goal.Description = workspaceGoal.Description;
            goal.Category = workspaceGoal.Category;
            goal.Timeframe = workspaceGoal.Timeframe;
            goal.Status = workspaceGoal.Status;
            goal.Source = workspaceGoal.Source;
            goal.MatchedFunctionalLimitationId = workspaceGoal.MatchedFunctionalLimitationId;
            goal.ClinicId = clinicId;
            goal.OriginatingNoteId ??= note.Id;
            goal.LastUpdatedUtc = DateTime.UtcNow;

            if (workspaceGoal.Status == GoalStatus.Met)
            {
                goal.MetUtc ??= DateTime.UtcNow;
                goal.MetByNoteId = note.Id;
            }
            else
            {
                goal.MetUtc = null;
                goal.MetByNoteId = null;
            }

            if (workspaceGoal.Status == GoalStatus.Archived)
            {
                goal.ArchivedUtc ??= DateTime.UtcNow;
                goal.ArchivedByNoteId = note.Id;
            }
            else
            {
                goal.ArchivedUtc = null;
                goal.ArchivedByNoteId = null;
            }

            if (db.Entry(goal).State == EntityState.Detached && existingGoals.All(existing => existing.Id != goal.Id))
            {
                db.PatientGoals.Add(goal);
                existingGoals.Add(goal);
            }
        }

        var requestedGoalIds = requestedGoals
            .Where(goal => goal.PatientGoalId.HasValue)
            .Select(goal => goal.PatientGoalId!.Value)
            .ToHashSet();

        foreach (var existingGoal in existingGoals.Where(goal =>
                     goal.OriginatingNoteId == note.Id &&
                     goal.Status == GoalStatus.Active &&
                     !requestedGoalIds.Contains(goal.Id)))
        {
            existingGoal.Status = GoalStatus.Archived;
            existingGoal.ArchivedUtc ??= DateTime.UtcNow;
            existingGoal.ArchivedByNoteId = note.Id;
            existingGoal.LastUpdatedUtc = DateTime.UtcNow;
        }
    }

    private Task<PayloadDeserializationResult> DeserializePayloadAsync(
        ClinicalNote note,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(note.ContentJson))
        {
            return Task.FromResult(new PayloadDeserializationResult(
                new NoteWorkspaceV2Payload { NoteType = note.NoteType },
                CanBackfill: false));
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(note.ContentJson);
        }
        catch (JsonException)
        {
            return Task.FromResult(new PayloadDeserializationResult(
                new NoteWorkspaceV2Payload { NoteType = note.NoteType },
                CanBackfill: false));
        }

        using (document)
        {
            if (TryReadSchemaVersion(document.RootElement, out var schemaVersion)
                && schemaVersion == WorkspaceSchemaVersions.EvalReevalProgressV2)
            {
                try
                {
                    var payload = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(note.ContentJson, SerializerOptions);
                    if (payload is not null)
                    {
                        payload.NoteType = note.NoteType;
                        payload.Plan ??= new WorkspacePlanV2();
                        NormalizeCptModifierSources(payload.Plan.SelectedCptCodes);
                        return Task.FromResult(new PayloadDeserializationResult(payload, CanBackfill: false));
                    }
                }
                catch (JsonException)
                {
                    return Task.FromResult(new PayloadDeserializationResult(
                        new NoteWorkspaceV2Payload { NoteType = note.NoteType },
                        CanBackfill: false));
                }
            }

            var normalizedContentJson = NoteWriteService.NormalizeContentJson(
                note.NoteType,
                note.IsReEvaluation,
                note.DateOfService,
                note.ContentJson);

            if (!string.Equals(normalizedContentJson, note.ContentJson, StringComparison.Ordinal))
            {
                try
                {
                    var payload = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(normalizedContentJson, SerializerOptions);
                    if (payload is not null)
                    {
                        payload.NoteType = note.NoteType;
                        payload.Plan ??= new WorkspacePlanV2();
                        NormalizeCptModifierSources(payload.Plan.SelectedCptCodes);
                        return Task.FromResult(new PayloadDeserializationResult(payload, CanBackfill: true));
                    }
                }
                catch (JsonException)
                {
                    return Task.FromResult(new PayloadDeserializationResult(
                        new NoteWorkspaceV2Payload { NoteType = note.NoteType },
                        CanBackfill: false));
                }
            }
        }

        return Task.FromResult(new PayloadDeserializationResult(
            new NoteWorkspaceV2Payload { NoteType = note.NoteType },
            CanBackfill: false));
    }

    private static NoteWorkspaceV2Payload ClonePayload(NoteWorkspaceV2Payload payload)
    {
        return JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(
                   JsonSerializer.Serialize(payload, SerializerOptions),
                   SerializerOptions)
               ?? new NoteWorkspaceV2Payload { NoteType = payload.NoteType };
    }

    private static string BuildPlanOfCareNarrative(WorkspacePlanV2 plan)
    {
        var parts = new List<string>();

        if (!string.IsNullOrWhiteSpace(plan.ComputedPlanOfCare.FrequencyDisplay) &&
            !string.IsNullOrWhiteSpace(plan.ComputedPlanOfCare.DurationDisplay))
        {
            parts.Add($"Treat {plan.ComputedPlanOfCare.FrequencyDisplay} for {plan.ComputedPlanOfCare.DurationDisplay}.");
        }

        if (plan.TreatmentFocuses.Count > 0)
        {
            parts.Add($"Primary focus areas: {string.Join(", ", plan.TreatmentFocuses.OrderBy(value => value))}.");
        }

        if (plan.SelectedCptCodes.Count > 0)
        {
            parts.Add($"Planned CPTs: {string.Join(", ", plan.SelectedCptCodes.Select(code => $"{code.Code} x{code.Units}"))}.");
        }

        if (plan.ComputedPlanOfCare.ProgressNoteDueDates.Count > 0)
        {
            parts.Add($"Next progress note checkpoints: {string.Join(", ", plan.ComputedPlanOfCare.ProgressNoteDueDates.Select(date => date.ToString("yyyy-MM-dd")))}.");
        }

        return string.Join(" ", parts);
    }

    private OutcomeMeasureEntryV2? TryMapLegacyOutcomeMeasure(LegacyOutcomeMeasureEntry? entry)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(entry.Score))
        {
            return null;
        }

        if (!outcomeMeasureRegistry.TryResolveSupportedMeasureType(entry.Name, out var measureType))
        {
            return null;
        }

        if (!double.TryParse(entry.Score, out var parsedScore))
        {
            return null;
        }

        return new OutcomeMeasureEntryV2
        {
            MeasureType = measureType,
            Score = parsedScore,
            RecordedAtUtc = entry.Date ?? DateTime.UtcNow,
            MinimumDetectableChange = outcomeMeasureRegistry.GetDefinition(measureType).MinimumClinicallyImportantDifference
        };
    }

    private static bool TryReadSchemaVersion(JsonElement root, out int schemaVersion)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            schemaVersion = default;
            return false;
        }

        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, "schemaVersion", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out schemaVersion))
            {
                return true;
            }

            break;
        }

        schemaVersion = default;
        return false;
    }

    private static bool ShouldBackfillCanonicalWorkspacePayload(ClinicalNote note)
    {
        return note.NoteStatus == NoteStatus.Draft
               && !note.IsFinalized;
    }

    private sealed record PayloadDeserializationResult(NoteWorkspaceV2Payload Payload, bool CanBackfill);

    private sealed class LegacyOutcomeMeasureEntry
    {
        public string Name { get; set; } = string.Empty;
        public string? Score { get; set; }
        public DateTime? Date { get; set; }
    }
}
