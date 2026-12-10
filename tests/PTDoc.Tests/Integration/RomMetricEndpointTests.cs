using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PTDoc.Application.DTOs;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.Services;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Data;

namespace PTDoc.Tests.Integration;

[Trait("Category", "CoreCi")]
public sealed class RomMetricEndpointTests(PtDocApiFactory factory) : IClassFixture<PtDocApiFactory>
{
    [Fact]
    public async Task DirectMetricWritesAndMetadataOnlySavesAgreeAcrossAllNoteReads()
    {
        using var client = factory.CreateClientWithRole(Roles.PT);
        using var patientResponse = await client.PostAsJsonAsync("/api/v1/patients", new CreatePatientRequest
        {
            FirstName = "Synthetic",
            LastName = "ROM",
            DateOfBirth = DateTime.UnixEpoch,
            Email = $"rom-{Guid.NewGuid():N}@example.test"
        });
        patientResponse.EnsureSuccessStatusCode();
        var patientId = (await patientResponse.Content.ReadFromJsonAsync<PatientResponse>())!.Id;
        var rows = ObjectiveMetricDimensions.CreateRomRows(BodyPart.Knee,
            new("knee:flexion", "Flexion", "reference", "degrees", "source.md", "v1")).ToList();
        rows[0].Value = "101";
        rows[0].PreviousValue = "90";
        var payload = new NoteWorkspaceV2Payload { Objective = new() { MeasurementSchemaVersion = 1, Metrics = rows } };
        using var created = await client.PostAsJsonAsync("/api/v1/notes", new CreateNoteRequest
        {
            PatientId = patientId,
            DateOfService = DateTime.UtcNow.Date,
            NoteType = NoteType.Evaluation,
            ContentJson = JsonSerializer.Serialize(payload)
        });
        created.EnsureSuccessStatusCode();
        var noteId = (await created.Content.ReadFromJsonAsync<NoteOperationResponse>())!.Note!.Id;
        var path = $"/api/v1/notes/{noteId}";
        var metricPath = path + "/objective-metrics";
        var metrics = (await client.GetFromJsonAsync<List<ObjectiveMetricResponse>>(metricPath))!;
        Assert.Equal(4, metrics.Count);
        var measured = Assert.Single(metrics, m => m.Value == "101");
        using var badSide = await client.PutAsJsonAsync($"{metricPath}/{measured.Id}", new { Side = "left" });
        Assert.Equal(HttpStatusCode.BadRequest, badSide.StatusCode);
        var afterRejectedSide = (await client.GetFromJsonAsync<NoteDetailResponse>(path))!.Note!;
        Assert.Equal("Left", afterRejectedSide.ObjectiveMetrics.Single(m => m.Id == measured.Id).Side);
        Assert.Equal("Left", JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(afterRejectedSide.ContentJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Objective.Metrics.Single(m => m.Value == "101").Side);
        using var updated = await client.PutAsJsonAsync($"{metricPath}/{measured.Id}", new { Value = "110" });
        updated.EnsureSuccessStatusCode();
        using var metadataOnly = await client.PutAsJsonAsync(path, new UpdateNoteRequest { TotalMinutes = 15 });
        metadataOnly.EnsureSuccessStatusCode();

        var detail = (await client.GetFromJsonAsync<NoteDetailResponse>(path))!.Note!;
        var chart = Assert.Single((await client.GetFromJsonAsync<List<NoteResponse>>($"/api/v1/patients/{patientId}/notes"))!);
        foreach (var metric in new[] { detail.ObjectiveMetrics.Single(m => m.Id == measured.Id),
            chart.ObjectiveMetrics.Single(m => m.Id == measured.Id), (await updated.Content.ReadFromJsonAsync<ObjectiveMetricResponse>())! })
        {
            Assert.Equal("110", metric.Value);
            Assert.Equal("Flexion", metric.Name);
            Assert.Equal(rows[0].MovementId, metric.MovementId);
            Assert.Equal(rows[0].Side, metric.Side);
            Assert.Equal(rows[0].MotionMode, metric.MotionMode);
            Assert.Equal("degrees", metric.Unit);
            Assert.Equal("reference", metric.NormValue);
            Assert.Equal("90", metric.PreviousValue);
            Assert.Equal("source.md", metric.ReferenceDocumentPath);
            Assert.Equal("v1", metric.ReferenceVersion);
        }
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var stored = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(detail.ContentJson, json)!;
        Assert.Equal("110", stored.Objective.Metrics.Single(m => ObjectiveMetricDimensions.Key(m) == ObjectiveMetricDimensions.Key(rows[0])).Value);

        using var added = await client.PostAsJsonAsync(metricPath, new CreateObjectiveMetricRequest
        {
            BodyPart = BodyPart.Cervical,
            MetricType = MetricType.ROM,
            Value = "35",
            Unit = "degrees"
        });
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        using var removed = await client.DeleteAsync($"{metricPath}/{measured.Id}");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        using var saved = await client.PutAsJsonAsync(path, new UpdateNoteRequest { TotalMinutes = 20 });
        saved.EnsureSuccessStatusCode();
        detail = (await client.GetFromJsonAsync<NoteDetailResponse>(path))!.Note!;
        stored = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(detail.ContentJson, json)!;
        Assert.Equal(4, stored.Objective.Metrics.Count);
        Assert.Equal(4, detail.ObjectiveMetrics.Count);
        Assert.DoesNotContain(detail.ObjectiveMetrics, m => m.Id == measured.Id);
        Assert.DoesNotContain(stored.Objective.Metrics, m => ObjectiveMetricDimensions.Key(m) == ObjectiveMetricDimensions.Key(rows[0]));
        var unclassified = Assert.Single(stored.Objective.Metrics, m => m.BodyPart == BodyPart.Cervical);
        Assert.Equal("35", unclassified.Value);
        Assert.Null(unclassified.MotionMode);
        Assert.Null(unclassified.Side);
    }

    [Fact]
    public async Task WorkspacePost_RequiresExplicitListBeforeClearingStoredRows()
    {
        using var client = factory.CreateClientWithRole(Roles.PT);
        var payload = new NoteWorkspaceV2Payload
        {
            Objective = new() { MeasurementSchemaVersion = 1, Metrics = [new() { Name = "Flexion", MetricType = MetricType.ROM, Value = "42" }] }
        };
        var (patient, note, metric) = await SeedMeasuredNoteAsync(payload);
        var request = JsonSerializer.SerializeToNode(new NoteWorkspaceV2SaveRequest
        {
            NoteId = note.Id,
            PatientId = patient.Id,
            DateOfService = note.DateOfService,
            NoteType = note.NoteType,
            Payload = payload
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var objective = request["payload"]!["objective"]!.AsObject();
        objective.Remove("metrics");
        using var omitted = await client.PostAsJsonAsync("/api/v2/notes/workspace/", request);
        Assert.Equal(HttpStatusCode.BadRequest, omitted.StatusCode);
        var unchanged = await ReadStoredNoteAsync(note.Id);
        Assert.Equal(note.ContentJson, unchanged.ContentJson);
        Assert.Equal(metric.Id, Assert.Single(unchanged.ObjectiveMetrics).Id);

        objective["metrics"] = new JsonArray();
        using var cleared = await client.PostAsJsonAsync("/api/v2/notes/workspace/", request);
        cleared.EnsureSuccessStatusCode();
        var after = await ReadStoredNoteAsync(note.Id);
        Assert.Empty(after.ObjectiveMetrics);
        Assert.Empty(JsonNode.Parse(after.ContentJson)!["objective"]!["metrics"]!.AsArray());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PreMigrationMetric_UpdatesAndDeletesOnlyWhenOldColumnsIdentifyOneRow(bool ambiguous, bool delete)
    {
        using var client = factory.CreateClientWithRole(Roles.PT);
        var rows = new List<ObjectiveMetricInputV2>
        {
            new() { BodyPart = BodyPart.Knee, MetricType = MetricType.ROM, Value = "42", Name = "Flexion", PreviousValue = "40", NormValue = "recorded reference" }
        };
        if (ambiguous)
            rows.Add(new() { BodyPart = BodyPart.Knee, MetricType = MetricType.ROM, Value = "42", Name = "Extension" });
        var (_, note, metric) = await SeedMeasuredNoteAsync(new() { Objective = new() { Metrics = rows } });
        var metricPath = $"/api/v1/notes/{note.Id}/objective-metrics/{metric.Id}";
        using var response = delete ? await client.DeleteAsync(metricPath) : await client.PutAsJsonAsync(metricPath, new { Value = "44" });
        var detail = await ReadStoredNoteAsync(note.Id);
        if (ambiguous)
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal(note.ContentJson, detail.ContentJson);
            Assert.Equal(2, detail.ObjectiveMetrics.Count);
            Assert.All(detail.ObjectiveMetrics, m => Assert.Equal("42", m.Value));
        }
        else if (delete)
        {
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Empty(detail.ObjectiveMetrics);
            Assert.Empty(JsonNode.Parse(detail.ContentJson)!["objective"]!["metrics"]!.AsArray());
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var updated = Assert.Single(detail.ObjectiveMetrics);
            var json = Assert.Single(JsonNode.Parse(detail.ContentJson)!["objective"]!["metrics"]!.AsArray())!;
            Assert.Equal(metric.Id, updated.Id);
            Assert.Equal("44", updated.Value);
            Assert.Equal(updated.Value, (string?)json["value"]);
            Assert.Equal("Flexion", updated.Name);
            Assert.Equal(updated.Name, (string?)json["name"]);
            Assert.Equal("40", updated.PreviousValue);
            Assert.Equal(updated.PreviousValue, (string?)json["previousValue"]);
            Assert.Equal("recorded reference", updated.NormValue);
            Assert.Equal(updated.NormValue, (string?)json["normValue"]);
            Assert.Null(updated.MotionMode);
            Assert.Null(updated.Side);
        }
    }

    private async Task<ClinicalNote> ReadStoredNoteAsync(Guid noteId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.ClinicalNotes.AsNoTracking().Include(n => n.ObjectiveMetrics).SingleAsync(n => n.Id == noteId);
    }

    private async Task<(Patient, ClinicalNote, ObjectiveMetric)> SeedMeasuredNoteAsync(NoteWorkspaceV2Payload payload)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var patient = new Patient { FirstName = "Synthetic", LastName = "ROM", DateOfBirth = DateTime.UnixEpoch, ClinicId = PtDocApiFactory.AuthorizationClinicId };
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            ClinicId = patient.ClinicId,
            DateOfService = DateTime.UtcNow.Date,
            NoteType = NoteType.Evaluation,
            ContentJson = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        };
        foreach (var row in payload.Objective.Metrics)
            note.ObjectiveMetrics.Add(new ObjectiveMetric { BodyPart = row.BodyPart, MetricType = row.MetricType, Value = row.Value });
        db.AddRange(patient, note);
        await db.SaveChangesAsync();
        return (patient, note, note.ObjectiveMetrics.First());
    }
}
