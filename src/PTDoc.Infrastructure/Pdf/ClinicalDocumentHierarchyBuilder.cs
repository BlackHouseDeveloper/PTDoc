using System.Globalization;
using System.Text;
using System.Text.Json;
using PTDoc.Application.Intake;
using PTDoc.Application.Compliance;
using PTDoc.Application.DTOs;
using PTDoc.Application.Notes.Content;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.Pdf;
using PTDoc.Application.ReferenceData;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Notes.Workspace;

namespace PTDoc.Infrastructure.Pdf;

public sealed class ClinicalDocumentHierarchyBuilder : IClinicalDocumentHierarchyBuilder
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };
    private readonly WorkspaceSubjectiveCatalogNormalizer _subjectiveCatalogNormalizer;

    public ClinicalDocumentHierarchyBuilder(IIntakeReferenceDataCatalogService intakeReferenceData)
    {
        _subjectiveCatalogNormalizer = new WorkspaceSubjectiveCatalogNormalizer(intakeReferenceData);
    }

    public ClinicalDocumentHierarchy Build(NoteExportDto noteData)
    {
        var context = ExportDocumentContext.Create(noteData);
        var hierarchy = noteData.IsAddendum
            ? BuildAddendumDocument(noteData, context)
            : noteData.NoteType switch
            {
                NoteType.Evaluation => BuildInitialEvaluation(noteData, context),
                NoteType.ProgressNote => BuildProgressNote(noteData, context),
                NoteType.Daily => context.WorkspacePayload?.DryNeedling is not null
                    ? BuildDryNeedlingNote(noteData, context)
                    : BuildDailyNote(noteData, context),
                NoteType.Discharge => BuildDischargeSummary(noteData, context),
                _ => BuildFallbackDocument(noteData, context)
            };
        return SanitizeHierarchy(hierarchy);
    }

    private static ClinicalDocumentHierarchy BuildAddendumDocument(NoteExportDto noteData, ExportDocumentContext context)
    {
        return CreateDocument(
            noteData.NoteType,
            $"{noteData.NoteTypeDisplayName} Addendum",
            BuildHeaderSection(noteData, $"{noteData.NoteTypeDisplayName} Addendum"),
            Section("Addendum", ClinicalDocumentSourceKind.Note,
                Paragraph("Parent Note", noteData.ParentNoteId?.ToString("D")),
                Paragraph("Addendum Content", BuildAddendumContentSummary(noteData.ContentJson, context))),
            noteData.IncludeSignatureBlock ? BuildClinicianSignatureSection(noteData) : null);
    }

    private ClinicalDocumentHierarchy BuildInitialEvaluation(NoteExportDto noteData, ExportDocumentContext context)
    {
        var evaluation = context.EvaluationContent;
        var workspace = context.WorkspacePayload;

        return CreateDocument(
            noteData.NoteType,
            noteData.NoteTypeDisplayName,
            BuildHeaderSection(noteData, noteData.NoteTypeDisplayName),
            Section("Subjective Patient Report", ClinicalDocumentSourceKind.Note,
                Paragraph("Narrative Summary", FirstNonEmpty(
                    workspace?.Subjective.NarrativeContext.HistoryOfPresentIllness,
                    evaluation?.SubjectiveComplaints)),
                Field("Onset Injury Date", FormatDate(FirstNonNull(
                    workspace?.Subjective.NarrativeContext.DateOfInjury,
                    workspace?.Subjective.OnsetDate))),
                Paragraph("Primary Issue / Problem", BuildProblemSummary(workspace)),
                Paragraph("Difficulty Experienced", FirstNonEmpty(
                    workspace?.Subjective.NarrativeContext.DifficultyExperienced,
                    BuildFunctionalLimitationSummary(workspace),
                    evaluation?.FunctionalLimitations)),
                Paragraph("Pain Rating", BuildPainSummary(workspace)),
                Paragraph("Pain Description", BuildPainDescription(workspace)),
                Paragraph("Assistive Devices", BuildAssistiveDeviceSummary(workspace)),
                Paragraph("Living Situation", BuildLivingSituationSummary(workspace)),
                Paragraph("Home Layout", BuildHomeLayoutSummary(workspace)),
                Paragraph("Medical History / Comorbidities", FirstNonEmpty(
                    BuildComorbiditySummary(workspace),
                    evaluation?.MedicalHistory)),
                Paragraph("Current Medications", BuildMedicationSummary(workspace)),
                Paragraph("Diagnostic Testing / Imaging", BuildImagingSummary(workspace)),
                Paragraph("Patient Reported Goals", FirstNonEmpty(
                    workspace?.Assessment.PatientPersonalGoals,
                    BuildLegacyJsonValue(noteData.ContentJson, "patientReportedGoals"))),
                Paragraph("Previous Treatment / Reported Effectiveness", BuildPriorTreatmentSummary(workspace))),
            BuildEvaluationSection(noteData, context),
            Section("Treatment", ClinicalDocumentSourceKind.Note,
                BuildStructuredTreatmentTable(workspace),
                ParagraphIfPresent("Treatment Comments", BuildTreatmentComments(
                    workspace?.Plan.ClinicalSummary,
                    workspace?.Plan.PlanOfCareNarrative,
                    workspace?.Plan.HomeExerciseProgramNotes))),
            Section("Clinical Assessment", ClinicalDocumentSourceKind.Note,
                Paragraph("Narrative", FirstNonEmpty(
                    workspace?.Assessment.AssessmentNarrative,
                    evaluation?.Assessment)),
                Paragraph("Skilled PT Justification", workspace?.Assessment.SkilledPtJustification)),
            BuildDiagnosisSection(context),
            BuildPrecautionsSection(workspace),
            Section("Rehab Potential", ClinicalDocumentSourceKind.Note,
                Field("Rehab Potential", FirstNonEmpty(
                    workspace?.Assessment.OverallPrognosis,
                    evaluation?.Prognosis))),
            BuildGoalsSection(context),
            Section("Plan Of Care", ClinicalDocumentSourceKind.Note,
                Paragraph("Treatment Plan", BuildTreatmentPlanSummary(workspace, evaluation)),
                Paragraph("Plan Narrative", FirstNonEmpty(
                    workspace?.Plan.PlanOfCareNarrative,
                    BuildLegacyPlanOfCareSummary(evaluation?.PlanOfCare))),
                Field("Frequency", FirstNonEmpty(
                    workspace?.Plan.ComputedPlanOfCare.FrequencyDisplay,
                    evaluation?.PlanOfCare.FrequencyDuration)),
                Field("Duration", FirstNonEmpty(
                    workspace?.Plan.ComputedPlanOfCare.DurationDisplay,
                    ExtractDurationFromFrequency(evaluation?.PlanOfCare.FrequencyDuration)))),
            noteData.IncludeSignatureBlock ? BuildCertificationSection(noteData) : null,
            noteData.IncludeMedicareCompliance ? BuildChargesSection(noteData, context.CptCodes) : null);
    }

    private static ClinicalDocumentHierarchy BuildProgressNote(NoteExportDto noteData, ExportDocumentContext context)
    {
        var workspace = context.WorkspacePayload;
        var progress = context.ProgressContent;

        return CreateDocument(
            noteData.NoteType,
            "Physical Therapy Progress Note",
            BuildHeaderSection(noteData, "Physical Therapy Progress Note"),
            Section("Subjective", ClinicalDocumentSourceKind.Note,
                Paragraph("Functional Changes Narrative", FirstNonEmpty(
                    BuildProgressQuestionnaireSummary(workspace),
                    progress?.ProgressDescription,
                    BuildLegacyJsonValue(noteData.ContentJson, "subjective")))),
            BuildEvaluationSection(noteData, context),
            Section("Treatment", ClinicalDocumentSourceKind.Note,
                BuildStructuredTreatmentTable(workspace),
                ParagraphIfPresent("Treatment Comments", BuildTreatmentComments(
                    workspace?.Plan.ClinicalSummary,
                    workspace?.Plan.PlanOfCareNarrative,
                    workspace?.Plan.HomeExerciseProgramNotes,
                    progress?.PlanForNextPeriod))),
            Section("Clinical Assessment", ClinicalDocumentSourceKind.Note,
                Paragraph("Narrative", FirstNonEmpty(
                    workspace?.Assessment.AssessmentNarrative,
                    progress?.ProgressDescription)),
                Paragraph("Comparison To Initial Evaluation", progress?.ComparisonToInitialEval),
                Paragraph("Justification For Continued Care", progress?.JustificationForContinuedCare)),
            BuildDiagnosisSection(context),
            BuildPrecautionsSection(workspace),
            Section("Rehab Potential", ClinicalDocumentSourceKind.Note,
                Field("Rehab Potential", workspace?.Assessment.OverallPrognosis)),
            BuildGoalsSection(context),
            Section("Plan Of Care Progress", ClinicalDocumentSourceKind.Note,
                Paragraph("Plan Of Care Progress Narrative", FirstNonEmpty(
                    workspace?.Plan.PlanOfCareNarrative,
                    workspace?.Plan.ClinicalSummary,
                    progress?.PlanForNextPeriod)),
                Paragraph("Plan For Next Visit", FirstNonEmpty(
                    progress?.PlanForNextPeriod,
                    workspace?.Plan.FollowUpInstructions))),
            noteData.IncludeSignatureBlock ? BuildCertificationSection(noteData) : null,
            noteData.IncludeMedicareCompliance ? BuildChargesSection(noteData, context.CptCodes) : null);
    }

    private static ClinicalDocumentHierarchy BuildDailyNote(NoteExportDto noteData, ExportDocumentContext context)
    {
        var daily = context.DailyNoteContent;
        var workspace = context.WorkspacePayload;
        var rehabPotential = workspace?.Assessment.OverallPrognosis;
        var hasGoals = workspace?.Assessment.Goals.Count > 0;

        return CreateDocument(
            noteData.NoteType,
            "Physical Therapy Daily Note",
            BuildHeaderSection(noteData, "Physical Therapy Daily Note"),
            Section("Subjective", ClinicalDocumentSourceKind.Note,
                Paragraph("Functional Changes Narrative", BuildDailySubjectiveSummary(daily, workspace))),
            Section("Treatment", ClinicalDocumentSourceKind.Note,
                BuildDailyTreatmentTable(daily, workspace, context.CptCodes),
                BuildGradedObservationTable(noteData, workspace, MetricType.MMT),
                BuildGradedObservationTable(noteData, workspace, MetricType.JointMobility),
                BuildGradedObservationTable(noteData, workspace, MetricType.Other),
                BuildRangeOfMotionTable(noteData, workspace),
                Paragraph("Additional Comments", FirstNonEmpty(
                    daily?.AssessmentComments,
                    workspace?.Assessment.AssessmentNarrative,
                    workspace?.Plan.ClinicalSummary))),
            Section("Assessment", ClinicalDocumentSourceKind.Note,
                Field("Functional Goal Addressed", FirstNonEmpty(
                    JoinList(daily?.FocusedActivities),
                    JoinSet(workspace?.Plan.TreatmentFocuses))),
                Field("VC", FirstNonEmpty(BuildCueSummary(daily), BuildWorkspaceCueSummary(workspace))),
                Field("Assistance", FirstNonEmpty(BuildAssistanceSummary(daily), BuildWorkspaceAssistanceSummary(workspace))),
                Field("Visual Instruction", BuildVisualInstructionSummary(daily)),
                Field("Education", BuildEducationSummary(daily, workspace)),
                Field("Response", daily?.TreatmentResponse.HasValue == true
                    ? ((TreatmentResponse)daily.TreatmentResponse.Value).ToString()
                    : FirstNonEmpty(workspace?.DailyTreatment.ResponseToTreatment)),
                Paragraph("Clinical Assessment Narrative", FirstNonEmpty(
                    daily?.AssessmentNarrative,
                    daily?.ClinicalInterpretation,
                    workspace?.Assessment.AssessmentNarrative,
                    workspace?.Assessment.FunctionalLimitationsSummary,
                    workspace?.Assessment.DeficitsSummary))),
            Section("Therapy Diagnosis", ClinicalDocumentSourceKind.Note,
                BuildDiagnosisTableNode(context)),
            BuildPrecautionsSection(workspace),
            string.IsNullOrWhiteSpace(rehabPotential)
                ? null
                : Section("Rehab Potential", ClinicalDocumentSourceKind.Note,
                    Field("Rehab Potential", rehabPotential)),
            Section("Plan (Daily Note)", ClinicalDocumentSourceKind.Note,
                Paragraph("Plan", BuildDailyPlanSummary(daily, workspace))),
            hasGoals == true
                ? BuildGoalsSection(context)
                : null,
            noteData.IncludeSignatureBlock ? BuildClinicianSignatureSection(noteData) : null,
            noteData.IncludeMedicareCompliance ? BuildChargesSection(noteData, context.CptCodes) : null);
    }

    private static ClinicalDocumentHierarchy BuildDryNeedlingNote(NoteExportDto noteData, ExportDocumentContext context)
    {
        var workspace = context.WorkspacePayload;
        var dryNeedling = workspace?.DryNeedling;

        return CreateDocument(
            noteData.NoteType,
            "Physical Therapy Dry Needling Note",
            BuildHeaderSection(noteData, "Physical Therapy Dry Needling Note"),
            Section("Dry Needling Treatment", ClinicalDocumentSourceKind.Note,
                Field("Date Of Treatment", FormatDate(FirstNonNull(dryNeedling?.DateOfTreatment, noteData.DateOfService))),
                Field("Billing Designation", DryNeedlingBillingPolicy.NonBillableDesignation),
                Field("Location", dryNeedling?.Location),
                Field("Needling Type", dryNeedling?.NeedlingType),
                Field("Pain Before", FormatPainScore(dryNeedling?.PainBefore)),
                Field("Pain After", FormatPainScore(dryNeedling?.PainAfter)),
                Field("Response", dryNeedling?.ResponseDescription),
                Field("Additional Notes", dryNeedling?.AdditionalNotes)),
            BuildDiagnosisSection(context),
            Section("Assessment", ClinicalDocumentSourceKind.Note,
                Paragraph("Clinical Assessment Narrative", FirstNonEmpty(
                    workspace?.Assessment.AssessmentNarrative,
                    workspace?.Plan.ClinicalSummary,
                    dryNeedling?.ResponseDescription))),
            Section("Plan", ClinicalDocumentSourceKind.Note,
                Paragraph("Follow-Up", FirstNonEmpty(
                    workspace?.Plan.FollowUpInstructions,
                    workspace?.Plan.HomeExerciseProgramNotes,
                    dryNeedling?.AdditionalNotes))),
            noteData.IncludeSignatureBlock ? BuildClinicianSignatureSection(noteData) : null,
            ShouldIncludeCharges(noteData, context) ? BuildChargesSection(noteData, context.CptCodes) : null);
    }

    private static ClinicalDocumentHierarchy BuildDischargeSummary(NoteExportDto noteData, ExportDocumentContext context)
    {
        var workspace = context.WorkspacePayload;
        var discharge = context.DischargeContent;

        return CreateDocument(
            noteData.NoteType,
            "Physical Therapy Discharge Summary",
            BuildHeaderSection(noteData, "Physical Therapy Discharge Summary"),
            Section("Subjective", ClinicalDocumentSourceKind.Note,
                Paragraph("Final Functional Changes Narrative", FirstNonEmpty(
                    BuildLegacyJsonValue(noteData.ContentJson, "subjective"),
                    discharge?.FunctionalStatusAtDischarge,
                    workspace?.Assessment.FunctionalLimitationsSummary,
                    discharge?.ProgressSummary,
                    workspace?.Plan.ClinicalSummary))),
            BuildDischargeEvaluationSection(noteData, context),
            Section("Assessment", ClinicalDocumentSourceKind.Note,
                Paragraph("Clinical Assessment Narrative", FirstNonEmpty(
                    workspace?.Plan.ClinicalSummary,
                    discharge?.ProgressSummary,
                    workspace?.Plan.DischargePlanningNotes))),
            BuildDiagnosisSection(context),
            Section("Rehab Potential", ClinicalDocumentSourceKind.Note,
                Field("Rehab Potential", workspace?.Assessment.OverallPrognosis)),
            Section("Treatment", ClinicalDocumentSourceKind.Note,
                BuildStructuredTreatmentTable(workspace),
                ParagraphIfPresent("Treatment Comments", BuildTreatmentComments(
                    workspace?.Plan.ClinicalSummary,
                    workspace?.Plan.PlanOfCareNarrative,
                    workspace?.Plan.HomeExerciseProgramNotes,
                    discharge?.ProgressSummary))),
            BuildGoalsSection(context),
            Section("Discharge Plan Of Care", ClinicalDocumentSourceKind.Note,
                Field("Documentation Mode", GetDischargeDocumentationMode(workspace?.Plan)),
                Field("Billing Status", GetDischargeBillingStatus(workspace?.Plan)),
                Field("Reason For Discharge", BuildDischargeReason(workspace?.Plan, discharge, noteData.ContentJson)),
                Field("Discharge Prognosis", workspace?.Assessment.OverallPrognosis),
                Paragraph("Discharge Instructions", FirstNonEmpty(
                    discharge?.FollowUpRecommendations,
                    discharge?.HepRecommendations,
                    workspace?.Plan.DischargeRecommendations,
                    workspace?.Plan.PostDischargeInstructions,
                    workspace?.Plan.FollowUpInstructions,
                    workspace?.Plan.DischargePlanningNotes))),
            noteData.IncludeSignatureBlock ? BuildClinicianSignatureSection(noteData) : null,
            ShouldIncludeCharges(noteData, context) ? BuildChargesSection(noteData, context.CptCodes) : null);
    }

    private static ClinicalDocumentHierarchy BuildFallbackDocument(NoteExportDto noteData, ExportDocumentContext context)
    {
        return CreateDocument(
            noteData.NoteType,
            noteData.NoteTypeDisplayName,
            BuildHeaderSection(noteData, noteData.NoteTypeDisplayName),
            Section("Clinical Content", ClinicalDocumentSourceKind.Note,
                Paragraph("Subjective", BuildLegacyJsonValue(noteData.ContentJson, "subjective")),
                Paragraph("Objective", BuildLegacyJsonValue(noteData.ContentJson, "objective")),
                Paragraph("Assessment", BuildLegacyJsonValue(noteData.ContentJson, "assessment")),
                Paragraph("Plan", BuildLegacyJsonValue(noteData.ContentJson, "plan"))),
            noteData.IncludeMedicareCompliance ? BuildChargesSection(noteData, context.CptCodes) : null);
    }

    private static ClinicalDocumentHierarchy CreateDocument(
        NoteType noteType,
        string documentType,
        params ClinicalDocumentNode?[] children)
    {
        return new ClinicalDocumentHierarchy
        {
            NoteType = noteType,
            DocumentType = documentType,
            Root = new ClinicalDocumentNode
            {
                Title = documentType,
                Kind = ClinicalDocumentNodeKind.Document,
                Source = ClinicalDocumentSourceKind.Static,
                Children = children.Where(child => child is not null).Cast<ClinicalDocumentNode>().ToList()
            }
        };
    }

    private static ClinicalDocumentHierarchy SanitizeHierarchy(ClinicalDocumentHierarchy hierarchy)
    {
        hierarchy.Root.Children = hierarchy.Root.Children
            .Select(CleanNode)
            .Where(node => node is not null)
            .Cast<ClinicalDocumentNode>()
            .ToList();
        return hierarchy;
    }

    private static ClinicalDocumentNode? CleanNode(ClinicalDocumentNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node.Kind is ClinicalDocumentNodeKind.Todo or ClinicalDocumentNodeKind.RenderHint)
        {
            return null;
        }

        node.Children = node.Children
            .Select(CleanNode)
            .Where(child => child is not null)
            .Cast<ClinicalDocumentNode>()
            .ToList();

        if (node.Kind is ClinicalDocumentNodeKind.Section or ClinicalDocumentNodeKind.Group or ClinicalDocumentNodeKind.Signature
            && string.IsNullOrWhiteSpace(node.Value)
            && node.Children.Count == 0
            && node.Table is null)
        {
            return null;
        }

        return node;
    }

    private static ClinicalDocumentNode BuildHeaderSection(NoteExportDto noteData, string title)
    {
        return Section("Header", ClinicalDocumentSourceKind.Static,
            Group("Clinic Branding", ClinicalDocumentSourceKind.Static,
                string.IsNullOrWhiteSpace(noteData.ClinicName)
                    ? null
                    : Field("Clinic", noteData.ClinicName)),
            Group("Patient Header", ClinicalDocumentSourceKind.Patient,
                Field("Patient Name", BuildPatientName(noteData)),
                Field("Date Of Birth", FormatDate(noteData.PatientDateOfBirth)),
                Field("Medical Record Number", noteData.PatientMedicalRecordNumber),
                Field("Document Date", noteData.DateOfService.ToString("M/d/yyyy", CultureInfo.InvariantCulture))),
            Field("Document Title", title, ClinicalDocumentSourceKind.Static),
            Field("Document Status", Fallback(noteData.ExportStatusLabel, noteData.NoteStatus.ToString()), ClinicalDocumentSourceKind.Note),
            noteData.IsAddendum
                ? Field("Document Kind", "Addendum", ClinicalDocumentSourceKind.Note)
                : null);
    }

    private static ClinicalDocumentNode BuildEvaluationSection(NoteExportDto noteData, ExportDocumentContext context)
    {
        var workspace = context.WorkspacePayload;

        return Section("Evaluations", ClinicalDocumentSourceKind.Note,
            BuildOutcomeMeasureTable(context),
            Paragraph("Posture Findings", BuildPostureSummary(workspace)),
            Paragraph("Palpation Findings", BuildPalpationSummary(workspace)),
            BuildSpecialTestTable(noteData, workspace),
            BuildGradedObservationTable(noteData, workspace, MetricType.MMT),
            BuildGradedObservationTable(noteData, workspace, MetricType.JointMobility),
            BuildGradedObservationTable(noteData, workspace, MetricType.Other),
            BuildRangeOfMotionTable(noteData, workspace),
            Paragraph("Additional Findings", workspace?.Objective.ClinicalObservationNotes));
    }

    private static ClinicalDocumentNode BuildDischargeEvaluationSection(NoteExportDto noteData, ExportDocumentContext context)
    {
        var workspace = context.WorkspacePayload;

        return Section("Evaluations", ClinicalDocumentSourceKind.Aggregate,
            BuildOutcomeMeasureTable(context),
            Paragraph("Posture Findings", BuildPostureSummary(workspace)),
            Paragraph("Palpation Findings", BuildPalpationSummary(workspace)),
            BuildGradedObservationTable(noteData, workspace, MetricType.MMT),
            BuildGradedObservationTable(noteData, workspace, MetricType.JointMobility),
            BuildGradedObservationTable(noteData, workspace, MetricType.Other),
            BuildRangeOfMotionTable(noteData, workspace),
            Paragraph("Additional Findings", workspace?.Objective.ClinicalObservationNotes));
    }

    private static ClinicalDocumentNode BuildOutcomeMeasureTable(ExportDocumentContext context)
    {
        var rows = context.WorkspacePayload?.Objective.OutcomeMeasures
            .Select(entry => Row(
                GetOutcomeMeasureDisplay(entry.MeasureType),
                BuildOutcomeScore(entry),
                BuildOutcomeNotes(entry)))
            .ToList() ?? [];

        if (context.WorkspacePayload?.IntakeOutcomes is { } submitted)
        {
            foreach (var response in submitted.Responses)
            {
                var definition = submitted.Questionnaires.FirstOrDefault(q => q.Definition.InstrumentId == response.InstrumentId)?.Definition;
                var calculation = response.Result?.Calculation;
                var score = calculation?.Completion is PTDoc.Application.Outcomes.OutcomeCompletion.Complete or PTDoc.Application.Outcomes.OutcomeCompletion.Partial
                    ? string.Join("; ", calculation.Scores.Select(s => $"{s.DomainId}: {s.Value.ToString("0.##", CultureInfo.InvariantCulture)} {s.Unit}"))
                    : "Incomplete - no calculated score";
                if (calculation?.Completion == PTDoc.Application.Outcomes.OutcomeCompletion.Partial)
                    score += "; remaining subscales incomplete";
                rows.Add(Row(definition?.Name ?? response.InstrumentId, score,
                    $"Patient questionnaire; {response.DefinitionVersion}; intake {submitted.IntakeId}; {submitted.AnswerVersionUtc:O}"));
            }
        }

        return TableNode("Outcome Measure Table", ClinicalDocumentSourceKind.Note,
            columns:
            [
                Column("measure", "Outcome Measure"),
                Column("score", "Score"),
                Column("notes", "Notes")
            ],
            rows: rows);
    }

    private static ClinicalDocumentNode BuildSpecialTestTable(NoteExportDto noteData, NoteWorkspaceV2Payload? workspace)
    {
        var rows = workspace?.Objective.SpecialTests
            .Select(test => Row(
                noteData.DateOfService.ToString("M/d/yy", CultureInfo.InvariantCulture),
                test.Name,
                test.Result,
                Fallback(test.Notes)))
            .ToList() ?? [];

        return TableNode("Special Test Table", ClinicalDocumentSourceKind.Note,
            columns:
            [
                Column("date", "Date"),
                Column("test", "Special Test"),
                Column("findings", "Findings"),
                Column("notes", "Notes")
            ],
            rows: rows);
    }

    private static ClinicalDocumentNode? BuildGradedObservationTable(NoteExportDto noteData, NoteWorkspaceV2Payload? workspace, MetricType kind)
    {
        var recorded = (workspace?.Objective.Metrics ?? []).OfType<ObjectiveMetricInputV2>();
        var metrics = recorded.Concat(noteData.StoredLegacyGrades.Where(row =>
            workspace?.Objective.MeasurementSchemaVersion is null && !recorded.Any(m => m.MetricType == row.MetricType)));
        var rows = metrics.Where(m => kind == MetricType.Other
                ? GradedObservations.IsUnclassified(m)
                : m.MetricType == kind && GradedObservations.IsStructured(m))
            .Select(m => Row(m.BodyPart.ToString(), kind == MetricType.Other
                    ? $"{(m.IsAuthoredOther ? "Other measurement" : "Historical, unclassified")}: {m.Name}"
                    : string.IsNullOrWhiteSpace(m.Name) ? m.MovementId : m.Name,
                m.Side ?? (GradedObservations.IsStructured(m) ? "Unsided" : "Side not recorded"),
                Fallback(m.NormValue), Fallback(m.PreviousValue), Fallback(m.Value), Fallback(m.Unit),
                m.IsWithinNormalLimits ? "Within Normal Limits" : "Needs Review",
                string.Join("; ", new[] { m.ReferenceDocumentPath, m.ReferenceVersion }.Where(v => !string.IsNullOrWhiteSpace(v)))))
            .ToList();
        if (rows.Count == 0 && (kind != MetricType.MMT || noteData.NoteType == NoteType.Daily)) return null;
        var title = kind switch
        {
            MetricType.MMT => "Manual Muscle Testing Table",
            MetricType.JointMobility => "Joint Mobility Table",
            _ => metrics.Any(m => m.IsAuthoredOther) ? "Other and unclassified observations" : "Historical observations (unclassified)"
        };
        return TableNode(title, ClinicalDocumentSourceKind.Note,
            columns: [Column("region", "Region"), Column("movement", "Movement / assessment"), Column("side", "Side"),
                Column("reference", "Reference"), Column("prior", "Previous"), Column("current", "Current"),
                Column("unit", "Unit"), Column("status", "Observation"), Column("source", "Grading source")], rows: rows);
    }

    private static ClinicalDocumentNode BuildRangeOfMotionTable(NoteExportDto noteData, NoteWorkspaceV2Payload? workspace)
    {
        var metrics = ObjectiveMetricPersistence.HasAuthoritativeRom(workspace?.Objective)
            ? workspace?.Objective?.Metrics ?? []
            : noteData.StoredRomMetrics;
        var rows = metrics.Where(metric => metric?.MetricType == MetricType.ROM)
            .Select(metric => Row(
                $"{metric.BodyPart}: {metric.Name}",
                metric.Side ?? (metric.MotionMode.HasValue && ObjectiveMetricDimensions.IsSpine(metric.BodyPart) ? "Unsided" : "Side not recorded"),
                metric.MotionMode?.ToString() ?? "Mode not recorded",
                Fallback(metric.NormValue), Fallback(metric.PreviousValue), Fallback(metric.Value), Fallback(metric.Unit),
                string.Join("; ", new[] { metric.IsWithinNormalLimits ? "Within Normal Limits" : null,
                    metric.ReferenceDocumentPath, metric.ReferenceVersion }.Where(v => !string.IsNullOrWhiteSpace(v)))))
            .ToList();
        return TableNode("Range Of Motion Table", ClinicalDocumentSourceKind.Note,
            columns: [Column("measure", "Movement"), Column("side", "Side"), Column("mode", "Mode"),
                Column("norm", "Reference"), Column("initial", "Previous"), Column("current", "Current"),
                Column("unit", "Unit"), Column("comments", "Reference source / comments")], rows: rows);
    }

    private static ClinicalDocumentNode BuildDiagnosisSection(ExportDocumentContext context)
    {
        return Section("Therapy Diagnosis", ClinicalDocumentSourceKind.Note,
            BuildDiagnosisTableNode(context));
    }

    private static ClinicalDocumentNode BuildDiagnosisTableNode(ExportDocumentContext context)
    {
        var rows = GetDiagnosisRows(context);

        return TableNode("Diagnosis Code List", ClinicalDocumentSourceKind.Note,
            columns:
            [
                Column("code", "Code"),
                Column("description", "Description")
            ],
            rows: rows);
    }

    private static ClinicalDocumentNode BuildGoalsSection(ExportDocumentContext context)
    {
        IReadOnlyList<WorkspaceGoalEntryV2> goals = context.WorkspacePayload?.Assessment.Goals ?? [];
        var rows = goals
            .Select(goal => Row(
                FormatGoalType(goal.Timeframe),
                goal.Description,
                goal.Status.ToString()))
            .ToList();

        return Section("Goals", ClinicalDocumentSourceKind.Note,
            Paragraph("Goal Summary", BuildGoalSummary(goals)),
            TableNode("Goals Table", ClinicalDocumentSourceKind.Note,
                columns:
                [
                    Column("goalType", "Goal Type"),
                    Column("goalDescription", "Goal Description"),
                    Column("goalStatus", "Goal Status")
                ],
                rows: rows));
    }

    private static string BuildGoalSummary(IReadOnlyList<WorkspaceGoalEntryV2> goals)
    {
        return JoinList(goals.Select(goal => goal.Description));
    }

    private static ClinicalDocumentNode BuildCertificationSection(NoteExportDto noteData)
    {
        return Section("Signatures / Certification", ClinicalDocumentSourceKind.Note,
            BuildClinicianSignatureSection(noteData),
            Field("Signature Verification QR", "Renderer-generated verification graphic", ClinicalDocumentSourceKind.Render),
            Group("Certification Of Medical Necessity", ClinicalDocumentSourceKind.Static,
                Paragraph("Certification Statement",
                    "I establish this plan of treatment and certify the need for services furnished under this plan of treatment while under my care.",
                    ClinicalDocumentSourceKind.Static),
                Field("Referring Physician / NPI", BuildReferringPhysicianSummary(noteData), ClinicalDocumentSourceKind.Patient)));
    }

    private static ClinicalDocumentNode BuildClinicianSignatureSection(NoteExportDto noteData)
    {
        var signedByLabel = string.IsNullOrWhiteSpace(noteData.SignatureHash)
            ? "Prepared By"
            : "Signed By";

        return Group("Clinician Signature Block", ClinicalDocumentSourceKind.Note,
            Field(signedByLabel, Fallback(noteData.ClinicianDisplayName)),
            Field("Credentials", Fallback(noteData.ClinicianCredentials)),
            Field("Therapist NPI", Fallback(noteData.TherapistNpi)),
            Field("Signed On", FormatDateTime(noteData.SignedUtc)),
            Field("Signature Hash", Fallback(noteData.SignatureHash)));
    }

    private static ClinicalDocumentNode BuildChargesSection(NoteExportDto noteData, IReadOnlyList<CptCodeEntry> cptCodes)
    {
        var rows = cptCodes
            .Select(code => Row(
                "CPT",
                BuildChargeCodeLabel(code),
                string.Empty,
                code.Units.ToString(CultureInfo.InvariantCulture),
                code.Minutes?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                string.Empty))
            .ToList();

        return Section("Charges & Reporting", ClinicalDocumentSourceKind.Note,
            TableNode("Charges Table", ClinicalDocumentSourceKind.Note,
                columns:
                [
                    Column("type", "Type"),
                    Column("code", "Code"),
                    Column("severity", "Severity"),
                    Column("units", "Units"),
                    Column("minutes", "Minutes"),
                    Column("assistantInvolved", "Assistant Involved")
                ],
                rows: rows),
            Field("Total Timed Minutes", BuildTotalTimedMinutes(cptCodes), ClinicalDocumentSourceKind.Note),
            Field("Total Treatment Minutes", noteData.TotalTreatmentMinutes?.ToString(CultureInfo.InvariantCulture) ?? string.Empty, ClinicalDocumentSourceKind.Note));
    }

    private static ClinicalDocumentNode BuildDailyTreatmentTable(DailyNoteContentDto? daily, NoteWorkspaceV2Payload? workspace, IReadOnlyList<CptCodeEntry> cptCodes)
    {
        var rows = new List<ClinicalDocumentTableRow>();

        if (cptCodes.Any(code => string.Equals(code.Code, "97140", StringComparison.OrdinalIgnoreCase)))
        {
            rows.Add(Row("Manual Therapy", BuildCodeDetail("97140", cptCodes), "Yes"));
        }

        if (daily?.Exercises.Count > 0)
        {
            rows.Add(Row("Exercise Program", JoinList(daily.Exercises.Select(exercise => exercise.ExerciseName).ToList()), "Yes"));
        }
        else if (workspace?.Objective.ExerciseRows.Count > 0)
        {
            rows.AddRange(workspace.Objective.ExerciseRows
                .Where(row => !string.IsNullOrWhiteSpace(FirstNonEmpty(row.ActualExercisePerformed, row.SuggestedExercise)))
                .Select(row => Row(
                    FirstNonEmpty(row.ActualExercisePerformed, row.SuggestedExercise),
                    BuildExerciseRowDetails(row),
                    BuildExercisePerformedValue(row))));
        }

        if (workspace?.Plan.GeneralInterventions.Count > 0)
        {
            rows.AddRange(workspace.Plan.GeneralInterventions
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Name))
                .Select(entry => Row(
                    entry.Name,
                    BuildGeneralInterventionDetails(entry),
                    "Yes")));
        }

        var education = BuildEducationSummary(daily, workspace);
        if (!string.IsNullOrWhiteSpace(education))
        {
            rows.Add(Row("Patient Education", education, "Yes"));
        }

        if (!string.IsNullOrWhiteSpace(daily?.HepUpdates) || daily?.HepCompleted == true)
        {
            rows.Add(Row("HEP Development", FirstNonEmpty(daily?.HepUpdates, "Home exercise program reviewed"), "Yes"));
        }
        else if (!string.IsNullOrWhiteSpace(workspace?.Plan.HomeExerciseProgramNotes))
        {
            rows.Add(Row("HEP Development", workspace.Plan.HomeExerciseProgramNotes, "Yes"));
        }

        return TableNode("Treatment Table", ClinicalDocumentSourceKind.Note,
            columns:
            [
                Column("name", "Name"),
                Column("details", "Details"),
                Column("performed", "Performed")
            ],
            rows: rows);
    }

    private static ClinicalDocumentNode? BuildStructuredTreatmentTable(NoteWorkspaceV2Payload? workspace)
    {
        if (workspace is null)
        {
            return null;
        }

        var rows = new List<ClinicalDocumentTableRow>();

        rows.AddRange(workspace.Objective.ExerciseRows
            .Where(row => !string.IsNullOrWhiteSpace(FirstNonEmpty(row.ActualExercisePerformed, row.SuggestedExercise)))
            .Select(row => Row(
                FirstNonEmpty(row.ActualExercisePerformed, row.SuggestedExercise),
                BuildExerciseRowDetails(row),
                BuildExercisePerformedValue(row))));

        rows.AddRange(workspace.Plan.GeneralInterventions
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Name))
            .Select(entry => Row(
                entry.Name,
                BuildGeneralInterventionDetails(entry),
                "Yes")));

        return rows.Count == 0
            ? null
            : TableNode("Treatment Table", ClinicalDocumentSourceKind.Note,
                columns:
                [
                    Column("name", "Name"),
                    Column("details", "Details"),
                    Column("performed", "Performed")
                ],
                rows: rows);
    }

    private static ClinicalDocumentNode? BuildPrecautionsSection(NoteWorkspaceV2Payload? workspace)
    {
        var precautions = workspace?.Plan.FollowUpInstructions;
        return string.IsNullOrWhiteSpace(precautions)
            ? null
            : Section("Precautions To Therapy", ClinicalDocumentSourceKind.Note,
                Paragraph("Precautions", precautions));
    }

    private static ClinicalDocumentNode Section(string title, ClinicalDocumentSourceKind source, params ClinicalDocumentNode?[] children)
        => new()
        {
            Title = title,
            Kind = ClinicalDocumentNodeKind.Section,
            Source = source,
            Children = children.Where(child => child is not null).Cast<ClinicalDocumentNode>().ToList()
        };

    private static ClinicalDocumentNode Group(string title, ClinicalDocumentSourceKind source, params ClinicalDocumentNode?[] children)
        => new()
        {
            Title = title,
            Kind = ClinicalDocumentNodeKind.Group,
            Source = source,
            Children = children.Where(child => child is not null).Cast<ClinicalDocumentNode>().ToList()
        };

    private static ClinicalDocumentNode Field(string title, string? value, ClinicalDocumentSourceKind source = ClinicalDocumentSourceKind.Note)
        => new()
        {
            Title = title,
            Kind = ClinicalDocumentNodeKind.Field,
            Source = source,
            Value = value
        };

    private static ClinicalDocumentNode Paragraph(string title, string? value, ClinicalDocumentSourceKind source = ClinicalDocumentSourceKind.Note)
        => new()
        {
            Title = title,
            Kind = ClinicalDocumentNodeKind.Paragraph,
            Source = source,
            Value = value
        };

    private static ClinicalDocumentNode? ParagraphIfPresent(string title, string? value, ClinicalDocumentSourceKind source = ClinicalDocumentSourceKind.Note)
        => string.IsNullOrWhiteSpace(value) ? null : Paragraph(title, value, source);

    private static ClinicalDocumentNode TableNode(
        string title,
        ClinicalDocumentSourceKind source,
        IEnumerable<ClinicalDocumentTableColumn> columns,
        IEnumerable<ClinicalDocumentTableRow>? rows = null,
        IEnumerable<ClinicalDocumentTableColumnGroup>? columnGroups = null)
        => new()
        {
            Title = title,
            Kind = ClinicalDocumentNodeKind.Table,
            Source = source,
            Table = new ClinicalDocumentTable
            {
                Columns = columns.ToList(),
                Rows = rows?.ToList() ?? [],
                ColumnGroups = columnGroups?.ToList() ?? []
            }
        };

    private static ClinicalDocumentTableColumn Column(string key, string title) => new()
    {
        Key = key,
        Title = title
    };

    private static ClinicalDocumentTableRow Row(params string?[] values) => new()
    {
        Values = values.ToList()
    };

    private static string BuildPatientName(NoteExportDto noteData)
    {
        var fullName = $"{noteData.PatientFirstName} {noteData.PatientLastName}".Trim();
        return Fallback(fullName, "Patient name not recorded");
    }

    private static string BuildProblemSummary(NoteWorkspaceV2Payload? workspace)
    {
        if (workspace is null)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(workspace.Subjective.NarrativeContext.ChiefComplaint))
        {
            parts.Add(workspace.Subjective.NarrativeContext.ChiefComplaint);
        }

        if (workspace.Subjective.Problems.Count > 0)
        {
            parts.Add(string.Join(", ", workspace.Subjective.Problems.OrderBy(value => value)));
        }

        if (!string.IsNullOrWhiteSpace(workspace.Subjective.OtherProblem))
        {
            parts.Add(workspace.Subjective.OtherProblem);
        }

        return string.Join("; ", parts.Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    private static string BuildPainSummary(NoteWorkspaceV2Payload? workspace)
    {
        if (workspace is null)
        {
            return string.Empty;
        }

        var values = new List<string>();
        if (workspace.Subjective.IsPainScoreDocumented || workspace.Subjective.CurrentPainScore > 0)
        {
            values.Add($"Current {workspace.Subjective.CurrentPainScore}/10");
        }

        if (workspace.Subjective.BestPainScore > 0)
        {
            values.Add($"Best {workspace.Subjective.BestPainScore}/10");
        }

        if (workspace.Subjective.WorstPainScore > 0)
        {
            values.Add($"Worst {workspace.Subjective.WorstPainScore}/10");
        }

        if (!string.IsNullOrWhiteSpace(workspace.Subjective.PainFrequency))
        {
            values.Add($"Frequency {workspace.Subjective.PainFrequency}");
        }

        return string.Join("; ", values);
    }

    private static string BuildPainDescription(NoteWorkspaceV2Payload? workspace)
    {
        if (workspace is null)
        {
            return string.Empty;
        }

        var values = new List<string>();
        if (workspace.Subjective.Locations.Count > 0)
        {
            values.Add($"Locations: {string.Join(", ", workspace.Subjective.Locations.OrderBy(value => value))}");
        }

        if (!string.IsNullOrWhiteSpace(workspace.Subjective.OtherLocation))
        {
            values.Add($"Other location: {workspace.Subjective.OtherLocation}");
        }

        return string.Join("; ", values);
    }

    private string BuildAssistiveDeviceSummary(NoteWorkspaceV2Payload? workspace)
    {
        if (workspace is null)
        {
            return string.Empty;
        }

        var selections = _subjectiveCatalogNormalizer.ParseAssistiveDeviceSelections(workspace.Subjective.AssistiveDevice);
        var values = new List<string>();
        if (workspace.Subjective.AssistiveDevice.UsesAssistiveDevice == true && !selections.HasSelections)
        {
            values.Add("Assistive device in use");
        }

        values.AddRange(selections.SelectedLabels.OrderBy(value => value, StringComparer.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(selections.OtherText))
        {
            values.Add(selections.OtherText.Trim());
        }

        return string.Join("; ", values);
    }

    private string BuildLivingSituationSummary(NoteWorkspaceV2Payload? workspace)
    {
        return workspace is null
            ? string.Empty
            : JoinSet(_subjectiveCatalogNormalizer.NormalizeLivingSituationLabels(workspace.Subjective.LivingSituation));
    }

    private string BuildHomeLayoutSummary(NoteWorkspaceV2Payload? workspace)
    {
        if (workspace is null)
        {
            return string.Empty;
        }

        var selections = _subjectiveCatalogNormalizer.ParseHouseLayoutSelections(workspace.Subjective.OtherLivingSituation);
        var values = selections.SelectedLabels
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (!string.IsNullOrWhiteSpace(selections.OtherText))
        {
            values.Add(selections.OtherText.Trim());
        }

        return string.Join("; ", values);
    }

    private string BuildComorbiditySummary(NoteWorkspaceV2Payload? workspace)
    {
        return workspace is null
            ? string.Empty
            : JoinSet(_subjectiveCatalogNormalizer.NormalizeComorbidityLabels(workspace.Subjective.Comorbidities));
    }

    private string BuildMedicationSummary(NoteWorkspaceV2Payload? workspace)
    {
        if (workspace is null)
        {
            return string.Empty;
        }

        var selections = _subjectiveCatalogNormalizer.ParseMedicationSelections(workspace.Subjective.Medications);
        var values = new List<string>();
        if (workspace.Subjective.TakingMedications == true && !selections.HasSelections)
        {
            values.Add("Taking medications");
        }

        values.AddRange(_subjectiveCatalogNormalizer.NormalizeMedicationSelectionLabels(selections.SelectedLabels));
        if (!string.IsNullOrWhiteSpace(selections.OtherText))
        {
            values.Add(selections.OtherText.Trim());
        }

        return string.Join("; ", values);
    }

    private static string BuildFunctionalLimitationSummary(NoteWorkspaceV2Payload? workspace)
        => workspace is null
            ? string.Empty
            : string.Join(", ",
                workspace.Subjective.FunctionalLimitations
                    .Select(item => FunctionalLimitationDisplayText.Format(item.Description, item.WordingVersion))
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Distinct(StringComparer.OrdinalIgnoreCase));

    private static string BuildImagingSummary(NoteWorkspaceV2Payload? workspace)
    {
        if (workspace is null)
        {
            return string.Empty;
        }

        var imaging = workspace.Subjective.Imaging;
        var values = new List<string>();

        if (imaging.HasImaging.HasValue)
        {
            values.Add(imaging.HasImaging.Value ? "Imaging completed" : "Imaging not completed");
        }

        if (imaging.Modalities.Count > 0)
        {
            values.Add($"Modalities: {string.Join(", ", imaging.Modalities.OrderBy(value => value))}");
        }

        if (!string.IsNullOrWhiteSpace(imaging.Findings))
        {
            values.Add($"Findings: {imaging.Findings}");
        }

        return string.Join("; ", values);
    }

    private static string BuildPriorTreatmentSummary(NoteWorkspaceV2Payload? workspace)
    {
        if (workspace is null)
        {
            return string.Empty;
        }

        var values = new List<string>();
        if (workspace.Subjective.PriorTreatment.Treatments.Count > 0)
        {
            values.Add($"Treatments: {string.Join(", ", workspace.Subjective.PriorTreatment.Treatments.OrderBy(value => value))}");
        }

        if (!string.IsNullOrWhiteSpace(workspace.Subjective.PriorTreatment.OtherTreatment))
        {
            values.Add($"Other: {workspace.Subjective.PriorTreatment.OtherTreatment}");
        }

        if (workspace.Subjective.PriorTreatment.WasHelpful.HasValue)
        {
            values.Add(workspace.Subjective.PriorTreatment.WasHelpful.Value ? "Helpful" : "Not helpful");
        }

        return string.Join("; ", values);
    }

    private static string BuildProgressQuestionnaireSummary(NoteWorkspaceV2Payload? workspace)
    {
        if (workspace is null)
        {
            return string.Empty;
        }

        var questionnaire = workspace.ProgressQuestionnaire;
        var values = new List<string>();
        if (questionnaire.PercentImproved is { } percent) values.Add($"Percent improved: {percent}%");
        if (questionnaire.Activities is { } activities)
        {
            foreach (var activity in (activities.Baseline ?? []).Where(a => a is not null))
            {
                var state = activities.ImprovedIds?.Contains(activity.Id) == true ? "Improved" : activities.SameIds?.Contains(activity.Id) == true ? "Same" : activities.WorseIds?.Contains(activity.Id) == true ? "Worse" : null;
                if (state is not null) values.Add($"{state}: {activity.BodyPart} — {FunctionalLimitationDisplayText.Format(activity.Description, activity.WordingVersion)}");
            }
            foreach (var activity in (activities.NewlyDifficult ?? []).Where(a => a is not null)) values.Add($"Newly difficult: {activity.BodyPart} — {FunctionalLimitationDisplayText.Format(activity.Description, activity.WordingVersion)}");
        }

        AddIfPresent(values, questionnaire.OverallCondition, "Overall condition");
        AddIfPresent(values, questionnaire.GoalProgress, "Goal progress");
        if (questionnaire.CurrentPainLevel > 0)
        {
            values.Add($"Current pain: {questionnaire.CurrentPainLevel}/10");
        }

        AddIfPresent(values, questionnaire.PainChange, "Pain change");
        AddIfPresent(values, questionnaire.DailyActivityEase, "Daily activity ease");
        if (questionnaire.ImprovedActivities.Count > 0)
        {
            values.Add($"Improved activities: {string.Join(", ", questionnaire.ImprovedActivities.OrderBy(value => value))}");
        }

        if (!string.IsNullOrWhiteSpace(questionnaire.ReturnedToActivities))
        {
            values.Add($"Returned to activities: {questionnaire.ReturnedToActivities}");
        }

        return string.Join("; ", values);
    }

    private static string BuildPostureSummary(NoteWorkspaceV2Payload? workspace)
    {
        if (workspace is null)
        {
            return string.Empty;
        }

        if (workspace.Objective.PostureObservation.IsNormal)
        {
            return "Normal";
        }

        var values = workspace.Objective.PostureObservation.Findings
            .OrderBy(value => value)
            .ToList();

        if (!string.IsNullOrWhiteSpace(workspace.Objective.PostureObservation.Other))
        {
            values.Add(workspace.Objective.PostureObservation.Other);
        }

        return string.Join(", ", values);
    }

    private static string BuildPalpationSummary(NoteWorkspaceV2Payload? workspace)
    {
        if (workspace is null)
        {
            return string.Empty;
        }

        if (workspace.Objective.PalpationObservation.IsNormal)
        {
            return "Normal";
        }

        var values = workspace.Objective.PalpationObservation.TenderMuscles
            .OrderBy(value => value)
            .ToList();

        if (!string.IsNullOrWhiteSpace(workspace.Objective.PalpationObservation.Other))
        {
            values.Add(workspace.Objective.PalpationObservation.Other);
        }

        return string.Join(", ", values);
    }

    private static string BuildTreatmentPlanSummary(NoteWorkspaceV2Payload? workspace, EvaluationContent? evaluation)
    {
        var values = new List<string>();

        if (workspace is not null)
        {
            if (workspace.Plan.TreatmentFocuses.Count > 0)
            {
                values.Add($"Treatment focus: {string.Join(", ", workspace.Plan.TreatmentFocuses.OrderBy(value => value))}");
            }

            if (workspace.Plan.SelectedCptCodes.Count > 0)
            {
                values.Add($"Planned CPTs: {string.Join(", ", workspace.Plan.SelectedCptCodes.Select(code => $"{code.Code} x{code.Units}"))}");
            }
        }

        if (!string.IsNullOrWhiteSpace(evaluation?.PlanOfCare.SkilledInterventions))
        {
            values.Add(evaluation.PlanOfCare.SkilledInterventions);
        }

        return string.Join("; ", values);
    }

    private static string BuildLegacyPlanOfCareSummary(PlanOfCareContent? planOfCare)
    {
        if (planOfCare is null)
        {
            return string.Empty;
        }

        var values = new List<string>();
        AddIfPresent(values, planOfCare.FrequencyDuration, "Frequency / duration");
        AddIfPresent(values, planOfCare.SkilledInterventions, "Interventions");
        if (planOfCare.ShortTermGoals.Count > 0)
        {
            values.Add($"Short-term goals: {string.Join(", ", planOfCare.ShortTermGoals)}");
        }

        if (planOfCare.LongTermGoals.Count > 0)
        {
            values.Add($"Long-term goals: {string.Join(", ", planOfCare.LongTermGoals)}");
        }

        return string.Join("; ", values);
    }

    private static string? ExtractDurationFromFrequency(string? frequencyDuration)
    {
        if (string.IsNullOrWhiteSpace(frequencyDuration))
        {
            return null;
        }

        var parts = frequencyDuration.Split("for", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 ? parts[^1] : frequencyDuration;
    }

    private static List<ClinicalDocumentTableRow> GetDiagnosisRows(ExportDocumentContext context)
    {
        if (context.WorkspacePayload?.Assessment.DiagnosisCodes.Count > 0)
        {
            return context.WorkspacePayload.Assessment.DiagnosisCodes
                .Select(code => Row(code.Code, code.Description))
                .ToList();
        }

        return context.PatientDiagnoses
            .Select(code => Row(code.IcdCode, code.Description))
            .ToList();
    }

    private static string FormatGoalType(GoalTimeframe timeframe)
        => timeframe == GoalTimeframe.ShortTerm ? "Short-Term" : "Long-Term";

    private static string BuildOutcomeScore(OutcomeMeasureEntryV2 entry)
        => entry.Score.ToString("0.##", CultureInfo.InvariantCulture);

    private static string BuildOutcomeNotes(OutcomeMeasureEntryV2 entry)
    {
        var values = new List<string> { $"Recorded {entry.RecordedAtUtc:M/d/yy}" };
        if (entry.MinimumDetectableChange.HasValue)
        {
            values.Add($"MDC {entry.MinimumDetectableChange.Value:0.##}");
        }

        return string.Join("; ", values);
    }

    private static string GetOutcomeMeasureDisplay(OutcomeMeasureType measureType)
        => measureType switch
        {
            OutcomeMeasureType.DASH => "DASH",
            OutcomeMeasureType.QuickDASH => "QuickDASH",
            OutcomeMeasureType.LEFS => "LEFS",
            OutcomeMeasureType.NPRS => "NPRS",
            OutcomeMeasureType.OswestryDisabilityIndex => "Oswestry Disability Index",
            OutcomeMeasureType.NeckDisabilityIndex => "Neck Disability Index",
            OutcomeMeasureType.PSFS => "PSFS",
            OutcomeMeasureType.VAS => "VAS",
            _ => measureType.ToString()
        };

    private static string BuildDailySubjectiveSummary(DailyNoteContentDto? daily, NoteWorkspaceV2Payload? workspace)
    {
        if (daily is not null)
        {
            var dailyValues = new List<string>();
            if (daily.ConditionChange.HasValue)
            {
                dailyValues.Add($"Condition change: {((ConditionChange)daily.ConditionChange.Value).ToString()}");
            }

            if (daily.CurrentPainScore.HasValue)
            {
                dailyValues.Add($"Current pain: {daily.CurrentPainScore.Value}/10");
            }

            if (daily.BestPainScore.HasValue)
            {
                dailyValues.Add($"Best pain: {daily.BestPainScore.Value}/10");
            }

            if (daily.WorstPainScore.HasValue)
            {
                dailyValues.Add($"Worst pain: {daily.WorstPainScore.Value}/10");
            }

            if (daily.LimitedActivities.Count > 0)
            {
                dailyValues.Add($"Limited activities: {string.Join(", ", daily.LimitedActivities.Select(activity => activity.ActivityName))}");
            }

            AddIfPresent(dailyValues, daily.ChangesSinceLastSession, "Changes");
            AddIfPresent(dailyValues, daily.ResponseToPriorTreatment, "Response to treatment");
            AddIfPresent(dailyValues, daily.BarriersToProgress, "Barriers");
            AddIfPresent(dailyValues, daily.PatientAdditionalComments, "Additional comments");
            return string.Join("; ", dailyValues);
        }

        var values = new List<string>();
        AddIfPresent(values, DailyQuestionnaireDefinition.Summarize(workspace?.DailyTreatment.Questionnaire), "Daily questionnaire");
        AddIfPresent(values, workspace?.DailyTreatment.SubjectiveUpdate, "Daily update");
        AddIfPresent(values, workspace?.DailyTreatment.ChangesSinceLastVisit, "Changes since last visit");
        AddIfPresent(values, workspace?.DailyTreatment.PainLevelChanges, "Pain changes");
        AddIfPresent(values, workspace?.DailyTreatment.FunctionalImprovements, "Functional improvements");
        AddIfPresent(values, workspace?.DailyTreatment.NewOrChangedSymptoms, "New or changed symptoms");
        AddIfPresent(values, workspace?.DailyTreatment.BarriersToProgress, "Barriers");
        AddIfPresent(values, BuildProblemSummary(workspace), "Problem");
        AddIfPresent(values, BuildPainSummary(workspace), "Pain");
        AddIfPresent(values, BuildPainDescription(workspace), "Pain details");
        AddIfPresent(values, BuildFunctionalLimitationSummary(workspace), "Functional limitations");
        AddIfPresent(values, workspace?.Subjective.NarrativeContext.HistoryOfPresentIllness, "History");
        AddIfPresent(values, workspace?.Subjective.NarrativeContext.DifficultyExperienced, "Difficulty");
        AddIfPresent(values, workspace?.Subjective.NarrativeContext.PatientHistorySummary, "Additional comments");
        return string.Join("; ", values);
    }

    private static string BuildCueSummary(DailyNoteContentDto? daily)
    {
        if (daily is null)
        {
            return string.Empty;
        }

        var cueLabels = daily.CueTypes
            .Select(value => ((CueType)value).ToString())
            .ToList();

        if (daily.CueIntensity.HasValue)
        {
            cueLabels.Add(((CueIntensity)daily.CueIntensity.Value).ToString());
        }

        return string.Join(", ", cueLabels);
    }

    private static string BuildAssistanceSummary(DailyNoteContentDto? daily)
        => daily is null
            ? string.Empty
            : string.Join(", ", daily.AssistanceLevels.Select(value => ((AssistanceLevel)value).ToString()));

    private static string BuildWorkspaceCueSummary(NoteWorkspaceV2Payload? workspace)
    {
        if (workspace is null)
        {
            return string.Empty;
        }

        var values = NonEmptyValues(workspace.Objective.ExerciseRows.Select(row => row.Cueing))
            .Concat(NonEmptyValues(workspace.Plan.GeneralInterventions.Select(entry => entry.Cueing)));

        return JoinList(values);
    }

    private static string BuildWorkspaceAssistanceSummary(NoteWorkspaceV2Payload? workspace)
    {
        if (workspace is null)
        {
            return string.Empty;
        }

        var values = NonEmptyValues(workspace.Objective.ExerciseRows.Select(row => row.AssistanceLevel))
            .Concat(NonEmptyValues(workspace.Plan.GeneralInterventions.Select(entry => entry.AssistanceLevel)));

        return JoinList(values);
    }

    private static string BuildVisualInstructionSummary(DailyNoteContentDto? daily)
        => daily is null || !daily.CueTypes.Contains((int)CueType.Visual)
            ? string.Empty
            : "Visual cueing documented";

    private static string BuildEducationSummary(DailyNoteContentDto? daily, NoteWorkspaceV2Payload? workspace)
    {
        if (daily is not null)
        {
            var values = daily.EducationTopics
                .Select(value => ((EducationTopic)value).ToString())
                .ToList();

            if (!string.IsNullOrWhiteSpace(daily.EducationOther))
            {
                values.Add(daily.EducationOther);
            }

            return string.Join(", ", values);
        }

        return FirstNonEmpty(workspace?.Plan.HomeExerciseProgramNotes, workspace?.Plan.FollowUpInstructions);
    }

    private static string BuildDailyPlanSummary(DailyNoteContentDto? daily, NoteWorkspaceV2Payload? workspace)
    {
        if (daily is not null)
        {
            var dailyValues = new List<string>();
            if (daily.PlanDirection.HasValue)
            {
                dailyValues.Add(((PlanDirection)daily.PlanDirection.Value).ToString());
            }

            AddIfPresent(dailyValues, daily.PlanFreeText, "Plan");
            AddIfPresent(dailyValues, daily.NextSessionPlan, "Next session");
            AddIfPresent(dailyValues, daily.GoalReassessmentPlan, "Goal reassessment");
            AddIfPresent(dailyValues, daily.ProgressionReasoning, "Progression reasoning");
            return string.Join("; ", dailyValues);
        }

        var values = new List<string>();
        if (workspace is not null)
        {
            if (workspace.Plan.TreatmentFocuses.Count > 0)
            {
                values.Add($"Treatment focus: {JoinSet(workspace.Plan.TreatmentFocuses)}");
            }

            if (workspace.Plan.GeneralInterventions.Count > 0)
            {
                values.Add($"Interventions: {JoinList(workspace.Plan.GeneralInterventions.Select(entry => entry.Name).ToList())}");
            }

            AddIfPresent(values, workspace.Plan.HomeExerciseProgramNotes, "Home exercise program");
            AddIfPresent(values, workspace.Plan.FollowUpInstructions, "Next session");
            AddIfPresent(values, workspace.Plan.ClinicalSummary, "Clinical summary");
            AddIfPresent(values, workspace.Plan.PlanOfCareNarrative, "Plan");
        }

        return string.Join("; ", values);
    }

    private static string BuildAddendumContentSummary(string contentJson, ExportDocumentContext context)
    {
        if (context.WorkspacePayload is not null)
        {
            var workspaceSummary = BuildTreatmentComments(
                context.WorkspacePayload.Subjective.NarrativeContext.ChiefComplaint,
                context.WorkspacePayload.Subjective.NarrativeContext.HistoryOfPresentIllness,
                context.WorkspacePayload.Objective.ClinicalObservationNotes,
                context.WorkspacePayload.Assessment.AssessmentNarrative,
                context.WorkspacePayload.Plan.ClinicalSummary,
                context.WorkspacePayload.Plan.PlanOfCareNarrative,
                context.WorkspacePayload.Plan.DischargePlanningNotes,
                context.WorkspacePayload.DailyTreatment.SubjectiveUpdate,
                context.WorkspacePayload.DailyTreatment.ResponseToTreatment);

            if (!string.IsNullOrWhiteSpace(workspaceSummary))
            {
                return workspaceSummary;
            }
        }

        if (string.IsNullOrWhiteSpace(contentJson))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(contentJson);
            if (document.RootElement.ValueKind == JsonValueKind.String)
            {
                return document.RootElement.GetString() ?? string.Empty;
            }

            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var propertyName in new[] { "content", "text", "addendum", "note", "comment", "summary" })
                {
                    if (document.RootElement.TryGetProperty(propertyName, out var property)
                        && property.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(property.GetString()))
                    {
                        return property.GetString()!;
                    }
                }
            }

            var values = new List<string>();
            CollectStringValues(document.RootElement, values);
            return string.Join("; ", values.Distinct(StringComparer.OrdinalIgnoreCase));
        }
        catch (JsonException)
        {
            return contentJson;
        }
    }

    private static void CollectStringValues(JsonElement element, ICollection<string> values)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectStringValues(property.Value, values);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectStringValues(item, values);
                }
                break;
            case JsonValueKind.String:
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    values.Add(value.Trim());
                }
                break;
        }
    }

    private static string BuildTreatmentComments(params string?[] values)
    {
        return string.Join("; ",
            values
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static string BuildExerciseRowDetails(ExerciseRowV2 row)
    {
        var values = new List<string>();
        AddIfPresent(values, row.CptCode, "CPT");
        AddIfPresent(values, row.AssistanceLevel, "Assistance");
        AddIfPresent(values, row.Cueing, "Cueing");
        if (row.IncludeInHomeExerciseProgram)
        {
            values.Add("HEP linked");
        }
        if (row.Prescription is not null &&
            (row.Prescription.Sets.HasValue || row.Prescription.Repetitions.HasValue || !string.IsNullOrWhiteSpace(row.Prescription.Frequency)))
        {
            AddIfPresent(values, row.Prescription.Sets?.ToString(CultureInfo.InvariantCulture), "Sets");
            AddIfPresent(values, row.Prescription.Repetitions?.ToString(CultureInfo.InvariantCulture), "Reps");
            AddIfPresent(values, row.Prescription.Frequency, "Frequency");
        }
        else
        {
            AddIfPresent(values, row.SetsRepsDuration, "Dosage");
        }
        AddIfPresent(values, row.Category, "Category");
        AddIfPresent(values, row.InterventionRegion?.ToString(), "Region");
        AddIfPresent(values, row.Notes, "Notes");
        AddIfPresent(values, row.ResistanceOrWeight, "Resistance");
        AddIfPresent(values, row.TimeMinutes?.ToString(CultureInfo.InvariantCulture), "Minutes");
        AddIfPresent(values, row.CptDescription, "Description");
        return string.Join("; ", values);
    }

    private static string BuildExercisePerformedValue(ExerciseRowV2 row)
        => row.IsCheckedSuggestedExercise
           || !string.IsNullOrWhiteSpace(row.ActualExercisePerformed)
           || row.TimeMinutes.HasValue
            ? "Yes"
            : string.Empty;

    private static string BuildGeneralInterventionDetails(GeneralInterventionEntryV2 entry)
    {
        var values = new List<string>();
        AddIfPresent(values, entry.CptCode, "CPT");
        AddIfPresent(values, entry.AssistanceLevel, "Assistance");
        AddIfPresent(values, entry.Response, "Response");
        if (entry.IncludeInHomeExerciseProgram)
        {
            values.Add("HEP linked");
        }
        AddIfPresent(values, entry.Cueing, "Cueing");
        AddIfPresent(values, entry.Category, "Category");
        AddIfPresent(values, entry.InterventionRegion?.ToString(), "Region");
        AddIfPresent(values, entry.CptDescription, "Description");
        AddIfPresent(values, entry.TimeMinutes?.ToString(CultureInfo.InvariantCulture), "Minutes");
        AddIfPresent(values, entry.Notes, "Notes");
        return string.Join("; ", values);
    }

    private static bool ShouldIncludeCharges(NoteExportDto noteData, ExportDocumentContext context)
    {
        if (!noteData.IncludeMedicareCompliance)
        {
            return false;
        }

        if (noteData.NoteType == NoteType.Discharge
            && IsNonBillableDischarge(context.WorkspacePayload?.Plan))
        {
            return false;
        }

        if (context.WorkspacePayload?.DryNeedling is not null)
        {
            return false;
        }

        return true;
    }

    private static string GetDischargeDocumentationMode(WorkspacePlanV2? plan)
    {
        if (string.IsNullOrWhiteSpace(plan?.DischargeDocumentationMode))
        {
            return "Standard billable discharge";
        }

        return plan.DischargeDocumentationMode.Trim();
    }

    private static string GetDischargeBillingStatus(WorkspacePlanV2? plan) =>
        IsNonBillableDischarge(plan)
            ? $"Non-billable - {GetDischargeDocumentationMode(plan)}"
            : "Billable";

    private static string BuildDischargeReason(WorkspacePlanV2? plan, DischargeContent? discharge, string? contentJson)
    {
        if (!string.IsNullOrWhiteSpace(plan?.PrimaryDischargeReason))
        {
            if (string.Equals(plan.PrimaryDischargeReason, "Other", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(plan.OtherDischargeReasonExplanation))
            {
                return $"Other: {plan.OtherDischargeReasonExplanation.Trim()}";
            }

            return plan.PrimaryDischargeReason.Trim();
        }

        return FirstNonEmpty(
            discharge?.ReasonForDischarge,
            BuildLegacyJsonValue(contentJson ?? string.Empty, "reasonForDischarge"));
    }

    private static bool IsNonBillableDischarge(WorkspacePlanV2? plan) =>
        plan is not null
        && (plan.IsNonBillableDischarge
            || !string.Equals(GetDischargeDocumentationMode(plan), "Standard billable discharge", StringComparison.OrdinalIgnoreCase));

    private static string FormatPainScore(int? value)
        => value.HasValue ? $"{value.Value}/10" : string.Empty;

    private static string BuildReferringPhysicianSummary(NoteExportDto noteData)
    {
        var values = new List<string>();
        AddIfPresent(values, noteData.ReferringPhysician, null);
        AddIfPresent(values, noteData.ReferringPhysicianNpi, "NPI");
        AddIfPresent(values, FormatDateTime(noteData.PhysicianSignedUtc), "Physician signed on");
        return string.Join("; ", values);
    }

    private static string BuildChargeCodeLabel(CptCodeEntry entry)
        => entry.Code;

    private static string BuildCodeDetail(string code, IReadOnlyList<CptCodeEntry> cptCodes)
    {
        var match = cptCodes.FirstOrDefault(entry => string.Equals(entry.Code, code, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return string.Empty;
        }

        if (match.Minutes.HasValue)
        {
            return $"{BuildChargeCodeLabel(match)} ({match.Minutes.Value} min)";
        }

        return BuildChargeCodeLabel(match);
    }

    private static string BuildTotalTimedMinutes(IReadOnlyList<CptCodeEntry> cptCodes)
    {
        var total = cptCodes
            .Where(code => KnownTimedCptCodes.Codes.Contains(code.Code) && code.Minutes.HasValue)
            .Sum(code => code.Minutes!.Value);

        return total == 0 ? string.Empty : total.ToString(CultureInfo.InvariantCulture);
    }

    private static string BuildLegacyJsonValue(string contentJson, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(contentJson))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(contentJson);
            if (!document.RootElement.TryGetProperty(propertyName, out var property))
            {
                return string.Empty;
            }

            return JsonToText(property);
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    private static string JsonToText(JsonElement element)
        => element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? string.Empty,
            JsonValueKind.Number => element.ToString(),
            JsonValueKind.True => "Yes",
            JsonValueKind.False => "No",
            JsonValueKind.Array => string.Join(", ", element.EnumerateArray().Select(JsonToText).Where(value => !string.IsNullOrWhiteSpace(value))),
            JsonValueKind.Object => string.Join("; ", element.EnumerateObject().Select(property => $"{ToTitle(property.Name)}: {JsonToText(property.Value)}")),
            _ => string.Empty
        };

    private static string ToTitle(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length + 4);
        for (var i = 0; i < value.Length; i++)
        {
            var character = value[i];
            if (i > 0 && char.IsUpper(character) && char.IsLower(value[i - 1]))
            {
                builder.Append(' ');
            }

            builder.Append(i == 0 ? char.ToUpperInvariant(character) : character);
        }

        return builder.ToString();
    }

    private static string JoinSet(IEnumerable<string>? values)
        => values is null ? string.Empty : string.Join(", ", values.Where(value => !string.IsNullOrWhiteSpace(value)).OrderBy(value => value));

    private static string JoinList(IEnumerable<string>? values)
        => values is null ? string.Empty : string.Join(", ", values.Where(value => !string.IsNullOrWhiteSpace(value)));

    private static IEnumerable<string> NonEmptyValues(IEnumerable<string?> values) =>
        values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim());

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    private static DateTime? FirstNonNull(params DateTime?[] values)
        => values.FirstOrDefault(value => value.HasValue);

    private static void AddIfPresent(List<string> values, string? candidate, string? label)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return;
        }

        values.Add(string.IsNullOrWhiteSpace(label) ? candidate : $"{label}: {candidate}");
    }

    private static string FormatDate(DateTime? value)
        => value.HasValue ? value.Value.ToString("M/d/yyyy", CultureInfo.InvariantCulture) : string.Empty;

    private static string FormatDateTime(DateTime? value)
        => value.HasValue ? value.Value.ToString("M/d/yyyy h:mm tt", CultureInfo.InvariantCulture) : string.Empty;

    private static string Fallback(string? value, string fallback = "")
        => string.IsNullOrWhiteSpace(value) ? fallback : value;

    private sealed class ExportDocumentContext
    {
        public NoteWorkspaceV2Payload? WorkspacePayload { get; init; }
        public DailyNoteContentDto? DailyNoteContent { get; init; }
        public EvaluationContent? EvaluationContent { get; init; }
        public ProgressNoteContent? ProgressContent { get; init; }
        public DischargeContent? DischargeContent { get; init; }
        public IReadOnlyList<CptCodeEntry> CptCodes { get; init; } = [];
        public IReadOnlyList<PatientDiagnosisDto> PatientDiagnoses { get; init; } = [];

        public static ExportDocumentContext Create(NoteExportDto noteData)
        {
            var workspacePayload = LooksLikeWorkspacePayload(noteData.ContentJson)
                ? TryDeserialize<NoteWorkspaceV2Payload>(noteData.ContentJson, payload =>
                    payload is not null && payload.SchemaVersion == WorkspaceSchemaVersions.EvalReevalProgressV2)
                : null;

            return new ExportDocumentContext
            {
                WorkspacePayload = workspacePayload,
                DailyNoteContent = noteData.NoteType == NoteType.Daily
                    && workspacePayload is null
                    ? TryDeserialize<DailyNoteContentDto>(noteData.ContentJson)
                    : null,
                EvaluationContent = noteData.NoteType == NoteType.Evaluation
                    && workspacePayload is null
                    ? TryDeserialize<EvaluationContent>(noteData.ContentJson)
                    : null,
                ProgressContent = noteData.NoteType == NoteType.ProgressNote
                    && workspacePayload is null
                    ? TryDeserialize<ProgressNoteContent>(noteData.ContentJson)
                    : null,
                DischargeContent = noteData.NoteType == NoteType.Discharge
                    && workspacePayload is null
                    ? TryDeserialize<DischargeContent>(noteData.ContentJson)
                    : null,
                CptCodes = workspacePayload?.DryNeedling is null
                    ? ParseCptCodes(noteData.CptCodesJson)
                    : [],
                PatientDiagnoses = ParseDiagnoses(noteData.PatientDiagnosisCodesJson)
            };
        }

        private static T? TryDeserialize<T>(string json, Func<T?, bool>? predicate = null)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return default;
            }

            try
            {
                var value = JsonSerializer.Deserialize<T>(json, SerializerOptions);
                if (predicate is not null && !predicate(value))
                {
                    return default;
                }

                return value;
            }
            catch (JsonException)
            {
                return default;
            }
        }

        private static bool LooksLikeWorkspacePayload(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return false;
            }

            try
            {
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (property.NameEquals("schemaVersion")
                        || property.NameEquals("subjective")
                        || property.NameEquals("Subjective")
                        || property.NameEquals("objective")
                        || property.NameEquals("Objective")
                        || property.NameEquals("assessment")
                        || property.NameEquals("Assessment")
                        || property.NameEquals("plan")
                        || property.NameEquals("Plan")
                        || property.NameEquals("dailyTreatment")
                        || property.NameEquals("DailyTreatment")
                        || property.NameEquals("dryNeedling")
                        || property.NameEquals("DryNeedling"))
                    {
                        return true;
                    }
                }

                return false;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static IReadOnlyList<CptCodeEntry> ParseCptCodes(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return [];
            }

            try
            {
                return JsonSerializer.Deserialize<List<CptCodeEntry>>(json, SerializerOptions) ?? [];
            }
            catch (JsonException)
            {
                return [];
            }
        }

        private static IReadOnlyList<PatientDiagnosisDto> ParseDiagnoses(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return [];
            }

            try
            {
                return JsonSerializer.Deserialize<List<PatientDiagnosisDto>>(json, SerializerOptions) ?? [];
            }
            catch (JsonException)
            {
                return [];
            }
        }
    }
}
