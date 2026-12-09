namespace PTDoc.UI.Components.Appointments;

public sealed class AppointmentDetailViewModel
{
    public Guid AppointmentId { get; init; }
    public Guid? VisitNoteId { get; init; }
    public Guid PatientRecordId { get; init; }
    public string PatientName { get; init; } = string.Empty;
    public string PatientId { get; init; } = string.Empty;
    public string ClinicianId { get; init; } = string.Empty;
    public string ClinicianName { get; init; } = string.Empty;
    public DateTime AppointmentDate { get; init; } = DateTime.Today;
    public TimeOnly StartTime { get; init; } = new(9, 0);
    public int DurationMinutes { get; init; } = 45;
    public string AppointmentType { get; init; } = string.Empty;
    public Guid? VisitTypeId { get; init; }
    public string AppointmentStatus { get; init; } = string.Empty;
    public string VisitWorkflowStatus { get; init; } = string.Empty;
    public string? IntakeStatus { get; init; }
    public decimal? CopayAmount { get; init; }
    public bool CanRecordCopay { get; init; }
    public string CopayStatusLabel { get; init; } = "Copay not configured";
    public string CopayActionUnavailableReason { get; init; } = "Copay collection is not configured for this appointment.";
    public DateTime? ProgressNoteDueDate { get; init; }
    public int? VisitNumber { get; init; }
    public string Notes { get; init; } = string.Empty;
    public DateTime LastModifiedUtc { get; init; }

    public TimeOnly? ClinicEndTime { get; init; }
    public TimeOnly EndTime => ClinicEndTime ?? StartTime.AddMinutes(DurationMinutes);

    public bool IsEvaluationAppointment =>
        AppointmentType.Contains("Evaluation", StringComparison.OrdinalIgnoreCase);
}
