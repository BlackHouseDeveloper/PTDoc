using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Data;

namespace PTDoc.Infrastructure.Notes.Workspace;

/// <summary>Keep typed observations in the same transaction as versioned note JSON, including offline writes.</summary>
public static class ObjectiveMetricPersistence
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static bool HasAuthoritativeRom(WorkspaceObjectiveV2? objective) =>
        objective?.MeasurementSchemaVersion is not null || objective?.Metrics?.Any(m => m?.MetricType == MetricType.ROM) == true;

    public static async Task<IReadOnlyList<ObjectiveMetricInputV2>> ReadLegacyRomForExportAsync(
        ApplicationDbContext db, Guid noteId, string contentJson, CancellationToken ct = default)
    {
        try
        {
            var payload = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(contentJson, JsonOptions);
            if (HasAuthoritativeRom(payload?.Objective))
                return [];
        }
        catch (JsonException) { /* A legacy note can have only relational measurements. */ }

        var metrics = await db.ObjectiveMetrics.AsNoTracking().Where(m => m.NoteId == noteId && m.MetricType == MetricType.ROM)
            .OrderBy(m => m.Id).ToListAsync(ct);
        return metrics.Select(ObjectiveMetricInputV2.FromMetric).ToList();
    }

    public static async Task<IReadOnlyList<ObjectiveMetricInputV2>> ReadLegacyGradesForExportAsync(
        ApplicationDbContext db, Guid noteId, string contentJson, CancellationToken ct = default)
    {
        WorkspaceObjectiveV2? objective = null;
        try { objective = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(contentJson, JsonOptions)?.Objective; }
        catch (JsonException) { /* Legacy notes can contain only relational observations. */ }
        if (objective?.MeasurementSchemaVersion is not null) return [];
        var rows = await db.ObjectiveMetrics.AsNoTracking().Where(m => m.NoteId == noteId &&
            (m.MetricType == MetricType.MMT || m.MetricType == MetricType.Other || m.MetricType == MetricType.JointMobility))
            .OrderBy(m => m.Id).ToListAsync(ct);
        return rows.Select(ObjectiveMetricInputV2.FromMetric).ToList();
    }

    internal static async Task<IReadOnlyList<ObjectiveMetricInputV2>> ReadGradeSnapshotAsync(
        ApplicationDbContext db, ClinicalNote? note, string? incomingJson, CancellationToken ct)
    {
        if (note is null || !ObjectiveMetricDimensions.NeedsStoredGradeSnapshot(note.ContentJson, incomingJson)) return [];
        var stored = await db.ObjectiveMetrics.AsNoTracking().Where(m => m.NoteId == note.Id &&
            (m.MetricType == MetricType.MMT || m.MetricType == MetricType.Other || m.MetricType == MetricType.JointMobility)).ToListAsync(ct);
        return stored.Select(ObjectiveMetricInputV2.FromMetric).ToList();
    }

    internal static async Task ReplaceVersionedAsync(ApplicationDbContext db, ClinicalNote note, CancellationToken ct)
    {
        NoteWorkspaceV2Payload? payload;
        try { payload = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(note.ContentJson, JsonOptions); }
        catch (JsonException) { return; }
        if (payload?.Objective is { MeasurementSchemaVersion: null } objective)
        {
            // A workspace save can mirror authored Other rows before the note has a
            // measurement version. Only that validated subset is authoritative here.
            var original = db.Entry(note).Property(n => n.ContentJson).OriginalValue;
            if (original != note.ContentJson && ObjectiveMetricDimensions.AuthoredOtherChanged(original, objective))
            {
                var pending = objective.Metrics.Where(m => m.MetricType == MetricType.Other).ToList();
                var stored = await db.ObjectiveMetrics.Where(m => m.NoteId == note.Id && m.MetricType == MetricType.Other).ToListAsync(ct);
                // Consume each exact copy once so unchanged rows keep their IDs, including duplicates.
                foreach (var metric in stored)
                {
                    var copy = ObjectiveMetricInputV2.FromMetric(metric);
                    var index = pending.FindIndex(row => ObjectiveMetricDimensions.SameStoredMeasurement(row, copy));
                    if (index < 0) db.ObjectiveMetrics.Remove(metric);
                    else pending.RemoveAt(index);
                }
                AddRows(db, note, pending);
            }
            return;
        }
        if (payload?.Objective?.MeasurementSchemaVersion is not (1 or 2)) return;
        if (await FillComparisonsAsync(db, note, payload.Objective.Metrics, ct))
            note.ContentJson = JsonSerializer.Serialize(payload, JsonOptions);
        await ReplaceAsync(db, note, payload.Objective.Metrics, ct);
    }

    internal static async Task<bool> FillComparisonsAsync(ApplicationDbContext db, ClinicalNote note,
        IEnumerable<ObjectiveMetricInputV2> rows, CancellationToken ct)
    {
        var current = rows.ToList();
        var missing = current.Where(row => string.IsNullOrWhiteSpace(row.PreviousValue) &&
            !GradedObservations.IsUnclassified(row) &&
            (row.MetricType != MetricType.ROM || CanCompareRom(row))).ToList();
        if (missing.Count == 0) return false;

        var regions = missing.Select(row => row.BodyPart).Distinct().ToArray();
        var history = await db.ObjectiveMetrics.AsNoTracking()
            .Where(m => regions.Contains(m.BodyPart) && m.NoteId != note.Id && m.Note != null
                && m.Note.PatientId == note.PatientId && m.Note.ClinicId == note.ClinicId
                && m.Note.DateOfService < note.DateOfService && m.Value != "")
            .Select(m => new
            {
                m.NoteId,
                m.BodyPart,
                m.MetricType,
                m.MovementId,
                m.Name,
                m.Side,
                m.MotionMode,
                m.Unit,
                m.Value,
                m.Note!.DateOfService
            }).ToListAsync(ct);
        // A typed MMT value and movement ID alone cannot establish the original scale.
        var strengthKeys = missing.Where(row => row.MetricType == MetricType.MMT).Select(ObjectiveMetricDimensions.Key).ToHashSet();
        var noteIds = history.Where(m => m.MetricType == MetricType.MMT && strengthKeys.Contains(
            ObjectiveMetricDimensions.Key(m.BodyPart, m.MetricType, m.MovementId, m.Name, m.Side, m.MotionMode, m.Unit)))
            .Select(m => m.NoteId).Distinct().ToArray();
        if (noteIds.Length > 0)
        {
            var notes = await db.ClinicalNotes.AsNoTracking().Where(n => noteIds.Contains(n.Id))
                .Select(n => new { n.Id, n.ContentJson }).ToListAsync(ct);
            var confirmed = notes.SelectMany(n => ObjectiveMetricDimensions.RecordedStrengthGrades(n.ContentJson)
                .Select(row => (n.Id, Key: ObjectiveMetricDimensions.Key(row), row.Value))).ToHashSet();
            // One confirmed grade can account for only one typed copy, even when
            // a legacy row in the same note has identical dimensions and value.
            history.RemoveAll(m => m.MetricType == MetricType.MMT && !confirmed.Remove((m.NoteId,
                ObjectiveMetricDimensions.Key(m.BodyPart, m.MetricType, m.MovementId, m.Name, m.Side, m.MotionMode, m.Unit), m.Value)));
        }
        var byCell = history.Where(m => !GradedObservations.IsGraded(m.MetricType) || !string.IsNullOrWhiteSpace(m.MovementId)).ToLookup(m => ObjectiveMetricDimensions.Key(m.BodyPart, m.MetricType,
            m.MovementId, m.Name, m.Side, m.MotionMode, m.Unit));
        // Older non-ROM rows lack a movement name. Match only when both ends
        // identify one observation using the dimensions those rows retained.
        var byLegacyCell = history.Where(m => m.MetricType != MetricType.ROM).ToLookup(m =>
            ObjectiveMetricDimensions.Key(m.BodyPart, m.MetricType, null, null, m.Side, m.MotionMode, m.Unit));
        var currentByLegacyCell = current.Where(m => m.MetricType != MetricType.ROM)
            .ToLookup(m => ObjectiveMetricDimensions.Key(m) with { Movement = string.Empty });
        var changed = false;
        foreach (var row in missing)
        {
            var key = ObjectiveMetricDimensions.Key(row);
            var matches = byCell[key];
            var fallback = !byCell.Contains(key);
            if (fallback)
            {
                var legacyKey = key with { Movement = string.Empty };
                if (row.MetricType == MetricType.ROM || GradedObservations.IsStructured(row) || !byLegacyCell.Contains(legacyKey) || currentByLegacyCell[legacyKey].Count() != 1)
                    continue;
                matches = byLegacyCell[legacyKey];
            }
            var latestDate = matches.Max(m => m.DateOfService);
            var latest = matches.Where(m => m.DateOfService == latestDate).Take(2).ToArray();
            if (latest.Length != 1) continue;
            if (fallback && (!string.IsNullOrWhiteSpace(latest[0].Name) || !string.IsNullOrWhiteSpace(latest[0].MovementId))) continue;
            if (GradedObservations.IsStructured(row) &&
                !GradedObservations.Grades(row.MetricType).Contains(latest[0].Value, StringComparer.Ordinal)) continue;
            row.PreviousValue = latest[0].Value;
            changed = true;
        }
        return changed;
    }

    private static bool CanCompareRom(ObjectiveMetricInputV2 row) =>
        row.BodyPart != BodyPart.Other && row.MotionMode.HasValue && !string.IsNullOrWhiteSpace(row.Unit) &&
        (!string.IsNullOrWhiteSpace(row.MovementId) || !string.IsNullOrWhiteSpace(row.Name)) &&
        (!ObjectiveMetricDimensions.IsPaired(row.BodyPart) || row.Side is "Left" or "Right");

    internal static async Task ReplaceAsync(ApplicationDbContext db, ClinicalNote note, IEnumerable<ObjectiveMetricInputV2> rows, CancellationToken ct)
    {
        var existing = await db.ObjectiveMetrics.Where(m => m.NoteId == note.Id).ToListAsync(ct);
        db.ObjectiveMetrics.RemoveRange(existing);
        note.ObjectiveMetrics.Clear();
        AddRows(db, note, rows);
    }

    private static void AddRows(ApplicationDbContext db, ClinicalNote note, IEnumerable<ObjectiveMetricInputV2> rows)
    {
        foreach (var m in rows.Where(m => m.IsWithinNormalLimits || !string.IsNullOrWhiteSpace(m.Value) || m.MotionMode.HasValue || m.MovementId is not null || GradedObservations.IsUnclassified(m)))
            db.ObjectiveMetrics.Add(new ObjectiveMetric
            {
                NoteId = note.Id,
                Note = note,
                Name = m.Name,
                BodyPart = m.BodyPart,
                MetricType = m.MetricType,
                Value = m.Value,
                IsWNL = m.IsWithinNormalLimits,
                MovementId = m.MovementId,
                Side = m.Side,
                MotionMode = m.MotionMode,
                Unit = m.Unit,
                NormValue = m.NormValue,
                PreviousValue = m.PreviousValue,
                ReferenceDocumentPath = m.ReferenceDocumentPath,
                ReferenceVersion = m.ReferenceVersion
            });
    }
}
