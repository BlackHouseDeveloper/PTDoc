using System.Security.Claims;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PTDoc.Application.AI;
using PTDoc.Application.Compliance;
using PTDoc.Application.DTOs;
using PTDoc.Application.Integrations;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.Outcomes;
using PTDoc.Application.ReferenceData;
using PTDoc.Application.Services;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Outcomes;
using PTDoc.Infrastructure.ReferenceData;
using PTDoc.UI.Components.Notes.Models;
using PTDoc.UI.Services;
using Xunit;

namespace PTDoc.Tests.UI.Pages;

[Trait("Category", "CoreCi")]
public sealed class NoteWorkspacePageTests : TestContext
{
    private readonly TestAuthorizationContext authorization;

    public NoteWorkspacePageTests()
    {
        Services.AddLogging();
        Services.AddSingleton<IIntakeReferenceDataCatalogService, IntakeReferenceDataCatalogService>();
        Services.AddSingleton<IToastService, ToastService>();

        authorization = this.AddTestAuthorization();
        authorization.SetAuthorized("test-user");
        authorization.SetRoles(Roles.PT);
        authorization.SetPolicies(AuthorizationPolicies.HepRead);

        var integrationClient = new Mock<IIntegrationClientService>(MockBehavior.Strict);
        integrationClient
            .Setup(service => service.GetHepProgramsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<HepProgramResponse>());
        integrationClient
            .Setup(service => service.GetHepTrackingAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<HepTrackingObservationResponse>());
        Services.AddSingleton(integrationClient.Object);
    }

    [Fact]
    public async Task HandoffCannotOpenWhenAnEditArrivesDuringItsSave()
    {
        var handoffs = new Mock<INoteHandoffService>(MockBehavior.Strict);
        Services.AddSingleton(handoffs.Object);
        var (cut, notes, autosave, _) = RenderFailedSaveNavigationNote(enableHandoff: true);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saved = new TaskCompletionSource<NoteWorkspaceSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        notes.Setup(service => service.SaveDraftAsync(It.IsAny<NoteWorkspaceDraft>(), It.IsAny<CancellationToken>()))
            .Returns((NoteWorkspaceDraft _, CancellationToken _) => { started.TrySetResult(); return saved.Task; });
        await cut.InvokeAsync(autosave.MarkDirty);
        var open = cut.FindAll("button").Single(button => button.TextContent == "Send to clinician").ClickAsync(new MouseEventArgs());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cut.InvokeAsync(autosave.MarkDirty);
        saved.SetResult(new NoteWorkspaceSaveResult { Success = true, NoteId = Guid.Parse(cut.Instance.NoteId!), Status = NoteStatus.Draft });
        await open;
        Assert.Contains("Save the note successfully before sending it.", cut.Markup);
        Assert.Empty(cut.FindAll(".handoff-dialog"));
        handoffs.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EncounterIntake_LocksTypeSelectorAndResetsForAnotherNote(bool hasIntake)
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var nextNoteId = Guid.NewGuid();
        var patient = new Mock<IPatientService>();
        patient.Setup(value => value.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse { Id = patientId, FirstName = "Synthetic", LastName = "TypeLock" });
        var service = new Mock<INoteWorkspaceService>();
        TaskCompletionSource<NoteWorkspaceLoadResult>? delayedNext = null;
        NoteWorkspaceLoadResult Loaded(Guid id) => new()
        {
            Success = true,
            NoteId = id,
            LastModifiedUtc = DateTime.UtcNow,
            WorkspaceNoteType = "Evaluation Note",
            HasEncounterIntake = id == noteId && hasIntake,
            Payload = new NoteWorkspacePayload()
        };
        service.Setup(value => value.LoadAsync(patientId, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, Guid id, CancellationToken _) => id == nextNoteId && delayedNext is not null
                ? delayedNext.Task : Task.FromResult(Loaded(id)));
        Services.AddSingleton(patient.Object);
        Services.AddSingleton(service.Object);
        Services.AddSingleton(Mock.Of<IAiClinicalGenerationService>());
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton(new DraftAutosaveService());
        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString()).Add(component => component.NoteId, noteId.ToString()));
        cut.WaitForAssertion(() => Assert.Equal(hasIntake, cut.Find("[data-testid='note-type-select']").HasAttribute("disabled")));
        cut.SetParametersAndRender(parameters => parameters.Add(component => component.NoteId, noteId.ToString()));
        service.Verify(value => value.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()), Times.Once);
        if (hasIntake)
        {
            Assert.Contains("Note type is locked because an intake", cut.Markup);
            await cut.InvokeAsync(() => cut.FindComponent<global::PTDoc.UI.Components.Notes.NoteTypeContainer>()
                .Instance.NoteTypeChanged.InvokeAsync("Progress Note"));
            Assert.Equal("Evaluation Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value"));
            service.Verify(value => value.SaveDraftAsync(It.IsAny<NoteWorkspaceDraft>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        cut.SetParametersAndRender(parameters => parameters.Add(component => component.NoteId, nextNoteId.ToString()));
        cut.WaitForAssertion(() => Assert.False(cut.Find("[data-testid='note-type-select']").HasAttribute("disabled")));
        service.Verify(value => value.LoadAsync(patientId, nextNoteId, It.IsAny<CancellationToken>()), Times.Once);
        Assert.DoesNotContain("Note type is locked because an intake", cut.Markup);
        cut.SetParametersAndRender(parameters => parameters.Add(component => component.NoteId, noteId.ToString()));
        cut.WaitForAssertion(() => Assert.Equal(hasIntake, cut.Find("[data-testid='note-type-select']").HasAttribute("disabled")));
        service.Verify(value => value.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()), Times.Exactly(2));

        // A slow response for the previous route must not replace the current note's lock.
        delayedNext = new(TaskCreationOptions.RunContinuationsAsynchronously);
        cut.SetParametersAndRender(parameters => parameters.Add(component => component.NoteId, nextNoteId.ToString()));
        service.Verify(value => value.LoadAsync(patientId, nextNoteId, It.IsAny<CancellationToken>()), Times.Exactly(2));
        cut.SetParametersAndRender(parameters => parameters.Add(component => component.NoteId, noteId.ToString()));
        await cut.InvokeAsync(() => delayedNext.SetResult(Loaded(nextNoteId)));
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(hasIntake, cut.Find("[data-testid='note-type-select']").HasAttribute("disabled"));
            service.Verify(value => value.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()), Times.Exactly(3));
        });
    }

    [Fact]
    public void ReviewedEncounterIntake_ReplacesSubjectiveOnly_AfterExplicitAcceptance()
    {
        var authorization = this.AddTestAuthorization();
        authorization.SetAuthorized("synthetic-pt");
        authorization.SetRoles(Roles.PT);
        authorization.SetPolicies(AuthorizationPolicies.HepRead, AuthorizationPolicies.IntakeWrite);
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var service = new Mock<INoteWorkspaceService>();
        var patient = new Mock<IPatientService>();
        patient.Setup(value => value.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse { Id = patientId, FirstName = "Synthetic", LastName = "Review", DateOfBirth = new DateTime(1990, 1, 1) });
        service.Setup(value => value.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult
            {
                Success = true,
                NoteId = noteId,
                LastModifiedUtc = DateTime.UtcNow,
                Payload = new NoteWorkspacePayload
                {
                    Subjective = new SubjectiveVm { SelectedBodyPart = "Cervical", KnownCause = "Original cause" },
                    Objective = new ObjectiveVm { SelectedBodyPart = "Cervical", ClinicalObservationNotes = "Measured findings", Metrics = [new() { Name = "Flexion", BodyPart = "Cervical", Value = "44" }] },
                    Assessment = new AssessmentWorkspaceVm { AssessmentNarrative = "Accepted assessment" },
                    Plan = new PlanVm { HomeExerciseProgramNotes = "Accepted plan" },
                    StructuredPayload = new NoteWorkspaceV2Payload()
                }
            });
        service.Setup(value => value.GetEncounterEvaluationSeedAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceEvaluationSeedResult { Success = true, HasSeed = true, Payload = new NoteWorkspacePayload { Subjective = new SubjectiveVm { SelectedBodyPart = "Knee", KnownCause = "Current patient answer" }, StructuredPayload = new NoteWorkspaceV2Payload() } });
        NoteWorkspaceDraft? saved = null;
        service.Setup(value => value.SaveDraftAsync(It.IsAny<NoteWorkspaceDraft>(), It.IsAny<CancellationToken>()))
            .Callback<NoteWorkspaceDraft, CancellationToken>((value, _) => saved = value)
            .ReturnsAsync(new NoteWorkspaceSaveResult { Success = true, NoteId = noteId, LastModifiedUtc = DateTime.UtcNow.AddSeconds(1) });
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton(patient.Object);
        Services.AddSingleton(service.Object);
        Services.AddSingleton(Mock.Of<IAiClinicalGenerationService>());
        Services.AddSingleton(new DraftAutosaveService());
        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString()).Add(component => component.NoteId, noteId.ToString()));
        cut.WaitForAssertion(() => Assert.Contains("Original cause", cut.Markup));
        cut.FindAll("button").Single(button => button.TextContent == "Review submitted intake").Click();
        cut.WaitForAssertion(() => Assert.Contains("Replace subjective with reviewed intake", cut.Markup));
        Assert.Contains("Original cause", cut.Markup);
        Assert.Null(saved);
        cut.FindAll("button").Single(button => button.TextContent == "Replace subjective with reviewed intake").Click();
        cut.Find("button[aria-label='Save draft']").Click();
        cut.WaitForAssertion(() => Assert.NotNull(saved));
        Assert.Equal("Current patient answer", saved!.Payload.Subjective.KnownCause);
        Assert.Equal("Cervical", saved.Payload.Subjective.SelectedBodyPart);
        Assert.Equal("Cervical", saved.Payload.Objective.SelectedBodyPart);
        Assert.Equal("Cervical", Assert.Single(saved.Payload.Objective.Metrics).BodyPart);
        Assert.Equal("44", Assert.Single(saved.Payload.Objective.Metrics).Value);
        Assert.Equal("Measured findings", saved.Payload.Objective.ClinicalObservationNotes);
        Assert.Equal("Accepted assessment", saved.Payload.Assessment.AssessmentNarrative);
        Assert.Equal("Accepted plan", saved.Payload.Plan.HomeExerciseProgramNotes);
    }

    [Fact]
    public async Task FailedSaveNavigation_OffersStayAndExplicitDiscard_WithoutDisposalRetry()
    {
        var (cut, service, autosave, navigation) = RenderFailedSaveNavigationNote();
        var history = (FakeNavigationManager)navigation;
        await cut.InvokeAsync(() =>
        {
            autosave.MarkDirty();
            navigation.NavigateTo("/dashboard");
        });
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid='failed-save-navigation']")));
        cut.WaitForAssertion(() => Assert.Equal(NavigationState.Prevented, history.History.First().State));
        Assert.True(autosave.IsDirty);
        Assert.Contains("a save already sent may have reached the server", cut.Find("[data-testid='failed-save-navigation']").TextContent);
        Assert.Equal("Leave without retrying", cut.Find("[data-testid='failed-save-discard']").TextContent);

        await cut.InvokeAsync(() => cut.Find("[data-testid='failed-save-stay']").Click());
        Assert.Empty(cut.FindAll("[data-testid='failed-save-navigation']"));
        Assert.True(autosave.IsDirty);
        cut.WaitForAssertion(() => Assert.Equal(NavigationState.Prevented, history.History.First().State));

        await cut.InvokeAsync(() => navigation.NavigateTo("/dashboard"));
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid='failed-save-discard']")));
        await cut.InvokeAsync(() => cut.Find("[data-testid='failed-save-discard']").Click());
        cut.WaitForAssertion(() =>
        {
            Assert.EndsWith("/dashboard", navigation.Uri, StringComparison.Ordinal);
            Assert.False(autosave.IsDirty);
            Assert.Equal(NavigationState.Succeeded, ((FakeNavigationManager)navigation).History.First().State);
        });
        var savesBeforeDisposal = service.Invocations.Count(call => call.Method.Name == nameof(INoteWorkspaceService.SaveDraftAsync));
        cut.Dispose();
        Assert.Equal(savesBeforeDisposal, service.Invocations.Count(call => call.Method.Name == nameof(INoteWorkspaceService.SaveDraftAsync)));
    }

    [Fact]
    public async Task FailedSaveNavigation_RetryRequiresIncompleteConfirmationBeforeLeaving()
    {
        var (cut, service, autosave, navigation) = RenderFailedSaveNavigationNote();
        await cut.InvokeAsync(() =>
        {
            autosave.MarkDirty();
            navigation.NavigateTo("/dashboard");
        });
        cut.WaitForAssertion(() => Assert.False(cut.Find("[data-testid='failed-save-retry']").HasAttribute("disabled")));
        service.Setup(item => item.SaveDraftAsync(It.IsAny<NoteWorkspaceDraft>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceSaveResult { Success = true, NoteId = Guid.NewGuid(), Status = NoteStatus.Draft });
        // Await persistence and the visible-saving delay before checking the confirmation render.
        await cut.Find("[data-testid='failed-save-retry']").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid='incomplete-note-modal']")));
        Assert.False(navigation.Uri.EndsWith("/dashboard", StringComparison.Ordinal));
        Assert.False(autosave.IsDirty);
        await cut.Find("[data-testid='incomplete-note-continue']").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() =>
        {
            Assert.EndsWith("/dashboard", navigation.Uri, StringComparison.Ordinal);
            Assert.False(autosave.IsDirty);
            Assert.Equal(NavigationState.Succeeded, ((FakeNavigationManager)navigation).History.First().State);
        });
    }

    [Fact]
    public async Task FailedSaveNavigation_RetryThenStay_DoesNotNavigateWhenDelayedSaveCompletes()
    {
        var (cut, service, autosave, navigation) = RenderFailedSaveNavigationNote();
        await cut.InvokeAsync(() =>
        {
            autosave.MarkDirty();
            navigation.NavigateTo("/dashboard");
        });
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid='failed-save-retry']")));

        var saveStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var saveCompletion = new TaskCompletionSource<NoteWorkspaceSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Setup(item => item.SaveDraftAsync(It.IsAny<NoteWorkspaceDraft>(), It.IsAny<CancellationToken>()))
            .Returns((NoteWorkspaceDraft _, CancellationToken _) =>
            {
                saveStarted.TrySetResult(true);
                return saveCompletion.Task;
            });

        var retry = cut.Find("[data-testid='failed-save-retry']").ClickAsync(new MouseEventArgs());
        await saveStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await cut.InvokeAsync(() => cut.Find("[data-testid='failed-save-stay']").Click());
        saveCompletion.SetResult(new NoteWorkspaceSaveResult
        {
            Success = true,
            NoteId = Guid.NewGuid(),
            Status = NoteStatus.Draft
        });
        await retry;

        cut.WaitForAssertion(() =>
            Assert.False(navigation.Uri.EndsWith("/dashboard", StringComparison.Ordinal)));
        Assert.Empty(cut.FindAll("[data-testid='failed-save-navigation']"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedSaveNavigation_DiscardCancelsAndDrainsDelayedDirectSaveBeforeLeaving(bool committedAfterCancellation)
    {
        var patientId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);
        var directSaveStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var directSaveCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayedDirectSave = new TaskCompletionSource<NoteWorkspaceSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var saveAttempts = 0;

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Synthetic",
                LastName = "Fixture",
                DateOfBirth = new DateTime(1988, 1, 1)
            });
        noteWorkspaceService
            .Setup(service => service.GetEvaluationSeedAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceEvaluationSeedResult { Success = true, HasSeed = false });
        noteWorkspaceService
            .Setup(service => service.GetCarryForwardSeedAsync(patientId, "Progress Note", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceCarryForwardSeedResult { Success = true, HasSeed = false });
        noteWorkspaceService
            .Setup(service => service.SaveDraftAsync(It.IsAny<NoteWorkspaceDraft>(), It.IsAny<CancellationToken>()))
            .Returns((NoteWorkspaceDraft _, CancellationToken cancellationToken) =>
            {
                if (saveAttempts++ == 0)
                {
                    return Task.FromResult(new NoteWorkspaceSaveResult
                    {
                        Success = false,
                        ErrorMessage = "Synthetic save failure."
                    });
                }

                directSaveStarted.TrySetResult(true);
                cancellationToken.Register(() =>
                {
                    directSaveCancelled.TrySetResult(true);
                });
                return delayedDirectSave.Task;
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo($"/patient/{patientId}/new-note");
        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString()));
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid='footer-save']")));

        await cut.InvokeAsync(() => navigation.NavigateTo("/dashboard"));
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid='failed-save-retry']")));

        var retry = cut.Find("[data-testid='failed-save-retry']").ClickAsync(new MouseEventArgs());
        await directSaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var discard = cut.Find("[data-testid='failed-save-discard']").ClickAsync(new MouseEventArgs());
        await directSaveCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cut.WaitForAssertion(() => Assert.True(cut.Find("[data-testid='failed-save-stay']").HasAttribute("disabled")));
        Assert.False(navigation.Uri.EndsWith("/dashboard", StringComparison.Ordinal));
        // Cancellation cannot guarantee that the remote write did not commit.
        if (committedAfterCancellation)
            delayedDirectSave.SetResult(new NoteWorkspaceSaveResult { Success = true, NoteId = Guid.NewGuid(), Status = NoteStatus.Draft });
        else
            delayedDirectSave.SetCanceled();
        await Task.WhenAll(retry, discard);

        cut.WaitForAssertion(() =>
            Assert.EndsWith("/dashboard", navigation.Uri, StringComparison.Ordinal));
        Assert.Equal(2, saveAttempts);
        Assert.Empty(cut.FindAll("[data-testid='incomplete-note-modal']"));
    }

    private (IRenderedComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage> Cut,
        Mock<INoteWorkspaceService> Service, DraftAutosaveService Autosave, NavigationManager Navigation)
        RenderFailedSaveNavigationNote(bool enableHandoff = false)
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var patients = new Mock<IPatientService>(MockBehavior.Strict);
        patients.Setup(item => item.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse { Id = patientId, FirstName = "Synthetic", LastName = "Fixture", DateOfBirth = new DateTime(1988, 1, 1) });
        var notes = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        notes.Setup(item => item.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult
            {
                Success = true,
                NoteId = noteId,
                WorkspaceNoteType = "Evaluation Note",
                Status = NoteStatus.Draft,
                DateOfService = new DateTime(2026, 10, 26),
                Payload = new NoteWorkspacePayload
                {
                    WorkspaceNoteType = "Evaluation Note",
                    StructuredPayload = new NoteWorkspaceV2Payload { NoteType = NoteType.Evaluation },
                    Subjective = new SubjectiveVm(),
                    Objective = new ObjectiveVm(),
                    Assessment = new AssessmentWorkspaceVm(),
                    Plan = new PlanVm()
                }
            });
        notes.Setup(item => item.SaveDraftAsync(It.IsAny<NoteWorkspaceDraft>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceSaveResult { Success = false, ErrorMessage = "Synthetic save failure." });
        if (enableHandoff)
        {
            authorization.SetPolicies(AuthorizationPolicies.HepRead, AuthorizationPolicies.NoteWrite);
        }
        Services.AddAuthorizationCore();
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patients.Object);
        Services.AddSingleton(notes.Object);
        Services.AddSingleton(new Mock<IAiClinicalGenerationService>().Object);
        var autosave = new DraftAutosaveService();
        Services.AddSingleton(autosave);
        var navigation = Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo($"/patient/{patientId}/note/{noteId}");
        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString())
            .Add(component => component.NoteId, noteId.ToString()));
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid='footer-save']")));
        return (cut, notes, autosave, navigation);
    }

    [Fact]
    public void NewNotePage_AutoStartsEvaluation_WhenApplicableIntakeSeedExists()
    {
        var patientId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Taylor",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.GetEvaluationSeedAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceEvaluationSeedResult
            {
                Success = true,
                HasSeed = true,
                FromLockedSubmittedIntake = true,
                Payload = new NoteWorkspacePayload
                {
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Evaluation,
                        SeedContext = new WorkspaceSeedContextV2
                        {
                            Kind = WorkspaceSeedKind.IntakePrefill,
                            SourceIntakeId = Guid.NewGuid(),
                            FromLockedSubmittedIntake = true,
                            SourceReferenceDateUtc = new DateTime(2026, 4, 5, 12, 0, 0, DateTimeKind.Utc)
                        },
                        Subjective = new WorkspaceSubjectiveV2
                        {
                            Problems = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Pain" },
                            Locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Left knee" },
                            CurrentPainScore = 7,
                            CurrentLevelOfFunction = "Independent in home with rest breaks for prolonged walking.",
                            AssistiveDevice = new AssistiveDeviceDetailsV2
                            {
                                UsesAssistiveDevice = true,
                                Devices = ["cane"]
                            },
                            LivingSituation = ["lives-alone"],
                            OtherLivingSituation = "single-story-main-floor-bed-bath; Basement laundry",
                            Comorbidities = ["hypertension"],
                            Medications = [new MedicationEntryV2 { Name = "zestril-lisinopril" }]
                        },
                        Objective = new WorkspaceObjectiveV2
                        {
                            PrimaryBodyPart = BodyPart.Knee,
                            RecommendedOutcomeMeasures = ["LEFS"]
                        }
                    },
                    Subjective = new SubjectiveVm
                    {
                        Problems = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Pain" },
                        Locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Left knee" },
                        CurrentPainScore = 7,
                        CurrentLevelOfFunction = "Independent in home with rest breaks for prolonged walking."
                    },
                    Objective = new ObjectiveVm
                    {
                        RecommendedOutcomeMeasures = ["LEFS"]
                    }
                }
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString()));

        cut.WaitForAssertion(() =>
        {
            var noteTypeSelect = cut.Find("[data-testid='note-type-select']");
            Assert.Equal("Evaluation Note", noteTypeSelect.GetAttribute("value"));
            Assert.Single(cut.FindAll("[data-testid='soap-tab-interventions']"));
            Assert.Contains("Started a new Evaluation note with the latest submitted intake prefill.", cut.Markup, StringComparison.Ordinal);
            Assert.Equal("7", cut.Find("#q3-current").GetAttribute("value"));
            Assert.Contains("Submitted intake", cut.Find("[data-testid='note-workspace-seed-source']").TextContent, StringComparison.Ordinal);
            Assert.Contains("Editable draft", cut.Find("[data-testid='note-workspace-seed-state']").TextContent, StringComparison.Ordinal);
            Assert.Contains("Assistive device: Cane", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Living: Lives alone", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Home layout: Single-Story Home: Bedroom and bathroom on main floor", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Other living/home: Basement laundry", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Comorbidity: Hypertension (High Blood Pressure)", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Medication: Zestril / Lisinopril", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Outcome measure: LEFS", cut.Markup, StringComparison.Ordinal);
            Assert.Equal(
                "Independent in home with rest breaks for prolonged walking.",
                cut.Find("#current-level-of-function").GetAttribute("value"));
        });

        noteWorkspaceService.Verify(service => service.GetEvaluationSeedAsync(patientId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void ExistingDischargeNote_DoesNotRenderInterventionsTab()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Strict);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Drew",
                LastName = "Discharge",
                DateOfBirth = new DateTime(1980, 6, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult
            {
                Success = true,
                NoteId = noteId,
                WorkspaceNoteType = "Discharge Note",
                DateOfService = new DateTime(2026, 4, 18),
                Status = NoteStatus.Draft,
                Payload = new NoteWorkspacePayload
                {
                    WorkspaceNoteType = "Discharge Note",
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Discharge
                    },
                    Subjective = new SubjectiveVm(),
                    Objective = new ObjectiveVm(),
                    Assessment = new AssessmentWorkspaceVm(),
                    Plan = new PlanVm(),
                    DailyTreatment = new DailyTreatmentVm(),
                    DischargeSubjective = new DischargeSubjectiveVm()
                }
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString())
            .Add(component => component.NoteId, noteId.ToString()));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Discharge Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value"));
            Assert.Empty(cut.FindAll("[data-testid='soap-tab-interventions']"));
        });

        noteWorkspaceService.Verify(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void ExistingEvaluationNote_InterventionsRoute_RendersEvaluationInterventionsTab()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Strict);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Eva",
                LastName = "Evaluation",
                DateOfBirth = new DateTime(1984, 2, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult
            {
                Success = true,
                NoteId = noteId,
                WorkspaceNoteType = "Evaluation Note",
                DateOfService = new DateTime(2026, 4, 18),
                Status = NoteStatus.Draft,
                Payload = new NoteWorkspacePayload
                {
                    WorkspaceNoteType = "Evaluation Note",
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Evaluation
                    },
                    Subjective = new SubjectiveVm(),
                    Objective = new ObjectiveVm(),
                    Assessment = new AssessmentWorkspaceVm(),
                    Plan = new PlanVm(),
                    BillingSettings = new BillingModifierSettingsVm()
                }
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        Services.GetRequiredService<NavigationManager>().NavigateTo($"/patient/{patientId}/note/{noteId}?section=interventions");

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString())
            .Add(component => component.NoteId, noteId.ToString()));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Evaluation Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value"));
            Assert.Single(cut.FindAll("[data-testid='soap-tab-interventions']"));
            Assert.NotEmpty(cut.FindAll("[data-testid='evaluation-interventions-section']"));
            Assert.NotEmpty(cut.FindAll("[data-testid='evaluation-cpt-card']"));
        });

        noteWorkspaceService.Verify(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void NewNotePage_SeededEvaluation_RendersCanonicalSuggestedOutcomeChipsOnObjectiveTab()
    {
        var patientId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Jamie",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.GetEvaluationSeedAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceEvaluationSeedResult
            {
                Success = true,
                HasSeed = true,
                FromLockedSubmittedIntake = true,
                Payload = new NoteWorkspacePayload
                {
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Evaluation,
                        SeedContext = new WorkspaceSeedContextV2
                        {
                            Kind = WorkspaceSeedKind.IntakePrefill,
                            SourceIntakeId = Guid.NewGuid(),
                            FromLockedSubmittedIntake = true,
                            SourceReferenceDateUtc = new DateTime(2026, 4, 5, 12, 0, 0, DateTimeKind.Utc)
                        },
                        Objective = new WorkspaceObjectiveV2
                        {
                            PrimaryBodyPart = BodyPart.Shoulder,
                            RecommendedOutcomeMeasures = ["QuickDASH", "NPRS"]
                        }
                    },
                    Subjective = new SubjectiveVm(),
                    Objective = new ObjectiveVm
                    {
                        SelectedBodyPart = BodyPart.Shoulder.ToString(),
                        RecommendedOutcomeMeasures = ["QuickDASH", "NPRS"]
                    }
                }
            });

        noteWorkspaceService
            .Setup(service => service.GetBodyRegionCatalogAsync(BodyPart.Shoulder, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BodyRegionCatalog
            {
                BodyPart = BodyPart.Shoulder,
                OutcomeMeasureOptions =
                [
                    "DASH - Disabilities of the Arm, Shoulder and Hand",
                    "QuickDASH - Quick Disabilities of the Arm, Shoulder and Hand",
                    "NPRS - Numeric Pain Rating Scale",
                    "PSFS - Patient-Specific Functional Scale"
                ]
            });

        Services.AddAuthorizationCore();
        Services.AddLogging();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString()));

        cut.WaitForAssertion(() => Assert.Equal("Evaluation Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value")));

        cut.Find("[data-testid='footer-next']").Click();
        cut.WaitForAssertion(() => Assert.Contains("Required documentation is incomplete", cut.Find("[data-testid='incomplete-note-modal']").TextContent, StringComparison.Ordinal));
        cut.Find("[data-testid='incomplete-note-continue']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Suggested from Intake", cut.Markup, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("QuickDASH", cut.Markup, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("NPRS", cut.Markup, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("VAS", cut.Markup, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void NewNotePage_AppliesSignedCarryForward_ForDefaultProgressNote_WhenNoEvaluationSeedExists()
    {
        var patientId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Jordan",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.GetEvaluationSeedAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceEvaluationSeedResult
            {
                Success = true,
                HasSeed = false
            });

        noteWorkspaceService
            .Setup(service => service.GetCarryForwardSeedAsync(patientId, "Progress Note", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceCarryForwardSeedResult
            {
                Success = true,
                HasSeed = false
            });

        noteWorkspaceService
            .Setup(service => service.GetCarryForwardSeedAsync(patientId, "Progress Note", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceCarryForwardSeedResult
            {
                Success = true,
                HasSeed = true,
                SourceNoteType = "Evaluation Note",
                SourceNoteDateOfService = new DateTime(2026, 4, 1),
                Payload = new NoteWorkspacePayload
                {
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.ProgressNote,
                        SeedContext = new WorkspaceSeedContextV2
                        {
                            Kind = WorkspaceSeedKind.SignedCarryForward,
                            SourceNoteId = Guid.NewGuid(),
                            SourceNoteType = NoteType.Evaluation,
                            SourceReferenceDateUtc = new DateTime(2026, 4, 1)
                        },
                        Subjective = new WorkspaceSubjectiveV2
                        {
                            CurrentPainScore = 4,
                            Medications = [new MedicationEntryV2 { Name = "Ibuprofen" }]
                        },
                        Objective = new WorkspaceObjectiveV2
                        {
                            PrimaryBodyPart = BodyPart.Knee,
                            RecommendedOutcomeMeasures = ["LEFS"]
                        }
                    },
                    Subjective = new SubjectiveVm
                    {
                        CurrentPainScore = 4,
                        TakingMedications = true,
                        MedicationDetails = "Ibuprofen"
                    },
                    Objective = new ObjectiveVm
                    {
                        SelectedBodyPart = BodyPart.Knee.ToString(),
                        RecommendedOutcomeMeasures = ["LEFS"]
                    }
                }
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString()));

        cut.WaitForAssertion(() =>
        {
            var noteTypeSelect = cut.Find("[data-testid='note-type-select']");
            Assert.Equal("Progress Note", noteTypeSelect.GetAttribute("value"));
            Assert.Single(cut.FindAll("[data-testid='soap-tab-interventions']"));
            Assert.Contains("Started a new Progress Note with carry-forward from the latest signed Evaluation Note.", cut.Markup, StringComparison.Ordinal);
            Assert.Equal("4", cut.Find("#progress-current-pain").GetAttribute("value"));
            Assert.Contains("Signed Evaluation Note", cut.Find("[data-testid='note-workspace-seed-source']").TextContent, StringComparison.Ordinal);
            Assert.Contains("Medication: Ibuprofen", cut.Markup, StringComparison.Ordinal);
        });

        noteWorkspaceService.Verify(service => service.GetEvaluationSeedAsync(patientId, It.IsAny<CancellationToken>()), Times.Once);
        noteWorkspaceService.Verify(service => service.GetCarryForwardSeedAsync(patientId, "Progress Note", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void NewNotePage_ShowsMedicationFallbackChip_WhenSeedOnlyFlagsTakingMedications()
    {
        var patientId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Jordan",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.GetEvaluationSeedAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceEvaluationSeedResult
            {
                Success = true,
                HasSeed = true,
                FromLockedSubmittedIntake = true,
                Payload = new NoteWorkspacePayload
                {
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Evaluation,
                        SeedContext = new WorkspaceSeedContextV2
                        {
                            Kind = WorkspaceSeedKind.IntakePrefill,
                            SourceIntakeId = Guid.NewGuid(),
                            FromLockedSubmittedIntake = true,
                            SourceReferenceDateUtc = new DateTime(2026, 4, 5, 12, 0, 0, DateTimeKind.Utc)
                        },
                        Subjective = new WorkspaceSubjectiveV2
                        {
                            TakingMedications = true
                        }
                    },
                    Subjective = new SubjectiveVm
                    {
                        TakingMedications = true
                    },
                    Objective = new ObjectiveVm()
                }
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString()));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Taking medications", cut.Markup, StringComparison.Ordinal);
        });

        noteWorkspaceService.Verify(service => service.GetEvaluationSeedAsync(patientId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void NewNotePage_AppliesSignedCarryForward_ForPtaDefaultDailyNote()
    {
        var patientId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Casey",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.GetCarryForwardSeedAsync(patientId, "Daily Treatment Note", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceCarryForwardSeedResult
            {
                Success = true,
                HasSeed = true,
                SourceNoteType = "Progress Note",
                SourceNoteDateOfService = new DateTime(2026, 4, 2),
                Payload = new NoteWorkspacePayload
                {
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Daily,
                        SeedContext = new WorkspaceSeedContextV2
                        {
                            Kind = WorkspaceSeedKind.SignedCarryForward,
                            SourceNoteId = Guid.NewGuid(),
                            SourceNoteType = NoteType.ProgressNote,
                            SourceReferenceDateUtc = new DateTime(2026, 4, 2)
                        },
                        Subjective = new WorkspaceSubjectiveV2
                        {
                            CurrentPainScore = 0,
                            Locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Right shoulder" }
                        }
                    },
                    Subjective = new SubjectiveVm
                    {
                        CurrentPainScore = 0,
                        Locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Right shoulder" }
                    }
                }
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PTA));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString()));

        cut.WaitForAssertion(() =>
        {
            var noteTypeSelect = cut.Find("[data-testid='note-type-select']");
            Assert.Equal("Daily Treatment Note", noteTypeSelect.GetAttribute("value"));
            Assert.Single(cut.FindAll("[data-testid='soap-tab-interventions']"));
            Assert.Contains("Started a new Daily Treatment Note with carry-forward from the latest signed Progress Note.", cut.Markup, StringComparison.Ordinal);
            Assert.Equal(string.Empty, cut.Find("#daily-current-pain").GetAttribute("value"));
            Assert.False(cut.Find("#daily-current-pain").HasAttribute("disabled"));
            Assert.Contains("Signed Progress Note", cut.Find("[data-testid='note-workspace-seed-source']").TextContent, StringComparison.Ordinal);
        });

        noteWorkspaceService.Verify(service => service.GetEvaluationSeedAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        noteWorkspaceService.Verify(service => service.GetCarryForwardSeedAsync(patientId, "Daily Treatment Note", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void ExistingDailyNote_LoadsPersistedDailyTreatmentFields()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Riley",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult
            {
                Success = true,
                NoteId = noteId,
                WorkspaceNoteType = "Daily Treatment Note",
                DateOfService = new DateTime(2026, 4, 9),
                Status = NoteStatus.Draft,
                Payload = new NoteWorkspacePayload
                {
                    WorkspaceNoteType = "Daily Treatment Note",
                    DailyTreatment = new DailyTreatmentVm
                    {
                        ResponseToTreatment = "Tolerated gait training without symptom flare."
                    },
                    Plan = new PlanVm
                    {
                        TreatmentFrequency = "2x/week",
                        TreatmentDuration = "6 weeks",
                        HomeExerciseProgramNotes = "Continue HEP."
                    }
                }
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        Services.GetRequiredService<NavigationManager>().NavigateTo($"/patient/{patientId}/note/{noteId}?section=interventions");

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString())
            .Add(component => component.NoteId, noteId.ToString()));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Daily Treatment Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value"));
            var responseField = cut.Find("#daily-response-to-treatment");
            Assert.True(
                string.Equals("Tolerated gait training without symptom flare.", responseField.GetAttribute("value"), StringComparison.Ordinal) ||
                string.Equals("Tolerated gait training without symptom flare.", responseField.TextContent, StringComparison.Ordinal),
                "Expected persisted response-to-treatment text to render in the Daily/Progress Interventions field.");
        });

        noteWorkspaceService.Verify(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void AppointmentDailyFallback_WithSignedCarryForward_KeepsDailyTreatmentNote()
    {
        var patientId = Guid.NewGuid();
        var appointmentId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Jordan",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.GetCarryForwardSeedAsync(patientId, "Daily Treatment Note", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceCarryForwardSeedResult
            {
                Success = true,
                HasSeed = true,
                SourceNoteType = "Progress Note",
                SourceNoteDateOfService = new DateTime(2026, 4, 2),
                Payload = new NoteWorkspacePayload
                {
                    WorkspaceNoteType = "Daily Treatment Note",
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Daily,
                        SeedContext = new WorkspaceSeedContextV2
                        {
                            Kind = WorkspaceSeedKind.SignedCarryForward,
                            SourceNoteId = Guid.NewGuid(),
                            SourceNoteType = NoteType.ProgressNote,
                            SourceReferenceDateUtc = new DateTime(2026, 4, 2)
                        }
                    },
                    Subjective = new SubjectiveVm
                    {
                        CurrentPainScore = 2
                    }
                }
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"/patient/{patientId}/new-note?noteType=Daily%20Treatment%20Note"
            + $"&appointmentId={appointmentId:D}&allowEvaluationFallback=true");

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString()));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Daily Treatment Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value"));
            Assert.Contains("Started a new Daily Treatment Note with carry-forward from the latest signed Progress Note.", cut.Markup, StringComparison.Ordinal);
        });

        noteWorkspaceService.Verify(service => service.GetCarryForwardSeedAsync(patientId, "Daily Treatment Note", It.IsAny<CancellationToken>()), Times.Once);
        noteWorkspaceService.Verify(service => service.GetEvaluationSeedAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void ReEvaluationAppointment_SavesAsEvaluationWithoutStandaloneIntakePrefill()
    {
        var patientId = Guid.NewGuid();
        var appointmentId = Guid.NewGuid();
        var patients = new Mock<IPatientService>(MockBehavior.Strict);
        patients.Setup(p => p.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse { Id = patientId, FirstName = "Synthetic", LastName = "Return" });
        var notes = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        notes.Setup(s => s.GetReEvaluationComparisonAsync(patientId, It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReEvaluationComparison(
                new SignedVisitSummary(Guid.NewGuid(), NoteType.Evaluation, new DateTime(2026, 3, 1),
                    "Synthetic baseline", null, null, [], [], ["Knee flexion 80 degrees"]),
                new SignedVisitSummary(Guid.NewGuid(), NoteType.Daily, new DateTime(2026, 3, 8),
                    null, "Synthetic prior response", null, [], [], [])));
        notes.Setup(s => s.SaveDraftAsync(It.IsAny<NoteWorkspaceDraft>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceSaveResult { Success = true, NoteId = Guid.NewGuid(), Status = NoteStatus.Draft });
        Services.AddAuthorizationCore();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patients.Object);
        Services.AddSingleton(notes.Object);
        Services.AddSingleton(Mock.Of<IAiClinicalGenerationService>());
        Services.AddSingleton(new DraftAutosaveService());
        Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"/patient/{patientId}/new-note?noteType=Evaluation%20Note&appointmentId={appointmentId:D}&isReEvaluation=true");

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(p =>
            p.Add(c => c.PatientId, patientId.ToString()));
        cut.WaitForAssertion(() => Assert.Contains("Re-evaluation", cut.Markup));
        var comparison = cut.Find("[data-testid='re-evaluation-comparison']");
        Assert.Contains("Evaluation baseline", comparison.TextContent);
        Assert.Contains("Synthetic baseline", comparison.TextContent);
        Assert.Contains("Knee flexion 80 degrees", comparison.TextContent);
        Assert.Contains("Prior status", comparison.TextContent);
        Assert.Contains("Synthetic prior response", comparison.TextContent);
        Assert.Empty(comparison.QuerySelectorAll("input, textarea, select, [contenteditable]"));
        cut.Find("[data-testid='footer-save']").Click();
        cut.WaitForAssertion(() => notes.Verify(s => s.SaveDraftAsync(It.Is<NoteWorkspaceDraft>(d =>
            d.IsReEvaluation && d.AppointmentId == appointmentId && d.WorkspaceNoteType == "Evaluation Note" &&
            string.IsNullOrEmpty(d.Payload.Assessment.AssessmentNarrative) &&
            string.IsNullOrEmpty(d.Payload.DailyTreatment.ResponseToTreatment)),
            It.IsAny<CancellationToken>()), Times.Once));
        notes.Verify(s => s.GetEvaluationSeedAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        notes.Verify(s => s.GetCarryForwardSeedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void AppointmentDailyFallback_WithoutCarryForward_UsesEvaluationSeedAndPreservesAppointmentContext()
    {
        var patientId = Guid.NewGuid();
        var appointmentId = Guid.NewGuid();
        var savedNoteId = Guid.NewGuid();
        var dateOfService = new DateTime(2026, 4, 9);
        var savedDrafts = new List<NoteWorkspaceDraft>();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Casey",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.GetCarryForwardSeedAsync(patientId, "Daily Treatment Note", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceCarryForwardSeedResult
            {
                Success = true,
                HasSeed = false
            });

        noteWorkspaceService
            .Setup(service => service.GetEvaluationSeedAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceEvaluationSeedResult
            {
                Success = true,
                HasSeed = true,
                FromLockedSubmittedIntake = true,
                Payload = new NoteWorkspacePayload
                {
                    WorkspaceNoteType = "Evaluation Note",
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Evaluation,
                        SeedContext = new WorkspaceSeedContextV2
                        {
                            Kind = WorkspaceSeedKind.IntakePrefill,
                            SourceIntakeId = Guid.NewGuid(),
                            FromLockedSubmittedIntake = true,
                            SourceReferenceDateUtc = new DateTime(2026, 4, 8, 12, 0, 0, DateTimeKind.Utc)
                        }
                    },
                    Subjective = new SubjectiveVm
                    {
                        CurrentPainScore = 6,
                        CurrentLevelOfFunction = "Limited walking tolerance."
                    }
                }
            });

        noteWorkspaceService
            .Setup(service => service.SaveDraftAsync(It.IsAny<NoteWorkspaceDraft>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((NoteWorkspaceDraft draft, CancellationToken _) =>
            {
                savedDrafts.Add(draft);
                return new NoteWorkspaceSaveResult
                {
                    Success = true,
                    NoteId = savedNoteId,
                    Status = NoteStatus.Draft
                };
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"/patient/{patientId}/new-note?noteType=Daily%20Treatment%20Note"
            + $"&appointmentId={appointmentId:D}"
            + $"&dateOfService={dateOfService.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}"
            + "&allowEvaluationFallback=true");

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString()));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Evaluation Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value"));
            Assert.Contains("Started a new Evaluation note from this appointment with the latest submitted intake prefill.", cut.Markup, StringComparison.Ordinal);
        });

        cut.Find("[data-testid='footer-save']").Click();

        cut.WaitForAssertion(() =>
        {
            var savedDraft = Assert.Single(savedDrafts);
            Assert.Equal("Evaluation Note", savedDraft.WorkspaceNoteType);
            Assert.Equal(appointmentId, savedDraft.AppointmentId);
            Assert.Equal(dateOfService, savedDraft.DateOfService.Date);
        });
    }

    [Fact]
    public void ExplicitDailyNoteWithoutAppointmentFallback_DoesNotUseEvaluationSeed()
    {
        var patientId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Parker",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.GetCarryForwardSeedAsync(patientId, "Daily Treatment Note", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceCarryForwardSeedResult
            {
                Success = true,
                HasSeed = false
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"/patient/{patientId}/new-note?noteType=Daily%20Treatment%20Note");

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString()));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Daily Treatment Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value"));
        });

        noteWorkspaceService.Verify(service => service.GetCarryForwardSeedAsync(patientId, "Daily Treatment Note", It.IsAny<CancellationToken>()), Times.Once);
        noteWorkspaceService.Verify(service => service.GetEvaluationSeedAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void ExistingSignedNote_ShowsLockedSeedSummary_WhenStructuredSeedContextIsPersisted()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Morgan",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult
            {
                Success = true,
                NoteId = noteId,
                WorkspaceNoteType = "Progress Note",
                DateOfService = new DateTime(2026, 4, 6),
                Status = NoteStatus.Signed,
                Payload = new NoteWorkspacePayload
                {
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.ProgressNote,
                        SeedContext = new WorkspaceSeedContextV2
                        {
                            Kind = WorkspaceSeedKind.SignedCarryForward,
                            SourceNoteId = Guid.NewGuid(),
                            SourceNoteType = NoteType.Evaluation,
                            SourceReferenceDateUtc = new DateTime(2026, 4, 1)
                        },
                        Subjective = new WorkspaceSubjectiveV2
                        {
                            CurrentPainScore = 5,
                            Locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Left knee" }
                        }
                    },
                    Subjective = new SubjectiveVm
                    {
                        CurrentPainScore = 5,
                        Locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Left knee" }
                    }
                }
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString())
            .Add(component => component.NoteId, noteId.ToString()));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Locked after signature", cut.Find("[data-testid='note-workspace-seed-state']").TextContent, StringComparison.Ordinal);
            Assert.Contains("Location: Left knee", cut.Markup, StringComparison.Ordinal);
        });

        noteWorkspaceService.Verify(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()), Times.Once);
        noteWorkspaceService.Verify(service => service.GetEvaluationSeedAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        noteWorkspaceService.Verify(service => service.GetCarryForwardSeedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PtCanApplySaveTimeOverride_FromWorkspacePanel()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);
        var savedDrafts = new List<NoteWorkspaceDraft>();

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Avery",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult
            {
                Success = true,
                NoteId = noteId,
                WorkspaceNoteType = "Progress Note",
                DateOfService = new DateTime(2026, 4, 6),
                IsReEvaluation = true,
                Status = NoteStatus.Draft,
                Payload = new NoteWorkspacePayload
                {
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.ProgressNote
                    },
                    Subjective = new SubjectiveVm(),
                    Objective = new ObjectiveVm { SelectedBodyPart = "Knee" },
                    Assessment = new AssessmentWorkspaceVm(),
                    Plan = new PlanVm()
                }
            });

        noteWorkspaceService
            .Setup(service => service.SaveDraftAsync(It.IsAny<NoteWorkspaceDraft>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((NoteWorkspaceDraft draft, CancellationToken _) =>
            {
                savedDrafts.Add(draft);

                return savedDrafts.Count == 1
                    ? new NoteWorkspaceSaveResult
                    {
                        Success = false,
                        ErrorMessage = "Minutes fall below standard 8-minute threshold.",
                        Warnings = ["Minutes fall below standard 8-minute threshold."],
                        RequiresOverride = true,
                        RuleType = ComplianceRuleType.EightMinuteRule,
                        IsOverridable = true,
                        OverrideRequirements =
                        [
                            new OverrideRequirement
                            {
                                RuleType = ComplianceRuleType.EightMinuteRule,
                                Message = "Minutes fall below standard 8-minute threshold.",
                                AttestationText = "I acknowledge this override and attest that the justification is accurate and clinically necessary."
                            }
                        ]
                    }
                    : new NoteWorkspaceSaveResult
                    {
                        Success = true,
                        NoteId = noteId,
                        IsReEvaluation = true,
                        Status = NoteStatus.Draft
                    };
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString())
            .Add(component => component.NoteId, noteId.ToString()));

        cut.WaitForAssertion(() => Assert.Equal("Progress Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value")));

        cut.Find("[data-testid='footer-save']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("PT Compliance Override Required", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Eight-minute rule", cut.Find("[data-testid='note-workspace-override-rule']").TextContent, StringComparison.Ordinal);
        });

        await cut.InvokeAsync(() => cut.Find("[data-testid='note-workspace-override-reason']").Input("Clinical judgment supports billing this visit despite the 8-minute warning."));
        await cut.InvokeAsync(() => cut.Find("[data-testid='note-workspace-override-save']").Click());

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Draft saved with PT override.", cut.Find("[data-testid='note-workspace-alert']").TextContent, StringComparison.Ordinal);
            Assert.Equal(2, savedDrafts.Count);
            Assert.NotNull(savedDrafts[1].Override);
            Assert.Equal(ComplianceRuleType.EightMinuteRule, savedDrafts[1].Override!.RuleType);
            Assert.Equal("Clinical judgment supports billing this visit despite the 8-minute warning.", savedDrafts[1].Override!.Reason);
            Assert.Equal(noteId, savedDrafts[1].NoteId);
            Assert.True(savedDrafts[1].IsExistingNote);
            Assert.True(savedDrafts[1].IsReEvaluation);
        });
    }

    [Fact]
    public void NewNoteFirstSave_CanonicalRoutePreservesActiveSection()
    {
        var patientId = Guid.NewGuid();
        var savedNoteId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Jordan",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.GetEvaluationSeedAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceEvaluationSeedResult
            {
                Success = true,
                HasSeed = false
            });

        noteWorkspaceService
            .Setup(service => service.GetCarryForwardSeedAsync(patientId, "Progress Note", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceCarryForwardSeedResult
            {
                Success = true,
                HasSeed = false
            });

        noteWorkspaceService
            .Setup(service => service.SaveDraftAsync(It.IsAny<NoteWorkspaceDraft>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceSaveResult
            {
                Success = true,
                NoteId = savedNoteId,
                Status = NoteStatus.Draft
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        Services.GetRequiredService<NavigationManager>().NavigateTo($"/patient/{patientId}/new-note");

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString()));

        cut.WaitForAssertion(() => Assert.Equal("Progress Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value")));

        cut.Find("[data-testid='footer-next']").Click();
        cut.WaitForAssertion(() => Assert.Contains("soap-tab-nav__tab--active", cut.Find("[data-testid='soap-tab-objective']").GetAttribute("class") ?? string.Empty, StringComparison.Ordinal));

        cut.Find("[data-testid='footer-save']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.EndsWith(
                $"/patient/{patientId}/note/{savedNoteId:D}?section=objective",
                Services.GetRequiredService<NavigationManager>().Uri,
                StringComparison.Ordinal);
            Assert.Contains("Saved", cut.Find("[data-testid='footer-state-label']").TextContent, StringComparison.Ordinal);
        });
        cut.SetParametersAndRender(parameters => parameters.Add(component => component.NoteId, savedNoteId.ToString()));
        noteWorkspaceService.Verify(service => service.LoadAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains("soap-tab-nav__tab--active", cut.Find("[data-testid='soap-tab-objective']").GetAttribute("class") ?? string.Empty);
    }

    [Fact]
    public async Task ManualSave_ShowsSavingStateWhilePersistenceIsInFlight()
    {
        var patientId = Guid.NewGuid();
        var savedNoteId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);
        var saveCompletion = new TaskCompletionSource<NoteWorkspaceSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Morgan",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.GetEvaluationSeedAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceEvaluationSeedResult
            {
                Success = true,
                HasSeed = false
            });

        noteWorkspaceService
            .Setup(service => service.GetCarryForwardSeedAsync(patientId, "Progress Note", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceCarryForwardSeedResult
            {
                Success = true,
                HasSeed = false
            });

        noteWorkspaceService
            .Setup(service => service.SaveDraftAsync(It.IsAny<NoteWorkspaceDraft>(), It.IsAny<CancellationToken>()))
            .Returns(() => saveCompletion.Task);

        Services.AddAuthorizationCore();
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString()));

        cut.WaitForAssertion(() => Assert.Equal("Progress Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value")));

        var clickTask = cut.Find("[data-testid='footer-save']").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Saving", cut.Find("[data-testid='footer-state-label']").TextContent, StringComparison.Ordinal);
        });

        saveCompletion.SetResult(new NoteWorkspaceSaveResult
        {
            Success = true,
            NoteId = savedNoteId,
            Status = NoteStatus.Draft
        });

        await clickTask;

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Saved", cut.Find("[data-testid='footer-state-label']").TextContent, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task EditDuringInFlightSave_IsNotOverwrittenByOlderSaveResponse()
    {
        var patientId = Guid.NewGuid();
        var savedNoteId = Guid.NewGuid();
        var firstSaveCompletion = new TaskCompletionSource<NoteWorkspaceSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var savedDrafts = new List<NoteWorkspaceDraft>();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Morgan",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });
        noteWorkspaceService
            .Setup(service => service.GetEvaluationSeedAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceEvaluationSeedResult { Success = true, HasSeed = false });
        noteWorkspaceService
            .Setup(service => service.GetCarryForwardSeedAsync(patientId, "Progress Note", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceCarryForwardSeedResult { Success = true, HasSeed = false });
        noteWorkspaceService
            .Setup(service => service.SaveDraftAsync(It.IsAny<NoteWorkspaceDraft>(), It.IsAny<CancellationToken>()))
            .Returns((NoteWorkspaceDraft draft, CancellationToken _) =>
            {
                savedDrafts.Add(draft);
                if (savedDrafts.Count == 1)
                {
                    return firstSaveCompletion.Task;
                }

                return Task.FromResult(new NoteWorkspaceSaveResult
                {
                    Success = true,
                    NoteId = savedNoteId,
                    LastModifiedUtc = new DateTime(2026, 7, 11, 17, 1, 0, DateTimeKind.Utc),
                    Status = NoteStatus.Draft,
                    Payload = draft.Payload
                });
            });

        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddAuthorizationCore();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"/patient/{patientId}/new-note?noteType=Evaluation%20Note");

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString()));
        cut.WaitForAssertion(() => Assert.Equal("Evaluation Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value")));
        cut.Find("#additional-functional-limitations").Input("First edit sent to server");

        var clickTask = cut.Find("[data-testid='footer-save']").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.Contains("Saving", cut.Find("[data-testid='footer-state-label']").TextContent, StringComparison.Ordinal));
        cut.Find("#additional-functional-limitations").Input("Newer local edit must win");

        firstSaveCompletion.SetResult(new NoteWorkspaceSaveResult
        {
            Success = true,
            NoteId = savedNoteId,
            LastModifiedUtc = new DateTime(2026, 7, 11, 17, 0, 0, DateTimeKind.Utc),
            Status = NoteStatus.Draft,
            Payload = new NoteWorkspacePayload
            {
                WorkspaceNoteType = "Evaluation Note",
                Subjective = new SubjectiveVm { AdditionalFunctionalLimitations = "Older server response" },
                Objective = new ObjectiveVm(),
                Assessment = new AssessmentWorkspaceVm(),
                Plan = new PlanVm()
            }
        });

        await clickTask;
        cut.SetParametersAndRender(parameters => parameters.Add(component => component.NoteId, savedNoteId.ToString()));
        noteWorkspaceService.Verify(service => service.LoadAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal("Newer local edit must win", cut.Find("#additional-functional-limitations").GetAttribute("value"));
        cut.WaitForAssertion(
            () =>
            {
                Assert.True(savedDrafts.Count >= 2);
                Assert.Equal("Newer local edit must win", savedDrafts[^1].Payload.Subjective.AdditionalFunctionalLimitations);
                Assert.Equal("Newer local edit must win", cut.Find("#additional-functional-limitations").GetAttribute("value"));
                Assert.Contains("Saved", cut.Find("[data-testid='footer-state-label']").TextContent, StringComparison.Ordinal);
                Assert.Contains(JSInterop.Invocations["import"], invocation =>
                    invocation.Arguments.Count > 0 &&
                    string.Equals(
                        invocation.Arguments[0]?.ToString(),
                        "./_content/PTDoc.UI/js/navigation.js",
                        StringComparison.Ordinal));
            },
            TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void ManualSaveFailure_ShowsFailedStateInlineBannerAndToast()
    {
        var patientId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Morgan",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.GetEvaluationSeedAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceEvaluationSeedResult
            {
                Success = true,
                HasSeed = false
            });

        noteWorkspaceService
            .Setup(service => service.GetCarryForwardSeedAsync(patientId, "Progress Note", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceCarryForwardSeedResult
            {
                Success = true,
                HasSeed = false
            });

        noteWorkspaceService
            .Setup(service => service.SaveDraftAsync(It.IsAny<NoteWorkspaceDraft>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceSaveResult
            {
                Success = false,
                ErrorMessage = "Treatment frequency is required before saving."
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString()));

        cut.WaitForAssertion(() => Assert.Equal("Progress Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value")));

        cut.Find("[data-testid='soap-tab-plan']").Click();
        cut.WaitForAssertion(() => Assert.Contains("Plan for next visit", cut.Markup, StringComparison.Ordinal));
        cut.Find("textarea").Input("Manual save failure regression edit.");

        cut.Find("[data-testid='footer-save']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Treatment frequency is required before saving.", cut.Find("[data-testid='note-workspace-alert']").TextContent, StringComparison.Ordinal);
            Assert.Contains("Failed", cut.Find("[data-testid='footer-state-label']").TextContent, StringComparison.Ordinal);
            var toast = Assert.Single(Services.GetRequiredService<IToastService>().GetAll());
            Assert.Equal(ToastLevel.Error, toast.Level);
            Assert.Equal("Treatment frequency is required before saving.", toast.Message);
        });
    }

    [Fact]
    public void ManualSaveFailure_WithWarningsOnly_StillUsesErrorTone()
    {
        var patientId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Morgan",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.GetEvaluationSeedAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceEvaluationSeedResult
            {
                Success = true,
                HasSeed = false
            });

        noteWorkspaceService
            .Setup(service => service.GetCarryForwardSeedAsync(patientId, "Progress Note", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceCarryForwardSeedResult
            {
                Success = true,
                HasSeed = false
            });

        noteWorkspaceService
            .Setup(service => service.SaveDraftAsync(It.IsAny<NoteWorkspaceDraft>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceSaveResult
            {
                Success = false,
                ErrorMessage = "Draft save was rejected.",
                Warnings = ["Review treatment frequency."]
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString()));

        cut.WaitForAssertion(() => Assert.Equal("Progress Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value")));

        cut.Find("[data-testid='footer-save']").Click();

        cut.WaitForAssertion(() =>
        {
            var alert = cut.Find("[data-testid='note-workspace-alert']");
            Assert.Contains("Draft save was rejected.", alert.TextContent, StringComparison.Ordinal);
            Assert.Contains("note-workspace__alert--error", alert.ClassList);
            Assert.Contains("Failed", cut.Find("[data-testid='footer-state-label']").TextContent, StringComparison.Ordinal);
        });
    }


    [Fact]
    public void ExistingProgressNote_LoadSyncsSelectedBodyPartSoObjectiveCatalogLoads()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Morgan",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult
            {
                Success = true,
                NoteId = noteId,
                WorkspaceNoteType = "Progress Note",
                DateOfService = new DateTime(2026, 4, 18),
                Status = NoteStatus.Draft,
                Payload = new NoteWorkspacePayload
                {
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.ProgressNote
                    },
                    Subjective = new SubjectiveVm
                    {
                        SelectedBodyPart = BodyPart.Knee.ToString(),
                        CurrentPainScore = 4
                    },
                    Objective = new ObjectiveVm { SelectedBodyPart = "Knee" },
                    Assessment = new AssessmentWorkspaceVm(),
                    Plan = new PlanVm()
                }
            });

        noteWorkspaceService
            .Setup(service => service.GetBodyRegionCatalogAsync(BodyPart.Knee, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BodyRegionCatalog
            {
                BodyPart = BodyPart.Knee,
                NormalRangeOfMotionOptions = ["Knee flexion 0-135"],
                SpecialTestsOptions = ["McMurray"],
                TenderMuscleOptions = ["Quadriceps"],
                ExerciseOptions = ["Heel slides"],
                MmtGradeOptions = ["4/5", "5/5"]
            });

        Services.AddAuthorizationCore();
        Services.AddLogging();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString())
            .Add(component => component.NoteId, noteId.ToString()));

        cut.WaitForAssertion(() => Assert.Equal("Progress Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value")));

        noteWorkspaceService.Verify(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()), Times.Once);
        // The activity editor also loads a catalog; verify the Objective step independently.
        noteWorkspaceService.Invocations.Clear();

        cut.Find("[data-testid='footer-next']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Knee", cut.Find("[data-testid='objective-body-part-select']").GetAttribute("value"));
            Assert.Contains("Knee flexion 0-135", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("McMurray", cut.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("Select a body part to load source-backed ROM options.", cut.Markup, StringComparison.Ordinal);
        });

        noteWorkspaceService.Verify(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()), Times.Never);
        noteWorkspaceService.Verify(service => service.GetBodyRegionCatalogAsync(BodyPart.Knee, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void ExistingDailyTreatmentNote_AssessmentRendersAdditionalNotesOnly()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Strict);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Ella",
                LastName = "Adams",
                DateOfBirth = new DateTime(1971, 2, 14, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult
            {
                Success = true,
                NoteId = noteId,
                WorkspaceNoteType = "Daily Treatment Note",
                DateOfService = new DateTime(2026, 4, 18),
                Status = NoteStatus.Draft,
                Payload = new NoteWorkspacePayload
                {
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Daily
                    },
                    Subjective = new SubjectiveVm
                    {
                        Locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Knee Pain" },
                        OtherLocation = "Right knee",
                        OtherProblem = "Pain with stairs"
                    },
                    Objective = new ObjectiveVm { SelectedBodyPart = "Knee" },
                    Assessment = new AssessmentWorkspaceVm
                    {
                        AssessmentNarrative = "Existing assessment"
                    },
                    Plan = new PlanVm(),
                    DailyTreatment = new DailyTreatmentVm
                    {
                        SubjectiveUpdate = "Reports symptoms improved after HEP.",
                        ChangesSinceLastVisit = "Better stair tolerance.",
                        NewOrChangedSymptoms = "No new symptoms."
                    }
                }
            });

        Services.AddAuthorizationCore();
        Services.AddLogging();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString())
            .Add(component => component.NoteId, noteId.ToString()));

        cut.WaitForAssertion(() => Assert.Equal("Daily Treatment Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value")));

        cut.Find("[data-testid='soap-tab-assessment']").Click();
        cut.WaitForAssertion(() => cut.Find("[data-testid='daily-progress-simple-assessment-section']"));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Additional Notes", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Existing assessment", cut.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("Generate Assessment", cut.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("Deficits &amp; Impairments", cut.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("ICD-10 Diagnosis Codes", cut.Markup, StringComparison.Ordinal);
        });

        noteWorkspaceService.Verify(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()), Times.Once);
        aiService.Verify(service => service.GenerateAssessmentAsync(It.IsAny<AssessmentGenerationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void ExistingDailyTreatmentNote_AssessmentWithoutDailyComplaintStillRendersAdditionalNotes()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Strict);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Ella",
                LastName = "Adams",
                DateOfBirth = new DateTime(1971, 2, 14, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult
            {
                Success = true,
                NoteId = noteId,
                WorkspaceNoteType = "Daily Treatment Note",
                DateOfService = new DateTime(2026, 4, 18),
                Status = NoteStatus.Draft,
                Payload = new NoteWorkspacePayload
                {
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Daily
                    },
                    Subjective = new SubjectiveVm(),
                    Objective = new ObjectiveVm { SelectedBodyPart = "Knee" },
                    Assessment = new AssessmentWorkspaceVm
                    {
                        AssessmentNarrative = "Existing assessment"
                    },
                    Plan = new PlanVm(),
                    DailyTreatment = new DailyTreatmentVm()
                }
            });

        Services.AddAuthorizationCore();
        Services.AddLogging();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString())
            .Add(component => component.NoteId, noteId.ToString()));

        cut.WaitForAssertion(() => Assert.Equal("Daily Treatment Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value")));

        cut.Find("[data-testid='soap-tab-assessment']").Click();
        cut.WaitForAssertion(() => cut.Find("[data-testid='daily-progress-simple-assessment-section']"));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Additional Notes", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Existing assessment", cut.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("Generate Assessment", cut.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("A chief complaint is required before generating an assessment.", cut.Markup, StringComparison.Ordinal);
        });

        noteWorkspaceService.Verify(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()), Times.Once);
        aiService.Verify(service => service.GenerateAssessmentAsync(It.IsAny<AssessmentGenerationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void AssessmentInputs_UseCurrentMeasurementsForSelectedRegion()
    {
        var mapper = new NoteWorkspacePayloadMapper(new IntakeReferenceDataCatalogService(), new OutcomeMeasureRegistry());
        var payload = mapper.MapToUiPayload(new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Evaluation,
            Objective = new WorkspaceObjectiveV2
            {
                PrimaryBodyPart = BodyPart.Knee,
                Metrics =
                [
                    new() { Name = "Flexion", BodyPart = BodyPart.Knee, MetricType = MetricType.ROM, Side = "Left", MotionMode = RomMotionMode.Active, Unit = "degrees", Value = "90" },
                    new() { Name = "Flexion", BodyPart = BodyPart.Knee, MetricType = MetricType.ROM, Side = "Right", MotionMode = RomMotionMode.Passive, Unit = "degrees", Value = "98" },
                    new() { Name = "Flexion", BodyPart = BodyPart.Cervical, MetricType = MetricType.ROM, Unit = "degrees", Value = "44" },
                    new() { Name = "Extension", BodyPart = BodyPart.Other, MetricType = MetricType.MMT, Value = "4/5" }
                ]
            }
        });
        // The editor can be newer than the last saved structured snapshot.
        payload.Objective.Metrics[0].Value = "98";
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var patient = new Mock<IPatientService>();
        patient.Setup(s => s.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse { Id = patientId, FirstName = "Synthetic", LastName = "Assessment" });
        var workspace = new Mock<INoteWorkspaceService>();
        workspace.Setup(s => s.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult { Success = true, NoteId = noteId, WorkspaceNoteType = "Evaluation Note", Status = NoteStatus.Draft, Payload = payload });
        Services.AddSingleton(patient.Object);
        Services.AddSingleton(workspace.Object);
        Services.AddSingleton(Mock.Of<IAiClinicalGenerationService>());
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton(new DraftAutosaveService());

        var page = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(c => c.PatientId, patientId.ToString()).Add(c => c.NoteId, noteId.ToString()));
        page.WaitForAssertion(() => Assert.Equal("Evaluation Note", page.Find("[data-testid='note-type-select']").GetAttribute("value")));
        page.Find("[data-testid='soap-tab-assessment']").Click();
        page.WaitForAssertion(() => page.Find("[data-testid='incomplete-note-modal']"));
        page.Find("[data-testid='incomplete-note-continue']").Click();
        var assessment = page.FindComponent<global::PTDoc.UI.Components.Notes.Workspace.AssessmentTab>().Instance;
        var metrics = assessment.ObjectiveInputs.Where(input => input.Label == "Objective metric - ROM").ToArray();
        Assert.All(metrics, input => Assert.Equal("Knee", input.BodyPart));
        Assert.Equal(new[] { "Knee Flexion Left Active (degrees); 98", "Knee Flexion Right Passive (degrees); 98" },
            metrics.Select(input => input.Value));
        var strength = Assert.Single(assessment.ObjectiveInputs, input => input.Label == "Objective metric - MMT");
        Assert.Equal("Knee", strength.BodyPart);
        Assert.Equal("Extension; 4/5", strength.Value);
    }

    [Theory]
    [InlineData(false, null, "Unable to rise from chair without pushing off with hands")]
    [InlineData(true, null, "Unable to rise from chair without pushing off with hands")]
    [InlineData(false, "difficulty-v1", "Difficulty with: rise from chair without pushing off with hands")]
    [InlineData(true, "difficulty-v1", "Difficulty with: rise from chair without pushing off with hands")]
    public void AiRequests_UseConfirmedFunctionalLimitationWording(bool isReEvaluation, string? wordingVersion, string expectedDescription)
    {
        const string canonical = "Unable to rise from chair without pushing off with hands";
        const string historical = "Unable to sleep comfortably";
        const string flatOnly = "Unable to kneel on the floor";
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var mapper = new NoteWorkspacePayloadMapper(new IntakeReferenceDataCatalogService(), new OutcomeMeasureRegistry());
        var payload = mapper.MapToUiPayload(new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Evaluation,
            Subjective = new WorkspaceSubjectiveV2
            {
                Problems = ["Pain"],
                FunctionalLimitations =
                [
                    new FunctionalLimitationEntryV2
                    {
                        Id = "stable-chair",
                        BodyPart = BodyPart.Knee,
                        Category = "Mobility & Transfers",
                        Description = canonical,
                        WordingVersion = wordingVersion,
                        MeasurePrompt = "Number of repetitions",
                        QuantifiedValue = 3,
                        QuantifiedUnit = "repetitions",
                        Notes = "Needs hand support"
                    },
                    new FunctionalLimitationEntryV2
                    {
                        Id = "historical-sleep",
                        BodyPart = BodyPart.Knee,
                        Category = "Sleep",
                        Description = historical
                    }
                ]
            },
            Objective = new WorkspaceObjectiveV2 { PrimaryBodyPart = BodyPart.Knee }
        });
        // Legacy flat-only entries have no wording metadata and must retain their original text.
        payload.Subjective.FunctionalLimitations.Add(flatOnly);

        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        patientService.Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse { Id = patientId, FirstName = "Synthetic", LastName = "Wording" });
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        noteWorkspaceService.Setup(service => service.GetReEvaluationComparisonAsync(patientId, It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReEvaluationComparison(null, null));
        noteWorkspaceService.Setup(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult
            {
                Success = true,
                NoteId = noteId,
                WorkspaceNoteType = "Evaluation Note",
                IsReEvaluation = isReEvaluation,
                Status = NoteStatus.Draft,
                Payload = payload
            });

        AssessmentGenerationRequest? assessmentRequest = null;
        PrognosisGenerationRequest? prognosisRequest = null;
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Strict);
        aiService.Setup(service => service.GenerateAssessmentAsync(It.IsAny<AssessmentGenerationRequest>(), It.IsAny<CancellationToken>()))
            .Callback<AssessmentGenerationRequest, CancellationToken>((request, _) => assessmentRequest = request)
            .ReturnsAsync((AssessmentGenerationRequest request, CancellationToken _) => new AssessmentGenerationResult
            {
                GeneratedText = "Assessment draft",
                Confidence = 0.85,
                SourceInputs = request,
                Success = true
            });
        aiService.Setup(service => service.GeneratePrognosisAsync(It.IsAny<PrognosisGenerationRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PrognosisGenerationRequest, CancellationToken>((request, _) => prognosisRequest = request)
            .ReturnsAsync((PrognosisGenerationRequest request, CancellationToken _) => new PrognosisGenerationResult
            {
                GeneratedText = "Prognosis draft",
                Confidence = 0.85,
                SourceInputs = request,
                Success = true
            });

        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString())
            .Add(component => component.NoteId, noteId.ToString()));
        cut.WaitForAssertion(() => Assert.Equal("Evaluation Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value")));
        cut.Find("[data-testid='soap-tab-assessment']").Click();
        cut.WaitForAssertion(() => cut.Find("[data-testid='incomplete-note-modal']"));
        cut.Find("[data-testid='incomplete-note-continue']").Click();
        cut.WaitForAssertion(() => Assert.False(cut.Find("[data-testid='assessment-generate-btn']").HasAttribute("disabled")));
        cut.Find("[data-testid='assessment-generate-btn']").Click();
        cut.WaitForAssertion(() => Assert.NotNull(assessmentRequest));
        cut.Find("[data-testid='ai-suggest-prognosis-btn']").Click();
        cut.WaitForAssertion(() => Assert.NotNull(prognosisRequest));

        var assessment = Assert.IsType<AssessmentGenerationRequest>(assessmentRequest);
        var prognosis = Assert.IsType<PrognosisGenerationRequest>(prognosisRequest);
        noteWorkspaceService.Verify(service => service.GetReEvaluationComparisonAsync(
            patientId, It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()), isReEvaluation ? Times.Once() : Times.Never());
        foreach (var inputs in new[] { assessment.SubjectiveInputs, prognosis.StructuredInputs })
        {
            var flatInput = inputs.First(input => input.Label == "Functional limitations");
            Assert.Equal(
                new[] { expectedDescription, historical, flatOnly }.OrderBy(value => value, StringComparer.Ordinal),
                flatInput.Value.Split(", ").OrderBy(value => value, StringComparer.Ordinal));
            Assert.Contains(inputs, input => input.Label == "Functional limitation - Mobility & Transfers"
                && input.Value == $"{expectedDescription}; Number of repetitions; 3 repetitions; Needs hand support"
                && input.BodyPart == "Knee");
            Assert.Contains(inputs, input => input.Label == "Functional limitation - Sleep" && input.Value == historical);
            if (wordingVersion is not null)
            {
                Assert.All(inputs, input => Assert.DoesNotContain(canonical, input.Value, StringComparison.Ordinal));
            }
        }

        Assert.Equal($"{expectedDescription}, {historical}", assessment.FunctionalLimitations);
        Assert.Equal($"{expectedDescription}, {historical}", prognosis.FunctionalLimitations);
        Assert.Contains(canonical, payload.Subjective.FunctionalLimitations);
        var entry = Assert.Single(payload.Subjective.StructuredFunctionalLimitations, limitation => limitation.Id == "stable-chair");
        Assert.Equal(canonical, entry.Description);
        Assert.Equal(wordingVersion, entry.WordingVersion);
        aiService.Verify(service => service.GenerateAssessmentAsync(It.IsAny<AssessmentGenerationRequest>(), It.IsAny<CancellationToken>()), Times.Once);
        aiService.Verify(service => service.GeneratePrognosisAsync(It.IsAny<PrognosisGenerationRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void ReviewPage_RegeneratedSummaryRequiresExplicitAcceptance()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Strict);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Morgan",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult
            {
                Success = true,
                NoteId = noteId,
                WorkspaceNoteType = "Progress Note",
                DateOfService = new DateTime(2026, 4, 18),
                Status = NoteStatus.Draft,
                Payload = new NoteWorkspacePayload
                {
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.ProgressNote
                    },
                    Subjective = new SubjectiveVm(),
                    Objective = new ObjectiveVm { SelectedBodyPart = "Knee" },
                    Assessment = new AssessmentWorkspaceVm(),
                    Plan = new PlanVm
                    {
                        ClinicalSummary = "Existing summary"
                    }
                }
            });

        aiService
            .Setup(service => service.GeneratePlanOfCareAsync(It.IsAny<PlanOfCareGenerationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlanGenerationResult
            {
                GeneratedText = "AI summary draft",
                Confidence = 0.85,
                SourceInputs = new PlanOfCareGenerationRequest
                {
                    NoteId = noteId,
                    Diagnosis = "Progress note",
                    SelectedBodyPart = "Knee"
                },
                Success = true
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString())
            .Add(component => component.NoteId, noteId.ToString()));

        cut.WaitForAssertion(() => Assert.Equal("Progress Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value")));

        cut.Find("[data-testid='footer-review']").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid='soap-review-page']"));

        cut.FindAll("button.soap-review-page__text-action")
            .First(button => button.TextContent.Contains("Regenerate", StringComparison.Ordinal))
            .Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("AI-generated clinical summary ready for review", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("AI summary draft", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Accept Summary", cut.Markup, StringComparison.Ordinal);
        });

        cut.FindAll("button.soap-review-page__button")
            .First(button => button.TextContent.Contains("Discard", StringComparison.Ordinal))
            .Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Existing summary", cut.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("AI-generated clinical summary ready for review", cut.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("AI summary draft", cut.Markup, StringComparison.Ordinal);
        });

        noteWorkspaceService.Verify(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()), Times.Once);
        aiService.VerifyAll();
    }

    [Fact]
    public void ReviewPage_AcceptSummary_PersistsReviewDecisionAndMarksNoteUnsaved()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Strict);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Morgan",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult
            {
                Success = true,
                NoteId = noteId,
                WorkspaceNoteType = "Progress Note",
                DateOfService = new DateTime(2026, 4, 18),
                Status = NoteStatus.Draft,
                Payload = new NoteWorkspacePayload
                {
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.ProgressNote
                    },
                    Subjective = new SubjectiveVm(),
                    Objective = new ObjectiveVm { SelectedBodyPart = "Knee" },
                    Assessment = new AssessmentWorkspaceVm(),
                    Plan = new PlanVm
                    {
                        ClinicalSummary = "Existing summary"
                    }
                }
            });

        aiService
            .Setup(service => service.GeneratePlanOfCareAsync(It.IsAny<PlanOfCareGenerationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlanGenerationResult
            {
                GeneratedText = "AI summary draft",
                Confidence = 0.85,
                SourceInputs = new PlanOfCareGenerationRequest
                {
                    NoteId = noteId,
                    Diagnosis = "Progress note",
                    SelectedBodyPart = "Knee"
                },
                Success = true
            });

        noteWorkspaceService
            .Setup(service => service.AcceptAiSuggestionAsync(
                noteId,
                "plan",
                "AI summary draft",
                "ClinicalSummary",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceAiAcceptanceResult
            {
                Success = true
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString())
            .Add(component => component.NoteId, noteId.ToString()));

        cut.WaitForAssertion(() => Assert.Equal("Progress Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value")));

        cut.Find("[data-testid='footer-review']").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid='soap-review-page']"));

        cut.FindAll("button.soap-review-page__text-action")
            .First(button => button.TextContent.Contains("Regenerate", StringComparison.Ordinal))
            .Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("AI-generated clinical summary ready for review", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("AI summary draft", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Accept Summary", cut.Markup, StringComparison.Ordinal);
        });

        cut.FindAll("button.soap-review-page__button")
            .First(button => button.TextContent.Contains("Accept Summary", StringComparison.Ordinal))
            .Click();

        cut.WaitForAssertion(() =>
        {
            var alert = cut.Find("[data-testid='note-workspace-alert']");
            Assert.Contains("Clinical summary accepted. Save the note to keep the updated summary.", alert.TextContent, StringComparison.Ordinal);
            Assert.Contains("AI summary draft", cut.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("AI-generated clinical summary ready for review", cut.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("Accept Summary", cut.Markup, StringComparison.Ordinal);
        });

        cut.FindAll("button.soap-review-page__text-action")
            .Last(button => button.TextContent.Contains("Edit", StringComparison.Ordinal))
            .Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("AI summary draft", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Unsaved", cut.Find("[data-testid='footer-state-label']").TextContent, StringComparison.Ordinal);
        });

        noteWorkspaceService.Verify(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()), Times.Once);
        noteWorkspaceService.VerifyAll();
        aiService.VerifyAll();
    }

    [Fact]
    public void ReviewPage_RegeneratedSummaryFailure_ShowsSharedErrorWithReferenceId()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Strict);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Morgan",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult
            {
                Success = true,
                NoteId = noteId,
                WorkspaceNoteType = "Progress Note",
                DateOfService = new DateTime(2026, 4, 18),
                Status = NoteStatus.Draft,
                Payload = new NoteWorkspacePayload
                {
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.ProgressNote
                    },
                    Subjective = new SubjectiveVm(),
                    Objective = new ObjectiveVm { SelectedBodyPart = "Knee" },
                    Assessment = new AssessmentWorkspaceVm(),
                    Plan = new PlanVm
                    {
                        ClinicalSummary = "Existing summary"
                    }
                }
            });

        aiService
            .Setup(service => service.GeneratePlanOfCareAsync(It.IsAny<PlanOfCareGenerationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlanGenerationResult
            {
                GeneratedText = string.Empty,
                Confidence = 0,
                SourceInputs = new PlanOfCareGenerationRequest
                {
                    NoteId = noteId,
                    Diagnosis = "Progress note",
                    SelectedBodyPart = "Knee"
                },
                Success = false,
                ErrorMessage = "AI generation failed. Please try again or contact support. Reference ID: ai-ref-123"
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString())
            .Add(component => component.NoteId, noteId.ToString()));

        cut.WaitForAssertion(() => Assert.Equal("Progress Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value")));

        cut.Find("[data-testid='footer-review']").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid='soap-review-page']"));

        cut.FindAll("button.soap-review-page__text-action")
            .First(button => button.TextContent.Contains("Regenerate", StringComparison.Ordinal))
            .Click();

        cut.WaitForAssertion(() =>
        {
            var alert = cut.Find("[data-testid='note-workspace-alert']");
            Assert.Contains("AI generation failed. Please try again or contact support. Reference ID: ai-ref-123", alert.TextContent, StringComparison.Ordinal);
            Assert.DoesNotContain("AI-generated clinical summary ready for review", cut.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("Accept Summary", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Existing summary", cut.Markup, StringComparison.Ordinal);
        });

        noteWorkspaceService.Verify(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()), Times.Once);
        aiService.VerifyAll();
    }

    [Fact]
    public void ReviewPage_RegeneratedSummaryException_ShowsSharedErrorAndKeepsExistingSummary()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Strict);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Morgan",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult
            {
                Success = true,
                NoteId = noteId,
                WorkspaceNoteType = "Progress Note",
                DateOfService = new DateTime(2026, 4, 18),
                Status = NoteStatus.Draft,
                Payload = new NoteWorkspacePayload
                {
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.ProgressNote
                    },
                    Subjective = new SubjectiveVm(),
                    Objective = new ObjectiveVm { SelectedBodyPart = "Knee" },
                    Assessment = new AssessmentWorkspaceVm(),
                    Plan = new PlanVm
                    {
                        ClinicalSummary = "Existing summary"
                    }
                }
            });

        aiService
            .Setup(service => service.GeneratePlanOfCareAsync(It.IsAny<PlanOfCareGenerationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network timeout"));

        Services.AddAuthorizationCore();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString())
            .Add(component => component.NoteId, noteId.ToString()));

        cut.WaitForAssertion(() => Assert.Equal("Progress Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value")));

        cut.Find("[data-testid='footer-review']").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid='soap-review-page']"));

        cut.FindAll("button.soap-review-page__text-action")
            .First(button => button.TextContent.Contains("Regenerate", StringComparison.Ordinal))
            .Click();

        cut.WaitForAssertion(() =>
        {
            var alert = cut.Find("[data-testid='note-workspace-alert']");
            Assert.Contains("Unable to generate a clinical summary.", alert.TextContent, StringComparison.Ordinal);
            Assert.DoesNotContain("AI-generated clinical summary ready for review", cut.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("Accept Summary", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Existing summary", cut.Markup, StringComparison.Ordinal);
        });

        noteWorkspaceService.Verify(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()), Times.Once);
        aiService.VerifyAll();
    }

    [Fact]
    public void ReviewPage_AcceptSummaryException_ShowsSharedErrorAndKeepsPendingSummaryForRetry()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Strict);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Morgan",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult
            {
                Success = true,
                NoteId = noteId,
                WorkspaceNoteType = "Progress Note",
                DateOfService = new DateTime(2026, 4, 18),
                Status = NoteStatus.Draft,
                Payload = new NoteWorkspacePayload
                {
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.ProgressNote
                    },
                    Subjective = new SubjectiveVm(),
                    Objective = new ObjectiveVm { SelectedBodyPart = "Knee" },
                    Assessment = new AssessmentWorkspaceVm(),
                    Plan = new PlanVm
                    {
                        ClinicalSummary = "Existing summary"
                    }
                }
            });

        aiService
            .Setup(service => service.GeneratePlanOfCareAsync(It.IsAny<PlanOfCareGenerationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlanGenerationResult
            {
                GeneratedText = "AI summary draft",
                Confidence = 0.85,
                SourceInputs = new PlanOfCareGenerationRequest
                {
                    NoteId = noteId,
                    Diagnosis = "Progress note",
                    SelectedBodyPart = "Knee"
                },
                Success = true
            });

        noteWorkspaceService
            .Setup(service => service.AcceptAiSuggestionAsync(
                noteId,
                "plan",
                "AI summary draft",
                "ClinicalSummary",
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("accept request failed"));

        Services.AddAuthorizationCore();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString())
            .Add(component => component.NoteId, noteId.ToString()));

        cut.WaitForAssertion(() => Assert.Equal("Progress Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value")));

        cut.Find("[data-testid='footer-review']").Click();

        cut.WaitForAssertion(() => cut.Find("[data-testid='soap-review-page']"));

        cut.FindAll("button.soap-review-page__text-action")
            .First(button => button.TextContent.Contains("Regenerate", StringComparison.Ordinal))
            .Click();

        cut.WaitForAssertion(() => Assert.Contains("Accept Summary", cut.Markup, StringComparison.Ordinal));

        cut.FindAll("button.soap-review-page__button")
            .First(button => button.TextContent.Contains("Accept Summary", StringComparison.Ordinal))
            .Click();

        cut.WaitForAssertion(() =>
        {
            var alert = cut.Find("[data-testid='note-workspace-alert']");
            Assert.Contains("Unable to accept AI-generated summary content.", alert.TextContent, StringComparison.Ordinal);
            Assert.Contains("AI-generated clinical summary ready for review", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("AI summary draft", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Accept Summary", cut.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("Unsaved", cut.Markup, StringComparison.Ordinal);
        });

        noteWorkspaceService.Verify(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()), Times.Once);
        noteWorkspaceService.VerifyAll();
        aiService.VerifyAll();
    }

    [Fact]
    public void DailyReviewNavigation_SaveCancellation_ShowsHandledWorkspaceAlert()
    {
        var patientId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Strict);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Audit",
                LastName = "Daily",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.GetCarryForwardSeedAsync(patientId, "Daily Treatment Note", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceCarryForwardSeedResult
            {
                Success = true,
                HasSeed = false
            });

        noteWorkspaceService
            .Setup(service => service.SaveDraftAsync(It.IsAny<NoteWorkspaceDraft>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException("save canceled"));

        Services.AddAuthorizationCore();
        Services.AddLogging();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"/patient/{patientId}/new-note?noteType=Daily%20Treatment%20Note");

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString()));

        cut.WaitForAssertion(() => Assert.Equal("Daily Treatment Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value")));

        cut.Find("[data-testid='footer-review']").Click();

        cut.WaitForAssertion(() =>
        {
            var alert = cut.Find("[data-testid='note-workspace-alert']");
            Assert.Contains("Unable to open that note section right now. Please retry.", alert.TextContent, StringComparison.Ordinal);
            Assert.DoesNotContain("soap-review-page", cut.Markup, StringComparison.Ordinal);
        });

        noteWorkspaceService.Verify(service => service.GetCarryForwardSeedAsync(patientId, "Daily Treatment Note", It.IsAny<CancellationToken>()), Times.Once);
        noteWorkspaceService.Verify(service => service.SaveDraftAsync(It.IsAny<NoteWorkspaceDraft>(), It.IsAny<CancellationToken>()), Times.Once);
        patientService.VerifyAll();
    }

    [Fact]
    public void GetUserFacingMessage_TrimsHttpRequestMessages()
    {
        var message = GetNoteWorkspaceUserFacingMessage(
            new HttpRequestException("  Connection refused (localhost:5170)  "),
            "Unable to save draft right now. Please retry.");

        Assert.Equal("Connection refused (localhost:5170)", message);
    }

    [Fact]
    public void GetUserFacingMessage_FallsBackForGenericStatusMessagesAfterTrim()
    {
        var message = GetNoteWorkspaceUserFacingMessage(
            new HttpRequestException("  Response status code does not indicate success: 500 (Internal Server Error).  "),
            "Unable to export the note as PDF.");

        Assert.Equal("Unable to export the note as PDF.", message);
    }

    [Fact]
    public void IncompleteEvaluationNote_NavigationShowsGuardAndCancelFocusesPlan()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Guard",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult
            {
                Success = true,
                NoteId = noteId,
                WorkspaceNoteType = "Evaluation Note",
                DateOfService = new DateTime(2026, 7, 9),
                Status = NoteStatus.Draft,
                Payload = new NoteWorkspacePayload
                {
                    WorkspaceNoteType = "Evaluation Note",
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Evaluation
                    },
                    Subjective = new SubjectiveVm(),
                    Objective = new ObjectiveVm(),
                    Assessment = new AssessmentWorkspaceVm(),
                    Plan = new PlanVm(),
                    DailyTreatment = new DailyTreatmentVm(),
                    DischargeSubjective = new DischargeSubjectiveVm()
                }
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        Services.GetRequiredService<NavigationManager>().NavigateTo($"/patient/{patientId}/note/{noteId}");

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString())
            .Add(component => component.NoteId, noteId.ToString()));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Evaluation Note", cut.Find("[data-testid='note-type-select']").GetAttribute("value"));
            Assert.Contains("2", cut.Find("[data-testid='missing-required-count']").TextContent, StringComparison.Ordinal);
        });

        Services.GetRequiredService<NavigationManager>().NavigateTo("/dashboard");

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Required documentation is incomplete", cut.Find("[data-testid='incomplete-note-modal']").TextContent, StringComparison.Ordinal);
        });

        cut.Find("[data-testid='incomplete-note-cancel']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("soap-tab-nav__tab--active", cut.Find("[data-testid='soap-tab-plan']").GetAttribute("class") ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("Treatment Plan", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Select the planned visit frequency before leaving this incomplete note.", cut.Find("[data-testid='note-workspace-alert']").TextContent, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void IncompleteEvaluationNote_SectionNavigationShowsGuardBeforeChangingSections()
    {
        var patientId = Guid.NewGuid();
        var noteId = Guid.NewGuid();
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        var noteWorkspaceService = new Mock<INoteWorkspaceService>(MockBehavior.Strict);
        var aiService = new Mock<IAiClinicalGenerationService>(MockBehavior.Loose);

        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientResponse
            {
                Id = patientId,
                FirstName = "Guard",
                LastName = "Patient",
                DateOfBirth = new DateTime(1988, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

        noteWorkspaceService
            .Setup(service => service.LoadAsync(patientId, noteId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWorkspaceLoadResult
            {
                Success = true,
                NoteId = noteId,
                WorkspaceNoteType = "Evaluation Note",
                DateOfService = new DateTime(2026, 7, 9),
                Status = NoteStatus.Draft,
                Payload = new NoteWorkspacePayload
                {
                    WorkspaceNoteType = "Evaluation Note",
                    StructuredPayload = new NoteWorkspaceV2Payload
                    {
                        NoteType = NoteType.Evaluation
                    },
                    Subjective = new SubjectiveVm(),
                    Objective = new ObjectiveVm(),
                    Assessment = new AssessmentWorkspaceVm(),
                    Plan = new PlanVm(),
                    DailyTreatment = new DailyTreatmentVm(),
                    DischargeSubjective = new DischargeSubjectiveVm()
                }
            });

        Services.AddAuthorizationCore();
        Services.AddSingleton<IOutcomeMeasureRegistry>(new OutcomeMeasureRegistry());
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthenticationStateProvider(Roles.PT));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton(noteWorkspaceService.Object);
        Services.AddSingleton(aiService.Object);
        Services.AddSingleton(new DraftAutosaveService());

        Services.GetRequiredService<NavigationManager>().NavigateTo($"/patient/{patientId}/note/{noteId}");

        var cut = RenderComponent<global::PTDoc.UI.Pages.Patient.NoteWorkspacePage>(parameters => parameters
            .Add(component => component.PatientId, patientId.ToString())
            .Add(component => component.NoteId, noteId.ToString()));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("soap-tab-nav__tab--active", cut.Find("[data-testid='soap-tab-subjective']").GetAttribute("class") ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("2", cut.Find("[data-testid='missing-required-count']").TextContent, StringComparison.Ordinal);
        });

        cut.Find("[data-testid='soap-tab-objective']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Required documentation is incomplete", cut.Find("[data-testid='incomplete-note-modal']").TextContent, StringComparison.Ordinal);
            Assert.Contains("soap-tab-nav__tab--active", cut.Find("[data-testid='soap-tab-subjective']").GetAttribute("class") ?? string.Empty, StringComparison.Ordinal);
        });

        cut.Find("[data-testid='incomplete-note-continue']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("soap-tab-nav__tab--active", cut.Find("[data-testid='soap-tab-objective']").GetAttribute("class") ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("Required documentation is incomplete", cut.Markup, StringComparison.Ordinal);
        });
    }

    private static string GetNoteWorkspaceUserFacingMessage(Exception exception, string fallback)
    {
        var method = typeof(global::PTDoc.UI.Pages.Patient.NoteWorkspacePage).GetMethod(
            "GetUserFacingMessage",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);

        Assert.NotNull(method);
        return Assert.IsType<string>(method.Invoke(null, new object[] { exception, fallback }));
    }

    private sealed class TestAuthenticationStateProvider(string role) : AuthenticationStateProvider
    {
        private readonly AuthenticationState _state = new(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(ClaimTypes.Name, "test-user"),
            new Claim(ClaimTypes.Role, role)
        ], "TestAuth")));

        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(_state);
    }
}
