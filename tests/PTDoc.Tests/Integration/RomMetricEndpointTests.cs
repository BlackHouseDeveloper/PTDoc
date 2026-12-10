using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PTDoc.Application.DTOs;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.Services;
using PTDoc.Core.Models;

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
}
