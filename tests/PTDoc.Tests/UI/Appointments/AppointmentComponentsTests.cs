using System.Globalization;
using AngleSharp.Html.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using PTDoc.Application.Appointments;
using PTDoc.Application.DTOs;
using PTDoc.Application.Integrations;
using PTDoc.Core.Models;
using PTDoc.UI.Components.Appointments;

namespace PTDoc.Tests.UI.Appointments;

[Trait("Category", "CoreCi")]
public sealed class AppointmentComponentsTests : TestContext
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AppointmentType_UnavailablePersistedTypeRequiresExplicitReplacement(bool hasActiveCatalog)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var unavailableId = Guid.NewGuid();
        var activeId = Guid.NewGuid();
        NewAppointmentModal.AppointmentFormData? saved = null;
        var cut = RenderComponent<NewAppointmentModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.AvailableClinicians, [new() { Id = "clinician-1", Name = "Eligible PT" }])
            .Add(component => component.AvailableVisitTypes, hasActiveCatalog
                ? new[] { new NewAppointmentModal.VisitTypeOption { Id = activeId, Name = "Active custom visit", DurationMinutes = 30 } }
                : Array.Empty<NewAppointmentModal.VisitTypeOption>())
            .Add(component => component.InitialValues, new NewAppointmentModal.AppointmentFormData
            {
                PatientId = "patient-1",
                ClinicianId = "clinician-1",
                AppointmentType = "Retired custom visit",
                VisitTypeId = unavailableId,
                AppointmentDate = DateTime.Today,
                AppointmentTime = TimeSpan.FromHours(9),
                DurationMinutes = 45
            })
            .Add(component => component.OnSubmit, data =>
            {
                saved = data;
                return Task.FromResult(false);
            }));

        var unavailableOption = cut.Find($"#appointmentType option[value='{unavailableId}']");
        Assert.True(unavailableOption.HasAttribute("disabled"));
        Assert.Contains("Retired custom visit", unavailableOption.TextContent, StringComparison.Ordinal);
        cut.Find("form").Submit();
        Assert.Null(saved);
        Assert.Contains("Select a replacement before saving", cut.Markup, StringComparison.Ordinal);
        Assert.Equal("true", cut.Find("#appointmentType").GetAttribute("aria-invalid"));

        cut.Find("#appointmentType").Change(hasActiveCatalog ? activeId.ToString() : "Follow Up");
        cut.Find("form").Submit();
        cut.WaitForAssertion(() => Assert.NotNull(saved));
        Assert.Equal(hasActiveCatalog ? activeId : (Guid?)null, saved!.VisitTypeId);
        Assert.Equal(hasActiveCatalog ? "Active custom visit" : "Follow Up", saved.AppointmentType);
    }

    [Theory]
    [InlineData("Follow Up", "Follow-Up")]
    [InlineData("Follow-up", "Follow-Up")]
    [InlineData("Custom visit", "Custom visit")]
    public void AppointmentType_ResolvesLegacyNamesToPersistedOptions(string legacyName, string catalogName)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var id = Guid.NewGuid();
        var cut = RenderComponent<NewAppointmentModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.AvailableVisitTypes, new[]
            {
                new NewAppointmentModal.VisitTypeOption { Id = id, Name = catalogName, DurationMinutes = 45 }
            })
            .Add(component => component.InitialValues, new NewAppointmentModal.AppointmentFormData { AppointmentType = legacyName }));
        Assert.Equal(id.ToString(), cut.Find("#appointmentType").GetAttribute("value"));
    }

    [Fact]
    public void AppointmentType_PrefersExactCustomNameOverLegacyAlias()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var exactId = Guid.NewGuid();
        var cut = RenderComponent<NewAppointmentModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.AvailableVisitTypes, new[]
            {
                new NewAppointmentModal.VisitTypeOption { Id = Guid.NewGuid(), Name = "Follow-Up", DurationMinutes = 45 },
                new NewAppointmentModal.VisitTypeOption { Id = exactId, Name = "Follow Up", DurationMinutes = 30 }
            })
            .Add(component => component.InitialValues, new NewAppointmentModal.AppointmentFormData { AppointmentType = "Follow Up" }));
        Assert.Equal(exactId.ToString(), cut.Find("#appointmentType").GetAttribute("value"));
    }

    [Fact]
    public void NewAppointmentModal_CleansAccessibilityBeforeNotifyingParentOfClose()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var module = JSInterop.SetupModule("./_content/PTDoc.UI/js/modal.js");
        module.Mode = JSRuntimeMode.Loose;
        var closed = false;
        var cut = RenderComponent<NewAppointmentModal>(parameters => parameters
            .Add(value => value.IsOpen, true)
            .Add(value => value.IsOpenChanged, open =>
            {
                if (!open)
                {
                    Assert.NotEmpty(module.Invocations["unregisterEscapeHandler"]);
                    closed = true;
                }
            }));
        cut.WaitForAssertion(() => Assert.NotEmpty(module.Invocations["registerEscapeHandler"]));
        cut.Find(".btn-cancel").Click();
        cut.WaitForAssertion(() => Assert.True(closed));
    }

    [Theory]
    [InlineData(3, 8, 2)]
    [InlineData(11, 1, 1)]
    public void Scheduler_DisablesDstGapOrAmbiguousSlot_AndReturnsClinicWallTime(int month, int day, int disabledHour)
    {
        var clinicianId = Guid.NewGuid();
        AppointmentSlotSelection? selected = null;
        var date = new DateTime(2026, month, day);
        var cut = RenderComponent<ClinicianScheduler>(parameters => parameters
            .Add(value => value.SelectedDate, date)
            .Add(value => value.StartHour, 0).Add(value => value.EndHour, 4)
            .Add(value => value.DisplayTimeZone, TimeZoneInfo.FindSystemTimeZoneById("America/New_York"))
            .Add(value => value.Clinicians, new List<ClinicianSchedule> { new() { ClinicianId = clinicianId, Name = "Synthetic PT", IsSchedulable = true } })
            .Add(value => value.OnSlotSelected, slot => selected = slot));
        var slots = cut.FindAll(".appointment-slot");
        Assert.True(slots[disabledHour].HasAttribute("disabled"));
        slots[3].Click();
        Assert.NotNull(selected);
        Assert.Equal(clinicianId, selected!.ClinicianId);
        Assert.Equal(date, selected.Date);
        Assert.Equal(TimeSpan.FromHours(3), selected.Time);
        Assert.Contains("America/New_York", slots[3].GetAttribute("aria-label"));
    }

    [Theory]
    [InlineData(3, 8, 6, 60, 3, "50.0000%")]
    [InlineData(11, 1, 5, 120, 2, "25.0000%")]
    [InlineData(11, 1, 5, 60, 1, "0.0000%")]
    public void Scheduler_DstCardUsesClinicEndpointsAndDetailsKeepElapsedDuration(
        int month, int day, int startHourUtc, int elapsedMinutes, int endHourLocal, string expectedHeight)
    {
        var start = new DateTime(2026, month, day, startHourUtc, 30, 0, DateTimeKind.Utc);
        var clinicianId = Guid.NewGuid();
        AppointmentDetailViewModel? detail = null;
        var cut = RenderComponent<ClinicianScheduler>(parameters => parameters
            .Add(value => value.SelectedDate, start.Date)
            .Add(value => value.StartHour, 0)
            .Add(value => value.EndHour, 4)
            .Add(value => value.DisplayTimeZone, TimeZoneInfo.FindSystemTimeZoneById("America/New_York"))
            .Add(value => value.Clinicians, new List<ClinicianSchedule> { new() { ClinicianId = clinicianId } })
            .Add(value => value.Appointments, new List<AppointmentListItemResponse>
            {
                new() { Id = Guid.NewGuid(), ClinicianId = clinicianId, StartTimeUtc = start, EndTimeUtc = start.AddMinutes(elapsedMinutes) }
            })
            .Add(value => value.OnAppointmentSelected, appointment => detail = appointment));

        var card = cut.Find(".appointment-block");
        Assert.Equal($"top: 37.5000%; height: {expectedHeight};", card.GetAttribute("style"));
        Assert.Equal(endHourLocal == 1, card.ClassList.Contains("appointment-block--folded"));
        card.Click();
        Assert.NotNull(detail);
        Assert.Equal(new TimeOnly(1, 30), detail.StartTime);
        Assert.Equal(new TimeOnly(endHourLocal, 30), detail.EndTime);
        Assert.Equal(elapsedMinutes, detail.DurationMinutes);
    }

    [Fact]
    public void Scheduler_UsesStableClinicianIdsAndClinicZoneForSameNameColumns()
    {
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        var cut = RenderComponent<ClinicianScheduler>(parameters => parameters
            .Add(value => value.SelectedDate, new DateTime(2026, 11, 2))
            .Add(value => value.DisplayTimeZone, TimeZoneInfo.FindSystemTimeZoneById("America/New_York"))
            .Add(value => value.Clinicians, new List<ClinicianSchedule>
            {
                new() { ClinicianId = first, Name = "Same Name", IsSchedulable = true },
                new() { ClinicianId = second, Name = "Same Name", IsSchedulable = true }
            })
            .Add(value => value.Appointments, new List<AppointmentListItemResponse>
            {
                new() { Id = Guid.NewGuid(), ClinicianId = second, ClinicianName = "Same Name", PatientName = "Synthetic", StartTimeUtc = new(2026, 11, 2, 15, 0, 0, DateTimeKind.Utc), EndTimeUtc = new(2026, 11, 2, 15, 45, 0, DateTimeKind.Utc) }
            }));
        var columns = cut.FindAll(".clinician-column");
        Assert.Empty(columns[0].QuerySelectorAll(".appointment-block"));
        Assert.Single(columns[1].QuerySelectorAll(".appointment-block"));
        Assert.Contains("10:00 AM", columns[1].TextContent);
    }

    [Fact]
    public void AppointmentDetailModal_CheckedInAppointment_ShowsEnabledStartVisitOnly()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var requestedAction = string.Empty;

        var cut = RenderComponent<AppointmentDetailModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.Appointment, CreateAppointment(status: "Checked In"))
            .Add(component => component.OnActionRequested, action => requestedAction = action));

        Assert.Contains("Start Visit", cut.Markup, StringComparison.Ordinal);

        var startVisitButtons = cut.FindAll("button").Where(button => button.TextContent.Contains("Start Visit", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(startVisitButtons);
        Assert.All(startVisitButtons, button => Assert.False(button.HasAttribute("disabled")));
        Assert.DoesNotContain(cut.FindAll("button"), button => button.TextContent.Contains("Check In", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(cut.FindAll("button"), button => button.TextContent.Contains("Start Note", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(cut.FindAll("button"), button => button.TextContent.Contains("Send Reminder", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(cut.FindAll("button"), button => button.TextContent.Contains("Edit Appointment", StringComparison.OrdinalIgnoreCase));

        startVisitButtons[0].Click();

        Assert.Equal("start-visit", requestedAction);
    }

    [Fact]
    public void AppointmentDetailModal_NoteStartedAppointment_ShowsEnterVisitAction()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var requestedAction = string.Empty;

        var cut = RenderComponent<AppointmentDetailModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.Appointment, CreateAppointment(status: "Note Started"))
            .Add(component => component.OnActionRequested, action => requestedAction = action));

        var enterVisitButtons = cut.FindAll("button").Where(button => button.TextContent.Contains("Enter Visit", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(enterVisitButtons);
        Assert.All(enterVisitButtons, button => Assert.False(button.HasAttribute("disabled")));
        Assert.DoesNotContain(cut.FindAll("button"), button => button.TextContent.Contains("Send Reminder", StringComparison.OrdinalIgnoreCase));

        enterVisitButtons[0].Click();

        Assert.Equal("start-visit", requestedAction);
    }

    [Fact]
    public void AppointmentDetailModal_UsesVisitWorkflowStatusForPrimaryAction()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var requestedAction = string.Empty;

        var cut = RenderComponent<AppointmentDetailModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.Appointment, CreateAppointment(status: "Checked In", visitWorkflowStatus: "Note Started"))
            .Add(component => component.OnActionRequested, action => requestedAction = action));

        Assert.Contains("Note Started", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Start Visit", cut.Markup, StringComparison.Ordinal);

        var enterVisitButtons = cut.FindAll("button").Where(button => button.TextContent.Contains("Enter Visit", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(enterVisitButtons);
        Assert.All(enterVisitButtons, button => Assert.False(button.HasAttribute("disabled")));

        enterVisitButtons[0].Click();

        Assert.Equal("start-visit", requestedAction);
    }

    [Fact]
    public void AppointmentDetailModal_ScheduledAppointment_ShowsCheckInAction()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var requestedAction = string.Empty;

        var cut = RenderComponent<AppointmentDetailModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.Appointment, CreateAppointment(status: "Scheduled"))
            .Add(component => component.OnActionRequested, action => requestedAction = action));

        Assert.DoesNotContain(cut.FindAll("button"), button => button.TextContent.Contains("Start Visit", StringComparison.OrdinalIgnoreCase));

        var checkInButtons = cut.FindAll("button").Where(button => button.TextContent.Contains("Check In", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(checkInButtons);
        Assert.All(checkInButtons, button => Assert.False(button.HasAttribute("disabled")));

        checkInButtons[0].Click();

        Assert.Equal("check-in", requestedAction);
    }

    [Fact]
    public void AppointmentDetailModal_ShowsBillingAndDocumentReadiness()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;

        var cut = RenderComponent<AppointmentDetailModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.Appointment, CreateAppointment(status: "Completed")));

        Assert.Contains("Billing & Documents", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Copay not configured", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Intake complete", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Visit note missing", cut.Markup, StringComparison.Ordinal);

        var copayButton = Assert.Single(cut.FindAll("button"), button => button.TextContent.Contains("Record Copay", StringComparison.Ordinal));
        Assert.True(copayButton.HasAttribute("disabled"));
        Assert.Contains("Copay collection is not configured for this appointment.", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void AppointmentDetailModal_ScheduledAppointmentWithoutNote_RendersPendingClinicalDocument()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;

        var cut = RenderComponent<AppointmentDetailModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.Appointment, CreateAppointment(status: "Scheduled", notes: null)));

        Assert.Contains("Visit note pending", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Visit note missing", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void AppointmentDetailModal_UsesExplicitVisitNoteForClinicalDocumentReadiness()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;

        var cut = RenderComponent<AppointmentDetailModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.Appointment, CreateAppointment(
                status: "Completed",
                visitWorkflowStatus: "Completed",
                visitNoteId: Guid.NewGuid())));

        Assert.Contains("Visit note complete", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void AppointmentDetailModal_CopayAvailable_EnablesRecordCopayAction()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var requestedAction = string.Empty;

        var cut = RenderComponent<AppointmentDetailModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.Appointment, CreateAppointment(
                status: "Scheduled",
                canRecordCopay: true,
                copayStatusLabel: "Copay ready"))
            .Add(component => component.OnActionRequested, action => requestedAction = action));

        Assert.Contains("Copay ready", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Copay collection is not configured for this appointment.", cut.Markup, StringComparison.Ordinal);

        var copayButton = Assert.Single(cut.FindAll("button"), button => button.TextContent.Contains("Record Copay", StringComparison.Ordinal));
        Assert.False(copayButton.HasAttribute("disabled"));

        copayButton.Click();

        Assert.Equal("record-copay", requestedAction);
    }

    [Fact]
    public void AppointmentPaymentModal_InitializesAcceptUiWhenConfigurationArrivesAfterOpen()
    {
        var jsRuntime = new RecordingJsRuntime();
        Services.AddSingleton<IJSRuntime>(jsRuntime);

        var cut = RenderComponent<AppointmentPaymentModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.Appointment, CreateAppointment(status: "Scheduled", canRecordCopay: true, copayAmount: 30m)));

        Assert.Contains("Collect copay before check-in", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("lockBodyScroll", jsRuntime.Invocations);
        Assert.DoesNotContain("initialize", jsRuntime.Invocations);

        cut.SetParametersAndRender(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.Appointment, CreateAppointment(status: "Scheduled", canRecordCopay: true, copayAmount: 30m))
            .Add(component => component.Configuration, new PaymentClientConfigurationResponse
            {
                Enabled = true,
                Environment = "Sandbox",
                ApiLoginId = "login",
                ClientKey = "client-key"
            }));

        Assert.Contains("initialize", jsRuntime.Invocations);
    }

    [Fact]
    public void AppointmentPaymentModal_OpenWithoutAppointment_DoesNotInitializeModalInterop()
    {
        var jsRuntime = new RecordingJsRuntime();
        Services.AddSingleton<IJSRuntime>(jsRuntime);

        var cut = RenderComponent<AppointmentPaymentModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.Configuration, new PaymentClientConfigurationResponse
            {
                Enabled = true,
                Environment = "Sandbox",
                ApiLoginId = "login",
                ClientKey = "client-key"
            }));

        Assert.DoesNotContain("Collect copay before check-in", cut.Markup, StringComparison.Ordinal);
        Assert.Empty(jsRuntime.Invocations);
    }

    [Fact]
    public void AppointmentDetailModal_NullIntakeStatus_RendersNeutralDocumentBadge()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var appointment = CreateAppointment(status: "Scheduled", intakeStatus: null);

        var cut = RenderComponent<AppointmentDetailModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.Appointment, appointment));

        Assert.Contains("Intake pending", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("appointment-detail-modal__status-badge--neutral", cut.Markup, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Cancelled")]
    [InlineData("No Show")]
    [InlineData("Completed")]
    public void AppointmentDetailModal_ClosedAppointment_DisablesPrimaryActionWithReason(string status)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;

        var cut = RenderComponent<AppointmentDetailModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.Appointment, CreateAppointment(status: status))
            .Add(component => component.OnAppointmentTypeChanged, _ => Task.FromResult(true)));

        var primaryButtons = cut.FindAll("button").Where(button => button.TextContent.Contains("Start Visit", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(primaryButtons);
        var reasonId = primaryButtons[0].GetAttribute("aria-describedby");
        Assert.False(string.IsNullOrWhiteSpace(reasonId));
        var reason = cut.Find($"#{reasonId}");
        Assert.Contains("This appointment is closed and cannot be started.", reason.TextContent, StringComparison.Ordinal);

        Assert.All(primaryButtons, button =>
        {
            Assert.True(button.HasAttribute("disabled"));
            Assert.Equal(reasonId, button.GetAttribute("aria-describedby"));
        });

        Assert.DoesNotContain(cut.FindAll("button"), button => button.TextContent.Contains("Send Reminder", StringComparison.OrdinalIgnoreCase));

        var editButton = Assert.Single(cut.FindAll("button"), button => button.TextContent.Contains("Edit Appointment", StringComparison.Ordinal));
        Assert.True(editButton.HasAttribute("disabled"));
        Assert.Equal(reasonId, editButton.GetAttribute("aria-describedby"));
        Assert.True(cut.Find("#appointment-detail-type").HasAttribute("disabled"));
        Assert.True(cut.Find(".appointment-detail-modal__save-type").HasAttribute("disabled"));
        Assert.Contains("Closed appointments cannot be edited.", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void AppointmentDetailModal_EditAppointment_RequestsEditAction()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var requestedAction = string.Empty;

        var cut = RenderComponent<AppointmentDetailModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.Appointment, CreateAppointment(status: "Scheduled"))
            .Add(component => component.OnActionRequested, action => requestedAction = action));

        cut.FindAll("button")
            .First(button => button.TextContent.Contains("Edit Appointment", StringComparison.Ordinal))
            .Click();

        Assert.Equal("edit-appointment", requestedAction);
    }

    [Fact]
    public void AppointmentDetailModal_ShowsPrototypeVisitInformationAndSchedulingNote()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;

        var cut = RenderComponent<AppointmentDetailModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.Appointment, CreateAppointment(
                status: "Scheduled",
                progressNoteDueDate: new DateTime(2026, 5, 25),
                visitNumber: 4)));

        Assert.Contains("Progress Note Due", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("May 25, 2026", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Visit 4", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Appointment Notes", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Shoulder mobility follow-up.", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Alex Patient", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("PT-123456", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Tue, May 19, 2026", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("9:00 AM", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("45 minutes", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Scheduled", cut.Markup, StringComparison.Ordinal);
        Assert.Equal("Follow-up", Assert.IsAssignableFrom<IHtmlSelectElement>(cut.Find("#appointment-detail-type")).Value);
    }

    [Fact]
    public void AppointmentDetailModal_MissingVisitInformation_UsesNonMisleadingFallbacks()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;

        var cut = RenderComponent<AppointmentDetailModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.Appointment, CreateAppointment(status: "Scheduled", notes: null)));

        Assert.Equal(2, cut.FindAll(".appointment-detail-modal__visit-grid .appointment-detail-modal__field-value")
            .Count(element => element.TextContent.Contains("Not available", StringComparison.Ordinal)));
        Assert.Contains("Appointment notes are not available yet.", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void AppointmentDetailModal_AppointmentTypeEditor_UsesCatalogAndSavesSelection()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var requestedType = string.Empty;

        var cut = RenderComponent<AppointmentDetailModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.Appointment, CreateAppointment(status: "Scheduled"))
            .Add(component => component.OnAppointmentTypeChanged, type =>
            {
                requestedType = type;
                return Task.FromResult(true);
            }));

        var typeSelect = cut.Find("#appointment-detail-type");
        Assert.Equal(AppointmentTypeCatalog.All.Count, typeSelect.QuerySelectorAll("option").Length);
        Assert.Equal("Follow-up", Assert.IsAssignableFrom<IHtmlSelectElement>(typeSelect).Value);

        typeSelect.Change("Re-evaluation");
        cut.Find(".appointment-detail-modal__save-type").Click();

        Assert.Equal("Re-evaluation", requestedType);
        Assert.Contains("Appointment type updated.", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void AppointmentDetailModal_FailedAppointmentTypeUpdate_RestoresPersistedType()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;

        var cut = RenderComponent<AppointmentDetailModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.Appointment, CreateAppointment(status: "Scheduled"))
            .Add(component => component.OnAppointmentTypeChanged, _ => Task.FromResult(false)));

        cut.Find("#appointment-detail-type").Change("Discharge");
        cut.Find(".appointment-detail-modal__save-type").Click();

        Assert.Equal(
            "Follow-up",
            Assert.IsAssignableFrom<IHtmlSelectElement>(cut.Find("#appointment-detail-type")).Value);
        Assert.Contains("The previous type is still in effect.", cut.Markup, StringComparison.Ordinal);
        Assert.Equal("alert", cut.Find(".appointment-detail-modal__type-feedback--error").GetAttribute("role"));
    }

    [Theory]
    [InlineData("Initial Evaluation", "Evaluation Note")]
    [InlineData("Re-Evaluation", "Evaluation Note")]
    [InlineData("Discharge", "Discharge Note")]
    [InlineData("Follow Up", "Daily Treatment Note")]
    [InlineData("Wellness Visit", "Daily Treatment Note")]
    public void AppointmentsPage_ResolvesVisitNoteTypeFromAppointmentType(string appointmentType, string expectedNoteType)
    {
        Assert.Equal(expectedNoteType, AppointmentVisitNoteTypeResolver.Resolve(appointmentType));
    }

    [Theory]
    [InlineData("Initial Evaluation", "Evaluation Note", false)]
    [InlineData("Re-Evaluation", "Evaluation Note", false)]
    [InlineData("Discharge", "Discharge Note", false)]
    [InlineData("Follow Up", "Daily Treatment Note", true)]
    [InlineData("Wellness Visit", "Daily Treatment Note", true)]
    [InlineData("Unexpected Consult", "Daily Treatment Note", false)]
    public void AppointmentsPage_ResolvesVisitNoteIntentFromAppointmentType(
        string appointmentType,
        string expectedNoteType,
        bool expectedEvaluationFallback)
    {
        var result = AppointmentVisitNoteTypeResolver.ResolveIntent(appointmentType);

        Assert.Equal(expectedNoteType, result.WorkspaceNoteType);
        Assert.Equal(expectedEvaluationFallback, result.AllowEvaluationFallback);
        Assert.Equal(appointmentType == "Re-Evaluation", result.IsReEvaluation);
    }

    [Fact]
    public void NewAppointmentModal_EmptySubmit_ShowsInlineValidationAndDoesNotCallSubmit()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var submitCalled = false;

        var cut = RenderComponent<NewAppointmentModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.OnSubmit, _ =>
            {
                submitCalled = true;
                return Task.FromResult(true);
            }));

        cut.Find("form").Submit();

        Assert.False(submitCalled);
        Assert.Contains("Review required appointment details.", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Select a patient.", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Select an appointment type.", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Select a clinician.", cut.Markup, StringComparison.Ordinal);
        Assert.Equal("true", cut.Find("#patient").GetAttribute("aria-invalid"));
        Assert.Equal("true", cut.Find("#appointmentType").GetAttribute("aria-invalid"));
        Assert.Equal("true", cut.Find("#clinician").GetAttribute("aria-invalid"));
    }

    [Theory]
    [InlineData(35)]
    [InlineData(5)]
    [InlineData(120)]
    public void NewAppointmentModal_CustomVisitDuration_IsVisibleAndSubmitted(int minutes)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var typeId = Guid.NewGuid();
        NewAppointmentModal.AppointmentFormData? submitted = null;
        var cut = RenderComponent<NewAppointmentModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.AvailablePatients, new() { new() { Id = "patient-1", Name = "Synthetic Patient" } })
            .Add(component => component.AvailableClinicians, new() { new() { Id = "clinician-1", Name = "Synthetic PT" } })
            .Add(component => component.AvailableVisitTypes, new[]
            {
                new NewAppointmentModal.VisitTypeOption { Id = typeId, Name = "Custom visit", DurationMinutes = minutes }
            })
            .Add(component => component.OnSubmit, value =>
            {
                submitted = value;
                return Task.FromResult(false);
            }));

        cut.Find("#patient").Change("patient-1");
        cut.Find("#clinician").Change("clinician-1");
        cut.Find("#appointmentType").Change(typeId.ToString());
        Assert.Equal(minutes.ToString(CultureInfo.InvariantCulture), ((IHtmlSelectElement)cut.Find("#duration")).Value);
        cut.Find("form").Submit();
        Assert.NotNull(submitted);
        Assert.Equal(minutes, submitted.DurationMinutes);
        Assert.Equal(typeId, submitted.VisitTypeId);
        Assert.Equal(minutes.ToString(CultureInfo.InvariantCulture), ((IHtmlSelectElement)cut.Find("#duration")).Value);
    }

    [Fact]
    public void NewAppointmentModal_HistoricalCustomDuration_RemainsVisibleWithoutActiveType()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = RenderComponent<NewAppointmentModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.InitialValues, new() { DurationMinutes = 37 }));
        Assert.Equal("37", ((IHtmlSelectElement)cut.Find("#duration")).Value);
        cut.Find("#duration").Change("60");
        Assert.Equal("60", ((IHtmlSelectElement)cut.Find("#duration")).Value);
    }

    [Fact]
    public void NewAppointmentModal_WhenParentFails_KeepsModalOpenAndPreservesValues()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;

        var cut = RenderComponent<NewAppointmentModal>(parameters => parameters
            .Add(component => component.IsOpen, true)
            .Add(component => component.AvailablePatients, new List<NewAppointmentModal.PatientOption>
            {
                new() { Id = "patient-1", Name = "Alex Patient" }
            })
            .Add(component => component.AvailableClinicians, new List<NewAppointmentModal.ClinicianOption>
            {
                new() { Id = "clinician-1", Name = "Dr. Taylor" }
            })
            .Add(component => component.OnSubmit, _ => Task.FromResult(false)));

        cut.Find("#patient").Change("patient-1");
        cut.Find("#appointmentType").Change("Follow Up");
        cut.Find("#clinician").Change("clinician-1");
        cut.Find("#notes").Input("Keep this note");
        cut.Find("form").Submit();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Unable to save the appointment.", cut.Markup, StringComparison.Ordinal);
            Assert.NotEmpty(cut.FindAll(".modal-container"));
            Assert.Contains("Keep this note", cut.Markup, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void AppointmentFiltersPanel_ExposesExpandedAndControlsAttributes()
    {
        var cut = RenderComponent<AppointmentFiltersPanel>(parameters => parameters
            .Add(component => component.Filter, new AppointmentsFilter()));

        var appointmentTypeButton = cut.Find("button[aria-controls='appointment-type-filter-options']");
        Assert.Equal("false", appointmentTypeButton.GetAttribute("aria-expanded"));
        Assert.Equal("true", appointmentTypeButton.GetAttribute("aria-haspopup"));

        appointmentTypeButton.Click();

        appointmentTypeButton = cut.Find("button[aria-controls='appointment-type-filter-options']");
        Assert.Equal("true", appointmentTypeButton.GetAttribute("aria-expanded"));
        Assert.NotNull(cut.Find("#appointment-type-filter-options"));
    }

    [Fact]
    public void AppointmentsRightColumn_FilteredEmptyState_RendersClearFiltersAction()
    {
        var clearCalled = false;

        var cut = RenderComponent<AppointmentsRightColumn>(parameters => parameters
            .Add(component => component.ShowEmptyState, true)
            .Add(component => component.HasActiveFilters, true)
            .Add(component => component.EmptyStateTitle, "No appointments match the current filters")
            .Add(component => component.EmptyStateDescription, "Clear filters or adjust the selected date to view appointments.")
            .Add(component => component.OnClearFilters, () => { clearCalled = true; }));

        Assert.Contains("No appointments match the current filters", cut.Markup, StringComparison.Ordinal);

        cut.Find(".appointments-empty-state__action").Click();

        Assert.True(clearCalled);
    }

    [Fact]
    public void AppointmentsViewTabs_ExposeSelectedNavigationState()
    {
        var cut = RenderComponent<AppointmentsViewTabs>(parameters => parameters
            .Add(component => component.SelectedView, AppointmentsView.Week));

        var links = cut.FindAll(".tab-button");
        Assert.Null(links[0].GetAttribute("aria-current"));
        Assert.Equal("page", links[1].GetAttribute("aria-current"));
        Assert.Empty(cut.FindAll("[role='tab']"));
    }

    [Fact]
    public void AppointmentsViewTabs_WithoutCallback_RetainsHrefFallbacks()
    {
        var cut = RenderComponent<AppointmentsViewTabs>(parameters => parameters
            .Add(component => component.SelectedView, AppointmentsView.Today));

        var links = cut.FindAll(".tab-button");

        Assert.Equal("/appointments?dateRange=today", links[0].GetAttribute("href"));
        Assert.Equal("/appointments?dateRange=week", links[1].GetAttribute("href"));
        links[1].Click();
    }

    [Fact]
    public void AppointmentsViewTabs_Click_InvokesRouteBackedViewChange()
    {
        AppointmentsView? selectedView = null;
        var cut = RenderComponent<AppointmentsViewTabs>(parameters => parameters
            .Add(component => component.SelectedView, AppointmentsView.Today)
            .Add(component => component.OnViewChanged, view => selectedView = view));

        var weekView = cut.FindAll(".tab-button")
            .First(link => link.TextContent.Contains("Week View", StringComparison.Ordinal));

        Assert.Equal("/appointments?dateRange=week", weekView.GetAttribute("href"));

        weekView.Click();

        Assert.Equal(AppointmentsView.Week, selectedView);
    }

    [Fact]
    public void AppointmentsLeftColumn_WeekGrouping_ExposesExplicitPressedState()
    {
        var cut = RenderComponent<AppointmentsLeftColumn>(parameters => parameters
            .Add(component => component.SelectedView, AppointmentsView.Week)
            .Add(component => component.WeekGrouping, AppointmentsWeekGrouping.Day));

        var buttons = cut.FindAll(".week-grouping-control__button");

        Assert.Equal("false", buttons[0].GetAttribute("aria-pressed"));
        Assert.Equal("true", buttons[1].GetAttribute("aria-pressed"));
    }

    [Fact]
    public void AppointmentsLeftColumn_ClinicianSearchWithNoMatches_UsesMatchingEmptyState()
    {
        var cut = RenderComponent<AppointmentsLeftColumn>(parameters => parameters
            .Add(component => component.SelectedView, AppointmentsView.Week)
            .Add(component => component.ShowClinicianSelector, true)
            .Add(component => component.ClinicianOptions,
            [
                new WeekClinicianFilterOption { Id = Guid.NewGuid().ToString("D"), Name = "Taylor PT" }
            ]));

        cut.Find("#appointments-week-clinician-search").Input("No Match");

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("No matching clinicians", cut.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("No clinicians available", cut.Markup, StringComparison.Ordinal);
            Assert.True(cut.Find("#appointments-week-clinician-select").HasAttribute("disabled"));
        });
    }

    [Fact]
    public void AppointmentsDaySwitcher_WeekView_ShowsWeekRangeAndWeekNavigationLabels()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var nonUsCulture = CultureInfo.GetCultureInfo("fr-FR");
            CultureInfo.CurrentCulture = nonUsCulture;
            CultureInfo.CurrentUICulture = nonUsCulture;

            var cut = RenderComponent<AppointmentsDaySwitcher>(parameters => parameters
                .Add(component => component.SelectedDate, new DateTime(2026, 6, 9))
                .Add(component => component.SelectedView, AppointmentsView.Week));

            Assert.Contains("juin 7 - 13, 2026", cut.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("13/06/2026", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Week Schedule", cut.Markup, StringComparison.Ordinal);
            Assert.Equal("Previous week", cut.FindAll("button")[0].GetAttribute("aria-label"));
            Assert.Equal("Next week", cut.FindAll("button")[1].GetAttribute("aria-label"));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public void ClinicianScheduler_WeekView_RendersClinicianNameOnAppointmentCard()
    {
        var selectedDate = DateTime.Today;
        var localStart = selectedDate.AddHours(9);

        var cut = RenderComponent<ClinicianScheduler>(parameters => parameters
            .Add(component => component.SelectedDate, selectedDate)
            .Add(component => component.View, AppointmentsView.Week)
            .Add(component => component.WeekGrouping, AppointmentsWeekGrouping.Day)
            .Add(component => component.Clinicians, new List<ClinicianSchedule>
            {
                new() { Name = "Dr. Taylor", AppointmentCount = 1 }
            })
            .Add(component => component.Appointments, new List<AppointmentListItemResponse>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    PatientRecordId = Guid.NewGuid(),
                    PatientName = "Alex Patient",
                    MedicalRecordNumber = "PT-123456",
                    ClinicianId = Guid.NewGuid(),
                    ClinicianName = "Taylor",
                    StartTimeUtc = localStart.ToUniversalTime(),
                    EndTimeUtc = localStart.AddMinutes(45).ToUniversalTime(),
                    AppointmentType = "Follow Up",
                    AppointmentStatus = "Scheduled",
                    VisitWorkflowStatus = string.Empty,
                    IntakeStatus = "Completed",
                    Notes = "Follow up."
                }
            }));

        Assert.Contains("Alex Patient", cut.Markup, StringComparison.Ordinal);
        Assert.Equal("Dr. Taylor", cut.Find(".appointment-clinician").TextContent.Trim());
    }

    private static AppointmentDetailViewModel CreateAppointment(
        string status,
        string? visitWorkflowStatus = null,
        string? intakeStatus = "Completed",
        Guid? visitNoteId = null,
        bool canRecordCopay = false,
        string copayStatusLabel = "Copay not configured",
        decimal? copayAmount = null,
        DateTime? progressNoteDueDate = null,
        int? visitNumber = null,
        string? notes = "Shoulder mobility follow-up.")
    {
        return new AppointmentDetailViewModel
        {
            AppointmentId = Guid.NewGuid(),
            VisitNoteId = visitNoteId,
            PatientRecordId = Guid.NewGuid(),
            PatientName = "Alex Patient",
            PatientId = "PT-123456",
            ClinicianId = Guid.NewGuid().ToString(),
            ClinicianName = "Dr. Taylor",
            AppointmentDate = new DateTime(2026, 5, 19),
            StartTime = new TimeOnly(9, 0),
            DurationMinutes = 45,
            AppointmentType = "Follow Up",
            AppointmentStatus = status,
            VisitWorkflowStatus = visitWorkflowStatus ?? string.Empty,
            IntakeStatus = intakeStatus,
            CopayAmount = copayAmount,
            CanRecordCopay = canRecordCopay,
            CopayStatusLabel = copayStatusLabel,
            ProgressNoteDueDate = progressNoteDueDate,
            VisitNumber = visitNumber,
            Notes = notes ?? string.Empty
        };
    }

    private sealed class RecordingJsRuntime : IJSRuntime
    {
        public List<string> Invocations { get; } = new();

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            return InvokeAsync<TValue>(identifier, CancellationToken.None, args);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Invocations.Add(identifier);
            if (string.Equals(identifier, "import", StringComparison.Ordinal))
            {
                return new ValueTask<TValue>((TValue)(object)new RecordingJsObjectReference(Invocations));
            }

            return new ValueTask<TValue>(default(TValue)!);
        }
    }

    private sealed class RecordingJsObjectReference(List<string> invocations) : IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            return InvokeAsync<TValue>(identifier, CancellationToken.None, args);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            invocations.Add(identifier);
            return new ValueTask<TValue>(default(TValue)!);
        }

        public ValueTask DisposeAsync()
        {
            invocations.Add("module.dispose");
            return ValueTask.CompletedTask;
        }
    }
}
