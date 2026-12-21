using PTDoc.Core.Models;

using PTDoc.Application.Notes.Workspace;

namespace PTDoc.UI.Components.Notes.Models;

/// <summary>
/// View model for the Objective SOAP section.
/// Body-part-dependent sub-sections (ROM, MMT, etc.) are stubs pending
/// integration with the Chief Complaint body-part selector.
/// </summary>
public class ObjectiveVm
{
    // Set from the subjective section when a chief-complaint body part is selected.
    public string? SelectedBodyPart { get; set; }

    public List<ObjectiveMetricRowEntry> Metrics { get; set; } = new();

    // Gait Analysis
    public bool IsGaitUnremarkable { get; set; }
    public string? PrimaryGaitPattern { get; set; }
    public HashSet<string> GaitDeviations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? AdditionalGaitObservations { get; set; }

    // Outcome measures (added via OutcomeMeasurePanel)
    public List<string> RecommendedOutcomeMeasures { get; set; } = new();
    public List<OutcomeMeasureEntry> OutcomeMeasures { get; set; } = new();
    public List<SpecialTestEntry> SpecialTests { get; set; } = new();
    public bool IsPalpationUnremarkable { get; set; }
    public HashSet<string> TenderMuscles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? PalpationComments { get; set; }
    public bool IsPostureUnremarkable { get; set; }
    public HashSet<string> PostureFindings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? OtherPostureFinding { get; set; }

    // Free-text notes (body-part-dependent sections collapsed until body part selected)
    public string? ClinicalObservationNotes { get; set; }

    public List<ExerciseRowEntry> ExerciseRows { get; set; } = new();
}

public abstract class ObjectiveEditorRow
{
    // Editor-only identity survives cloned render models, including ambiguous duplicate legacy observations.
    // The workspace mapper deliberately does not persist this as a clinical observation dimension.
    public Guid EditorRowId { get; set; } = Guid.NewGuid();
}

public sealed class ObjectiveMetricRowEntry : ObjectiveEditorRow
{
    public bool IsLegacyMmt { get; set; }
    internal bool IsHistorical => MetricType == MetricType.Other && !IsAuthoredOther ||
        MetricType == MetricType.MMT && (IsLegacyMmt || string.IsNullOrWhiteSpace(MovementId));
    public bool IsAuthoredOther { get; set; }
    public string? MovementId { get; set; }
    public RomMotionMode? MotionMode { get; set; }
    public string? ReferenceDocumentPath { get; set; }
    public string? ReferenceVersion { get; set; }
    public string? Side { get; set; }
    public string? Unit { get; set; }

    public string Name { get; set; } = string.Empty;
    public string? BodyPart { get; set; }
    public MetricType MetricType { get; set; } = MetricType.Other;
    public string Value { get; set; } = string.Empty;
    public string? PreviousValue { get; set; }
    public string? NormValue { get; set; }
    public bool IsWithinNormalLimits { get; set; }

    internal ObjectiveMetricInputV2 Dimensions() => new()
    {
        BodyPart = Enum.TryParse<BodyPart>(BodyPart, out var region) ? region : PTDoc.Core.Models.BodyPart.Other,
        MetricType = MetricType,
        IsLegacyMmt = IsLegacyMmt,
        MovementId = MovementId,
        Name = Name,
        Side = Side,
        Unit = Unit,
        MotionMode = MotionMode
    };

    internal static ObjectiveMetricRowEntry FromGrade(ObjectiveMetricInputV2 grade) => new()
    {
        BodyPart = grade.BodyPart.ToString(),
        MetricType = grade.MetricType,
        MovementId = grade.MovementId,
        Name = grade.Name,
        Side = grade.Side,
        Unit = grade.Unit,
        ReferenceDocumentPath = grade.ReferenceDocumentPath,
        ReferenceVersion = grade.ReferenceVersion
    };

    internal static void SeedMmt(List<ObjectiveMetricRowEntry> rows, IEnumerable<ObjectiveMetricInputV2> rom)
    {
        var seeds = GradedObservations.SeedMmt(rom, rows.Select(row => row.Dimensions()));
        rows.AddRange(seeds.Select(FromGrade));
    }

    public string GetMeasurementResult()
    {
        var value = Value?.Trim() ?? string.Empty;
        if (!IsWithinNormalLimits) return value;
        return value.Length == 0 ? "Within normal limits" : $"{value} (Within normal limits)";
    }

    public string GetMeasurementLabel()
    {
        if (GradedObservations.IsGraded(MetricType) && !string.IsNullOrWhiteSpace(MovementId))
        {
            var assessment = string.IsNullOrWhiteSpace(Name) ? MovementId : Name;
            return $"{BodyPart} {assessment} ({Side ?? "Unsided"})";
        }
        if (MetricType != MetricType.ROM) return Name?.Trim() ?? string.Empty;
        var movement = string.IsNullOrWhiteSpace(Name) ? MovementId : Name.Trim();
        if (string.IsNullOrWhiteSpace(movement) && string.IsNullOrWhiteSpace(Value) && string.IsNullOrWhiteSpace(PreviousValue) &&
            string.IsNullOrWhiteSpace(NormValue) && !IsWithinNormalLimits) return string.Empty;
        var region = BodyPart == "PelvicFloor" ? "Pelvic Floor" : BodyPart;
        var parts = new[] { region, movement ?? "ROM", Side, MotionMode?.ToString() };
        var label = string.Join(" ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
        return string.IsNullOrWhiteSpace(Unit) ? label : $"{label} ({Unit.Trim()})";
    }
}

public sealed class SpecialTestEntry : ObjectiveEditorRow
{
    public string Name { get; set; } = string.Empty;
    public string? Side { get; set; }
    public string Result { get; set; } = string.Empty;
    public string? Notes { get; set; }
}

public sealed class ExerciseRowEntry : ObjectiveEditorRow
{
    public string? SourceItemId { get; set; }
    public string? SourceCatalogVersion { get; set; }
    public string? Category { get; set; }
    public InterventionRegion? InterventionRegion { get; set; }
    public ExercisePrescriptionEntry? Prescription { get; set; }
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

public sealed class ExercisePrescriptionEntry
{
    public int? Sets { get; set; }
    public int? Repetitions { get; set; }
    public string? Frequency { get; set; }
}

public class OutcomeMeasureEntry
{
    public string Name { get; set; } = string.Empty;
    public string? Score { get; set; }
    public DateTime? Date { get; set; }
}
