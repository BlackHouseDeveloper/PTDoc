using System;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Core.Models;

namespace PTDoc.Application.Pdf;

/// <summary>
/// Request to export a clinical note as PDF.
/// </summary>
public class PdfExportRequest
{
    public Guid NoteId { get; set; }
    public bool IncludeMedicareCompliance { get; set; } = true;
    public bool IncludeSignatureBlock { get; set; } = true;
}

/// <summary>
/// Result of PDF export operation.
/// </summary>
public class PdfExportResult
{
    public byte[] PdfBytes { get; set; } = Array.Empty<byte>();
    public string FileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = "application/pdf";
    public int FileSizeBytes { get; set; }
}

/// <summary>
/// Data transfer object containing all data needed for PDF export.
/// Prevents Infrastructure layer (PDF renderer) from accessing DbContext directly.
/// </summary>
public class NoteExportDto
{
    public IReadOnlyList<ObjectiveMetricInputV2> StoredLegacyGrades { get; set; } = [];
    public IReadOnlyList<ObjectiveMetricInputV2> StoredRomMetrics { get; set; } = [];
    public Guid NoteId { get; set; }
    public bool IsAddendum { get; set; }
    public Guid? ParentNoteId { get; set; }
    public NoteType NoteType { get; set; }
    public bool IsReEvaluation { get; set; }
    public NoteStatus NoteStatus { get; set; }
    public DateTime DateOfService { get; set; }
    public string NoteTypeDisplayName { get; set; } = string.Empty;
    public string ExportStatusLabel { get; set; } = string.Empty;
    public string ExportStatusWatermark { get; set; } = string.Empty;
    public string ContentJson { get; set; } = string.Empty;
    public string CptCodesJson { get; set; } = "[]";
    public int? TotalTreatmentMinutes { get; set; }

    // Clinic branding (NO migration-backed branding profile in beta)
    public string ClinicName { get; set; } = string.Empty;

    // Patient information (NO PHI in logs - only for PDF rendering)
    public string PatientFirstName { get; set; } = string.Empty;
    public string PatientLastName { get; set; } = string.Empty;
    public DateTime? PatientDateOfBirth { get; set; }
    public string PatientMedicalRecordNumber { get; set; } = string.Empty;
    public string PatientDiagnosisCodesJson { get; set; } = "[]";
    public string? ReferringPhysician { get; set; }
    public string? ReferringPhysicianNpi { get; set; }

    // Signature information
    public string? SignatureHash { get; set; }
    public DateTime? SignedUtc { get; set; }
    public Guid? SignedByUserId { get; set; }
    public string? TherapistNpi { get; set; }
    public string? PhysicianSignatureHash { get; set; }
    public DateTime? PhysicianSignedUtc { get; set; }
    public string ClinicianDisplayName { get; set; } = string.Empty;
    public string ClinicianCredentials { get; set; } = string.Empty;

    // Export options
    public bool IncludeMedicareCompliance { get; set; }
    public bool IncludeSignatureBlock { get; set; }
}
