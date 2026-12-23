using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PTDoc.Application.Compliance;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.Services;
using PTDoc.Core.Models;

namespace PTDoc.Api.Notes;

public static class NoteWorkspaceV2Endpoints
{
    public static WebApplication MapNoteWorkspaceV2Endpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v2/notes/workspace")
            .WithTags("Note Workspace V2");

        group.MapGet("/{patientId:guid}/{noteId:guid}", LoadWorkspace)
            .RequireAuthorization(AuthorizationPolicies.NoteRead)
            .WithName("LoadNoteWorkspaceV2")
            .WithSummary("Load a typed v2 eval/reeval/progress workspace snapshot");

        group.MapGet("/{patientId:guid}/{noteId:guid}/intake-seed", GetEncounterEvaluationSeed)
            .RequireAuthorization(AuthorizationPolicies.NoteRead, AuthorizationPolicies.IntakeRead)
            .WithName("GetEncounterEvaluationSeedWorkspaceV2");

        group.MapGet("/{patientId:guid}/evaluation-seed", GetEvaluationSeed)
            .RequireAuthorization(AuthorizationPolicies.NoteRead)
            .WithName("GetEvaluationSeedWorkspaceV2")
            .WithSummary("Build a typed Evaluation workspace seed from the latest applicable intake");

        group.MapGet("/{patientId:guid}/re-evaluation-comparison", GetReEvaluationComparison)
            .RequireAuthorization(AuthorizationPolicies.NoteRead)
            .WithName("GetReEvaluationComparison")
            .WithSummary("Read signed baseline and prior status separately from current findings");

        group.MapGet("/{patientId:guid}/carry-forward", GetCarryForwardSeed)
            .RequireAuthorization(AuthorizationPolicies.NoteRead)
            .WithName("GetCarryForwardSeedWorkspaceV2")
            .WithSummary("Build a typed signed-note carry-forward seed for a new workspace draft");

        group.MapPost("/", SaveWorkspace)
            .RequireAuthorization(AuthorizationPolicies.NoteWrite)
            .WithName("SaveNoteWorkspaceV2")
            .WithSummary("Save a typed v2 eval/reeval/progress workspace snapshot");

        group.MapGet("/catalogs/body-regions/{bodyPart}", GetBodyRegionCatalog)
            .RequireAuthorization(AuthorizationPolicies.ClinicalStaff)
            .WithName("GetNoteWorkspaceV2BodyRegionCatalog")
            .WithSummary("Get source-backed reference data for a body region");

        group.MapGet("/catalogs/interventions", GetInterventionLibraryCatalog)
            .RequireAuthorization(AuthorizationPolicies.ClinicalStaff)
            .WithName("GetNoteWorkspaceV2InterventionLibraryCatalog")
            .WithSummary("Get the source-backed exercise and manual-technique library");

        group.MapGet("/lookup/icd10", SearchIcd10)
            .RequireAuthorization(AuthorizationPolicies.ClinicalStaff)
            .WithName("SearchNoteWorkspaceV2Icd10")
            .WithSummary("Search source-backed ICD-10 reference data");

        group.MapGet("/lookup/cpt", SearchCpt)
            .RequireAuthorization(AuthorizationPolicies.ClinicalStaff)
            .WithName("SearchNoteWorkspaceV2Cpt")
            .WithSummary("Search CPT reference data available to the v2 workspace");

        return app;
    }

    private static async Task<IResult> GetReEvaluationComparison(
        Guid patientId, [FromQuery] DateOnly serviceDate, INoteWorkspaceV2Service service, CancellationToken cancellationToken)
    {
        var comparison = await service.GetReEvaluationComparisonAsync(patientId, serviceDate, cancellationToken);
        return comparison is null ? Results.NotFound() : Results.Ok(comparison);
    }

    private static async Task<IResult> LoadWorkspace(
        Guid patientId,
        Guid noteId,
        INoteWorkspaceV2Service service,
        CancellationToken cancellationToken)
    {
        var workspace = await service.LoadAsync(patientId, noteId, cancellationToken);
        return workspace is null
            ? Results.NotFound(new { error = $"Workspace note {noteId} was not found for patient {patientId}." })
            : Results.Ok(workspace);
    }

    private static async Task<IResult> GetEncounterEvaluationSeed(
        Guid patientId, Guid noteId, INoteWorkspaceV2Service service, CancellationToken cancellationToken)
    {
        try
        {
            var seed = await service.GetEncounterEvaluationSeedAsync(patientId, noteId, cancellationToken);
            return seed is null ? Results.NotFound() : Results.Ok(seed);
        }
        catch (ProgressIntakeConflictException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }
    }

    private static async Task<IResult> GetEvaluationSeed(
        Guid patientId,
        INoteWorkspaceV2Service service,
        CancellationToken cancellationToken)
    {
        var seed = await service.GetEvaluationSeedAsync(patientId, cancellationToken);
        return seed is null
            ? Results.NotFound(new { error = $"No applicable intake seed was found for patient {patientId}." })
            : Results.Ok(seed);
    }

    private static async Task<IResult> GetCarryForwardSeed(
        Guid patientId,
        [FromQuery] NoteType noteType,
        INoteWorkspaceV2Service service,
        CancellationToken cancellationToken)
    {
        var seed = await service.GetCarryForwardSeedAsync(patientId, noteType, cancellationToken);
        return seed is null
            ? Results.NotFound(new { error = $"No applicable signed-note carry-forward seed was found for patient {patientId} and note type {noteType}." })
            : Results.Ok(seed);
    }

    private static async Task<IResult> SaveWorkspace(
        [FromBody] NoteWorkspaceV2SaveRequest request,
        INoteWorkspaceV2Service service,
        CancellationToken cancellationToken)
    {
        var validationErrors = new Dictionary<string, string[]>();

        if (request.PatientId == Guid.Empty)
        {
            validationErrors[nameof(request.PatientId)] = ["PatientId is required."];
        }

        if (request.DateOfService == default)
        {
            validationErrors[nameof(request.DateOfService)] = ["DateOfService is required."];
        }

        if (!Enum.IsDefined(typeof(NoteType), request.NoteType))
        {
            validationErrors[nameof(request.NoteType)] = [$"NoteType '{request.NoteType}' is not supported."];
        }

        if (validationErrors.Count > 0)
        {
            return Results.ValidationProblem(validationErrors);
        }

        try
        {
            var saved = await service.SaveAsync(request, cancellationToken);
            return saved.IsValid
                ? Results.Ok(saved)
                : Results.UnprocessableEntity(saved);
        }
        catch (UnauthorizedAccessException ex)
        {
            return Results.Json(new NoteWorkspaceV2SaveResponse
            {
                IsValid = false,
                Errors = [ex.Message]
            }, statusCode: StatusCodes.Status403Forbidden);
        }
        catch (KeyNotFoundException ex)
        {
            return Results.NotFound(new NoteWorkspaceV2SaveResponse
            {
                IsValid = false,
                Errors = [ex.Message]
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            return Results.Conflict(new NoteWorkspaceV2SaveResponse
            {
                IsValid = false,
                Errors = ["The note workspace changed while it was being saved. Reload the workspace and try again."]
            });
        }
        catch (InvalidOperationException ex)
        {
            return Results.Conflict(new NoteWorkspaceV2SaveResponse
            {
                IsValid = false,
                Errors = [ex.Message]
            });
        }
        catch (ArgumentException ex)
        {
            var response = new NoteWorkspaceV2SaveResponse
            {
                IsValid = false,
                Errors = [ex.Message]
            };

            if (request.Override?.RuleType is { } overrideRuleType)
            {
                response.RequiresOverride = true;
                response.RuleType = overrideRuleType;
                response.IsOverridable = true;
                response.OverrideRequirements =
                [
                    new OverrideRequirement
                    {
                        RuleType = overrideRuleType,
                        IsOverridable = true,
                        Message = ex.Message
                    }
                ];
            }

            return Results.UnprocessableEntity(response);
        }
    }

    private static IResult GetBodyRegionCatalog(
        BodyPart bodyPart,
        IWorkspaceReferenceCatalogService catalogs)
    {
        if (!Enum.IsDefined(typeof(BodyPart), bodyPart))
        {
            return Results.BadRequest(new { error = $"Unknown body part '{bodyPart}'." });
        }

        return Results.Ok(catalogs.GetBodyRegionCatalog(bodyPart));
    }

    private static IResult GetInterventionLibraryCatalog(IWorkspaceReferenceCatalogService catalogs) =>
        Results.Ok(catalogs.GetInterventionLibraryCatalog());

    private static IResult SearchIcd10(
        [FromQuery(Name = "q")] string? query,
        IWorkspaceReferenceCatalogService catalogs,
        [FromQuery] int take = 20)
    {
        var takeClamped = Math.Clamp(take, 1, 100);
        return Results.Ok(catalogs.SearchIcd10(query, takeClamped));
    }

    private static IResult SearchCpt(
        [FromQuery(Name = "q")] string? query,
        IWorkspaceReferenceCatalogService catalogs,
        [FromQuery] int take = 20)
    {
        var takeClamped = Math.Clamp(take, 1, 100);
        return Results.Ok(catalogs.SearchCpt(query, takeClamped));
    }
}
