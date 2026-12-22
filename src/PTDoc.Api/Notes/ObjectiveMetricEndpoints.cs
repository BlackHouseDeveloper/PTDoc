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
            MovementId = request.MovementId?.Trim(),
            Value = request.Value.Trim(),
            Side = request.Side?.Trim(),
            Unit = request.Unit?.Trim(),
            IsWNL = request.IsWNL,
            LastModifiedUtc = DateTime.UtcNow
        };

        if (GradedObservations.IsGraded(metric.MetricType) && metric.MovementId is { Length: > 0 } identity)
        {
            var grade = GradedObservations.New(metric.BodyPart, metric.MetricType, identity, null, metric.Side);
            metric.ReferenceDocumentPath = grade.ReferenceDocumentPath;
            metric.ReferenceVersion = grade.ReferenceVersion;
        }

        var errors = ObjectiveMetricDimensions.Validate([DirectWriteInput(metric)]);
        if (errors.Count > 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["measurement"] = errors.ToArray() });

        var jsonError = await UpdateMeasurementJsonAsync(db, note, null, metric, cancellationToken);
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

        var savedRow = ObjectiveMetricInputV2.FromMetric(metric);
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

        var jsonError = await UpdateMeasurementJsonAsync(db, note, original, metric, cancellationToken);
        if (jsonError is not null) return jsonError;
        // Other authorship is recorded in the matching JSON row and checked there.
        var errors = ObjectiveMetricDimensions.Validate([DirectWriteInput(metric)],
            savedRow.MetricType == MetricType.Other ? null : [savedRow]);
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

        if (metric.MetricType == MetricType.MMT && string.IsNullOrWhiteSpace(metric.MovementId))
            return Results.Conflict(new { error = "Preserve the original unclassified observation." });

        var jsonError = await UpdateMeasurementJsonAsync(db, note, ObjectiveMetricResponse.FromMetric(metric), null, cancellationToken);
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
    private static async Task<IResult?> UpdateMeasurementJsonAsync(ApplicationDbContext db, ClinicalNote note,
        ObjectiveMetricResponse? original, ObjectiveMetric? updated, CancellationToken cancellationToken)
    {
        var createWithMetadata = original is null && updated is not null &&
            (updated.MetricType == MetricType.Other || updated.MovementId is not null);
        var requiresJson = createWithMetadata || original?.MetricType is MetricType.Other or MetricType.MMT || updated?.MetricType == MetricType.Other;
        JsonObject? root;
        try { root = JsonNode.Parse(note.ContentJson, new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject; }
        catch (JsonException) { return requiresJson ? MeasurementConflict() : null; }
        if (root is null) return requiresJson ? MeasurementConflict() : null;
        if (createWithMetadata && root.Count == 0)
        {
            root["schemaVersion"] = WorkspaceSchemaVersions.EvalReevalProgressV2;
            root["noteType"] = (int)note.NoteType;
        }
        if (createWithMetadata && (root["schemaVersion"] is not JsonValue schema ||
            !schema.TryGetValue<int>(out var version) || version != WorkspaceSchemaVersions.EvalReevalProgressV2))
            return MeasurementConflict();
        if (createWithMetadata && !root.ContainsKey("objective")) root["objective"] = new JsonObject();
        if (root["objective"] is not JsonObject objective) return requiresJson ? MeasurementConflict() : null;
        var unversioned = objective["measurementSchemaVersion"] is null;
        if (createWithMetadata && unversioned && !objective.ContainsKey("metrics")) objective["metrics"] = new JsonArray();
        if (objective["metrics"] is not JsonArray rows)
            return !requiresJson && unversioned && objective["metrics"] is null ? null : MeasurementConflict();

        var recorded = new Dictionary<JsonObject, ObjectiveMetricInputV2>();
        try
        {
            foreach (var node in rows)
            {
                if (node is not JsonObject entry || entry.Deserialize<ObjectiveMetricInputV2>(JsonOptions) is not { } input)
                    return MeasurementConflict();
                recorded.Add(entry, input);
            }
        }
        catch (JsonException) { return MeasurementConflict(); }

        JsonObject? row = null;
        if (unversioned)
        {
            // Read the persisted pre-edit state even when PUT has already changed a tracked entity.
            var metrics = db.ObjectiveMetrics.Where(m => m.NoteId == note.Id);
            var persisted = await (createWithMetadata ? metrics.AsTracking() : metrics.AsNoTracking())
                .OrderBy(m => m.Id).ToListAsync(cancellationToken);
            var claimed = new HashSet<JsonObject>();
            var missing = new List<ObjectiveMetric>();
            foreach (var metric in persisted)
            {
                var before = ObjectiveMetricResponse.FromMetric(metric);
                var matches = recorded.Where(pair => Matches(pair.Value, before, true)).Take(2).ToArray();
                if (matches.Length == 0)
                {
                    missing.Add(metric);
                    continue;
                }
                if (matches.Length != 1 || !claimed.Add(matches[0].Key)) return MeasurementConflict();
                // Promotion switches later edits to exact matching. Keep the original typed ID
                // and carry over the metadata that only the pre-migration JSON recorded.
                if (createWithMetadata && HasOnlyLegacyFields(before))
                    CopyLegacyMetadata(metric, matches[0].Value);
                if (metric.Id == original?.Id) row = matches[0].Key;
            }
            foreach (var metric in missing)
            {
                var before = ObjectiveMetricResponse.FromMetric(metric);
                // Conflicting copies of the same cell cannot safely become two observations.
                if (recorded.Any(pair => !claimed.Contains(pair.Key) && SameCell(pair.Value, before, true)))
                    return MeasurementConflict();
                var input = ObjectiveMetricInputV2.FromMetric(metric);
                var entry = JsonSerializer.SerializeToNode(input, JsonOptions)!.AsObject();
                recorded.Add(entry, input);
                claimed.Add(entry);
                rows.Add(entry);
                if (metric.Id == original?.Id) row = entry;
            }
        }
        else if (original is not null)
        {
            var matches = recorded.Where(pair => Matches(pair.Value, original, false)).Take(2).ToArray();
            if (matches.Length == 1) row = matches[0].Key;
        }

        var hasGradingSchema = objective["measurementSchemaVersion"] is JsonValue marker &&
            marker.TryGetValue<int>(out var measurementVersion) && measurementVersion == 2;
        if (original?.MetricType == MetricType.MMT &&
            (!hasGradingSchema || row is null || recorded[row].IsLegacyMmt))
            return Results.Conflict(new { error = "Preserve the original unclassified observation." });
        if (createWithMetadata && !hasGradingSchema)
        {
            foreach (var (entry, saved) in recorded)
                if (saved.MetricType == MetricType.MMT && !string.IsNullOrWhiteSpace(saved.MovementId))
                    entry["isLegacyMmt"] = true;
        }

        // Include relational-only historical rows reconciled above in the pre-insert snapshot.
        var baseline = createWithMetadata ? root.ToJsonString() : null;
        if (original is null)
        {
            var created = DirectWriteInput(updated!);
            row = JsonSerializer.SerializeToNode(created, JsonOptions)!.AsObject();
            rows.Add(row);
        }
        else
        {
            if (row is null) return MeasurementConflict();
            if (original.MetricType == MetricType.Other &&
                (!recorded.TryGetValue(row, out var other) || !other.IsAuthoredOther) &&
                (updated is null || (updated.MetricType, updated.BodyPart, updated.Value, updated.Side, updated.Unit, updated.IsWNL) !=
                    (original.MetricType, original.BodyPart, original.Value, original.Side, original.Unit, original.IsWNL)))
                return Results.Conflict(new { error = "Preserve the original unclassified observation." });
            if (updated is not null && (original.MotionMode.HasValue || original.MovementId is not null) &&
                ObjectiveMetricDimensions.Key(updated) != ObjectiveMetricDimensions.Key(original.BodyPart, original.MetricType,
                    original.MovementId, original.Name, original.Side, original.MotionMode, original.Unit))
                return Results.Conflict(new { error = "Change dimensioned observations in the note workspace." });

            if (updated is not null && unversioned && HasOnlyLegacyFields(original) && recorded.TryGetValue(row, out var existing))
                CopyLegacyMetadata(updated, existing);
        }

        if (updated is null)
            rows.Remove(row);
        else
        {
            // The typed row does not store authorship. A collision would make the next
            // direct edit or deletion impossible to associate with the correct JSON row.
            if (updated.MetricType == MetricType.Other)
            {
                var proposed = ObjectiveMetricResponse.FromMetric(updated);
                if (recorded.Any(pair => pair.Key != row && Matches(pair.Value, proposed, false)))
                    return MeasurementConflict();
            }
            row["bodyPart"] = (int)updated.BodyPart;
            row["metricType"] = (int)updated.MetricType;
            row["value"] = updated.Value;
            row["side"] = updated.Side;
            row["unit"] = updated.Unit;
            row["isWithinNormalLimits"] = updated.IsWNL;
        }
        if (original is not null && updated is not null && original.MetricType != updated.MetricType)
        {
            if (updated.MetricType == MetricType.Other) row["isAuthoredOther"] = true;
            else row.Remove("isAuthoredOther");
        }
        if (createWithMetadata)
        {
            if (GradedObservations.IsGraded(updated!.MetricType)) objective["measurementSchemaVersion"] = 2;
            else if (unversioned) objective["measurementSchemaVersion"] = 1;
            var errors = ObjectiveMetricDimensions.ValidateJsonRevision(baseline, root.ToJsonString());
            if (errors.Count > 0)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["measurement"] = errors.ToArray() });
        }
        note.ContentJson = root.ToJsonString();
        return null;
    }

    // The direct API explicitly selects Other. For updates, the JSON guard above
    // rejects any change to an unmarked historical row before field validation.
    private static ObjectiveMetricInputV2 DirectWriteInput(ObjectiveMetric metric)
    {
        var input = ObjectiveMetricInputV2.FromMetric(metric);
        input.IsAuthoredOther = metric.MetricType == MetricType.Other;
        return input;
    }

    private static IResult MeasurementConflict() =>
        Results.Conflict(new { error = "This measurement cannot be identified uniquely. Reload the note workspace." });

    private static void CopyLegacyMetadata(ObjectiveMetric metric, ObjectiveMetricInputV2 existing)
    {
        if (!string.IsNullOrEmpty(existing.Name)) metric.Name = existing.Name;
        metric.PreviousValue = existing.PreviousValue;
        metric.NormValue = existing.NormValue;
        metric.ReferenceDocumentPath = existing.ReferenceDocumentPath;
        metric.ReferenceVersion = existing.ReferenceVersion;
    }

    private static bool HasOnlyLegacyFields(ObjectiveMetricResponse metric) =>
        metric.Name is null && metric.MovementId is null && metric.MotionMode is null && metric.PreviousValue is null &&
        metric.NormValue is null && metric.ReferenceDocumentPath is null && metric.ReferenceVersion is null;

    private static bool SameCell(ObjectiveMetricInputV2 stored, ObjectiveMetricResponse metric, bool unversioned) =>
        unversioned && HasOnlyLegacyFields(metric)
            ? stored.BodyPart == metric.BodyPart && stored.MetricType == metric.MetricType &&
              stored.MovementId is null && stored.MotionMode is null && stored.Side == metric.Side && stored.Unit == metric.Unit
            : ObjectiveMetricDimensions.Key(stored) == ObjectiveMetricDimensions.Key(metric.BodyPart, metric.MetricType,
                metric.MovementId, metric.Name, metric.Side, metric.MotionMode, metric.Unit);

    private static bool Matches(ObjectiveMetricInputV2 stored, ObjectiveMetricResponse metric, bool unversioned) =>
        stored.Value == metric.Value && stored.IsWithinNormalLimits == metric.IsWNL && SameCell(stored, metric, unversioned) &&
        ((unversioned && HasOnlyLegacyFields(metric)) ||
         (stored.PreviousValue == metric.PreviousValue && stored.NormValue == metric.NormValue &&
          stored.ReferenceDocumentPath == metric.ReferenceDocumentPath && stored.ReferenceVersion == metric.ReferenceVersion));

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
