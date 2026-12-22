using System.Text.Json;
using System.Text.RegularExpressions;
using PTDoc.Application.DTOs;
using PTDoc.Core.Models;

namespace PTDoc.Application.Notes.Workspace;

public readonly record struct ObjectiveMetricKey(BodyPart Region, MetricType Type, string Movement, string Side, RomMotionMode? Mode, string Unit);

public sealed record RomMovementDefinition(string Id, string Name, string? ReferenceValue, string? Unit,
    string? ReferenceDocumentPath, string? ReferenceVersion);

/// <summary>Observation dimensions, shared by ROM entry, storage and comparison. Never infers legacy mode.</summary>
public static class ObjectiveMetricDimensions
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static bool IsSpine(BodyPart region) => region is BodyPart.Cervical or BodyPart.Thoracic or BodyPart.Lumbar;
    public static bool IsPaired(BodyPart region) => region is BodyPart.Shoulder or BodyPart.Elbow or BodyPart.Wrist
        or BodyPart.Hand or BodyPart.Hip or BodyPart.Knee or BodyPart.Ankle or BodyPart.Foot;

    public static bool AppliesToRegion(BodyPart region, string label) => region switch
    {
        BodyPart.Cervical or BodyPart.Thoracic or BodyPart.Lumbar => true,
        BodyPart.Hand => new[] { "MCP ", "PIP ", "DIP ", "Thumb " }.Any(prefix => label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)),
        BodyPart.Foot => label.StartsWith("Great Toe ", StringComparison.OrdinalIgnoreCase) || label.StartsWith("Foot ", StringComparison.OrdinalIgnoreCase),
        _ => label.StartsWith(region + " ", StringComparison.OrdinalIgnoreCase)
    };

    public static RomMovementDefinition FromCatalog(BodyPart region, string label, CatalogAvailability availability)
    {
        var parts = label.Split(':', 2, StringSplitOptions.TrimEntries);
        var name = parts[0];
        var id = $"{region.ToString().ToLowerInvariant()}:{Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-')}";
        var reference = parts.Length == 2 ? parts[1] : null;
        return new(id, name, reference, reference?.Contains("degrees", StringComparison.OrdinalIgnoreCase) == true ? "degrees" : null,
            availability.Provenance?.DocumentPath, availability.Provenance?.Version);
    }

    public static IReadOnlyList<ObjectiveMetricInputV2> CreateRomRows(BodyPart region, RomMovementDefinition movement)
    {
        string?[] sides = IsPaired(region) ? ["Left", "Right"] : [null];
        return sides.SelectMany(side => new[] { RomMotionMode.Active, RomMotionMode.Passive }.Select(mode => new ObjectiveMetricInputV2
        {
            MovementId = movement.Id,
            Name = movement.Name,
            BodyPart = region,
            MetricType = MetricType.ROM,
            Side = side,
            MotionMode = mode,
            Unit = movement.Unit,
            NormValue = movement.ReferenceValue,
            ReferenceDocumentPath = movement.ReferenceDocumentPath,
            ReferenceVersion = movement.ReferenceVersion
        })).ToList();
    }

    public static ObjectiveMetricKey Key(BodyPart region, MetricType type, string? movementId, string? name, string? side, RomMotionMode? mode, string? unit)
        => new(region, type, Normalize(string.IsNullOrWhiteSpace(movementId) ? name : movementId), Normalize(side), mode, Normalize(unit));
    public static ObjectiveMetricKey Key(ObjectiveMetricInputV2 m) => Key(m.BodyPart, m.MetricType, m.MovementId, m.Name, m.Side, m.MotionMode, m.Unit);
    public static ObjectiveMetricKey Key(ObjectiveMetric m) => Key(m.BodyPart, m.MetricType, m.MovementId, m.Name, m.Side, m.MotionMode, m.Unit);
    private static string Normalize(string? value) => (value ?? string.Empty).Trim().ToUpperInvariant();

    public static IReadOnlyList<string> Validate(IEnumerable<ObjectiveMetricInputV2> rows,
        IEnumerable<ObjectiveMetricInputV2>? savedRows = null)
    {
        var errors = new List<string>();
        var seen = new HashSet<ObjectiveMetricKey>();
        // A legacy exemption belongs to one exact saved row, including its original grade and provenance.
        var historical = (savedRows ?? []).Where(GradedObservations.RequiresLegacyPreservation)
            .GroupBy(row => JsonSerializer.Serialize(row, JsonOptions))
            .ToDictionary(group => group.Key, group => group.Count());
        foreach (var m in rows)
        {
            if (m is null || m.Value is null)
            {
                errors.Add("Supply a measurement row with a current value or an empty string.");
                continue;
            }
            if (m.IsAuthoredOther && m.MetricType != MetricType.Other)
                errors.Add("Only an Other measurement may carry the explicit Other designation.");
            if (GradedObservations.RequiresLegacyPreservation(m))
            {
                var snapshot = JsonSerializer.Serialize(m, JsonOptions);
                if (historical.TryGetValue(snapshot, out var copies) && copies > 0)
                {
                    historical[snapshot] = copies - 1;
                    continue;
                }
                if (m.MetricType == MetricType.Other)
                    errors.Add("Only an unchanged saved observation can be unclassified. Mark new Other observations as authored.");
            }
            if (m.IsLegacyMmt)
                errors.Add("Only an unchanged historical MMT observation can retain its original scale.");
            if (m.MotionMode.HasValue && (!Enum.IsDefined(m.MotionMode.Value) || m.MetricType != MetricType.ROM))
                errors.Add("Active/passive mode is valid only for ROM observations.");
            if (m.MotionMode.HasValue && IsSpine(m.BodyPart) && !string.IsNullOrWhiteSpace(m.Side))
                errors.Add("Spine ROM uses an unsided observation; do not assign an artificial limb side.");
            if (m.MotionMode.HasValue && IsPaired(m.BodyPart) && m.Side is not ("Left" or "Right"))
                errors.Add("Select Left or Right for a paired-region ROM observation.");
            if ((m.MotionMode.HasValue || !string.IsNullOrWhiteSpace(m.MovementId)) && !seen.Add(Key(m)))
                errors.Add("Duplicate movement, side and mode observations are not allowed.");
            if (!Enum.IsDefined(m.MetricType)) errors.Add("Unknown objective measurement kind.");
            errors.AddRange(GradedObservations.Validate(m));
            Check(m.Name, 200); Check(m.Value, 200); Check(m.PreviousValue, 200); Check(m.NormValue, 200);
            Check(m.MovementId, 160); Check(m.Side, 20); Check(m.Unit, 50); Check(m.ReferenceDocumentPath, 500); Check(m.ReferenceVersion, 100);
        }
        if (historical.Any(entry => entry.Value > 0))
            errors.Add("Preserve the original unclassified observations when saving this note.");
        return errors;
        void Check(string? value, int limit) { if (value?.Length > limit) errors.Add($"An objective measurement field exceeds its {limit}-character limit."); }
    }
    /// <summary>Used by workspace, legacy note and offline writes, never by historical readers.</summary>
    public static IReadOnlyList<string> ValidateJsonRevision(string? existingJson, string? incomingJson,
        IEnumerable<ObjectiveMetricInputV2>? storedMetrics = null, bool replacesAllMetrics = false)
    {
        var old = ReadObjective(existingJson, out var invalidOldMeasurements);
        var current = ReadObjective(incomingJson, out var invalidNewMeasurements);
        if (invalidNewMeasurements)
            return ["The objective measurement data could not be read. Supply a valid measurements list."];
        // An unversioned MMT ID can round-trip only as an exact historical copy
        // in Validate below. Other dimensions still require a version marker.
        static bool RequiresVersion(ObjectiveMetricInputV2 m) =>
            m is not null && (m.MotionMode.HasValue ||
                m.MovementId is not null && m is not { MetricType: MetricType.MMT, IsLegacyMmt: true });
        var oldHasDimensions = invalidOldMeasurements || old?.MeasurementSchemaVersion is not null || old?.Metrics?.Any(RequiresVersion) == true;
        var newHasDimensions = current?.Metrics?.Any(RequiresVersion) == true;
        var version = current?.MeasurementSchemaVersion;
        var needsGradingSchema = old?.MeasurementSchemaVersion == 2 ||
            (current?.Metrics ?? []).Concat(old?.Metrics ?? []).Any(m =>
                m is not null && (m.MetricType == MetricType.JointMobility || GradedObservations.IsStructured(m)));
        if (old?.MeasurementSchemaVersion is not (null or 1 or 2) || version is not (null or 1 or 2) || (oldHasDimensions || newHasDimensions) && version is null ||
            needsGradingSchema && version != 2)
            return ["Use a compatible note editor to preserve the measurement kinds, dimensions and their schema version."];
        var saved = SavedMeasurements(old, storedMetrics);
        // SavedMeasurements appends typed-only rows after the recorded JSON rows.
        // Protect them during the first full replacement. Later v2 edits can remove a joint.
        var recordedCount = old?.Metrics?.Count ?? 0;
        if ((version is not null || replacesAllMetrics) && saved.Count > recordedCount)
        {
            var incoming = (current?.Metrics ?? []).Where(m => m.MetricType == MetricType.JointMobility).ToList();
            foreach (var joint in saved.Skip(recordedCount).Where(m => m.MetricType == MetricType.JointMobility))
            {
                // The draft preview can fill a previously empty comparison.
                var index = incoming.FindIndex(row => SameStoredMeasurement(row, joint, allowNewPreviousValue: true));
                if (index < 0)
                    return ["Preserve the stored joint-mobility observations when upgrading this note."];
                incoming.RemoveAt(index);
            }
        }
        // Unit and label can change in an older writer's projection of a graded row.
        static (BodyPart, string, string) Assessment(ObjectiveMetricInputV2 m) =>
            (m.BodyPart, Normalize(m.MovementId), Normalize(m.Side));
        var gradedMovements = saved.Where(m => m is not null && GradedObservations.IsStructured(m))
            .Select(Assessment).ToHashSet();
        if (current?.Metrics?.Any(m => m is { MetricType: MetricType.Other } &&
            gradedMovements.Contains(Assessment(m)) &&
            !saved.Any(oldRow => oldRow is { MetricType: MetricType.Other } &&
                oldRow.IsAuthoredOther == m.IsAuthoredOther && SameStoredMeasurement(m, oldRow))) == true)
            return ["A recorded graded observation cannot be reclassified as Other."];
        return Validate(current?.Metrics ?? [], saved);
    }

    public static List<ObjectiveMetricInputV2> SavedMeasurements(WorkspaceObjectiveV2? objective,
        IEnumerable<ObjectiveMetricInputV2>? storedMetrics)
    {
        var recorded = objective?.Metrics ?? [];
        if (objective?.MeasurementSchemaVersion is not null || storedMetrics is null) return recorded;

        // Match one typed copy to one JSON copy. JSON retains authorship and any
        // labels or reference fields predating the corresponding typed columns.
        var result = recorded.ToList();
        var unmatched = recorded.OfType<ObjectiveMetricInputV2>().ToList();
        // Match fully dimensioned copies before a pre-migration row can claim their label.
        foreach (var stored in storedMetrics.OrderBy(HasOnlyLegacyFields))
        {
            if (recorded.Count > 0 && !GradedObservations.IsGraded(stored.MetricType) && stored.MetricType != MetricType.Other)
                continue;
            var index = unmatched.FindIndex(row => SameStoredMeasurement(row, stored, allowMissingMetadata: true));
            if (index >= 0)
            {
                unmatched.RemoveAt(index);
                continue;
            }
            stored.MarkLegacyMmt();
            result.Add(stored);
        }
        return result;
    }

    private static bool HasOnlyLegacyFields(ObjectiveMetricInputV2 stored) =>
        string.IsNullOrEmpty(stored.Name) && stored.MovementId is null && stored.MotionMode is null &&
        stored.PreviousValue is null && stored.NormValue is null && stored.ReferenceDocumentPath is null && stored.ReferenceVersion is null;

    public static bool SameStoredMeasurement(ObjectiveMetricInputV2 row, ObjectiveMetricInputV2 stored,
        bool allowMissingMetadata = false, bool allowNewPreviousValue = false)
    {
        if ((row.MetricType, row.BodyPart, row.Value, row.Side, row.Unit, row.IsWithinNormalLimits, row.MovementId, row.MotionMode) !=
            (stored.MetricType, stored.BodyPart, stored.Value, stored.Side, stored.Unit, stored.IsWithinNormalLimits, stored.MovementId, stored.MotionMode))
            return false;
        if (allowMissingMetadata && HasOnlyLegacyFields(stored)) return true;
        if (row.PreviousValue != stored.PreviousValue && !(allowNewPreviousValue && string.IsNullOrWhiteSpace(stored.PreviousValue)))
            return false;
        return (row.Name, row.NormValue, row.ReferenceDocumentPath, row.ReferenceVersion) ==
            (stored.Name, stored.NormValue, stored.ReferenceDocumentPath, stored.ReferenceVersion);
    }

    public static bool NeedsStoredGradeSnapshot(string existingJson, string? incomingJson)
    {
        // An unchanged unversioned payload leaves typed-only observations in place.
        // Requiring those rows in the JSON would reject metadata-only updates.
        if (string.Equals(existingJson, incomingJson, StringComparison.Ordinal)) return false;
        var old = ReadObjective(existingJson, out var invalid);
        if (invalid || old?.MeasurementSchemaVersion is not null) return false;
        var current = ReadObjective(incomingJson, out _);
        // Removing the last authored Other can leave an empty incoming list.
        return current?.MeasurementSchemaVersion is 1 or 2 || current?.Metrics?.Any(GradedObservations.IsUnclassified) == true ||
            old?.Metrics?.Any(m => m is { MetricType: MetricType.Other, IsAuthoredOther: true }) == true;
    }

    public static bool AuthoredOtherChanged(string existingJson, WorkspaceObjectiveV2 current)
    {
        if (!current.ReceivedMetricsList) return false;
        var old = ReadObjective(existingJson, out var invalid);
        if (invalid || old?.MeasurementSchemaVersion is not null || old?.Metrics is null) return false;
        var previous = AuthoredRows(old).ToList();
        return previous.Count > 0 && !previous.SequenceEqual(AuthoredRows(current));

        static IEnumerable<string> AuthoredRows(WorkspaceObjectiveV2 objective) => objective.Metrics
            .Where(m => m is { MetricType: MetricType.Other, IsAuthoredOther: true })
            .Select(m => JsonSerializer.Serialize(m, JsonOptions));
    }

    public static IEnumerable<ObjectiveMetricInputV2> RecordedStrengthGrades(string contentJson)
    {
        var objective = ReadObjective(contentJson, out var invalid);
        if (invalid || objective?.MeasurementSchemaVersion != 2) return [];
        return objective.Metrics.Where(row => row.MetricType == MetricType.MMT && GradedObservations.IsStructured(row));
    }

    public static void EnsureValidJsonRevision(string? existingJson, string? incomingJson,
        IEnumerable<ObjectiveMetricInputV2>? storedMetrics = null)
    {
        var errors = ValidateJsonRevision(existingJson, incomingJson, storedMetrics);
        if (errors.Count > 0) throw new ArgumentException(string.Join(" ", errors));
    }

    public static bool HasInvalidMeasurementList(string json)
    {
        ReadObjective(json, out var invalid);
        return invalid;
    }

    public static WorkspaceObjectiveV2? ReadObjective(string? json, out bool invalidMeasurements)
    {
        invalidMeasurements = false;
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var schema = Property(root, "schemaVersion");
            if (schema.ValueKind == JsonValueKind.Undefined)
            {
                // Before the workspace envelope, Daily stored a different measure enum.
                var measures = Property(root, "objectiveMeasures");
                if (measures.ValueKind == JsonValueKind.Array)
                {
                    invalidMeasurements = true;
                    var rows = measures.Deserialize<List<ObjectiveMeasureEntryDto?>>(JsonOptions)!
                        .OfType<ObjectiveMeasureEntryDto>().Select(ObjectiveMetricInputV2.FromDaily)
                        .OfType<ObjectiveMetricInputV2>().ToList();
                    var dailyVersion = Property(root, "measurementSchemaVersion");
                    var legacyScale = dailyVersion.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ||
                        dailyVersion.ValueKind == JsonValueKind.Number && dailyVersion.TryGetInt32(out var value) && value == 1;
                    foreach (var row in rows)
                    {
                        row.IsAuthoredOther = false;
                        if (legacyScale) row.MarkLegacyMmt();
                    }
                    invalidMeasurements = rows.Any(row => row.Value is null);
                    return new WorkspaceObjectiveV2 { Metrics = rows };
                }
            }
            else if (schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version)
                || version != WorkspaceSchemaVersions.EvalReevalProgressV2) return null;
            var objective = Property(root, "objective");
            var marker = Property(objective, "measurementSchemaVersion");
            var metrics = Property(objective, "metrics");
            var versioned = marker.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
            if (versioned && schema.ValueKind == JsonValueKind.Undefined) return null;
            if (!versioned && metrics.ValueKind == JsonValueKind.Undefined) return null;
            invalidMeasurements = true;
            if (versioned && metrics.ValueKind != JsonValueKind.Array) return null;
            var result = objective.Deserialize<WorkspaceObjectiveV2>(JsonOptions);
            invalidMeasurements = result?.Metrics?.Any(row => row?.Value is null) == true;
            return result;
        }
        catch (JsonException) { return null; }
    }

    private static JsonElement Property(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        return default;
    }
}
