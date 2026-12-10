using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PTDoc.Application.Compliance;
using PTDoc.Application.DTOs;
using PTDoc.Application.Identity;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.Services;
using PTDoc.Application.Sync;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Data;

namespace PTDoc.Api.Notes;

/// <summary>
/// CRUD endpoints for objective metrics on editable clinical notes.
/// Mutations are guarded: the parent note must not be finalized.
/// Sprint O: TDD §5.4 ObjectiveMetric
/// </summary>
public static class ObjectiveMetricEndpoints
{
    public static void MapObjectiveMetricEndpoints(this IEndpointRouteBuilder app)
    {
        var readGroup = app.MapGroup("/api/v1/notes/{noteId:guid}/objective-metrics")
            .WithTags("Notes")
            .RequireAuthorization(AuthorizationPolicies.NoteRead);

        var writeGroup = app.MapGroup("/api/v1/notes/{noteId:guid}/objective-metrics")
            .WithTags("Notes")
            .RequireAuthorization(AuthorizationPolicies.NoteWrite);

        readGroup.MapGet("/", GetMetrics)
            .WithName("GetObjectiveMetrics")
            .WithSummary("Get all objective metrics for a note");

        writeGroup.MapPost("/", AddMetric)
            .WithName("AddObjectiveMetric")
            .WithSummary("Add an objective metric to an editable note");

        writeGroup.MapPut("/{metricId:guid}", UpdateMetric)
            .WithName("UpdateObjectiveMetric")
            .WithSummary("Update an objective metric on an editable note");

        writeGroup.MapDelete("/{metricId:guid}", DeleteMetric)
            .WithName("DeleteObjectiveMetric")
            .WithSummary("Delete an objective metric from an editable note");
    }

    // GET /api/v1/notes/{noteId}/objective-metrics
    private static async Task<IResult> GetMetrics(
        Guid noteId,
        [FromServices] ApplicationDbContext db,
        CancellationToken cancellationToken)
    {
        var noteExists = await db.ClinicalNotes
            .AsNoTracking()
            .AnyAsync(n => n.Id == noteId, cancellationToken);

        if (!noteExists)
            return Results.NotFound(new { error = $"Note {noteId} not found." });

        var metrics = await db.ObjectiveMetrics
            .AsNoTracking()
            .Where(m => m.NoteId == noteId)
            .ToListAsync(cancellationToken);

        return Results.Ok(metrics.Select(ObjectiveMetricResponse.FromMetric));
    }

    // POST /api/v1/notes/{noteId}/objective-metrics
    private static async Task<IResult> AddMetric(
        Guid noteId,
        [FromBody] CreateObjectiveMetricRequest request,
        [FromServices] ApplicationDbContext db,
        [FromServices] IAuditService auditService,
        [FromServices] IIdentityContextAccessor identityContext,
        [FromServices] ISyncEngine syncEngine,
        CancellationToken cancellationToken)
    {
        var note = await db.ClinicalNotes
            .FirstOrDefaultAsync(n => n.Id == noteId, cancellationToken);

        if (note is null)
            return Results.NotFound(new { error = $"Note {noteId} not found." });

        var finalizedResult = await RejectIfFinalizedAsync(
            note,
            auditService,
            identityContext,
            "ObjectiveMetricEndpoints.AddMetric",
            cancellationToken);
        if (finalizedResult is not null)
            return finalizedResult;

        if (string.IsNullOrWhiteSpace(request.Value))
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                { nameof(request.Value), ["Value is required."] }
            });

        var metric = new ObjectiveMetric
        {
            NoteId = noteId,
            BodyPart = request.BodyPart,
            MetricType = request.MetricType,
            Value = request.Value.Trim(),
            Side = request.Side?.Trim(),
            Unit = request.Unit?.Trim(),
            IsWNL = request.IsWNL,
            LastModifiedUtc = DateTime.UtcNow
        };

        var jsonError = UpdateMeasurementJson(note, null, metric);
        if (jsonError is not null) return jsonError;
        db.ObjectiveMetrics.Add(metric);

        // Update parent note sync/audit fields so metric changes propagate to clients
        note.LastModifiedUtc = DateTime.UtcNow;
        note.ModifiedByUserId = identityContext.GetCurrentUserId();
        note.SyncState = SyncState.Pending;

        await db.SaveChangesAsync(cancellationToken);
        await syncEngine.EnqueueAsync("ClinicalNote", noteId, SyncOperation.Update, cancellationToken);

        return Results.Created(
            $"/api/v1/notes/{noteId}/objective-metrics/{metric.Id}",
            ObjectiveMetricResponse.FromMetric(metric));
    }

    // PUT /api/v1/notes/{noteId}/objective-metrics/{metricId}
    private static async Task<IResult> UpdateMetric(
        Guid noteId,
        Guid metricId,
        [FromBody] UpdateObjectiveMetricRequest request,
        [FromServices] ApplicationDbContext db,
        [FromServices] IAuditService auditService,
        [FromServices] IIdentityContextAccessor identityContext,
        [FromServices] ISyncEngine syncEngine,
        CancellationToken cancellationToken)
    {
        var note = await db.ClinicalNotes
            .FirstOrDefaultAsync(n => n.Id == noteId, cancellationToken);

        if (note is null)
            return Results.NotFound(new { error = $"Note {noteId} not found." });

        var finalizedResult = await RejectIfFinalizedAsync(
            note,
            auditService,
            identityContext,
            "ObjectiveMetricEndpoints.UpdateMetric",
            cancellationToken);
        if (finalizedResult is not null)
            return finalizedResult;

        var metric = await db.ObjectiveMetrics
            .FirstOrDefaultAsync(m => m.Id == metricId && m.NoteId == noteId, cancellationToken);

        if (metric is null)
            return Results.NotFound(new { error = $"Metric {metricId} not found on note {noteId}." });

        var original = ObjectiveMetricResponse.FromMetric(metric);
        if (request.BodyPart is not null)
            metric.BodyPart = request.BodyPart.Value;

        if (request.MetricType is not null)
            metric.MetricType = request.MetricType.Value;

        if (request.Value is not null)
        {
            if (string.IsNullOrWhiteSpace(request.Value))
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    { nameof(request.Value), ["Value cannot be empty."] }
                });
            metric.Value = request.Value.Trim();
        }

        if (request.Side is not null)
            metric.Side = request.Side.Trim();

        if (request.Unit is not null)
            metric.Unit = request.Unit.Trim();

        if (request.IsWNL is not null)
            metric.IsWNL = request.IsWNL.Value;

        var jsonError = UpdateMeasurementJson(note, original, metric);
        if (jsonError is not null) return jsonError;
        var errors = ObjectiveMetricDimensions.Validate([ObjectiveMetricInputV2.FromMetric(metric)]);
        if (errors.Count > 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["measurement"] = errors.ToArray() });

        metric.LastModifiedUtc = DateTime.UtcNow;

        // Update parent note sync/audit fields
        note.LastModifiedUtc = DateTime.UtcNow;
        note.ModifiedByUserId = identityContext.GetCurrentUserId();
        note.SyncState = SyncState.Pending;

        await db.SaveChangesAsync(cancellationToken);
        await syncEngine.EnqueueAsync("ClinicalNote", noteId, SyncOperation.Update, cancellationToken);

        return Results.Ok(ObjectiveMetricResponse.FromMetric(metric));
    }

    // DELETE /api/v1/notes/{noteId}/objective-metrics/{metricId}
    private static async Task<IResult> DeleteMetric(
        Guid noteId,
        Guid metricId,
        [FromServices] ApplicationDbContext db,
        [FromServices] IAuditService auditService,
        [FromServices] IIdentityContextAccessor identityContext,
        [FromServices] ISyncEngine syncEngine,
        CancellationToken cancellationToken)
    {
        var note = await db.ClinicalNotes
            .FirstOrDefaultAsync(n => n.Id == noteId, cancellationToken);

        if (note is null)
            return Results.NotFound(new { error = $"Note {noteId} not found." });

        var finalizedResult = await RejectIfFinalizedAsync(
            note,
            auditService,
            identityContext,
            "ObjectiveMetricEndpoints.DeleteMetric",
            cancellationToken);
        if (finalizedResult is not null)
            return finalizedResult;

        var metric = await db.ObjectiveMetrics
            .FirstOrDefaultAsync(m => m.Id == metricId && m.NoteId == noteId, cancellationToken);

        if (metric is null)
            return Results.NotFound(new { error = $"Metric {metricId} not found on note {noteId}." });

        var jsonError = UpdateMeasurementJson(note, ObjectiveMetricResponse.FromMetric(metric), null);
        if (jsonError is not null) return jsonError;
        db.ObjectiveMetrics.Remove(metric);

        // Update parent note sync/audit fields
        note.LastModifiedUtc = DateTime.UtcNow;
        note.ModifiedByUserId = identityContext.GetCurrentUserId();
        note.SyncState = SyncState.Pending;

        await db.SaveChangesAsync(cancellationToken);
        await syncEngine.EnqueueAsync("ClinicalNote", noteId, SyncOperation.Update, cancellationToken);

        return Results.NoContent();
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // Update the same JSON row in the parent note transaction. Preserve unknown fields in
    // the clinical document, and never guess between indistinguishable legacy rows.
    private static IResult? UpdateMeasurementJson(ClinicalNote note, ObjectiveMetricResponse? original, ObjectiveMetric? updated)
    {
        JsonObject? root;
        try { root = JsonNode.Parse(note.ContentJson, new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject; }
        catch (JsonException) { return null; } // Legacy relational-only note.
        if (root?["objective"] is not JsonObject objective || objective["metrics"] is not JsonArray rows ||
            (rows.Count == 0 && objective["measurementSchemaVersion"] is null)) return null;

        JsonObject row;
        if (original is null)
        {
            row = new JsonObject();
            rows.Add(row);
        }
        else
        {
            var key = ObjectiveMetricDimensions.Key(original.BodyPart, original.MetricType, original.MovementId,
                original.Name, original.Side, original.MotionMode, original.Unit);
            if (updated is not null && (original.MotionMode.HasValue || original.MovementId is not null) &&
                ObjectiveMetricDimensions.Key(updated) != key)
                return Results.Conflict(new { error = "Change dimensioned observations in the note workspace." });

            // Pre-dimension workspace writes stored only region, type, value and WNL.
            // All seven added columns are null on those relational rows after migration.
            var legacy = objective["measurementSchemaVersion"] is null && original.Name is null &&
                original.MovementId is null && original.MotionMode is null && original.PreviousValue is null &&
                original.NormValue is null && original.ReferenceDocumentPath is null && original.ReferenceVersion is null;
            var matches = rows.OfType<JsonObject>()
                .Select(node => (Node: node, Metric: node.Deserialize<ObjectiveMetricInputV2>(JsonOptions)))
                .Where(pair =>
                {
                    var stored = pair.Metric;
                    if (stored is null || stored.Value != original.Value || stored.IsWithinNormalLimits != original.IsWNL)
                        return false;
                    if (legacy)
                        return stored.BodyPart == original.BodyPart && stored.MetricType == original.MetricType &&
                            stored.MovementId is null && stored.MotionMode is null && stored.Side == original.Side && stored.Unit == original.Unit;
                    return ObjectiveMetricDimensions.Key(stored) == key &&
                        stored.PreviousValue == original.PreviousValue && stored.NormValue == original.NormValue &&
                        stored.ReferenceDocumentPath == original.ReferenceDocumentPath && stored.ReferenceVersion == original.ReferenceVersion;
                }).Take(2).ToArray();
            if (matches.Length != 1)
                return Results.Conflict(new { error = "This measurement cannot be identified uniquely. Reload the note workspace." });
            row = matches[0].Node;
            if (legacy && updated is not null)
            {
                var recorded = matches[0].Metric!;
                updated.Name = recorded.Name;
                updated.PreviousValue = recorded.PreviousValue;
                updated.NormValue = recorded.NormValue;
                updated.ReferenceDocumentPath = recorded.ReferenceDocumentPath;
                updated.ReferenceVersion = recorded.ReferenceVersion;
            }
        }

        if (updated is null)
            rows.Remove(row);
        else
        {
            row["bodyPart"] = (int)updated.BodyPart;
            row["metricType"] = (int)updated.MetricType;
            row["value"] = updated.Value;
            row["side"] = updated.Side;
            row["unit"] = updated.Unit;
            row["isWithinNormalLimits"] = updated.IsWNL;
        }
        note.ContentJson = root.ToJsonString();
        return null;
    }

    private static async Task<IResult?> RejectIfFinalizedAsync(
        ClinicalNote note,
        IAuditService auditService,
        IIdentityContextAccessor identityContext,
        string source,
        CancellationToken cancellationToken)
    {
        if (!note.IsFinalized)
        {
            return null;
        }

        await auditService.LogRuleEvaluationAsync(
            AuditEvent.EditBlockedSignedNote(note.Id, identityContext.TryGetCurrentUserId(), source),
            cancellationToken);

        return Results.UnprocessableEntity(new
        {
            error = "Signed notes cannot be modified. Create addendum."
        });
    }
}

/// <summary>Request DTO for updating an objective metric (all fields optional).</summary>
public sealed class UpdateObjectiveMetricRequest
{
    public BodyPart? BodyPart { get; set; }
    public MetricType? MetricType { get; set; }
    public string? Value { get; set; }
    public string? Side { get; set; }
    public string? Unit { get; set; }
    public bool? IsWNL { get; set; }
}
