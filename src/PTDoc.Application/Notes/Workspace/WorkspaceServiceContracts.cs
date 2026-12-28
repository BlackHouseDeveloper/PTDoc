using PTDoc.Core.Models;

namespace PTDoc.Application.Notes.Workspace;

public interface INoteWorkspaceV2Service
{
    Task<ReEvaluationComparison?> GetReEvaluationComparisonAsync(Guid patientId, DateOnly serviceDate, CancellationToken cancellationToken = default);
    Task<NoteWorkspaceV2EvaluationSeedResponse?> GetEncounterEvaluationSeedAsync(Guid patientId, Guid noteId, CancellationToken cancellationToken = default);
    Task<NoteWorkspaceV2LoadResponse?> LoadAsync(Guid patientId, Guid noteId, CancellationToken cancellationToken = default);
    Task<NoteWorkspaceV2EvaluationSeedResponse?> GetEvaluationSeedAsync(Guid patientId, CancellationToken cancellationToken = default);
    Task<NoteWorkspaceV2CarryForwardResponse?> GetCarryForwardSeedAsync(Guid patientId, NoteType targetNoteType, CancellationToken cancellationToken = default);
    Task<NoteWorkspaceV2SaveResponse> SaveAsync(NoteWorkspaceV2SaveRequest request, CancellationToken cancellationToken = default);
}

public interface IWorkspaceReferenceCatalogService
{
    BodyRegionCatalog GetBodyRegionCatalog(BodyPart bodyPart);
    InterventionLibraryCatalog GetInterventionLibraryCatalog();
    InterventionLibraryItem? GetInterventionLibraryItem(string itemId);
    IReadOnlyList<CodeLookupEntry> SearchIcd10(string? query, int take = 20);
    IReadOnlyList<CodeLookupEntry> SearchCpt(string? query, int take = 20);
}

public interface IPlanOfCareCalculator
{
    ComputedPlanOfCareV2 Compute(PlanOfCareComputationRequest request);
}

public interface IAssessmentCompositionService
{
    AssessmentCompositionResult Compose(NoteWorkspaceV2Payload payload, Patient patient);
}

public interface IGoalManagementService
{
    IReadOnlyList<WorkspaceGoalSuggestionV2> SuggestGoals(NoteWorkspaceV2Payload payload, Patient patient);
    IReadOnlyList<SuggestedGoalTransition> ReconcileGoals(
        NoteWorkspaceV2Payload payload,
        IReadOnlyCollection<PatientGoal> activeGoals);
}
