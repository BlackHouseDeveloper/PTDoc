using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PTDoc.Application.DTOs;
using PTDoc.Application.Identity;
using PTDoc.Application.Integrations;
using PTDoc.Application.Services;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Data;

namespace PTDoc.Tests.Integration;

[Trait("Category", "CoreCi")]
public sealed class AppointmentApiIntegrationTests : IClassFixture<PtDocApiFactory>
{
    private readonly PtDocApiFactory _factory;

    public AppointmentApiIntegrationTests(PtDocApiFactory factory)
    {
        _factory = factory;
    }

    [Theory]
    [InlineData(3, 8, 14)]
    [InlineData(11, 1, 15)]
    public async Task SchedulingRoster_RestrictsAssigneesAndPreservesClinicTimeAcrossDst(int month, int day, int utcHour)
    {
        using var factory = await _factory.CreateClinicScopedFactoryAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var clinicId = PtDocApiFactory.AuthorizationClinicId;
        var clinic = await db.Clinics.SingleAsync(value => value.Id == clinicId);
        clinic.TimeZoneId = "America/New_York";
        var foreignClinic = new Clinic { Name = "Synthetic Foreign", Slug = $"foreign-{Guid.NewGuid():N}", OrganizationId = clinic.OrganizationId };
        // This account is administrative at home and explicitly granted PT in the scheduling clinic.
        var pt = new User { Username = $"pt-{Guid.NewGuid():N}", Role = Roles.Admin, ClinicId = foreignClinic.Id, FirstName = "Synthetic", LastName = "PT", PinHash = "test-only" };
        var pta = new User { Username = $"pta-{Guid.NewGuid():N}", Role = Roles.PTA, ClinicId = clinicId, FirstName = "Synthetic", LastName = "PTA", PinHash = "test-only" };
        var admin = new User { Username = $"admin-{Guid.NewGuid():N}", Role = Roles.Admin, ClinicId = clinicId, LicenseNumber = "license-does-not-grant-role", PinHash = "test-only" };
        var foreign = new User { Username = $"foreign-{Guid.NewGuid():N}", Role = Roles.PT, ClinicId = foreignClinic.Id, PinHash = "test-only" };
        var inactive = new User { Username = $"inactive-{Guid.NewGuid():N}", Role = Roles.PT, ClinicId = clinicId, IsActive = false, PinHash = "test-only" };
        var patient = new Patient { ClinicId = clinicId, FirstName = "Synthetic", LastName = "DST", DateOfBirth = new(1990, 1, 1) };
        db.AddRange(foreignClinic, pt, pta, admin, foreign, inactive, patient,
            new ClinicMembership { ClinicId = clinicId, UserId = pt.Id, Role = Roles.PT });
        var sunday = await db.ClinicBusinessHours.SingleAsync(value => value.ClinicId == clinicId && value.DayOfWeek == DayOfWeek.Sunday);
        sunday.IsOpen = true;
        sunday.StartLocalTime = new(0, 0);
        sunday.EndLocalTime = new(23, 0);
        await db.SaveChangesAsync();
        using var client = CreateClientWithRole(factory, Roles.Admin);
        var date = new DateTime(2026, month, day);
        var overview = await client.GetFromJsonAsync<AppointmentsOverviewResponse>($"/api/v1/appointments?startDate={date:yyyy-MM-dd}&endDate={date:yyyy-MM-dd}");
        Assert.NotNull(overview);
        Assert.Equal("America/New_York", overview!.ClinicTimeZoneId);
        Assert.Contains(overview.Clinicians, value => value.Id == pt.Id);
        Assert.Contains(overview.Clinicians, value => value.Id == pta.Id);
        Assert.DoesNotContain(overview.Clinicians, value => value.Id == admin.Id || value.Id == foreign.Id || value.Id == inactive.Id);
        foreach (var id in new[] { admin.Id, foreign.Id, inactive.Id })
        {
            using var rejected = await client.PostAsJsonAsync("/api/v1/appointments", new CreateAppointmentRequest
            { PatientId = patient.Id, ClinicianId = id, AppointmentType = "Follow-up", AppointmentDate = date, AppointmentTime = TimeSpan.FromHours(10), DurationMinutes = 45 });
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        using var accepted = await client.PostAsJsonAsync("/api/v1/appointments", new CreateAppointmentRequest
        { PatientId = patient.Id, ClinicianId = pt.Id, AppointmentType = "Follow-up", AppointmentDate = date, AppointmentTime = TimeSpan.FromHours(10), DurationMinutes = 45 });
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        var saved = await accepted.Content.ReadFromJsonAsync<AppointmentListItemResponse>();
        Assert.Equal(new DateTime(2026, month, day, utcHour, 0, 0, DateTimeKind.Utc), saved!.StartTimeUtc);
        using var invalid = await client.PostAsJsonAsync("/api/v1/appointments", new CreateAppointmentRequest
        { PatientId = patient.Id, ClinicianId = pta.Id, AppointmentType = "Follow-up", AppointmentDate = date, AppointmentTime = TimeSpan.FromHours(month == 3 ? 2.5 : 1.5), DurationMinutes = 45 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var grant = await db.ClinicMemberships.SingleAsync(value => value.UserId == pt.Id && value.ClinicId == clinicId);
        grant.IsActive = false;
        await db.SaveChangesAsync();
        var afterRevocation = await client.GetFromJsonAsync<AppointmentsOverviewResponse>($"/api/v1/appointments?startDate={date:yyyy-MM-dd}&endDate={date:yyyy-MM-dd}");
        Assert.Contains(afterRevocation!.Appointments, value => value.Id == saved.Id && value.ClinicianId == pt.Id);
        Assert.DoesNotContain(afterRevocation.Clinicians, value => value.Id == pt.Id);
        using var revoked = await client.PostAsJsonAsync("/api/v1/appointments", new CreateAppointmentRequest
        { PatientId = patient.Id, ClinicianId = pt.Id, AppointmentType = "Follow-up", AppointmentDate = date, AppointmentTime = TimeSpan.FromHours(12), DurationMinutes = 45 });
        Assert.Equal(HttpStatusCode.BadRequest, revoked.StatusCode);
        Assert.Contains("ClinicianId", await revoked.Content.ReadAsStringAsync());
        db.ChangeTracker.Clear();
        Assert.Single(await db.Appointments.Where(value => value.PatientId == patient.Id).ToListAsync());
    }

    [Fact]
    public async Task AppointmentsOverview_ReturnsVisitWorkflowStatus_FromLinkedNotes()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var clinician = await db.Users.SingleAsync(user => user.Username == "integration-pt");
        var date = new DateTime(2026, 6, 12, 0, 0, 0, DateTimeKind.Utc);
        var prefix = $"PR12-{Guid.NewGuid():N}";

        var scheduled = SeedAppointmentCase(db, clinician.Id, prefix, "Scheduled", date.AddHours(8), AppointmentStatus.Scheduled);
        var checkedIn = SeedAppointmentCase(db, clinician.Id, prefix, "CheckedIn", date.AddHours(9), AppointmentStatus.CheckedIn);
        var draftNote = SeedAppointmentCase(db, clinician.Id, prefix, "DraftNote", date.AddHours(10), AppointmentStatus.CheckedIn, NoteStatus.Draft);
        var pendingNote = SeedAppointmentCase(db, clinician.Id, prefix, "PendingNote", date.AddHours(11), AppointmentStatus.CheckedIn, NoteStatus.PendingCoSign);
        var signedNote = SeedAppointmentCase(db, clinician.Id, prefix, "SignedNote", date.AddHours(12), AppointmentStatus.CheckedIn, NoteStatus.Signed);
        var completed = SeedAppointmentCase(db, clinician.Id, prefix, "Completed", date.AddHours(13), AppointmentStatus.Completed);
        var completedWithDraft = SeedAppointmentCase(db, clinician.Id, prefix, "CompletedWithDraft", date.AddHours(16), AppointmentStatus.Completed, NoteStatus.Draft);
        var cancelledWithDraft = SeedAppointmentCase(db, clinician.Id, prefix, "CancelledWithDraft", date.AddHours(14), AppointmentStatus.Cancelled, NoteStatus.Draft);
        var noShowWithSigned = SeedAppointmentCase(db, clinician.Id, prefix, "NoShowWithSigned", date.AddHours(15), AppointmentStatus.NoShow, NoteStatus.Signed);
        db.Appointments.Add(new Appointment
        {
            Id = Guid.NewGuid(),
            PatientId = scheduled.PatientId,
            ClinicalId = clinician.Id,
            StartTimeUtc = date.AddDays(-1).AddHours(8),
            EndTimeUtc = date.AddDays(-1).AddHours(8).AddMinutes(45),
            AppointmentType = AppointmentType.FollowUp,
            Status = AppointmentStatus.Completed,
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = clinician.Id,
            SyncState = SyncState.Pending
        });
        db.ClinicalNotes.Add(new ClinicalNote
        {
            Id = Guid.NewGuid(),
            PatientId = scheduled.PatientId,
            NoteType = NoteType.Evaluation,
            NoteStatus = NoteStatus.Signed,
            ContentJson = JsonSerializer.Serialize(new
            {
                plan = new
                {
                    computedPlanOfCare = new
                    {
                        progressNoteDueDates = new[] { date.AddDays(3), date.AddDays(33) }
                    }
                }
            }),
            CptCodesJson = "[]",
            DateOfService = date.AddDays(-30),
            CreatedUtc = date.AddDays(-30),
            LastModifiedUtc = date.AddDays(-30),
            ModifiedByUserId = clinician.Id,
            SyncState = SyncState.Pending,
            SignatureHash = "signed-plan-of-care-note",
            SignedUtc = date.AddDays(-30),
            SignedByUserId = clinician.Id
        });

        await db.SaveChangesAsync();

        using var client = _factory.CreateClientWithRole(Roles.PT);
        using var response = await client.GetAsync($"/api/v1/appointments?startDate={date:yyyy-MM-dd}&endDate={date:yyyy-MM-dd}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var overview = await response.Content.ReadFromJsonAsync<AppointmentsOverviewResponse>();
        Assert.NotNull(overview);

        var appointmentsByPatient = overview!.Appointments
            .Where(appointment => appointment.PatientName.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(appointment => appointment.PatientName);

        Assert.Equal("Scheduled", appointmentsByPatient[scheduled.PatientName].VisitWorkflowStatus);
        Assert.Equal(1, appointmentsByPatient[scheduled.PatientName].VisitCount);
        Assert.Equal(2, appointmentsByPatient[scheduled.PatientName].VisitNumber);
        Assert.Equal(date.AddDays(3).Date, appointmentsByPatient[scheduled.PatientName].ProgressNoteDueDate);
        Assert.Null(appointmentsByPatient[scheduled.PatientName].VisitNoteId);
        Assert.Equal("Checked In", appointmentsByPatient[checkedIn.PatientName].VisitWorkflowStatus);
        Assert.Equal(1, appointmentsByPatient[checkedIn.PatientName].VisitCount);
        Assert.Equal(1, appointmentsByPatient[checkedIn.PatientName].VisitNumber);
        Assert.Null(appointmentsByPatient[checkedIn.PatientName].VisitNoteId);
        Assert.Equal("Note Started", appointmentsByPatient[draftNote.PatientName].VisitWorkflowStatus);
        Assert.Equal(draftNote.NoteId, appointmentsByPatient[draftNote.PatientName].VisitNoteId);
        Assert.Equal("Note Started", appointmentsByPatient[pendingNote.PatientName].VisitWorkflowStatus);
        Assert.Equal(pendingNote.NoteId, appointmentsByPatient[pendingNote.PatientName].VisitNoteId);
        Assert.Equal("Completed", appointmentsByPatient[signedNote.PatientName].VisitWorkflowStatus);
        Assert.Equal(signedNote.NoteId, appointmentsByPatient[signedNote.PatientName].VisitNoteId);
        Assert.Equal("Completed", appointmentsByPatient[completed.PatientName].VisitWorkflowStatus);
        Assert.Equal(1, appointmentsByPatient[completed.PatientName].VisitCount);
        Assert.Equal(1, appointmentsByPatient[completed.PatientName].VisitNumber);
        Assert.Null(appointmentsByPatient[completed.PatientName].VisitNoteId);
        Assert.Equal("Completed", appointmentsByPatient[completedWithDraft.PatientName].VisitWorkflowStatus);
        Assert.Null(appointmentsByPatient[completedWithDraft.PatientName].VisitNoteId);
        Assert.Equal("Cancelled", appointmentsByPatient[cancelledWithDraft.PatientName].VisitWorkflowStatus);
        Assert.Null(appointmentsByPatient[cancelledWithDraft.PatientName].VisitNumber);
        Assert.Null(appointmentsByPatient[cancelledWithDraft.PatientName].VisitNoteId);
        Assert.Equal("No Show", appointmentsByPatient[noShowWithSigned.PatientName].VisitWorkflowStatus);
        Assert.Null(appointmentsByPatient[noShowWithSigned.PatientName].VisitNoteId);
    }

    [Fact]
    public async Task UpdateAppointment_PersistsTypeNotesAndSchedule()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var clinician = await db.Users.SingleAsync(user => user.Username == "integration-pt");
        var seeded = SeedAppointmentCase(
            db,
            clinician.Id,
            $"UPDATE-{Guid.NewGuid():N}",
            "Appointment",
            new DateTime(2026, 7, 24, 14, 0, 0, DateTimeKind.Utc),
            AppointmentStatus.Scheduled);
        await db.SaveChangesAsync();

        var updatedClinicLocalStart = new DateTime(2026, 7, 24, 15, 30, 0, DateTimeKind.Unspecified);
        var expectedUtcStart = TimeZoneInfo.ConvertTimeToUtc(
            updatedClinicLocalStart,
            TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"));
        using var client = _factory.CreateClientWithRole(Roles.FrontDesk);
        using var response = await client.PutAsJsonAsync(
            $"/api/v1/appointments/{seeded.AppointmentId:D}",
            new UpdateAppointmentRequest
            {
                PatientId = seeded.PatientId,
                ClinicianId = clinician.Id,
                AppointmentType = "Re-Evaluation",
                AppointmentDate = updatedClinicLocalStart.Date,
                AppointmentTime = updatedClinicLocalStart.TimeOfDay,
                DurationMinutes = 60,
                Notes = "Updated appointment notes"
            });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<AppointmentListItemResponse>();
        Assert.NotNull(payload);
        Assert.Equal("Re-Evaluation", payload!.AppointmentType);
        Assert.Equal("Updated appointment notes", payload.Notes);
        Assert.Equal(expectedUtcStart, payload.StartTimeUtc);
        Assert.Equal(expectedUtcStart.AddMinutes(60), payload.EndTimeUtc);

        db.ChangeTracker.Clear();
        var persisted = await db.Appointments.SingleAsync(appointment => appointment.Id == seeded.AppointmentId);
        Assert.Equal(AppointmentType.ReEvaluation, persisted.AppointmentType);
        Assert.Equal("Updated appointment notes", persisted.Notes);
        Assert.Equal(expectedUtcStart, persisted.StartTimeUtc);
        Assert.Equal(expectedUtcStart.AddMinutes(60), persisted.EndTimeUtc);
    }

    [Fact]
    public async Task CreateAndUpdateAppointment_AcceptStableVisitTypeIdWithoutLegacyType()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var clinicId = Guid.NewGuid();
        var clinicianId = Guid.NewGuid();
        var localStart = new DateTime(2035, 8, 13, 9, 0, 0);
        var clinic = new Clinic
        {
            Id = clinicId,
            Name = "Stable Visit Type Clinic",
            Slug = $"stable-visit-type-{Guid.NewGuid():N}"
        };
        var clinician = new User
        {
            Id = clinicianId,
            Username = $"stable-visit-type-pt-{Guid.NewGuid():N}",
            PinHash = "integration-test-pin-hash",
            FirstName = "Stable",
            LastName = "Clinician",
            Role = Roles.PT,
            ClinicId = clinicId,
            CreatedAt = DateTime.UtcNow,
            IsActive = true
        };
        var visitTypes = new Dictionary<string, VisitType>
        {
            ["follow-up"] = new()
            {
                ClinicId = clinicId,
                Code = "follow-up",
                Name = "Follow-up",
                DurationMinutes = 45,
                PtaAllowed = true,
                DisplayOrder = 1,
                UpdatedByUserId = clinicianId
            },
            ["discharge"] = new()
            {
                ClinicId = clinicId,
                Code = "discharge",
                Name = "Discharge",
                DurationMinutes = 45,
                PtaAllowed = true,
                DisplayOrder = 2,
                UpdatedByUserId = clinicianId
            }
        };
        var businessHours = new ClinicBusinessHour
        {
            ClinicId = clinicId,
            DayOfWeek = localStart.DayOfWeek,
            IsOpen = true,
            StartLocalTime = new TimeOnly(8, 0),
            EndLocalTime = new TimeOnly(17, 0),
            UpdatedByUserId = clinicianId
        };
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Stable Visit Type",
            LastName = "Patient",
            DateOfBirth = new DateTime(1980, 1, 1),
            ClinicId = clinicId,
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = clinician.Id,
            SyncState = SyncState.Pending
        };
        db.AddRange(clinic, clinician, visitTypes["follow-up"], visitTypes["discharge"], businessHours, patient);
        await db.SaveChangesAsync();

        using var client = _factory.CreateClientWithRole(Roles.FrontDesk);
        using var createResponse = await client.PostAsJsonAsync(
            "/api/v1/appointments/",
            new CreateAppointmentRequest
            {
                PatientId = patient.Id,
                ClinicianId = clinician.Id,
                VisitTypeId = visitTypes["follow-up"].Id,
                AppointmentDate = localStart.Date,
                AppointmentTime = localStart.TimeOfDay,
                DurationMinutes = 45
            });

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<AppointmentListItemResponse>();
        Assert.NotNull(created);
        Assert.Equal(visitTypes["follow-up"].Id, created!.VisitTypeId);
        Assert.Equal("Follow-up", created.AppointmentType);

        using var updateResponse = await client.PutAsJsonAsync(
            $"/api/v1/appointments/{created.Id:D}",
            new UpdateAppointmentRequest
            {
                PatientId = patient.Id,
                ClinicianId = clinician.Id,
                VisitTypeId = visitTypes["discharge"].Id,
                AppointmentDate = localStart.Date,
                AppointmentTime = localStart.TimeOfDay,
                DurationMinutes = 45
            });

        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        var updated = await updateResponse.Content.ReadFromJsonAsync<AppointmentListItemResponse>();
        Assert.NotNull(updated);
        Assert.Equal(visitTypes["discharge"].Id, updated!.VisitTypeId);
        Assert.Equal("Discharge", updated.AppointmentType);

        db.ChangeTracker.Clear();
        var persisted = await db.Appointments.SingleAsync(item => item.Id == created.Id);
        Assert.Equal(visitTypes["discharge"].Id, persisted.VisitTypeId);
        Assert.Equal(AppointmentType.Discharge, persisted.AppointmentType);
    }

    [Fact]
    public async Task CreateAndUpdateAppointment_RejectPtaDisallowedVisitTypes()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var pta = await db.Users.SingleAsync(user => user.Username == "integration-pta");
        var visitTypes = await db.VisitTypes
            .Where(item => item.ClinicId == pta.ClinicId
                && (item.Code == "follow-up" || item.Code == "initial-evaluation"))
            .ToDictionaryAsync(item => item.Code);
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "PTA Visit Type",
            LastName = "Patient",
            DateOfBirth = new DateTime(1980, 1, 1),
            ClinicId = pta.ClinicId,
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = pta.Id,
            SyncState = SyncState.Pending
        };
        db.Patients.Add(patient);
        await db.SaveChangesAsync();

        using var client = _factory.CreateClientWithRole(Roles.PTA);
        var localStart = new DateTime(2035, 8, 13, 9, 0, 0, DateTimeKind.Unspecified);
        using var rejectedCreate = await client.PostAsJsonAsync(
            "/api/v1/appointments/",
            new CreateAppointmentRequest
            {
                PatientId = patient.Id,
                ClinicianId = pta.Id,
                VisitTypeId = visitTypes["initial-evaluation"].Id,
                AppointmentDate = localStart.Date,
                AppointmentTime = localStart.TimeOfDay,
                DurationMinutes = 60
            });

        Assert.Equal(HttpStatusCode.BadRequest, rejectedCreate.StatusCode);

        using var allowedCreate = await client.PostAsJsonAsync(
            "/api/v1/appointments/",
            new CreateAppointmentRequest
            {
                PatientId = patient.Id,
                ClinicianId = pta.Id,
                VisitTypeId = visitTypes["follow-up"].Id,
                AppointmentDate = localStart.Date,
                AppointmentTime = localStart.TimeOfDay,
                DurationMinutes = 30
            });
        Assert.Equal(HttpStatusCode.Created, allowedCreate.StatusCode);
        var created = await allowedCreate.Content.ReadFromJsonAsync<AppointmentListItemResponse>();
        Assert.NotNull(created);

        using var rejectedUpdate = await client.PutAsJsonAsync(
            $"/api/v1/appointments/{created!.Id:D}",
            new UpdateAppointmentRequest
            {
                PatientId = patient.Id,
                ClinicianId = pta.Id,
                VisitTypeId = visitTypes["initial-evaluation"].Id,
                AppointmentDate = localStart.Date,
                AppointmentTime = localStart.TimeOfDay,
                DurationMinutes = 60
            });

        Assert.Equal(HttpStatusCode.BadRequest, rejectedUpdate.StatusCode);
        db.ChangeTracker.Clear();
        var persisted = await db.Appointments.SingleAsync(item => item.Id == created.Id);
        Assert.Equal(visitTypes["follow-up"].Id, persisted.VisitTypeId);
        Assert.Equal(AppointmentType.FollowUp, persisted.AppointmentType);
    }

    [Fact]
    public async Task UpdateAppointmentType_ChangesOnlyType_AndRejectsStaleVersion()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var clinician = await db.Users.SingleAsync(user => user.Username == "integration-pt");
        var seeded = SeedAppointmentCase(
            db,
            clinician.Id,
            $"PATCH-{Guid.NewGuid():N}",
            "Appointment",
            new DateTime(2026, 8, 12, 14, 0, 0, DateTimeKind.Utc),
            AppointmentStatus.Scheduled);
        await db.SaveChangesAsync();

        var before = await db.Appointments.AsNoTracking()
            .SingleAsync(appointment => appointment.Id == seeded.AppointmentId);
        var expectedVersion = before.LastModifiedUtc;

        using var client = _factory.CreateClientWithRole(Roles.FrontDesk);
        using var response = await client.PatchAsJsonAsync(
            $"/api/v1/appointments/{seeded.AppointmentId:D}/appointment-type",
            new UpdateAppointmentTypeRequest
            {
                AppointmentType = "Discharge",
                ExpectedLastModifiedUtc = expectedVersion
            });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<AppointmentListItemResponse>();
        Assert.NotNull(payload);
        Assert.Equal("Discharge", payload!.AppointmentType);
        Assert.True(payload.LastModifiedUtc > expectedVersion);

        db.ChangeTracker.Clear();
        var after = await db.Appointments.AsNoTracking()
            .SingleAsync(appointment => appointment.Id == seeded.AppointmentId);
        Assert.Equal(AppointmentType.Discharge, after.AppointmentType);
        Assert.Equal(before.PatientId, after.PatientId);
        Assert.Equal(before.ClinicalId, after.ClinicalId);
        Assert.Equal(before.StartTimeUtc, after.StartTimeUtc);
        Assert.Equal(before.EndTimeUtc, after.EndTimeUtc);
        Assert.Equal(before.Notes, after.Notes);
        Assert.Equal(before.ClinicalVisitOrdinal, after.ClinicalVisitOrdinal);
        var dischargeVisitTypeId = await db.VisitTypes.AsNoTracking()
            .Where(item => item.ClinicId == clinician.ClinicId && item.Code == "discharge")
            .Select(item => item.Id)
            .SingleAsync();
        Assert.Equal(dischargeVisitTypeId, after.VisitTypeId);
        var audit = await db.AuditLogs.AsNoTracking()
            .SingleAsync(entry => entry.EventType == "AppointmentTypeChanged"
                && entry.EntityId == seeded.AppointmentId);
        Assert.Equal(nameof(Appointment), audit.EntityType);
        Assert.DoesNotContain(seeded.PatientName, audit.MetadataJson, StringComparison.OrdinalIgnoreCase);

        using var staleResponse = await client.PatchAsJsonAsync(
            $"/api/v1/appointments/{seeded.AppointmentId:D}/appointment-type",
            new UpdateAppointmentTypeRequest
            {
                AppointmentType = "Follow-up",
                ExpectedLastModifiedUtc = expectedVersion
            });

        Assert.Equal(HttpStatusCode.Conflict, staleResponse.StatusCode);
    }

    [Fact]
    public async Task UpdateAppointmentType_RejectsPtaDisallowedLegacyType()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var pta = await db.Users.SingleAsync(user => user.Username == "integration-pta");
        var followUpVisitTypeId = await db.VisitTypes
            .Where(item => item.ClinicId == pta.ClinicId && item.Code == "follow-up")
            .Select(item => item.Id)
            .SingleAsync();
        var seeded = SeedAppointmentCase(
            db,
            pta.Id,
            $"PTA-PATCH-{Guid.NewGuid():N}",
            "Appointment",
            new DateTime(2035, 8, 14, 16, 0, 0, DateTimeKind.Utc),
            AppointmentStatus.Scheduled);
        var appointment = db.Appointments.Local.Single(item => item.Id == seeded.AppointmentId);
        appointment.VisitTypeId = followUpVisitTypeId;
        await db.SaveChangesAsync();
        var expectedVersion = appointment.LastModifiedUtc;

        using var client = _factory.CreateClientWithRole(Roles.PTA);
        using var response = await client.PatchAsJsonAsync(
            $"/api/v1/appointments/{seeded.AppointmentId:D}/appointment-type",
            new UpdateAppointmentTypeRequest
            {
                AppointmentType = "Re-Evaluation",
                ExpectedLastModifiedUtc = expectedVersion
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        db.ChangeTracker.Clear();
        var persisted = await db.Appointments.SingleAsync(item => item.Id == seeded.AppointmentId);
        Assert.Equal(followUpVisitTypeId, persisted.VisitTypeId);
        Assert.Equal(AppointmentType.FollowUp, persisted.AppointmentType);
        Assert.Equal(expectedVersion, persisted.LastModifiedUtc);
    }

    [Fact]
    public async Task CreateAppointment_AssignsImmutablePatientScopedVisitOrdinals()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var clinician = await db.Users.SingleAsync(user => user.Username == "integration-pt");
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = "Ordinal",
            LastName = "Patient",
            DateOfBirth = new DateTime(1980, 1, 1),
            ClinicId = clinician.ClinicId,
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = clinician.Id,
            SyncState = SyncState.Pending
        };
        db.Patients.Add(patient);
        await db.SaveChangesAsync();

        using var client = _factory.CreateClientWithRole(Roles.FrontDesk);
        var first = await CreateAppointmentAsync(client, patient.Id, clinician.Id, new DateTime(2035, 8, 13, 9, 0, 0));
        var second = await CreateAppointmentAsync(client, patient.Id, clinician.Id, new DateTime(2035, 8, 13, 11, 0, 0));

        Assert.Equal(1, first.VisitNumber);
        Assert.Equal(2, second.VisitNumber);

        db.ChangeTracker.Clear();
        var persisted = await db.Appointments.AsNoTracking()
            .Where(appointment => appointment.PatientId == patient.Id)
            .OrderBy(appointment => appointment.ClinicalVisitOrdinal)
            .ToListAsync();
        Assert.Collection(
            persisted,
            appointment => Assert.Equal(1, appointment.ClinicalVisitOrdinal),
            appointment => Assert.Equal(2, appointment.ClinicalVisitOrdinal));

        Assert.Throws<InvalidOperationException>(() => persisted[0].AssignClinicalVisitOrdinal(2));
    }

    private static async Task<AppointmentListItemResponse> CreateAppointmentAsync(
        HttpClient client,
        Guid patientId,
        Guid clinicianId,
        DateTime localStart)
    {
        using var response = await client.PostAsJsonAsync(
            "/api/v1/appointments/",
            new CreateAppointmentRequest
            {
                PatientId = patientId,
                ClinicianId = clinicianId,
                AppointmentType = "Follow-up",
                AppointmentDate = localStart.Date,
                AppointmentTime = localStart.TimeOfDay,
                DurationMinutes = 45
            });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AppointmentListItemResponse>())!;
    }

    [Fact]
    public async Task CheckInAppointment_PersistsStatus_AndIsIdempotent()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var clinician = await db.Users.SingleAsync(user => user.Username == "integration-pt");
        var seeded = SeedAppointmentCase(
            db,
            clinician.Id,
            $"CHECKIN-{Guid.NewGuid():N}",
            "Appointment",
            new DateTime(2026, 7, 24, 16, 0, 0, DateTimeKind.Utc),
            AppointmentStatus.Scheduled);
        await db.SaveChangesAsync();

        using var client = _factory.CreateClientWithRole(Roles.FrontDesk);
        using var firstResponse = await client.PostAsync(
            $"/api/v1/appointments/{seeded.AppointmentId:D}/check-in",
            content: null);
        using var secondResponse = await client.PostAsync(
            $"/api/v1/appointments/{seeded.AppointmentId:D}/check-in",
            content: null);

        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);

        var firstPayload = await firstResponse.Content.ReadFromJsonAsync<AppointmentListItemResponse>();
        var secondPayload = await secondResponse.Content.ReadFromJsonAsync<AppointmentListItemResponse>();
        Assert.Equal("Checked In", firstPayload?.AppointmentStatus);
        Assert.Equal("Checked In", secondPayload?.AppointmentStatus);

        db.ChangeTracker.Clear();
        var persistedStatus = await db.Appointments
            .Where(appointment => appointment.Id == seeded.AppointmentId)
            .Select(appointment => appointment.Status)
            .SingleAsync();
        Assert.Equal(AppointmentStatus.CheckedIn, persistedStatus);
    }

    [Fact]
    public async Task CheckInAppointment_WithCopayDue_RequiresPaymentBeforeStatusChange()
    {
        using var factory = CreatePaymentConfiguredFactory(new FixedPaymentService(new PaymentResult { Success = true }));
        await EnsurePaymentFactoryDatabaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var clinician = await db.Users.SingleAsync(user => user.Username == "integration-pt");
        var seeded = SeedAppointmentCase(
            db,
            clinician.Id,
            $"PAY-{Guid.NewGuid():N}",
            "Due",
            new DateTime(2026, 7, 5, 14, 0, 0, DateTimeKind.Utc),
            AppointmentStatus.Scheduled,
            payerInfoJson: """{"copayAmount":"$30.00"}""");
        await db.SaveChangesAsync();

        using var client = CreateClientWithRole(factory, Roles.FrontDesk);
        using var response = await client.PostAsync($"/api/v1/appointments/{seeded.AppointmentId}/check-in", content: null);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);

        var appointmentStatus = await db.Appointments
            .Where(appointment => appointment.Id == seeded.AppointmentId)
            .Select(appointment => appointment.Status)
            .SingleAsync();
        Assert.Equal(AppointmentStatus.Scheduled, appointmentStatus);

        using var overviewResponse = await client.GetAsync("/api/v1/appointments?startDate=2026-07-05&endDate=2026-07-05");
        Assert.Equal(HttpStatusCode.OK, overviewResponse.StatusCode);
        var overview = await overviewResponse.Content.ReadFromJsonAsync<AppointmentsOverviewResponse>();
        var appointment = Assert.Single(
            overview!.Appointments,
            item => item.Id == seeded.AppointmentId);
        Assert.Equal(30m, appointment.CopayAmount);
        Assert.Equal("Copay due", appointment.CopayStatusLabel);
    }

    [Fact]
    public async Task CheckInAppointment_WithCopayDueAndPaymentsUnconfigured_ReturnsConfigurationError()
    {
        await EnsurePaymentFactoryDatabaseAsync(_factory);
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var clinician = await db.Users.SingleAsync(user => user.Username == "integration-pt");
        var seeded = SeedAppointmentCase(
            db,
            clinician.Id,
            $"PAY-{Guid.NewGuid():N}",
            "Unconfigured",
            new DateTime(2026, 7, 5, 14, 30, 0, DateTimeKind.Utc),
            AppointmentStatus.Scheduled,
            payerInfoJson: """{"copayAmount":"30.00"}""");
        await db.SaveChangesAsync();

        using var client = CreateClientWithRole(_factory, Roles.FrontDesk);
        using var response = await client.PostAsync($"/api/v1/appointments/{seeded.AppointmentId}/check-in", content: null);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Copay collection is not configured for this appointment.", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckInPayment_WhenPaymentFails_RecordsFailureAndKeepsAppointmentScheduled()
    {
        var gatewayErrorCode = new string('E', 90);
        var gatewayErrorMessage = new string('M', 550);
        using var factory = CreatePaymentConfiguredFactory(new FixedPaymentService(new PaymentResult
        {
            Success = false,
            ErrorCode = gatewayErrorCode,
            ErrorMessage = gatewayErrorMessage,
            Amount = 30m
        }));
        await EnsurePaymentFactoryDatabaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var clinician = await db.Users.SingleAsync(user => user.Username == "integration-pt");
        var seeded = SeedAppointmentCase(
            db,
            clinician.Id,
            $"PAY-{Guid.NewGuid():N}",
            "Failed",
            new DateTime(2026, 7, 5, 15, 0, 0, DateTimeKind.Utc),
            AppointmentStatus.Scheduled,
            payerInfoJson: """{"copayAmount":"30.00"}""");
        await db.SaveChangesAsync();

        using var client = CreateClientWithRole(factory, Roles.FrontDesk);
        using var response = await client.PostAsJsonAsync(
            $"/api/v1/appointments/{seeded.AppointmentId}/check-in-payment",
            new AppointmentCheckInPaymentRequest
            {
                OpaqueDataDescriptor = "COMMON.ACCEPT.INAPP.PAYMENT",
                OpaqueDataToken = "opaque-token"
            });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AppointmentCheckInPaymentResponse>();
        Assert.NotNull(body);
        Assert.False(body!.Payment.Success);
        Assert.Equal("Scheduled", body.Appointment?.AppointmentStatus);

        var transaction = await db.AppointmentPaymentTransactions.SingleAsync(payment => payment.AppointmentId == seeded.AppointmentId);
        Assert.Equal(AppointmentPaymentStatus.Failed, transaction.Status);
        Assert.Equal(gatewayErrorCode[..80], transaction.GatewayErrorCode);
        Assert.Equal(gatewayErrorMessage[..500], transaction.GatewayErrorMessage);
    }

    [Fact]
    public async Task CheckInPayment_WhenPaymentServiceThrows_MarksTransactionFailed()
    {
        using var factory = CreatePaymentConfiguredFactory(new ThrowingPaymentService());
        await EnsurePaymentFactoryDatabaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var clinician = await db.Users.SingleAsync(user => user.Username == "integration-pt");
        var seeded = SeedAppointmentCase(
            db,
            clinician.Id,
            $"PAY-{Guid.NewGuid():N}",
            "GatewayException",
            new DateTime(2026, 7, 5, 15, 30, 0, DateTimeKind.Utc),
            AppointmentStatus.Scheduled,
            payerInfoJson: """{"copayAmount":"30.00"}""");
        await db.SaveChangesAsync();

        using var client = CreateClientWithRole(factory, Roles.FrontDesk);
        using var response = await client.PostAsJsonAsync(
            $"/api/v1/appointments/{seeded.AppointmentId}/check-in-payment",
            new AppointmentCheckInPaymentRequest
            {
                OpaqueDataDescriptor = "COMMON.ACCEPT.INAPP.PAYMENT",
                OpaqueDataToken = "opaque-token"
            });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AppointmentCheckInPaymentResponse>();
        Assert.NotNull(body);
        Assert.False(body!.Payment.Success);
        Assert.Equal("GATEWAY_REQUEST_FAILED", body.Payment.ErrorCode);

        var transaction = await db.AppointmentPaymentTransactions.SingleAsync(payment => payment.AppointmentId == seeded.AppointmentId);
        Assert.Equal(AppointmentPaymentStatus.Failed, transaction.Status);
        Assert.Equal("GATEWAY_REQUEST_FAILED", transaction.GatewayErrorCode);
        Assert.Equal("Payment gateway request failed", transaction.GatewayErrorMessage);
    }

    [Fact]
    public async Task CheckInPayment_MissingOpaqueData_ReturnsFieldSpecificValidationErrors()
    {
        using var factory = CreatePaymentConfiguredFactory(new FixedPaymentService(new PaymentResult { Success = true }));
        await EnsurePaymentFactoryDatabaseAsync(factory);

        using var client = CreateClientWithRole(factory, Roles.FrontDesk);
        using var response = await client.PostAsJsonAsync(
            $"/api/v1/appointments/{Guid.NewGuid():D}/check-in-payment",
            new AppointmentCheckInPaymentRequest());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(nameof(AppointmentCheckInPaymentRequest.OpaqueDataDescriptor), body, StringComparison.Ordinal);
        Assert.Contains(nameof(AppointmentCheckInPaymentRequest.OpaqueDataToken), body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckInPayment_WhenPaymentSucceeds_RecordsTransactionAndChecksIn()
    {
        var expectedTransactionId = new string('T', 120);
        var expectedAuthorizationCode = new string('A', 80);
        var gatewayTransactionId = $"  {new string('T', 130)}  ";
        var gatewayAuthorizationCode = $"  {new string('A', 90)}  ";
        using var factory = CreatePaymentConfiguredFactory(new FixedPaymentService(new PaymentResult
        {
            Success = true,
            TransactionId = gatewayTransactionId,
            AuthorizationCode = gatewayAuthorizationCode,
            Amount = 30m,
            ProcessedAt = DateTime.UtcNow
        }));
        await EnsurePaymentFactoryDatabaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var clinician = await db.Users.SingleAsync(user => user.Username == "integration-pt");
        var seeded = SeedAppointmentCase(
            db,
            clinician.Id,
            $"PAY-{Guid.NewGuid():N}",
            "Success",
            new DateTime(2026, 7, 5, 16, 0, 0, DateTimeKind.Utc),
            AppointmentStatus.Scheduled,
            payerInfoJson: """{"copayAmount":"30.00"}""");
        await db.SaveChangesAsync();

        using var client = CreateClientWithRole(factory, Roles.FrontDesk);
        using var response = await client.PostAsJsonAsync(
            $"/api/v1/appointments/{seeded.AppointmentId}/check-in-payment",
            new AppointmentCheckInPaymentRequest
            {
                OpaqueDataDescriptor = "COMMON.ACCEPT.INAPP.PAYMENT",
                OpaqueDataToken = "opaque-token"
            });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AppointmentCheckInPaymentResponse>();
        Assert.NotNull(body);
        Assert.True(body!.Payment.Success);
        Assert.Equal(expectedTransactionId, body.Payment.TransactionId);
        Assert.Equal(expectedAuthorizationCode, body.Payment.AuthorizationCode);
        Assert.Equal("Checked In", body.Appointment?.AppointmentStatus);
        Assert.False(body.Appointment?.CanRecordCopay);
        Assert.Equal("Copay paid", body.Appointment?.CopayStatusLabel);

        var transaction = await db.AppointmentPaymentTransactions.SingleAsync(payment => payment.AppointmentId == seeded.AppointmentId);
        Assert.Equal(AppointmentPaymentStatus.Succeeded, transaction.Status);
        Assert.Equal(expectedTransactionId, transaction.TransactionId);
        Assert.Equal(expectedAuthorizationCode, transaction.AuthorizationCode);
    }

    [Fact]
    public async Task CheckInPayment_WhenPaymentSucceedsWithoutRealTransactionId_RecordsFailureAndKeepsAppointmentScheduled()
    {
        using var factory = CreatePaymentConfiguredFactory(new FixedPaymentService(new PaymentResult
        {
            Success = true,
            TransactionId = "   ",
            AuthorizationCode = "  AUTH42  ",
            Amount = 30m,
            ProcessedAt = DateTime.UtcNow
        }));
        await EnsurePaymentFactoryDatabaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var clinician = await db.Users.SingleAsync(user => user.Username == "integration-pt");
        var seeded = SeedAppointmentCase(
            db,
            clinician.Id,
            $"PAY-{Guid.NewGuid():N}",
            "BlankTransaction",
            new DateTime(2026, 7, 5, 16, 30, 0, DateTimeKind.Utc),
            AppointmentStatus.Scheduled,
            payerInfoJson: """{"copayAmount":"30.00"}""");
        await db.SaveChangesAsync();

        using var client = CreateClientWithRole(factory, Roles.FrontDesk);
        using var response = await client.PostAsJsonAsync(
            $"/api/v1/appointments/{seeded.AppointmentId}/check-in-payment",
            new AppointmentCheckInPaymentRequest
            {
                OpaqueDataDescriptor = "COMMON.ACCEPT.INAPP.PAYMENT",
                OpaqueDataToken = "opaque-token"
            });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AppointmentCheckInPaymentResponse>();
        Assert.NotNull(body);
        Assert.False(body!.Payment.Success);
        Assert.Equal("GATEWAY_RESPONSE_INVALID", body.Payment.ErrorCode);
        Assert.Equal("AUTH42", body.Payment.AuthorizationCode);
        Assert.Equal("Scheduled", body.Appointment?.AppointmentStatus);
        Assert.True(body.Appointment?.CanRecordCopay);
        Assert.Null(body.Appointment?.SuccessfulPaymentTransactionId);

        var transaction = await db.AppointmentPaymentTransactions.SingleAsync(payment => payment.AppointmentId == seeded.AppointmentId);
        Assert.Equal(AppointmentPaymentStatus.Failed, transaction.Status);
        Assert.Null(transaction.TransactionId);
        Assert.Equal("AUTH42", transaction.AuthorizationCode);
        Assert.Equal("GATEWAY_RESPONSE_INVALID", transaction.GatewayErrorCode);
    }

    [Fact]
    public async Task AppointmentsOverview_IgnoresWhitespaceSuccessfulPaymentTransactionId()
    {
        using var factory = CreatePaymentConfiguredFactory(new FixedPaymentService(new PaymentResult { Success = true }));
        await EnsurePaymentFactoryDatabaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var clinician = await db.Users.SingleAsync(user => user.Username == "integration-pt");
        var seeded = SeedAppointmentCase(
            db,
            clinician.Id,
            $"PAY-{Guid.NewGuid():N}",
            "WhitespacePaid",
            new DateTime(2026, 7, 5, 16, 45, 0, DateTimeKind.Utc),
            AppointmentStatus.Scheduled,
            payerInfoJson: """{"copayAmount":"30.00"}""");
        db.AppointmentPaymentTransactions.Add(new AppointmentPaymentTransaction
        {
            AppointmentId = seeded.AppointmentId,
            PatientId = seeded.PatientId,
            Amount = 30m,
            Status = AppointmentPaymentStatus.Succeeded,
            TransactionId = "   ",
            Processor = "AuthorizeNet",
            CreatedAtUtc = DateTime.UtcNow,
            ProcessedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        using var client = CreateClientWithRole(factory, Roles.FrontDesk);
        using var overviewResponse = await client.GetAsync("/api/v1/appointments?startDate=2026-07-05&endDate=2026-07-05");

        Assert.Equal(HttpStatusCode.OK, overviewResponse.StatusCode);
        var overview = await overviewResponse.Content.ReadFromJsonAsync<AppointmentsOverviewResponse>();
        var appointment = Assert.Single(
            overview!.Appointments,
            item => item.Id == seeded.AppointmentId);
        Assert.True(appointment.CanRecordCopay);
        Assert.Equal("Copay due", appointment.CopayStatusLabel);
        Assert.Null(appointment.SuccessfulPaymentTransactionId);
    }

    [Fact]
    public async Task CheckInPayment_WhenConcurrentRequests_ChargesGatewayOnce()
    {
        var paymentService = new BlockingPaymentService();
        using var factory = CreatePaymentConfiguredFactory(paymentService);
        await EnsurePaymentFactoryDatabaseAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var clinician = await db.Users.SingleAsync(user => user.Username == "integration-pt");
        var seeded = SeedAppointmentCase(
            db,
            clinician.Id,
            $"PAY-{Guid.NewGuid():N}",
            "Concurrent",
            new DateTime(2026, 7, 5, 17, 0, 0, DateTimeKind.Utc),
            AppointmentStatus.Scheduled,
            payerInfoJson: """{"copayAmount":"30.00"}""");
        await db.SaveChangesAsync();

        using var client = CreateClientWithRole(factory, Roles.FrontDesk);
        var firstRequest = PostCheckInPaymentAsync(client, seeded.AppointmentId);
        await paymentService.WaitForFirstRequestAsync();
        var secondRequest = PostCheckInPaymentAsync(client, seeded.AppointmentId);
        paymentService.Release();

        using var firstResponse = await firstRequest;
        using var secondResponse = await secondRequest;

        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.Equal(1, paymentService.CallCount);

        var transactions = await db.AppointmentPaymentTransactions
            .Where(payment => payment.AppointmentId == seeded.AppointmentId)
            .ToListAsync();
        var transaction = Assert.Single(transactions);
        Assert.Equal(AppointmentPaymentStatus.Succeeded, transaction.Status);
        Assert.Equal("60123456789", transaction.TransactionId);
    }

    private static SeededAppointmentCase SeedAppointmentCase(
        ApplicationDbContext db,
        Guid clinicianId,
        string prefix,
        string suffix,
        DateTime startTimeUtc,
        AppointmentStatus appointmentStatus,
        NoteStatus? noteStatus = null,
        string? payerInfoJson = null)
    {
        var clinicId = db.Users.Local.Single(user => user.Id == clinicianId).ClinicId;
        var patient = new Patient
        {
            Id = Guid.NewGuid(),
            FirstName = prefix,
            LastName = suffix,
            DateOfBirth = new DateTime(1980, 1, 1),
            MedicalRecordNumber = $"{prefix[..12]}-{suffix}",
            PayerInfoJson = payerInfoJson ?? "{}",
            ClinicId = clinicId,
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = clinicianId,
            SyncState = SyncState.Pending
        };

        var appointment = new Appointment
        {
            Id = Guid.NewGuid(),
            PatientId = patient.Id,
            ClinicalId = clinicianId,
            StartTimeUtc = startTimeUtc,
            EndTimeUtc = startTimeUtc.AddMinutes(45),
            AppointmentType = AppointmentType.FollowUp,
            Status = appointmentStatus,
            ClinicId = clinicId,
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = clinicianId,
            SyncState = SyncState.Pending
        };

        db.Patients.Add(patient);
        db.Appointments.Add(appointment);

        Guid? noteId = null;
        if (noteStatus.HasValue)
        {
            noteId = Guid.NewGuid();
            db.ClinicalNotes.Add(new ClinicalNote
            {
                Id = noteId.Value,
                PatientId = patient.Id,
                AppointmentId = appointment.Id,
                NoteType = NoteType.Daily,
                NoteStatus = noteStatus.Value,
                ContentJson = "{}",
                CptCodesJson = "[]",
                DateOfService = startTimeUtc.Date,
                CreatedUtc = startTimeUtc,
                LastModifiedUtc = startTimeUtc,
                ModifiedByUserId = clinicianId,
                SyncState = SyncState.Pending,
                SignatureHash = noteStatus == NoteStatus.Signed ? "signed-pr12-note" : null,
                SignedUtc = noteStatus == NoteStatus.Signed ? startTimeUtc : null,
                SignedByUserId = noteStatus == NoteStatus.Signed ? clinicianId : null
            });
        }

        return new SeededAppointmentCase(appointment.Id, patient.Id, noteId, $"{patient.FirstName} {patient.LastName}");
    }

    private WebApplicationFactory<Program> CreatePaymentConfiguredFactory(IPaymentService paymentService) =>
        _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Integrations:Payments:Enabled"] = "true",
                    ["Integrations:Payments:Environment"] = "Sandbox",
                    ["Integrations:Payments:ApiLoginId"] = "test-login",
                    ["Integrations:Payments:TransactionKey"] = "test-transaction-key",
                    ["Integrations:Payments:ClientKey"] = "test-client-key"
                });
            });

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IPaymentService>();
                services.AddSingleton(paymentService);
            });
        });

    private static HttpClient CreateClientWithRole(WebApplicationFactory<Program> factory, string role)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Test-Role", role);
        return client;
    }

    private static Task<HttpResponseMessage> PostCheckInPaymentAsync(HttpClient client, Guid appointmentId) =>
        client.PostAsJsonAsync(
            $"/api/v1/appointments/{appointmentId}/check-in-payment",
            new AppointmentCheckInPaymentRequest
            {
                OpaqueDataDescriptor = "COMMON.ACCEPT.INAPP.PAYMENT",
                OpaqueDataToken = "opaque-token"
            });

    private static async Task EnsurePaymentFactoryDatabaseAsync(WebApplicationFactory<Program> factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.MigrateAsync();

        // Seed the deterministic PT/FrontDesk actors used by the test auth
        // headers, including their explicit clinic memberships.
        await PtDocApiFactory.SeedTestUsersAsync(db);
    }

    private sealed class FixedPaymentService(PaymentResult result) : IPaymentService
    {
        public Task<PaymentResult> ProcessPaymentAsync(PaymentRequest request, CancellationToken cancellationToken = default)
        {
            result.Amount ??= request.Amount;
            result.ProcessedAt = result.ProcessedAt == default ? DateTime.UtcNow : result.ProcessedAt;
            return Task.FromResult(result);
        }

        public Task<PaymentResult> RefundPaymentAsync(string transactionId, decimal amount, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PaymentResult
            {
                Success = true,
                TransactionId = transactionId,
                Amount = amount,
                ProcessedAt = DateTime.UtcNow
            });

        public Task<PaymentResult> GetTransactionDetailsAsync(string transactionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PaymentResult
            {
                Success = true,
                TransactionId = transactionId,
                ProcessedAt = DateTime.UtcNow
            });
    }

    private sealed class BlockingPaymentService : IPaymentService
    {
        private readonly TaskCompletionSource firstRequestStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseRequest =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int callCount;

        public int CallCount => Volatile.Read(ref callCount);

        public async Task<PaymentResult> ProcessPaymentAsync(PaymentRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref callCount);
            firstRequestStarted.TrySetResult();
            await releaseRequest.Task.WaitAsync(cancellationToken);

            return new PaymentResult
            {
                Success = true,
                TransactionId = "60123456789",
                AuthorizationCode = "AUTH42",
                Amount = request.Amount,
                ProcessedAt = DateTime.UtcNow
            };
        }

        public Task WaitForFirstRequestAsync() => firstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public void Release() => releaseRequest.TrySetResult();

        public Task<PaymentResult> RefundPaymentAsync(string transactionId, decimal amount, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PaymentResult
            {
                Success = true,
                TransactionId = transactionId,
                Amount = amount,
                ProcessedAt = DateTime.UtcNow
            });

        public Task<PaymentResult> GetTransactionDetailsAsync(string transactionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PaymentResult
            {
                Success = true,
                TransactionId = transactionId,
                ProcessedAt = DateTime.UtcNow
            });
    }

    private sealed class ThrowingPaymentService : IPaymentService
    {
        public Task<PaymentResult> ProcessPaymentAsync(PaymentRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Gateway transport failed.");

        public Task<PaymentResult> RefundPaymentAsync(string transactionId, decimal amount, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PaymentResult
            {
                Success = false,
                ErrorCode = "NOT_SUPPORTED",
                ErrorMessage = "Refunds are not supported by this test service.",
                Amount = amount,
                ProcessedAt = DateTime.UtcNow
            });

        public Task<PaymentResult> GetTransactionDetailsAsync(string transactionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PaymentResult
            {
                Success = false,
                ErrorCode = "NOT_SUPPORTED",
                ErrorMessage = "Transaction lookup is not supported by this test service.",
                TransactionId = transactionId,
                ProcessedAt = DateTime.UtcNow
            });
    }

    private sealed record SeededAppointmentCase(Guid AppointmentId, Guid PatientId, Guid? NoteId, string PatientName);
}
