using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using PTDoc.Application.Observability;
using PTDoc.Application.Communication;
using PTDoc.Application.Identity;
using PTDoc.Application.Intake;
using PTDoc.Application.Settings;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Data;
using DeliveryChannel = PTDoc.Core.Communication.DeliveryChannel;

namespace PTDoc.Infrastructure.Settings;

public sealed class AppointmentCommunicationProcessor(
    ApplicationDbContext context,
    ICommunicationService communicationService,
    IIntakeCommunicationWorkflow intakeWorkflow,
    TimeProvider timeProvider,
    ILogger<AppointmentCommunicationProcessor> logger,
    IOperationMonitor? monitor = null) : IAppointmentCommunicationProcessor
{
    private const int BatchSize = 100;
    private const int CandidateBatchSize = 500;
    private const int MaximumAutoCheckInLeadHours = 168;

    public async Task ProcessDueAsync(CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        await RecoverInterruptedAsync(now, cancellationToken);
        await CancelObsoleteAsync(now, cancellationToken);
        await QueueEligibleAsync(now, cancellationToken);

        var dueIds = await context.AppointmentReminderDispatches
            .AsNoTracking()
            .Where(item =>
                (item.Status == ReminderDispatchStatus.Pending || item.Status == ReminderDispatchStatus.RetryScheduled)
                && item.NextAttemptAtUtc <= now)
            .OrderBy(item => item.NextAttemptAtUtc)
            .Select(item => item.Id)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);

        foreach (var dispatchId in dueIds)
        {
            var dispatch = await TryClaimDispatchAsync(dispatchId, now, cancellationToken);
            if (dispatch is null)
            {
                continue;
            }

            await ProcessDispatchAsync(dispatch, cancellationToken);
        }
    }

    private async Task QueueEligibleAsync(DateTime now, CancellationToken cancellationToken)
    {
        var horizon = now.AddHours(MaximumAutoCheckInLeadHours);
        var offset = 0;
        while (true)
        {
            var appointments = await context.Appointments
                .AsNoTracking()
                .Include(item => item.Patient)
                .Include(item => item.VisitType)
                .Where(item => item.ClinicId.HasValue
                    && item.StartTimeUtc > now
                    && item.StartTimeUtc <= horizon
                    && item.Status != AppointmentStatus.Cancelled
                    && item.Status != AppointmentStatus.Completed
                    && item.Status != AppointmentStatus.NoShow
                    && item.Status != AppointmentStatus.CheckedIn
                    && item.Status != AppointmentStatus.InProgress)
                .OrderBy(item => item.StartTimeUtc)
                .ThenBy(item => item.Id)
                .Skip(offset)
                .Take(CandidateBatchSize)
                .ToListAsync(cancellationToken);

            if (appointments.Count == 0)
            {
                return;
            }

            await QueueEligibleBatchAsync(appointments, now, cancellationToken);
            offset += appointments.Count;
            if (appointments.Count < CandidateBatchSize)
            {
                return;
            }
        }
    }

    private async Task QueueEligibleBatchAsync(
        IReadOnlyCollection<Appointment> appointments,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var clinicIds = appointments.Select(item => item.ClinicId!.Value).Distinct().ToArray();
        var patientIds = appointments.Select(item => item.PatientId).Distinct().ToArray();
        var appointmentIds = appointments.Select(item => item.Id).ToArray();
        var preferences = await context.SchedulingPreferences
            .AsNoTracking()
            .Where(item => clinicIds.Contains(item.ClinicId))
            .ToDictionaryAsync(item => item.ClinicId, cancellationToken);
        var autoPolicies = await context.AutoCheckInPolicies
            .AsNoTracking()
            .Where(item => clinicIds.Contains(item.ClinicId) && item.IsEnabled)
            .ToDictionaryAsync(item => item.ClinicId, cancellationToken);
        var intakeSummaries = await context.IntakeForms
            .AsNoTracking()
            .Where(item => item.ClinicId.HasValue
                && clinicIds.Contains(item.ClinicId.Value)
                && patientIds.Contains(item.PatientId))
            .Select(item => new { item.Id, ClinicId = item.ClinicId!.Value, item.PatientId, item.Consents, item.LastModifiedUtc, item.SubmittedAt })
            .ToListAsync(cancellationToken);
        var latestIntakes = intakeSummaries
            .GroupBy(item => (item.ClinicId, item.PatientId))
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderByDescending(item => item.LastModifiedUtc)
                    .ThenByDescending(item => item.Id)
                    .First());
        var intakeConsents = latestIntakes.ToDictionary(
            item => item.Key,
            item => item.Value.Consents);
        var patientsWithCompletedIntake = latestIntakes.Values
            .Where(item => item.SubmittedAt.HasValue)
            .Select(item => (item.ClinicId, item.PatientId))
            .ToHashSet();
        var existingIdempotencyKeys = new HashSet<string>(
            await context.AppointmentReminderDispatches
                .AsNoTracking()
                .Where(item => appointmentIds.Contains(item.AppointmentId))
                .Select(item => item.IdempotencyKey)
                .ToListAsync(cancellationToken),
            StringComparer.Ordinal);

        foreach (var appointment in appointments)
        {
            var clinicId = appointment.ClinicId!.Value;
            if (!HasClinicOwnedRelationships(appointment, clinicId)
                || appointment.Patient!.ConsentSigned != true)
            {
                continue;
            }

            var intakeKey = (clinicId, appointment.PatientId);
            var communicationConsent = ResolveCommunicationConsent(
                intakeConsents.GetValueOrDefault(intakeKey),
                appointment.Patient);
            if (preferences.TryGetValue(clinicId, out var preference)
                && preference.SendAppointmentReminders
                && IsDue(appointment.StartTimeUtc, preference.ReminderLeadHours, now))
            {
                QueueChannels(appointment, ReminderDispatchPurpose.AppointmentReminder,
                    preference.ReminderLeadHours,
                    enableEmail: communicationConsent.EmailAllowed,
                    enableSms: communicationConsent.TextAllowed,
                    now,
                    existingIdempotencyKeys);
            }

            if (autoPolicies.TryGetValue(clinicId, out var autoPolicy)
                && appointment.VisitType?.RequiresIntake == true
                && IsDue(appointment.StartTimeUtc, autoPolicy.LeadHours, now)
                && IsEligibleVisitType(autoPolicy, appointment.VisitTypeId))
            {
                if (!patientsWithCompletedIntake.Contains(intakeKey))
                {
                    QueueChannels(appointment, ReminderDispatchPurpose.AutoCheckIn,
                        autoPolicy.LeadHours,
                        autoPolicy.EnableEmail && communicationConsent.EmailAllowed,
                        autoPolicy.EnableSms && communicationConsent.TextAllowed,
                        now,
                        existingIdempotencyKeys);
                }
            }
        }

        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException exception) when (IsUniqueConstraintViolation(exception))
        {
            logger.LogInformation("Duplicate appointment communication candidates were suppressed by idempotency keys.");
            context.ChangeTracker.Clear();
        }
    }

    private void QueueChannels(
        Appointment appointment,
        ReminderDispatchPurpose purpose,
        int leadHours,
        bool enableEmail,
        bool enableSms,
        DateTime now,
        ISet<string> existingIdempotencyKeys)
    {
        if (enableEmail && !string.IsNullOrWhiteSpace(appointment.Patient?.Email))
            Queue(appointment, purpose, leadHours, ReminderChannel.Email, now, existingIdempotencyKeys);
        if (enableSms && !string.IsNullOrWhiteSpace(appointment.Patient?.Phone))
            Queue(appointment, purpose, leadHours, ReminderChannel.Sms, now, existingIdempotencyKeys);
    }

    private void Queue(
        Appointment appointment,
        ReminderDispatchPurpose purpose,
        int leadHours,
        ReminderChannel channel,
        DateTime now,
        ISet<string> existingIdempotencyKeys)
    {
        var version = appointment.LastModifiedUtc == default ? appointment.StartTimeUtc : appointment.LastModifiedUtc;
        var key = $"{purpose}:{appointment.Id:N}:{version.Ticks}:{leadHours}:{channel}";
        if (!existingIdempotencyKeys.Add(key)) return;
        context.AppointmentReminderDispatches.Add(new AppointmentReminderDispatch
        {
            ClinicId = appointment.ClinicId!.Value,
            AppointmentId = appointment.Id,
            AppointmentVersionUtc = version,
            ReminderLeadHours = leadHours,
            Purpose = purpose,
            Channel = channel,
            IdempotencyKey = key,
            Status = ReminderDispatchStatus.Pending,
            EligibleAtUtc = appointment.StartTimeUtc.AddHours(-leadHours),
            NextAttemptAtUtc = now,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
    }

    private async Task ProcessDispatchAsync(AppointmentReminderDispatch dispatch, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var appointment = await context.Appointments
            .AsNoTracking()
            .Include(item => item.Patient)
            .Include(item => item.Clinic)
            .Include(item => item.VisitType)
            .SingleOrDefaultAsync(item => item.Id == dispatch.AppointmentId && item.ClinicId == dispatch.ClinicId, cancellationToken);
        if (appointment?.Patient is null
            || !HasClinicOwnedRelationships(appointment, dispatch.ClinicId)
            || appointment.Status is AppointmentStatus.Cancelled
                or AppointmentStatus.Completed
                or AppointmentStatus.NoShow
                or AppointmentStatus.CheckedIn
                or AppointmentStatus.InProgress
            || appointment.StartTimeUtc <= now)
        {
            Suppress(
                dispatch,
                appointment is not null && !HasClinicOwnedRelationships(appointment, dispatch.ClinicId)
                    ? "tenant_relationship_mismatch"
                    : "appointment_ineligible",
                now);
            await context.SaveChangesAsync(cancellationToken);
            return;
        }

        var currentAppointmentVersion = appointment.LastModifiedUtc == default
            ? appointment.StartTimeUtc
            : appointment.LastModifiedUtc;
        if (currentAppointmentVersion != dispatch.AppointmentVersionUtc)
        {
            Suppress(dispatch, "appointment_changed", now);
            await context.SaveChangesAsync(cancellationToken);
            return;
        }

        var latestConsentJson = await context.IntakeForms
            .AsNoTracking()
            .Where(item => item.ClinicId == dispatch.ClinicId
                && item.PatientId == appointment.PatientId)
            .OrderByDescending(item => item.LastModifiedUtc)
            .ThenByDescending(item => item.Id)
            .Select(item => item.Consents)
            .FirstOrDefaultAsync(cancellationToken);
        var communicationConsent = ResolveCommunicationConsent(latestConsentJson, appointment.Patient);
        var channelAllowed = dispatch.Channel == ReminderChannel.Email
            ? communicationConsent.EmailAllowed
            : communicationConsent.TextAllowed;
        if (appointment.Patient.ConsentSigned != true || !channelAllowed)
        {
            Suppress(dispatch, "communication_consent_unavailable", now);
            await context.SaveChangesAsync(cancellationToken);
            return;
        }

        var obsoletePolicyReason = await GetObsoletePolicyReasonAsync(
            dispatch,
            appointment,
            cancellationToken);
        if (obsoletePolicyReason is not null)
        {
            Suppress(dispatch, obsoletePolicyReason, now);
            await context.SaveChangesAsync(cancellationToken);
            return;
        }

        TimeZoneInfo? reminderTimeZone = null;
        if (dispatch.Purpose == ReminderDispatchPurpose.AppointmentReminder
            && !TryResolveTimeZone(appointment.Clinic?.TimeZoneId, out reminderTimeZone))
        {
            Suppress(dispatch, "invalid_clinic_time_zone", now);
            await context.SaveChangesAsync(cancellationToken);
            return;
        }

        try
        {
            var result = dispatch.Purpose == ReminderDispatchPurpose.AutoCheckIn
                ? await SendAutoCheckInAsync(dispatch, appointment, latestConsentJson, cancellationToken)
                : await SendReminderAsync(dispatch, appointment, reminderTimeZone!, cancellationToken);
            if (result.Success)
            {
                dispatch.Status = ReminderDispatchStatus.Sent;
                dispatch.CompletedAtUtc = now;
                dispatch.LastStatusCode = result.StatusCode;
            }
            else
            {
                ScheduleRetry(dispatch, result.StatusCode, now,
                    dispatch.Purpose == ReminderDispatchPurpose.AutoCheckIn ? await GetAutoMaxAttemptsAsync(dispatch.ClinicId, cancellationToken) : 5);
            }
        }
        catch (DeliveryAcceptedAuditException exception)
        {
            monitor?.Record(OperationArea.AppointmentCommunication, OperationSignal.AuditFailed);
            logger.LogError(
                "Appointment communication was accepted by the provider but audit persistence failed. Purpose={Purpose} Channel={Channel} ExceptionType={ExceptionType}",
                dispatch.Purpose, dispatch.Channel, exception.GetType().Name);
            dispatch.Status = ReminderDispatchStatus.Sent;
            dispatch.CompletedAtUtc = now;
            dispatch.LastStatusCode = exception.DeliveryResult.ErrorCode
                ?? exception.DeliveryResult.Status.ToString();
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                "Appointment communication failed. Purpose={Purpose} Channel={Channel} ExceptionType={ExceptionType}",
                dispatch.Purpose, dispatch.Channel, exception.GetType().Name);
            var maximumAttempts = dispatch.Purpose == ReminderDispatchPurpose.AutoCheckIn
                ? await GetAutoMaxAttemptsAsync(dispatch.ClinicId, cancellationToken)
                : 5;
            ScheduleRetry(dispatch, "delivery_exception", now, maximumAttempts);
        }

        dispatch.UpdatedAtUtc = now;
        await context.SaveChangesAsync(cancellationToken);
        if (dispatch.Status is ReminderDispatchStatus.DeadLetter or ReminderDispatchStatus.RetryScheduled)
        {
            monitor?.Record(OperationArea.AppointmentCommunication, dispatch.Status == ReminderDispatchStatus.DeadLetter
                ? OperationSignal.DeadLetter
                : OperationSignal.Retry);
        }
    }

    private async Task<DeliveryOutcome> SendReminderAsync(
        AppointmentReminderDispatch dispatch,
        Appointment appointment,
        TimeZoneInfo zone,
        CancellationToken cancellationToken)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(appointment.StartTimeUtc, DateTimeKind.Utc), zone);
        var zoneName = zone.IsDaylightSavingTime(local)
            ? zone.DaylightName
            : zone.StandardName;
        var request = new AppointmentReminderDeliveryRequest
        {
            AppointmentId = appointment.Id,
            PatientId = appointment.PatientId,
            ClinicId = dispatch.ClinicId,
            Recipient = dispatch.Channel == ReminderChannel.Email ? appointment.Patient!.Email! : appointment.Patient!.Phone!,
            AppointmentLocalTime = $"{local:ddd, MMM d 'at' h:mm tt} {zoneName}",
            CorrelationId = dispatch.Id.ToString("N")
        };
        var result = dispatch.Channel == ReminderChannel.Email
            ? await communicationService.SendAppointmentReminderEmailAsync(request, cancellationToken)
            : await communicationService.SendAppointmentReminderSmsAsync(request, cancellationToken);
        return new DeliveryOutcome(result.Succeeded, result.ErrorCode ?? result.Status.ToString());
    }

    private async Task<DeliveryOutcome> SendAutoCheckInAsync(
        AppointmentReminderDispatch dispatch,
        Appointment appointment,
        string? sourceConsentJson,
        CancellationToken cancellationToken)
    {
        var templateKey = await context.AutoCheckInPolicies
            .Where(item => item.ClinicId == dispatch.ClinicId)
            .Select(item => item.TemplateKey)
            .SingleOrDefaultAsync(cancellationToken)
            ?? AutoCheckInTemplateCatalog.Default;

        var intake = await context.IntakeForms
            .Where(item => item.ClinicId == dispatch.ClinicId
                && item.PatientId == appointment.PatientId
                && !item.IsLocked
                && !item.SubmittedAt.HasValue)
            .OrderByDescending(item => item.LastModifiedUtc)
            .FirstOrDefaultAsync(cancellationToken);
        if (intake is null)
        {
            intake = new IntakeForm
            {
                Id = CreateAutoCheckInIntakeId(appointment.Id),
                PatientId = appointment.PatientId,
                ClinicId = dispatch.ClinicId,
                TemplateVersion = "1.0",
                AccessToken = PlaceholderHash(),
                ResponseJson = "{}",
                PainMapData = "{}",
                Consents = string.IsNullOrWhiteSpace(sourceConsentJson) ? "{}" : sourceConsentJson,
                LastModifiedUtc = timeProvider.GetUtcNow().UtcDateTime,
                ModifiedByUserId = IIdentityContextAccessor.SystemUserId,
                SyncState = SyncState.Pending
            };
            context.IntakeForms.Add(intake);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException exception) when (IsUniqueConstraintViolation(exception))
            {
                // Email and SMS dispatches can be processed by separate workers. A
                // deterministic appointment-scoped key makes draft creation a
                // database-backed get-or-create operation across those workers.
                context.Entry(intake).State = EntityState.Detached;
                intake = await context.IntakeForms.SingleAsync(
                    item => item.Id == CreateAutoCheckInIntakeId(appointment.Id)
                        && item.PatientId == appointment.PatientId
                        && item.ClinicId == dispatch.ClinicId
                        && !item.IsLocked
                        && !item.SubmittedAt.HasValue,
                    cancellationToken);
            }
        }

        var result = await intakeWorkflow.SendInviteAsync(new IntakeSendInviteRequest
        {
            IntakeId = intake.Id,
            Channel = dispatch.Channel == ReminderChannel.Email
                ? IntakeDeliveryChannel.Email
                : IntakeDeliveryChannel.Sms,
            TemplateKey = templateKey
        }, new IntakeCommunicationContext
        {
            UserId = IIdentityContextAccessor.SystemUserId,
            CorrelationId = dispatch.Id.ToString("N")
        }, cancellationToken);
        return new DeliveryOutcome(result.Success, result.Success ? "Sent" : "auto_check_in_delivery_failed");
    }

    private async Task<int> GetAutoMaxAttemptsAsync(Guid clinicId, CancellationToken cancellationToken) =>
        await context.AutoCheckInPolicies.Where(item => item.ClinicId == clinicId)
            .Select(item => (int?)item.MaxAttempts).SingleOrDefaultAsync(cancellationToken) ?? 3;

    private async Task<string?> GetObsoletePolicyReasonAsync(
        AppointmentReminderDispatch dispatch,
        Appointment appointment,
        CancellationToken cancellationToken)
    {
        if (dispatch.Purpose == ReminderDispatchPurpose.AppointmentReminder)
        {
            var preference = await context.SchedulingPreferences
                .AsNoTracking()
                .SingleOrDefaultAsync(item => item.ClinicId == dispatch.ClinicId, cancellationToken);
            return preference is null
                || !preference.SendAppointmentReminders
                || preference.ReminderLeadHours != dispatch.ReminderLeadHours
                    ? "reminder_policy_changed"
                    : null;
        }

        var policy = await context.AutoCheckInPolicies
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.ClinicId == dispatch.ClinicId, cancellationToken);
        var channelEnabled = dispatch.Channel == ReminderChannel.Email
            ? policy?.EnableEmail == true
            : policy?.EnableSms == true;
        if (policy is null
            || !policy.IsEnabled
            || !channelEnabled
            || policy.LeadHours != dispatch.ReminderLeadHours
            || appointment.VisitType?.RequiresIntake != true
            || !IsEligibleVisitType(policy, appointment.VisitTypeId))
        {
            return "auto_check_in_policy_changed";
        }

        var latestSubmittedAt = await context.IntakeForms
            .AsNoTracking()
            .Where(item => item.ClinicId == dispatch.ClinicId
                && item.PatientId == appointment.PatientId)
            .OrderByDescending(item => item.LastModifiedUtc)
            .ThenByDescending(item => item.Id)
            .Select(item => item.SubmittedAt)
            .FirstOrDefaultAsync(cancellationToken);
        return latestSubmittedAt.HasValue ? "intake_completed" : null;
    }

    private async Task<AppointmentReminderDispatch?> TryClaimDispatchAsync(
        Guid dispatchId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (!context.Database.IsRelational())
        {
            var inMemoryDispatch = await context.AppointmentReminderDispatches
                .SingleOrDefaultAsync(item => item.Id == dispatchId, cancellationToken);
            if (inMemoryDispatch is null
                || (inMemoryDispatch.Status != ReminderDispatchStatus.Pending
                    && inMemoryDispatch.Status != ReminderDispatchStatus.RetryScheduled)
                || inMemoryDispatch.NextAttemptAtUtc > now)
            {
                return null;
            }

            inMemoryDispatch.Status = ReminderDispatchStatus.Processing;
            inMemoryDispatch.AttemptCount++;
            inMemoryDispatch.UpdatedAtUtc = now;
            await context.SaveChangesAsync(cancellationToken);
            return inMemoryDispatch;
        }

        var claimed = await context.AppointmentReminderDispatches
            .Where(item => item.Id == dispatchId
                && (item.Status == ReminderDispatchStatus.Pending
                    || item.Status == ReminderDispatchStatus.RetryScheduled)
                && item.NextAttemptAtUtc <= now)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, ReminderDispatchStatus.Processing)
                .SetProperty(item => item.AttemptCount, item => item.AttemptCount + 1)
                .SetProperty(item => item.UpdatedAtUtc, now), cancellationToken);
        if (claimed == 0)
        {
            return null;
        }

        var trackedEntry = context.ChangeTracker.Entries<AppointmentReminderDispatch>()
            .SingleOrDefault(entry => entry.Entity.Id == dispatchId);
        if (trackedEntry is not null)
        {
            await trackedEntry.ReloadAsync(cancellationToken);
            return trackedEntry.Entity;
        }

        return await context.AppointmentReminderDispatches
            .SingleAsync(item => item.Id == dispatchId, cancellationToken);
    }

    private async Task RecoverInterruptedAsync(DateTime now, CancellationToken cancellationToken)
    {
        var stale = await context.AppointmentReminderDispatches
            .Where(item => item.Status == ReminderDispatchStatus.Processing && item.UpdatedAtUtc < now.AddMinutes(-10))
            .ToListAsync(cancellationToken);
        foreach (var item in stale)
        {
            item.Status = ReminderDispatchStatus.DeadLetter;
            item.LastStatusCode = "delivery_outcome_unknown";
            item.UpdatedAtUtc = now;
        }
        if (stale.Count > 0)
        {
            await context.SaveChangesAsync(cancellationToken);
            monitor?.Record(OperationArea.AppointmentCommunication, OperationSignal.DeadLetter, stale.Count);
        }
    }

    private async Task CancelObsoleteAsync(DateTime now, CancellationToken cancellationToken)
    {
        var candidates = await context.AppointmentReminderDispatches
            .Include(item => item.Appointment)
            .Where(item => item.Status == ReminderDispatchStatus.Pending || item.Status == ReminderDispatchStatus.RetryScheduled)
            .Where(item => item.Appointment == null
                || item.Appointment.ClinicId != item.ClinicId
                || (item.Appointment.ClinicId == item.ClinicId
                    && (item.Appointment.Status == AppointmentStatus.Cancelled
                        || item.Appointment.Status == AppointmentStatus.Completed
                        || item.Appointment.Status == AppointmentStatus.NoShow
                        || item.Appointment.Status == AppointmentStatus.CheckedIn
                        || item.Appointment.Status == AppointmentStatus.InProgress
                        || (item.Appointment.LastModifiedUtc == default
                            ? item.Appointment.StartTimeUtc
                            : item.Appointment.LastModifiedUtc) != item.AppointmentVersionUtc)))
            .OrderBy(item => item.UpdatedAtUtc)
            .ThenBy(item => item.Id)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        foreach (var item in candidates)
        {
            var appointment = item.Appointment;
            if (appointment is not null && appointment.ClinicId != item.ClinicId)
            {
                Suppress(item, "tenant_relationship_mismatch", now);
                continue;
            }

            var version = appointment?.LastModifiedUtc == default ? appointment?.StartTimeUtc : appointment?.LastModifiedUtc;
            if (appointment is null
                || appointment.Status is AppointmentStatus.Cancelled
                    or AppointmentStatus.Completed
                    or AppointmentStatus.NoShow
                    or AppointmentStatus.CheckedIn
                    or AppointmentStatus.InProgress
                || version != item.AppointmentVersionUtc)
            {
                item.Status = ReminderDispatchStatus.Cancelled;
                item.LastStatusCode = "appointment_changed";
                item.UpdatedAtUtc = now;
            }
        }
        if (context.ChangeTracker.HasChanges()) await context.SaveChangesAsync(cancellationToken);
    }

    private static void ScheduleRetry(AppointmentReminderDispatch dispatch, string code, DateTime now, int maxAttempts)
    {
        dispatch.LastStatusCode = Truncate(code, 80);
        if (dispatch.AttemptCount >= Math.Clamp(maxAttempts, 1, 10))
        {
            dispatch.Status = ReminderDispatchStatus.DeadLetter;
            dispatch.CompletedAtUtc = now;
            return;
        }

        dispatch.Status = ReminderDispatchStatus.RetryScheduled;
        dispatch.NextAttemptAtUtc = now.AddMinutes(Math.Min(60, 5 * Math.Pow(2, dispatch.AttemptCount - 1)));
    }

    private static void Suppress(AppointmentReminderDispatch dispatch, string reasonCode, DateTime now)
    {
        dispatch.Status = ReminderDispatchStatus.Suppressed;
        dispatch.LastStatusCode = reasonCode;
        dispatch.CompletedAtUtc = now;
        dispatch.UpdatedAtUtc = now;
    }

    private static bool IsDue(DateTime appointmentUtc, int leadHours, DateTime now) =>
        appointmentUtc.AddHours(-leadHours) <= now && appointmentUtc > now;

    private static bool IsEligibleVisitType(AutoCheckInPolicy policy, Guid? visitTypeId)
    {
        if (!visitTypeId.HasValue) return false;
        try
        {
            var eligible = JsonSerializer.Deserialize<Guid[]>(policy.EligibleVisitTypeIdsJson) ?? [];
            return eligible.Contains(visitTypeId.Value);
        }
        catch (JsonException) { return false; }
    }

    private static bool HasClinicOwnedRelationships(Appointment appointment, Guid clinicId) =>
        appointment.Patient?.ClinicId == clinicId
        && (!appointment.VisitTypeId.HasValue || appointment.VisitType?.ClinicId == clinicId);

    private static CommunicationConsent ResolveCommunicationConsent(string? consentJson, Patient patient)
    {
        if (!IntakeConsentJson.TryParse(consentJson, out var packet, out _))
            return new CommunicationConsent(false, false);

        var emailAllowed = IntakeConsentJson.IsEmailConsentActive(packet)
            && string.Equals(packet.CommunicationEmail?.Trim(), patient.Email?.Trim(), StringComparison.OrdinalIgnoreCase);
        var textAllowed = IntakeConsentJson.IsTextConsentActive(packet)
            && NormalizePhone(packet.CommunicationPhoneNumber) is { Length: > 0 } consentPhone
            && string.Equals(consentPhone, NormalizePhone(patient.Phone), StringComparison.Ordinal);
        return new CommunicationConsent(emailAllowed, textAllowed);
    }

    private static string NormalizePhone(string? value) =>
        new((value ?? string.Empty).Where(char.IsDigit).ToArray());

    private static bool TryResolveTimeZone(string? timeZoneId, out TimeZoneInfo timeZone)
    {
        try
        {
            timeZone = TimeZoneInfo.FindSystemTimeZoneById(
                string.IsNullOrWhiteSpace(timeZoneId) ? "America/Los_Angeles" : timeZoneId);
            return true;
        }
        catch (TimeZoneNotFoundException)
        {
            timeZone = TimeZoneInfo.Utc;
            return false;
        }
        catch (InvalidTimeZoneException)
        {
            timeZone = TimeZoneInfo.Utc;
            return false;
        }
    }

    private static string PlaceholderHash() =>
        Convert.ToHexString(SHA256.HashData(RandomNumberGenerator.GetBytes(32))).ToLowerInvariant();

    internal static Guid CreateAutoCheckInIntakeId(Guid appointmentId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"ptdoc:auto-check-in-intake:{appointmentId:N}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    internal static bool IsUniqueConstraintViolation(DbUpdateException exception)
    {
        for (var current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is SqliteException { SqliteExtendedErrorCode: 1555 or 2067 }
                || current is SqlException { Number: 2601 or 2627 }
                || current is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                return true;
            }
        }

        return false;
    }

    private static string Truncate(string value, int maxLength) => value.Length <= maxLength ? value : value[..maxLength];

    private sealed record DeliveryOutcome(bool Success, string StatusCode);
    private sealed record CommunicationConsent(bool EmailAllowed, bool TextAllowed);
}
