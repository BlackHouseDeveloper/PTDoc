using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PTDoc.Application.Compliance;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Core.Models;

namespace PTDoc.Infrastructure.Compliance;

/// <summary>
/// Produces deterministic SHA-256 hashes for the persisted note document state.
/// </summary>
public sealed class HashService : IHashService
{
    private static readonly Regex CollapseWhitespaceRegex = new(@"\s+", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public string GenerateHash(ClinicalNote note) => GenerateHash(note, includeDimensions: true);

    public HashVerificationStatus VerifyHash(ClinicalNote note, string expectedHash)
    {
        if (GenerateHash(note) == expectedHash) return HashVerificationStatus.Verified;
        if (GenerateHash(note, includeDimensions: false) != expectedHash) return HashVerificationStatus.Altered;

        // The six-field hash authenticates the signed JSON. Direct edits on old notes
        // could copy individual observations from that JSON into the new columns.
        var actual = note.ObjectiveMetrics.Select(ObjectiveMetricInputV2.FromMetric).ToList();
        var withoutJsonEvidence = actual.Count == 0
            ? HashVerificationStatus.Verified
            : HashVerificationStatus.HistoricalMetadataUnverified;
        JsonNode? root;
        try { root = JsonNode.Parse(note.ContentJson, new JsonNodeOptions { PropertyNameCaseInsensitive = true }); }
        catch (JsonException) { return withoutJsonEvidence; }
        try
        {
            if (root is not JsonObject || root["objective"] is not JsonObject objective)
                return withoutJsonEvidence;
            var hasVersion = objective.TryGetPropertyValue("measurementSchemaVersion", out var version);
            if (objective["metrics"] is not JsonArray rows)
                return hasVersion ? HashVerificationStatus.HistoricalMetadataUnverified : withoutJsonEvidence;
            var recorded = rows.Deserialize<List<ObjectiveMetricInputV2>>(JsonOptions)!;
            if (recorded.Any(m => m is null)) return HashVerificationStatus.HistoricalMetadataUnverified;
            if (!hasVersion)
            {
                // JSON-only observations have no corresponding typed row. For rows
                // that do correspond, check both directions, including multiplicity.
                var typedKeys = actual.Select(LegacyKey).ToHashSet();
                var evidence = recorded.Where(m => typedKeys.Contains(LegacyKey(m)));
                var supported = actual.All(m => m.MovementId is null && m.MotionMode is null)
                    && SameRows(actual, evidence);
                return supported ? HashVerificationStatus.Verified : HashVerificationStatus.HistoricalMetadataUnverified;
            }

            if (version is not null && version.Deserialize<int>(JsonOptions) != 1)
                return HashVerificationStatus.HistoricalMetadataUnverified;
            var expected = recorded.Where(m => !string.IsNullOrWhiteSpace(m.Value) || m.MotionMode.HasValue || m.MovementId is not null);
            if (SameRows(actual, expected)) return HashVerificationStatus.Verified;
            return version is null ? HashVerificationStatus.HistoricalMetadataUnverified : HashVerificationStatus.Altered;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return HashVerificationStatus.HistoricalMetadataUnverified;
        }

        static (BodyPart, MetricType, string, string?, string?, bool) LegacyKey(ObjectiveMetricInputV2 row) =>
            (row.BodyPart, row.MetricType, NormalizeString(row.Value), row.Side is null ? null : NormalizeString(row.Side),
                row.Unit is null ? null : NormalizeString(row.Unit), row.IsWithinNormalLimits);

        static bool SameRows(IEnumerable<ObjectiveMetricInputV2> left, IEnumerable<ObjectiveMetricInputV2> right) =>
            left.Select(Snapshot).Order(StringComparer.Ordinal).SequenceEqual(right.Select(Snapshot).Order(StringComparer.Ordinal));

        static string Snapshot(ObjectiveMetricInputV2 row) => JsonSerializer.Serialize(row, JsonOptions);
    }

    private static string GenerateHash(ClinicalNote note, bool includeDimensions)
    {
        ArgumentNullException.ThrowIfNull(note);

        var canonicalDocument = BuildCanonicalDocument(note, includeDimensions);
        using var sha256 = SHA256.Create();
        var hashBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(canonicalDocument));
        return Convert.ToHexString(hashBytes);
    }

    private static string BuildCanonicalDocument(ClinicalNote note, bool includeDimensions)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("PatientId", note.PatientId.ToString("D"));
            writer.WriteString("NoteType", note.NoteType.ToString());
            writer.WriteString("DateOfService", NormalizeDateTime(note.DateOfService));
            WriteNormalizedStringProperty(writer, "TherapistNpi", note.TherapistNpi);

            if (note.TotalTreatmentMinutes.HasValue)
            {
                writer.WriteNumber("TotalTreatmentMinutes", note.TotalTreatmentMinutes.Value);
            }
            else
            {
                writer.WriteNull("TotalTreatmentMinutes");
            }

            writer.WritePropertyName("ContentJson");
            WriteCanonicalJsonPayload(writer, note.ContentJson, sortTopLevelArrayItems: false);

            writer.WritePropertyName("CptCodesJson");
            WriteCanonicalJsonPayload(writer, note.CptCodesJson, sortTopLevelArrayItems: true);

            writer.WritePropertyName("ObjectiveMetrics");
            WriteObjectiveMetrics(writer, note.ObjectiveMetrics, includeDimensions);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteObjectiveMetrics(Utf8JsonWriter writer, IEnumerable<ObjectiveMetric>? metrics, bool includeDimensions)
    {
        var canonicalMetrics = (metrics ?? Array.Empty<ObjectiveMetric>())
            .Select(metric => BuildCanonicalObjectiveMetricJson(metric, includeDimensions))
            .OrderBy(json => json, StringComparer.Ordinal)
            .ToList();

        writer.WriteStartArray();
        foreach (var metricJson in canonicalMetrics)
        {
            using var metricDocument = JsonDocument.Parse(metricJson);
            metricDocument.RootElement.WriteTo(writer);
        }

        writer.WriteEndArray();
    }

    private static string BuildCanonicalObjectiveMetricJson(ObjectiveMetric metric, bool includeDimensions)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("BodyPart", metric.BodyPart.ToString());
            writer.WriteString("MetricType", metric.MetricType.ToString());
            writer.WriteString("Value", NormalizeString(metric.Value));
            WriteNormalizedStringProperty(writer, "Side", metric.Side);
            WriteNormalizedStringProperty(writer, "Unit", metric.Unit);
            writer.WriteBoolean("IsWNL", metric.IsWNL);
            if (includeDimensions)
            {
                writer.WriteString("Name", metric.Name);
                writer.WriteString("MovementId", metric.MovementId);
                writer.WriteString("MotionMode", metric.MotionMode?.ToString());
                writer.WriteString("PreviousValue", metric.PreviousValue);
                writer.WriteString("NormValue", metric.NormValue);
                writer.WriteString("ReferenceDocumentPath", metric.ReferenceDocumentPath);
                writer.WriteString("ReferenceVersion", metric.ReferenceVersion);
            }
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteCanonicalJsonPayload(
        Utf8JsonWriter writer,
        string? payload,
        bool sortTopLevelArrayItems)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            writer.WriteStringValue(string.Empty);
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            if (sortTopLevelArrayItems && document.RootElement.ValueKind == JsonValueKind.Array)
            {
                WriteSortedArray(writer, document.RootElement);
                return;
            }

            WriteCanonicalJsonElement(writer, document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            writer.WriteStringValue(NormalizeString(payload));
        }
    }

    private static void WriteSortedArray(Utf8JsonWriter writer, JsonElement arrayElement)
    {
        var canonicalItems = arrayElement
            .EnumerateArray()
            .Select(CanonicalizeJsonElementToString)
            .OrderBy(item => item, StringComparer.Ordinal)
            .ToList();

        writer.WriteStartArray();
        foreach (var item in canonicalItems)
        {
            using var itemDocument = JsonDocument.Parse(item);
            itemDocument.RootElement.WriteTo(writer);
        }

        writer.WriteEndArray();
    }

    private static string CanonicalizeJsonElementToString(JsonElement element)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteCanonicalJsonElement(writer, element);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteCanonicalJsonElement(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonicalJsonElement(writer, property.Value);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonicalJsonElement(writer, item);
                }

                writer.WriteEndArray();
                break;

            case JsonValueKind.String:
                writer.WriteStringValue(NormalizeString(element.GetString()));
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static void WriteNormalizedStringProperty(Utf8JsonWriter writer, string propertyName, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(propertyName);
            return;
        }

        writer.WriteString(propertyName, NormalizeString(value));
    }

    private static string NormalizeString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return CollapseWhitespaceRegex.Replace(value.Trim(), " ");
    }

    private static string NormalizeDateTime(DateTime value)
    {
        var utcValue = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };

        return utcValue.ToString("O");
    }
}
