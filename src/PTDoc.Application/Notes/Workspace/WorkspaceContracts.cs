using System.Text.Json;
using System.Text.Json.Serialization;
using PTDoc.Application.Compliance;
using PTDoc.Application.DTOs;
using PTDoc.Core.Models;
using PTDoc.Application.Outcomes;
using PTDoc.Application.ReferenceData;

namespace PTDoc.Application.Notes.Workspace;

public static class WorkspaceSchemaVersions
{
    public const int EvalReevalProgressV2 = 2;
}

public static class WorkspaceNoteTypeMapper
{
    public const string EvaluationNote = "Evaluation Note";
    public const string ProgressNote = "Progress Note";
    public const string DischargeNote = "Discharge Note";
    public const string DryNeedlingNote = "Dry Needling Note";
    public const string DailyTreatmentNote = "Daily Treatment Note";

    public static string ResolveWorkspaceNoteType(NoteWorkspaceV2Payload payload) =>
        payload.DryNeedling is null
            ? ToWorkspaceNoteType(payload.NoteType)
            : DryNeedlingNote;

    public static NoteType ToApiNoteType(string workspaceNoteType)
    {
        return workspaceNoteType switch
        {
            EvaluationNote => NoteType.Evaluation,
            ProgressNote => NoteType.ProgressNote,
            DischargeNote => NoteType.Discharge,
            DryNeedlingNote => NoteType.Daily,
            DailyTreatmentNote => NoteType.Daily,
            _ => NoteType.Evaluation
        };
    }

    public static string ToWorkspaceNoteType(NoteType noteType)
    {
        return noteType switch
        {
            NoteType.Evaluation => EvaluationNote,
            NoteType.ProgressNote => ProgressNote,
            NoteType.Discharge => DischargeNote,
            NoteType.Daily => DailyTreatmentNote,
            _ => EvaluationNote
        };
    }

    public static bool IsDryNeedlingWorkspaceType(string workspaceNoteType) =>
        string.Equals(workspaceNoteType, DryNeedlingNote, StringComparison.OrdinalIgnoreCase);
}

public sealed class NoteWorkspaceV2Payload
{
    public PTDoc.Application.Outcomes.WorkspaceIntakeOutcomeSnapshot? IntakeOutcomes { get; set; }
    public int SchemaVersion { get; set; } = WorkspaceSchemaVersions.EvalReevalProgressV2;
    public NoteType NoteType { get; set; }
    public WorkspaceSeedContextV2 SeedContext { get; set; } = new();
    public WorkspaceDryNeedlingV2? DryNeedling { get; set; }
    public WorkspaceDailyTreatmentV2 DailyTreatment { get; set; } = new();
    public WorkspaceSubjectiveV2 Subjective { get; set; } = new();
    public WorkspaceObjectiveV2 Objective { get; set; } = new();
    public WorkspaceAssessmentV2 Assessment { get; set; } = new();
    public WorkspacePlanV2 Plan { get; set; } = new();
    public WorkspaceDischargeV2 Discharge { get; set; } = new();
    public WorkspaceProgressNoteQuestionnaireV2 ProgressQuestionnaire { get; set; } = new();
    public WorkspaceBillingSettingsV2 BillingSettings { get; set; } = new();
}

public sealed class WorkspaceBillingSettingsV2
{
    public bool ModifierWorkflowEnabled { get; set; } = true;
    public bool AutoApplySuggestedModifiers { get; set; } = true;
    public bool RequireSuggestedModifierReview { get; set; } = true;
}

public sealed class WorkspaceDailyTreatmentV2
{
    public DailyQuestionnaireV1? Questionnaire { get; set; }
    public string ChangesSinceLastVisit { get; set; } = string.Empty;
    public string PainLevelChanges { get; set; } = string.Empty;
    public string SubjectiveUpdate { get; set; } = string.Empty;
    public string HepAdherence { get; set; } = string.Empty;
    public string HepUpdateNotes { get; set; } = string.Empty;
    public string FunctionalImprovements { get; set; } = string.Empty;
    public string NewOrChangedSymptoms { get; set; } = string.Empty;
    public string BarriersToProgress { get; set; } = string.Empty;
    public string PreviousTreatment { get; set; } = string.Empty;
    public HashSet<string> AssociatedSymptoms { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string ResponseToTreatment { get; set; } = string.Empty;
}

public sealed class WorkspaceDischargeV2
{
    public string? GoalsMetStatus { get; set; }
    public string? RemainingDifficulty { get; set; }
    public int? PercentImproved { get; set; }
    public string? PatientReportedOutcome { get; set; }
}

public sealed class WorkspaceDryNeedlingV2
{
    public DateTime? DateOfTreatment { get; set; }
    public string BillingDesignation { get; set; } = DryNeedlingBillingPolicy.NonBillableDesignation;
    public string Location { get; set; } = string.Empty;
    public string NeedlingType { get; set; } = string.Empty;
    public int? PainBefore { get; set; }
    public int? PainAfter { get; set; }
    public string ResponseDescription { get; set; } = string.Empty;
    public string AdditionalNotes { get; set; } = string.Empty;
}

public static class DryNeedlingBillingPolicy
{
    public const string NonBillableDesignation = "Non-billable";

    public static bool Enforce(NoteWorkspaceV2Payload payload)
    {
        if (payload.DryNeedling is null)
        {
            return false;
        }

        var changed = !string.Equals(
            payload.DryNeedling.BillingDesignation,
            NonBillableDesignation,
            StringComparison.Ordinal);

        payload.DryNeedling.BillingDesignation = NonBillableDesignation;
        payload.Plan ??= new WorkspacePlanV2();
        payload.Objective ??= new WorkspaceObjectiveV2();
        payload.Plan.SelectedCptCodes ??= [];
        payload.Plan.GeneralInterventions ??= [];
        payload.Objective.ExerciseRows ??= [];

        if (payload.Plan.SelectedCptCodes.Count > 0)
        {
            payload.Plan.SelectedCptCodes.Clear();
            changed = true;
        }

        foreach (var intervention in payload.Plan.GeneralInterventions)
        {
            if (!string.IsNullOrWhiteSpace(intervention.CptCode)
                || !string.IsNullOrWhiteSpace(intervention.CptDescription))
            {
                intervention.CptCode = null;
                intervention.CptDescription = null;
                changed = true;
            }
        }

        foreach (var row in payload.Objective.ExerciseRows)
        {
            if (!string.IsNullOrWhiteSpace(row.CptCode)
                || !string.IsNullOrWhiteSpace(row.CptDescription))
            {
                row.CptCode = null;
                row.CptDescription = null;
                changed = true;
            }
        }

        return changed;
    }
}

public enum WorkspaceSeedKind
{
    None = 0,
    IntakePrefill = 1,
    SignedCarryForward = 2
}

public sealed class WorkspaceSeedContextV2
{
    public WorkspaceSeedKind Kind { get; set; }
    public Guid? SourceIntakeId { get; set; }
    public string? SourceIntakeDefinitionId { get; set; }
    public DateTime? SourceIntakeVersionUtc { get; set; }
    public bool FromLockedSubmittedIntake { get; set; }
    public Guid? SourceNoteId { get; set; }
    public NoteType? SourceNoteType { get; set; }
    public DateTime? SourceReferenceDateUtc { get; set; }
}

public sealed class WorkspaceSubjectiveV2
{
    public HashSet<string> Problems { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? OtherProblem { get; set; }
    public HashSet<string> Locations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? OtherLocation { get; set; }
    public HashSet<string> PainDescriptors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? OtherPainDescriptor { get; set; }
    public int CurrentPainScore { get; set; }
    public int BestPainScore { get; set; }
    public int WorstPainScore { get; set; }
    public bool IsPainScoreDocumented { get; set; }
    public string PainFrequency { get; set; } = string.Empty;
    public Dictionary<string, string> SymptomFrequencies { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SymptomTimeOfDay { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTime? OnsetDate { get; set; }
    public bool OnsetOverAYearAgo { get; set; }
    public bool CauseUnknown { get; set; }
    public string? KnownCause { get; set; }
    public HashSet<string> PriorFunctionalLevel { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? CurrentLevelOfFunction { get; set; }
    public List<FunctionalLimitationEntryV2> FunctionalLimitations { get; set; } = new();
    public string? AdditionalFunctionalLimitations { get; set; }
    public ImagingDetailsV2 Imaging { get; set; } = new();
    public AssistiveDeviceDetailsV2 AssistiveDevice { get; set; } = new();
    public string EmploymentStatus { get; set; } = string.Empty;
    public HashSet<string> LivingSituation { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? OtherLivingSituation { get; set; }
    public HashSet<string> SupportSystem { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? OtherSupport { get; set; }
    public HashSet<string> Comorbidities { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public PriorTreatmentDetailsV2 PriorTreatment { get; set; } = new();
    public bool? TakingMedications { get; set; }
    public List<MedicationEntryV2> Medications { get; set; } = new();
    public SubjectNarrativeContextV2 NarrativeContext { get; set; } = new();
}

public sealed class FunctionalLimitationEntryV2
{
    // Display metadata never replaces the canonical description used for activity matching.
    public string? WordingVersion { get; set; }
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public BodyPart BodyPart { get; set; } = BodyPart.Other;
    public string Category { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool IsSourceBacked { get; set; }
    public string? MeasurePrompt { get; set; }
    public decimal? QuantifiedValue { get; set; }
    public string? QuantifiedUnit { get; set; }
    public string? Notes { get; set; }
}

public sealed class ImagingDetailsV2
{
    public bool? HasImaging { get; set; }
    public HashSet<string> Modalities { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? OtherModality { get; set; }
    public bool? PositiveFindings { get; set; }
    public string? Findings { get; set; }
}

public sealed class AssistiveDeviceDetailsV2
{
    public bool? UsesAssistiveDevice { get; set; }
    public HashSet<string> Devices { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? OtherDevice { get; set; }
}

public sealed class PriorTreatmentDetailsV2
{
    public HashSet<string> Treatments { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? OtherTreatment { get; set; }
    public bool? WasHelpful { get; set; }
}

public sealed class MedicationEntryV2
{
    public string Name { get; set; } = string.Empty;
    public string? Dosage { get; set; }
    public string? Frequency { get; set; }
}

public sealed class SubjectNarrativeContextV2
{
    public string? ChiefComplaint { get; set; }
    public DateTime? DateOfInjury { get; set; }
    public string? HistoryOfPresentIllness { get; set; }
    public string? MechanismOfInjury { get; set; }
    public string? DifficultyExperienced { get; set; }
    public string? PatientHistorySummary { get; set; }
}

public sealed class WorkspaceObjectiveV2 : IJsonOnDeserialized
{
    void IJsonOnDeserialized.OnDeserialized()
    {
        // A movement ID predates the separate grading scales. Preserve the JSON
        // row's origin even when it matches a typed copy or a valid grade.
        if (MeasurementSchemaVersion is not (null or 1) || Metrics is null) return;
        foreach (var row in Metrics)
            row?.MarkLegacyMmt();
    }

    private List<ObjectiveMetricInputV2> _metrics = new();
    internal bool ReceivedMetricsList { get; private set; }
    public int? MeasurementSchemaVersion { get; set; }
    public BodyPart PrimaryBodyPart { get; set; } = BodyPart.Other;
    public List<ObjectiveMetricInputV2> Metrics
    {
        get => _metrics;
        set
        {
            _metrics = value;
            ReceivedMetricsList = value is not null;
        }
    }
    public List<string> RecommendedOutcomeMeasures { get; set; } = new();
    public List<OutcomeMeasureEntryV2> OutcomeMeasures { get; set; } = new();
    public List<SpecialTestResultV2> SpecialTests { get; set; } = new();
    public List<ExerciseRowV2> ExerciseRows { get; set; } = new();
    public GaitObservationV2 GaitObservation { get; set; } = new();
    public PostureObservationV2 PostureObservation { get; set; } = new();
    public PalpationObservationV2 PalpationObservation { get; set; } = new();
    public string? ClinicalObservationNotes { get; set; }
}

public sealed class ObjectiveMetricInputV2
{
    // Only an exact saved copy can claim this designation on write.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsLegacyMmt { get; set; }

    internal void MarkLegacyMmt()
    {
        if (MetricType == MetricType.MMT && !string.IsNullOrWhiteSpace(MovementId))
            IsLegacyMmt = true;
    }

    // Old records omit this flag. Only an explicit Other observation carries it.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsAuthoredOther { get; set; }

    public static ObjectiveMetricInputV2? FromDaily(ObjectiveMeasureEntryDto metric)
    {
        if (metric.MeasureType is not ((int)ObjectiveMeasureType.MMT or (int)ObjectiveMeasureType.JointMobility or (int)ObjectiveMeasureType.Other) &&
            !metric.IsWithinNormalLimits && string.IsNullOrWhiteSpace(metric.Value) && metric.MotionMode is null && metric.MovementId is null)
        {
            return null;
        }

        return new ObjectiveMetricInputV2
        {
            IsAuthoredOther = metric.MeasureType == (int)ObjectiveMeasureType.Other && metric.AuthoredOtherFromWorkspace != false,
            IsLegacyMmt = metric.IsLegacyMmt,
            Name = metric.Specificity ?? string.Empty,
            MovementId = metric.MovementId,
            MotionMode = metric.MotionMode,
            Side = metric.Side,
            Unit = metric.Unit,
            ReferenceDocumentPath = metric.ReferenceDocumentPath,
            ReferenceVersion = metric.ReferenceVersion,

            BodyPart = Enum.TryParse<BodyPart>(metric.BodyPart, ignoreCase: true, out var parsed) ? parsed : BodyPart.Other,
            MetricType = metric.MeasureType switch
            {
                (int)ObjectiveMeasureType.MMT => MetricType.MMT,
                (int)ObjectiveMeasureType.JointMobility => MetricType.JointMobility,
                (int)ObjectiveMeasureType.ROM => MetricType.ROM,
                (int)ObjectiveMeasureType.Girth => MetricType.Girth,
                _ => MetricType.Other
            },
            Value = metric.Value,
            IsWithinNormalLimits = metric.IsWithinNormalLimits,
            PreviousValue = metric.BaselineValue,
            NormValue = metric.Notes
        };
    }

    public static ObjectiveMetricInputV2 FromMetric(ObjectiveMetric metric) => new()
    {
        Name = metric.Name ?? string.Empty,
        BodyPart = metric.BodyPart,
        MetricType = metric.MetricType,
        Value = metric.Value,
        IsWithinNormalLimits = metric.IsWNL,
        NormValue = metric.NormValue,
        PreviousValue = metric.PreviousValue,
        MovementId = metric.MovementId,
        Side = metric.Side,
        MotionMode = metric.MotionMode,
        Unit = metric.Unit,
        ReferenceDocumentPath = metric.ReferenceDocumentPath,
        ReferenceVersion = metric.ReferenceVersion
    };

    public string? MovementId { get; set; }
    public RomMotionMode? MotionMode { get; set; }
    public string? ReferenceDocumentPath { get; set; }
    public string? ReferenceVersion { get; set; }
    public string? Side { get; set; }
    public string? Unit { get; set; }

    public string Name { get; set; } = string.Empty;
    public BodyPart BodyPart { get; set; } = BodyPart.Other;
    public MetricType MetricType { get; set; } = MetricType.Other;
    public string Value { get; set; } = string.Empty;
    public bool IsWithinNormalLimits { get; set; }
    public string? PreviousValue { get; set; }
    public string? NormValue { get; set; }
}

public sealed class OutcomeMeasureEntryV2
{
    public OutcomeMeasureType MeasureType { get; set; }
    public double Score { get; set; }
    public DateTime RecordedAtUtc { get; set; }
    public double? MinimumDetectableChange { get; set; }
}

public sealed class SpecialTestResultV2
{
    public string Name { get; set; } = string.Empty;
    public string? Side { get; set; }
    public string Result { get; set; } = string.Empty;
    public string? Notes { get; set; }
}

public sealed class ExerciseRowV2
{
    public string? SourceItemId { get; set; }
    public string? SourceCatalogVersion { get; set; }
    public string? Category { get; set; }
    public InterventionRegion? InterventionRegion { get; set; }
    public ExercisePrescriptionV2? Prescription { get; set; }
    public string? Notes { get; set; }
    public string SuggestedExercise { get; set; } = string.Empty;
    public string ActualExercisePerformed { get; set; } = string.Empty;
    public string? SetsRepsDuration { get; set; }
    public string? ResistanceOrWeight { get; set; }
    public string? CptCode { get; set; }
    public string? CptDescription { get; set; }
    public int? TimeMinutes { get; set; }
    public string? AssistanceLevel { get; set; }
    public string? Cueing { get; set; }
    public bool IncludeInHomeExerciseProgram { get; set; }
    public bool IsCheckedSuggestedExercise { get; set; }
    public bool IsSourceBacked { get; set; }
}

public sealed class ExercisePrescriptionV2
{
    public int? Sets { get; set; }
    public int? Repetitions { get; set; }
    public string? Frequency { get; set; }
}

public enum InterventionKind
{
    General = 0,
    Exercise = 1,
    ManualTechnique = 2
}

public enum InterventionRegion
{
    General = 0,
    Shoulder = 1,
    Elbow = 2,
    HandWrist = 3,
    CervicalSpine = 4,
    LumbarSpine = 5,
    Hip = 6,
    Knee = 7,
    AnkleFoot = 8
}

public sealed class GaitObservationV2
{
    public bool IsNormal { get; set; }
    public string PrimaryPattern { get; set; } = string.Empty;
    public HashSet<string> Deviations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? AssistiveDevice { get; set; }
    public string? Other { get; set; }
    public string? AdditionalObservations { get; set; }
}

public sealed class PostureObservationV2
{
    public bool IsNormal { get; set; }
    public HashSet<string> Findings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? Other { get; set; }
}

public sealed class PalpationObservationV2
{
    public bool IsNormal { get; set; }
    public HashSet<string> TenderMuscles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? Other { get; set; }
}

public sealed class WorkspaceAssessmentV2
{
    public string AssessmentNarrative { get; set; } = string.Empty;
    public string? FindingsSummary { get; set; }
    public string FunctionalLimitationsSummary { get; set; } = string.Empty;
    public string DeficitsSummary { get; set; } = string.Empty;
    public List<string> DeficitCategories { get; set; } = new();
    public List<DiagnosisCodeV2> DiagnosisCodes { get; set; } = new();
    public List<WorkspaceGoalEntryV2> Goals { get; set; } = new();
    public bool? AppearsMotivated { get; set; }
    public string? MotivationLevel { get; set; }
    public HashSet<string> MotivatingFactors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? MotivationNotes { get; set; }
    public string? PatientPersonalGoals { get; set; }
    public string? SupportSystemLevel { get; set; }
    public HashSet<string> AvailableResources { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> BarriersToRecovery { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? SupportSystemDetails { get; set; }
    public string? SupportAdditionalNotes { get; set; }
    public string? OverallPrognosis { get; set; }
    public string? PrognosisNarrative { get; set; }
    public string? SkilledPtJustification { get; set; }
    public List<WorkspaceGoalSuggestionV2> GoalSuggestions { get; set; } = new();
}

public sealed class DiagnosisCodeV2
{
    public string Code { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
}

public sealed class WorkspaceGoalSuggestionV2
{
    public string Description { get; set; } = string.Empty;
    public string? Category { get; set; }
    public GoalTimeframe Timeframe { get; set; }
    public string? MatchedLimitationId { get; set; }
}

public sealed class WorkspaceGoalEntryV2
{
    public Guid? PatientGoalId { get; set; }
    public string Description { get; set; } = string.Empty;
    public string? Category { get; set; }
    public GoalTimeframe Timeframe { get; set; }
    public GoalStatus Status { get; set; } = GoalStatus.Active;
    public GoalSource Source { get; set; } = GoalSource.ClinicianAuthored;
    public string? MatchedFunctionalLimitationId { get; set; }
}

public sealed class WorkspacePlanV2
{
    public List<int> TreatmentFrequencyDaysPerWeek { get; set; } = new();
    public List<int> TreatmentDurationWeeks { get; set; } = new();
    public HashSet<string> TreatmentFocuses { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<GeneralInterventionEntryV2> GeneralInterventions { get; set; } = new();
    public List<PlannedCptCodeV2> SelectedCptCodes { get; set; } = new();
    public string? PlanOfCareNarrative { get; set; }
    public ComputedPlanOfCareV2 ComputedPlanOfCare { get; set; } = new();
    public string? HomeExerciseProgramNotes { get; set; }
    public string? DischargePlanningNotes { get; set; }
    public string? FollowUpInstructions { get; set; }
    public string? ClinicalSummary { get; set; }
    public string DischargeDocumentationMode { get; set; } = "Standard billable discharge";
    public bool IsNonBillableDischarge { get; set; }
    public string? FullDischargeSummary { get; set; }
    public string? PostDischargeInstructions { get; set; }
    public string? PrimaryDischargeReason { get; set; }
    public string? OtherDischargeReasonExplanation { get; set; }
    public string? DischargeRecommendations { get; set; }
    public List<string> CompletedDischargeChecklistItems { get; set; } = new();
}

public sealed class PlannedCptCodeV2
{
    public string Code { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int Units { get; set; } = 1;
    public int? Minutes { get; set; }
    public List<string> Modifiers { get; set; } = new();
    public List<string> ModifierOptions { get; set; } = new();
    public List<string> SuggestedModifiers { get; set; } = new();
    public string? ModifierSource { get; set; }
}

public sealed class GeneralInterventionEntryV2
{
    public InterventionKind Kind { get; set; }
    public string? SourceItemId { get; set; }
    public string? SourceCatalogVersion { get; set; }
    public InterventionRegion? InterventionRegion { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Category { get; set; }
    public bool IsSourceBacked { get; set; }
    public string? Notes { get; set; }
    public string? CptCode { get; set; }
    public string? CptDescription { get; set; }
    public int? TimeMinutes { get; set; }
    public string? AssistanceLevel { get; set; }
    public string? Cueing { get; set; }
    public string? Response { get; set; }
    public bool IncludeInHomeExerciseProgram { get; set; }
}

public sealed class ComputedPlanOfCareV2
{
    public string FrequencyDisplay { get; set; } = string.Empty;
    public string DurationDisplay { get; set; } = string.Empty;
    public DateTime? StartDate { get; set; }
    public DateTime? EndDate { get; set; }
    public List<DateTime> ProgressNoteDueDates { get; set; } = new();
    public DateTime? ScheduledVisitAlignedProgressNoteDate { get; set; }
}

public sealed class WorkspaceProgressNoteQuestionnaireV2
{
    public decimal? PercentImproved { get; set; }
    public ProgressActivityTrackingV1? Activities { get; set; }
    public string OverallCondition { get; set; } = string.Empty;
    public string GoalProgress { get; set; } = string.Empty;
    public int CurrentPainLevel { get; set; }
    public int BestPainLevel { get; set; }
    public int WorstPainLevel { get; set; }
    public string PainChange { get; set; } = string.Empty;
    public string PainFrequency { get; set; } = string.Empty;
    public string DailyActivityEase { get; set; } = string.Empty;
    public HashSet<string> ImprovedActivities { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SameActivities { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> WorseActivities { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> NewDifficultyActivities { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ImpactedAreas { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string ReturnedToActivities { get; set; } = string.Empty;
    public string HepAdherence { get; set; } = string.Empty;
    public string HepResponse { get; set; } = string.Empty;
    public bool? HasSetbacksOrNewSymptoms { get; set; }
    public string? SetbackDetails { get; set; }
    public bool? HasMedicalChanges { get; set; }
    public string? AdditionalInformation { get; set; }
}

public sealed class NoteWorkspaceV2SaveRequest : IJsonOnDeserialized
{
    public Guid? NoteId { get; set; }
    public DateTime? ExpectedLastModifiedUtc { get; set; }
    public Guid PatientId { get; set; }
    public Guid? AppointmentId { get; set; }
    public DateTime DateOfService { get; set; }
    public NoteType NoteType { get; set; }
    public bool IsReEvaluation { get; set; }
    public NoteWorkspaceV2Payload Payload { get; set; } = new();
    public OverrideSubmission? Override { get; set; }

    void IJsonOnDeserialized.OnDeserialized()
    {
        // On a save, only an explicitly supplied empty array may clear versioned rows.
        if (Payload?.Objective is { MeasurementSchemaVersion: not null, ReceivedMetricsList: false })
            throw new JsonException("A versioned objective section requires a measurements list.");
    }
}

public sealed class NoteWorkspaceV2LoadResponse
{
    public Guid NoteId { get; set; }
    public DateTime LastModifiedUtc { get; set; }
    public Guid PatientId { get; set; }
    public DateTime DateOfService { get; set; }
    public NoteType NoteType { get; set; }
    public bool IsReEvaluation { get; set; }
    public bool HasEncounterIntake { get; set; }
    public NoteStatus NoteStatus { get; set; }
    public bool IsSigned { get; set; }
    public PTDoc.Application.NoteTemplates.NoteTemplateVersionDto? TemplateVersion { get; set; }
    public NoteWorkspaceV2Payload Payload { get; set; } = new();
}

public sealed class NoteWorkspaceV2EvaluationSeedResponse
{
    public Guid PatientId { get; set; }
    public Guid SourceIntakeId { get; set; }
    public bool FromLockedSubmittedIntake { get; set; }
    public NoteWorkspaceV2Payload Payload { get; set; } = new();
}

// Comparison data is a read model only. Never merge it into the new workspace or intake.
public sealed record ReEvaluationComparison(SignedVisitSummary? Baseline, SignedVisitSummary? PriorStatus);

public sealed record SignedVisitSummary(
    Guid NoteId,
    NoteType NoteType,
    DateTime DateOfService,
    string? Assessment,
    string? TreatmentResponse,
    string? PlanOfCare,
    IReadOnlyList<string> Diagnoses,
    IReadOnlyList<string> Goals,
    IReadOnlyList<string> Measurements);

public sealed class NoteWorkspaceV2CarryForwardResponse
{
    public Guid PatientId { get; set; }
    public Guid SourceNoteId { get; set; }
    public NoteType SourceNoteType { get; set; }
    public DateTime SourceNoteDateOfService { get; set; }
    public NoteType TargetNoteType { get; set; }
    public NoteWorkspaceV2Payload Payload { get; set; } = new();
}

public sealed class NoteWorkspaceV2SaveResponse : ValidatedOperationResponse
{
    public NoteWorkspaceV2LoadResponse? Workspace { get; set; }
}

public sealed class BodyRegionCatalog
{
    public BodyPart BodyPart { get; set; }
    public CatalogAvailability FunctionalLimitations { get; set; } = CatalogAvailability.Available("Validated source document");
    public CatalogAvailability GoalTemplates { get; set; } = CatalogAvailability.Available("Validated source document");
    public CatalogAvailability AssistiveDevices { get; set; } = CatalogAvailability.Missing("Awaiting source document");
    public CatalogAvailability Comorbidities { get; set; } = CatalogAvailability.Missing("Awaiting source document");
    public CatalogAvailability SpecialTests { get; set; } = CatalogAvailability.Missing("Awaiting source document");
    public CatalogAvailability OutcomeMeasures { get; set; } = CatalogAvailability.Missing("Awaiting source mapping document");
    public CatalogAvailability NormalRangeOfMotion { get; set; } = CatalogAvailability.Missing("Awaiting source document");
    public CatalogAvailability TenderMuscles { get; set; } = CatalogAvailability.Missing("Awaiting source document");
    public CatalogAvailability Exercises { get; set; } = CatalogAvailability.Missing("Awaiting source document");
    public CatalogAvailability TreatmentFocuses { get; set; } = CatalogAvailability.Missing("Awaiting source document");
    public CatalogAvailability TreatmentInterventions { get; set; } = CatalogAvailability.Missing("Awaiting source document");
    public CatalogAvailability JointMobilityAndMmt { get; set; } = CatalogAvailability.Missing("Awaiting source document");
    public List<CatalogCategory> FunctionalLimitationCategories { get; set; } = new();
    public List<CatalogCategory> GoalTemplateCategories { get; set; } = new();
    public List<string> AssistiveDeviceOptions { get; set; } = new();
    public List<string> ComorbidityOptions { get; set; } = new();
    public List<string> SpecialTestsOptions { get; set; } = new();
    public List<string> OutcomeMeasureOptions { get; set; } = new();
    public List<string> NormalRangeOfMotionOptions { get; set; } = new();
    public List<string> TenderMuscleOptions { get; set; } = new();
    public List<string> ExerciseOptions { get; set; } = new();
    public List<string> TreatmentFocusOptions { get; set; } = new();
    public List<string> TreatmentInterventionOptions { get; set; } = new();
    public List<string> MmtGradeOptions { get; set; } = new();
    public List<string> JointMobilityGradeOptions { get; set; } = new();
}

public sealed class InterventionLibraryCatalog
{
    public string Version { get; set; } = string.Empty;
    public ReferenceDataProvenance? Provenance { get; set; }
    public List<InterventionLibraryItem> Items { get; set; } = new();
}

public sealed class InterventionLibraryItem
{
    public string Id { get; set; } = string.Empty;
    public InterventionKind Kind { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public InterventionRegion Region { get; set; }
    public List<string> SearchAliases { get; set; } = new();
    public ExercisePrescriptionV2? DefaultPrescription { get; set; }
    public bool IsSelectable { get; set; } = true;
}

public sealed class CatalogCategory
{
    public string Name { get; set; } = string.Empty;
    public List<string> Items { get; set; } = new();
}

public sealed class CatalogAvailability
{
    public bool IsAvailable { get; init; }
    public string Notes { get; init; } = string.Empty;
    public ReferenceDataProvenance? Provenance { get; init; }

    public static CatalogAvailability Available(string notes, ReferenceDataProvenance? provenance = null) => new() { IsAvailable = true, Notes = notes, Provenance = provenance };
    public static CatalogAvailability Missing(string notes, ReferenceDataProvenance? provenance = null) => new() { IsAvailable = false, Notes = notes, Provenance = provenance };
}

public sealed class CodeLookupEntry
{
    public string Code { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public ReferenceDataProvenance? Provenance { get; set; }
    public bool IsCompleteLibrary { get; set; }
    public List<string> ModifierOptions { get; set; } = new();
    public List<string> SuggestedModifiers { get; set; } = new();
    public string? ModifierSource { get; set; }
}

public sealed class SuggestedGoalTransition
{
    public Guid? ExistingGoalId { get; set; }
    public string? ExistingGoalDescription { get; set; }
    public bool ShouldMarkGoalMet { get; set; }
    public string? CompletionReason { get; set; }
    public WorkspaceGoalSuggestionV2? SuccessorGoal { get; set; }
}

public sealed class AssessmentCompositionResult
{
    public string Narrative { get; set; } = string.Empty;
    public string SkilledPtJustification { get; set; } = string.Empty;
    public List<string> ContributingDeficits { get; set; } = new();
}

public sealed class PlanOfCareComputationRequest
{
    public DateTime NoteDate { get; set; }
    public IReadOnlyCollection<int> FrequencyDaysPerWeek { get; init; } = Array.Empty<int>();
    public IReadOnlyCollection<int> DurationWeeks { get; init; } = Array.Empty<int>();
    public IReadOnlyCollection<DateTime> ScheduledVisits { get; init; } = Array.Empty<DateTime>();
}
