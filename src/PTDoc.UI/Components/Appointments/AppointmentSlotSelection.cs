namespace PTDoc.UI.Components.Appointments;

/// <summary>A clinician and wall-clock slot in the clinic's configured time zone.</summary>
public sealed record AppointmentSlotSelection(Guid ClinicianId, DateTime Date, TimeSpan Time)
{
    public static string? GetElementId(Guid? clinicianId, DateTime date, TimeSpan time) =>
        clinicianId.HasValue ? $"appointment-slot-{clinicianId:N}-{date.Date.Ticks}-{time.Ticks}" : null;
}
