using System.ComponentModel.DataAnnotations;
using PTDoc.Application.Compliance;
using PTDoc.Core.Models;

namespace PTDoc.Application.DTOs;

// ─── Note Request DTOs ────────────────────────────────────────────────────────

/// <summary>Request DTO for creating a clinical note.</summary>
public sealed class CreateNoteRequest
{
    [Required]
    public Guid PatientId { get; set; }

    public Guid? AppointmentId { get; set; }

    [Required]
    public NoteType NoteType { get; set; }
    /// <summary>True when this Evaluation note represents a re-evaluation.</summary>
    public bool IsReEvaluation { get; set; }

    /// <summary>SOAP note content as a JSON string.</summary>
    public string ContentJson { get; set; } = "{}";

    [Required]
    public DateTime DateOfService { get; set; }

    /// <summary>CPT codes as a JSON array string.</summary>
    public string CptCodesJson { get; set; } = "[]";

    /// <summary>Therapist NPI for billing/documentation.</summary>
    [MaxLength(10)]
    public string? TherapistNpi { get; set; }

    /// <summary>
    /// Total treatment time in minutes. When provided together with timed CPT codes, the
    /// 8-minute rule is validated and any advisory warning is included in the response.
    /// Omitting this field skips 8-minute rule validation.
    /// Sprint S: Used by the compliance rules engine to enforce Medicare billing requirements.
    /// </summary>
    public int? TotalMinutes { get; set; }

    public OverrideSubmission? Override { get; set; }
}

/// <summary>Request DTO for updating a draft clinical note.</summary>
public sealed class UpdateNoteRequest
{
    /// <summary>Updated SOAP note content as a JSON string.</summary>
    public string? ContentJson { get; set; }

    public DateTime? DateOfService { get; set; }

    /// <summary>CPT codes as a JSON array string.</summary>
    public string? CptCodesJson { get; set; }

    /// <summary>
    /// Total treatment time in minutes. When provided together with timed CPT codes, the
    /// 8-minute rule is validated and any advisory warning is included in the response.
    /// Omitting this field skips 8-minute rule validation.
    /// Sprint S: Used by the compliance rules engine to enforce Medicare billing requirements.
    /// </summary>
    public int? TotalMinutes { get; set; }

    public OverrideSubmission? Override { get; set; }
}

// ─── Objective Metric DTOs ────────────────────────────────────────────────────

/// <summary>Request DTO for creating an objective metric.</summary>
public sealed class CreateObjectiveMetricRequest
{
    [Required]
    public BodyPart BodyPart { get; set; }

    [Required]
    public MetricType MetricType { get; set; }

    [Required]
    [MaxLength(200)]
    public string Value { get; set; } = string.Empty;

    [MaxLength(160)]
    public string? MovementId { get; set; }

    /// <summary>Laterality: Left, Right, or Bilateral.</summary>
    [MaxLength(20)]
    public string? Side { get; set; }

    /// <summary>Unit of measurement (e.g. degrees, grade, sec).</summary>
    [MaxLength(50)]
    public string? Unit { get; set; }

    public bool IsWNL { get; set; }
}

/// <summary>Response DTO for an objective metric.</summary>
public sealed class ObjectiveMetricResponse
{
    public static ObjectiveMetricResponse FromMetric(ObjectiveMetric metric) => new()
    {
        Id = metric.Id,
        NoteId = metric.NoteId,
        BodyPart = metric.BodyPart,
        MetricType = metric.MetricType,
        Value = metric.Value,
        Name = metric.Name,
        NormValue = metric.NormValue,
        PreviousValue = metric.PreviousValue,
        MovementId = metric.MovementId,
        MotionMode = metric.MotionMode,
        ReferenceDocumentPath = metric.ReferenceDocumentPath,
        ReferenceVersion = metric.ReferenceVersion,
        Side = metric.Side,
        Unit = metric.Unit,
        IsWNL = metric.IsWNL,
        LastModifiedUtc = metric.LastModifiedUtc
    };

    public string? MovementId { get; set; }
    public RomMotionMode? MotionMode { get; set; }
    public string? ReferenceDocumentPath { get; set; }
    public string? ReferenceVersion { get; set; }
    public string? Name { get; set; }
    public string? NormValue { get; set; }
    public string? PreviousValue { get; set; }

    public Guid Id { get; set; }
    public Guid NoteId { get; set; }
    public BodyPart BodyPart { get; set; }
    public MetricType MetricType { get; set; }
    public string Value { get; set; } = string.Empty;
    public string? Side { get; set; }
    public string? Unit { get; set; }
    public bool IsWNL { get; set; }
    public DateTime LastModifiedUtc { get; set; }
}

// ─── Note Response DTOs ───────────────────────────────────────────────────────

/// <summary>Response DTO for a clinical note.</summary>
public sealed class NoteResponse
{
    public Guid Id { get; set; }
    public Guid PatientId { get; set; }
    public Guid? AppointmentId { get; set; }
    public Guid? ParentNoteId { get; set; }
    public bool IsAddendum { get; set; }
    public NoteType NoteType { get; set; }
    public Guid? TemplateVersionId { get; set; }
    public bool IsReEvaluation { get; set; }
    public NoteStatus NoteStatus { get; set; }
    public string ContentJson { get; set; } = "{}";
    public DateTime DateOfService { get; set; }
    public DateTime CreatedUtc { get; set; }
    public string? SignatureHash { get; set; }
    public DateTime? SignedUtc { get; set; }
    public Guid? SignedByUserId { get; set; }
    public string CptCodesJson { get; set; } = "[]";
    public string? TherapistNpi { get; set; }
    public int? TotalTreatmentMinutes { get; set; }
    public Guid? ClinicId { get; set; }
    public DateTime LastModifiedUtc { get; set; }
    public IReadOnlyCollection<ObjectiveMetricResponse> ObjectiveMetrics { get; set; } = Array.Empty<ObjectiveMetricResponse>();
}

/// <summary>
/// Advisory compliance warning surfaced alongside a note operation.
/// Returned when a compliance rule fires at Warning severity (e.g., 8-minute rule).
/// A non-null ComplianceWarning does NOT block the operation — it is informational.
/// </summary>
public sealed class ComplianceWarning
{
    public string RuleId { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public Dictionary<string, object> Data { get; set; } = new();
}

/// <summary>
/// Unified response envelope for create and update note operations.
/// Includes both validation state and the saved note payload when persistence succeeds.
/// ComplianceWarning is non-null only when an advisory rule fired (e.g., 8-minute rule).
/// </summary>
public sealed class NoteOperationResponse : ValidatedOperationResponse
{
    public NoteResponse? Note { get; set; }
    public ComplianceWarning? ComplianceWarning { get; set; }
}

public sealed class NoteDetailResponse
{
    public NoteResponse? Note { get; set; }
    public IReadOnlyCollection<NoteAddendumResponse> Addendums { get; set; } = Array.Empty<NoteAddendumResponse>();
}

public sealed class NoteAddendumResponse
{
    public Guid Id { get; set; }
    public Guid? ParentNoteId { get; set; }
    public bool IsLegacy { get; set; }
    public bool IsSigned { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime LastModifiedUtc { get; set; }
    public string Content { get; set; } = string.Empty;
    public string ContentFormat { get; set; } = "json";
    public string? SignatureHash { get; set; }
    public DateTime? SignedUtc { get; set; }
    public Guid? SignedByUserId { get; set; }
    public NoteType? NoteType { get; set; }
}

/// <summary>
/// Lightweight list-item projection returned by GET /api/v1/notes.
/// Omits ContentJson and full ObjectiveMetrics to keep list responses small.
/// </summary>
public sealed class NoteListItemApiResponse
{
    public Guid Id { get; set; }
    public Guid PatientId { get; set; }
    public string PatientName { get; set; } = string.Empty;
    public string NoteType { get; set; } = string.Empty;
    public bool IsSigned { get; set; }
    public NoteStatus? NoteStatus { get; set; }
    public DateTime DateOfService { get; set; }
    public DateTime LastModifiedUtc { get; set; }
    public string CptCodesJson { get; set; } = "[]";
}

public sealed class BatchNoteReadRequest
{
    public IReadOnlyList<Guid> NoteIds { get; set; } = Array.Empty<Guid>();
}

public sealed class ExportPreviewTargetRequest
{
    public IReadOnlyList<Guid> PatientIds { get; set; } = Array.Empty<Guid>();
    public DateTime? DateRangeStart { get; set; }
    public DateTime? DateRangeEnd { get; set; }
    public IReadOnlyList<string> NoteTypeFilters { get; set; } = Array.Empty<string>();
}

public sealed class ExportPreviewTargetResponse
{
    public Guid? NoteId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public NoteStatus? NoteStatus { get; set; }
    public string? SelectionNotice { get; set; }
    public string? UnavailableReason { get; set; }
    public bool CanDownloadPdf { get; set; }
}

/// <summary>
/// Request DTO for accepting AI-generated content into a specific section of a draft note.
///
/// This is the explicit clinician acceptance gate required by Sprint UC-Gamma:
/// AI output is NEVER persisted automatically — a clinician must call this endpoint
/// to write generated text into the note record.
/// </summary>
public sealed class AiSuggestionAcceptanceRequest
{
    /// <summary>
    /// The SOAP section to update (e.g., "assessment", "plan", "subjective", "objective").
    /// Case-insensitive; stored as lower-case in ContentJson.
    /// </summary>
    [Required]
    public string Section { get; set; } = string.Empty;

    /// <summary>
    /// The AI-generated text the clinician has reviewed and chosen to accept.
    /// </summary>
    [Required]
    public string GeneratedText { get; set; } = string.Empty;

    /// <summary>
    /// The type of generation (e.g., "Assessment", "Plan", "Goals").
    /// Used for audit logging only — not persisted in the note.
    /// </summary>
    [Required]
    public string GenerationType { get; set; } = string.Empty;
}
