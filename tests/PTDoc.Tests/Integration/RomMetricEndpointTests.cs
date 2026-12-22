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
    [Theory]
    [InlineData(MetricType.MMT)]
    [InlineData(MetricType.JointMobility)]
    public async Task DirectGradedCreationPersistsItsIdentityAndRejectsADuplicate(MetricType kind)
    {
        using var client = factory.CreateClientWithRole(Roles.PT);
        var (_, note, rom) = await SeedMeasuredNoteAsync(new()
        {
            Objective = new() { Metrics = [new() { BodyPart = BodyPart.Knee, MetricType = MetricType.ROM, Name = "Flexion", Value = "42", PreviousValue = "40" }] }
        });
        var path = $"/api/v1/notes/{note.Id}/objective-metrics";
        var request = new CreateObjectiveMetricRequest
        {
            MetricType = kind,
            BodyPart = BodyPart.Knee,
            MovementId = "knee:assessment",
            Side = "Left",
            Unit = "grade",
            Value = GradedObservations.Grades(kind)[2]
        };
        using var created = await client.PostAsJsonAsync(path, request);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var response = (await created.Content.ReadFromJsonAsync<ObjectiveMetricResponse>())!;
        Assert.Equal(request.MovementId, response.MovementId);
        using var duplicate = await client.PostAsJsonAsync(path, request);
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);

        var saved = await ReadStoredNoteAsync(note.Id);
        var typed = Assert.Single(saved.ObjectiveMetrics, row => row.MetricType == kind);
        var objective = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(saved.ContentJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Objective;
        Assert.Equal(2, objective.MeasurementSchemaVersion);
        var json = Assert.Single(objective.Metrics, row => row.MetricType == kind);
        Assert.Equal((request.MovementId, request.Value, request.Side), (typed.MovementId, typed.Value, typed.Side));
        Assert.Equal((typed.MovementId, typed.Value, typed.Side), (json.MovementId, json.Value, json.Side));
        Assert.False(string.IsNullOrWhiteSpace(json.ReferenceVersion));
        Assert.Equal(typed.ReferenceVersion, json.ReferenceVersion);

        using var direct = await client.PutAsJsonAsync($"{path}/{typed.Id}", new { MetricType = MetricType.Other, Unit = "seconds" });
        Assert.Equal(HttpStatusCode.Conflict, direct.StatusCode);
        json.MetricType = MetricType.Other;
        json.IsAuthoredOther = true;
        json.Name = "Renamed";
        json.Unit = "seconds";
        var replacement = new NoteWorkspaceV2Payload { NoteType = note.NoteType, Objective = objective };
        using var whole = await client.PutAsJsonAsync($"/api/v1/notes/{note.Id}",
            new UpdateNoteRequest { ContentJson = JsonSerializer.Serialize(replacement) });
        Assert.Equal(HttpStatusCode.BadRequest, whole.StatusCode);
        var unchanged = await ReadStoredNoteAsync(note.Id);
        Assert.Equal(saved.ContentJson, unchanged.ContentJson);
        var retained = Assert.Single(unchanged.ObjectiveMetrics, m => m.Id == typed.Id);
        Assert.Equal((kind, request.MovementId, request.Value, "grade"), (retained.MetricType, retained.MovementId, retained.Value, retained.Unit));

        // The fixture's legacy typed ROM row initially lacks the name and prior value in JSON.
        using var edited = await client.PutAsJsonAsync($"{path}/{rom.Id}", new { Value = "44" });
        edited.EnsureSuccessStatusCode();
        var updated = (await edited.Content.ReadFromJsonAsync<ObjectiveMetricResponse>())!;
        Assert.Equal((rom.Id, "Flexion", "40", "44"), (updated.Id, updated.Name, updated.PreviousValue, updated.Value));
    }

    [Fact]
    public async Task DirectPromotionPreservesIdentifiedV1MmtAndBlocksChangesToItsOriginalGrade()
    {
        using var client = factory.CreateClientWithRole(Roles.PT);
        var old = new ObjectiveMetricInputV2
        {
            BodyPart = BodyPart.Cervical,
            MetricType = MetricType.MMT,
            MovementId = "cervical:flexion",
            Value = GradedObservations.Grades(MetricType.JointMobility)[2],
            Unit = "grade"
        };
        var (_, note, metric) = await SeedMeasuredNoteAsync(new()
        {
            Objective = new() { MeasurementSchemaVersion = 1, Metrics = [old] }
        });
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var stored = await db.ObjectiveMetrics.SingleAsync(m => m.Id == metric.Id);
            stored.MovementId = old.MovementId;
            stored.Unit = old.Unit;
            await db.SaveChangesAsync();
        }
        var path = $"/api/v1/notes/{note.Id}/objective-metrics";
        using var edited = await client.PutAsJsonAsync($"{path}/{metric.Id}", new { Value = GradedObservations.Grades(MetricType.MMT)[3] });
        Assert.Equal(HttpStatusCode.Conflict, edited.StatusCode);
        using var added = await client.PostAsJsonAsync(path, new CreateObjectiveMetricRequest
        {
            BodyPart = BodyPart.Cervical,
            MetricType = MetricType.JointMobility,
            MovementId = "joint:1",
            Value = old.Value,
            Unit = "grade"
        });
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        using var deleted = await client.DeleteAsync($"{path}/{metric.Id}");
        Assert.Equal(HttpStatusCode.Conflict, deleted.StatusCode);
        var saved = await ReadStoredNoteAsync(note.Id);
        var objective = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(saved.ContentJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Objective;
        Assert.Equal(2, objective.MeasurementSchemaVersion);
        var historical = Assert.Single(objective.Metrics, row => row.MetricType == MetricType.MMT);
        Assert.True(historical.IsLegacyMmt);
        Assert.Equal((old.MovementId, old.Value), (historical.MovementId, historical.Value));
        Assert.Equal(old.Value, Assert.Single(saved.ObjectiveMetrics, row => row.Id == metric.Id).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DailyEditAndDeleteAfterUnversionedWorkspaceSaveKeepOtherRowsInSync(bool withHistory)
    {
        using var client = factory.CreateClientWithRole(Roles.PT);
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            Objective = new()
            {
                Metrics = [new() { MetricType = MetricType.Other, IsAuthoredOther = true, Name = "Timed task", Value = "12" }]
            }
        };
        var (patient, note, _) = await SeedMeasuredNoteAsync(payload);
        using var workspaceSave = await client.PostAsJsonAsync("/api/v2/notes/workspace/", new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            NoteType = note.NoteType,
            DateOfService = note.DateOfService,
            Payload = payload
        });
        workspaceSave.EnsureSuccessStatusCode();
        var mirrored = Assert.Single((await ReadStoredNoteAsync(note.Id)).ObjectiveMetrics);
        Assert.Equal(("Timed task", "12"), (mirrored.Name, mirrored.Value));

        var rom = new ObjectiveMetric { NoteId = note.Id, MetricType = MetricType.ROM, Value = "110" };
        var archived = new ObjectiveMetric { NoteId = note.Id, MetricType = MetricType.Other, Value = "archived" };
        if (withHistory)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.AddRange(rom, archived);
            await db.SaveChangesAsync();
        }

        async Task<DailyNoteContentDto> ReadDaily() =>
            (await client.GetFromJsonAsync<DailyNoteResponse>($"/api/v1/daily-notes/{note.Id}"))!.Content;
        Task<HttpResponseMessage> SaveDaily(DailyNoteContentDto content) =>
            client.PostAsJsonAsync("/api/v1/daily-notes/", new { patientId = patient.Id, note.DateOfService, content });

        var draft = await ReadDaily();
        Assert.Null(draft.MeasurementSchemaVersion);
        if (withHistory)
        {
            draft.ObjectiveMeasures.Clear();
            using var droppedHistory = await SaveDaily(draft);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, droppedHistory.StatusCode);
            draft = await ReadDaily();
        }
        Assert.Single(draft.ObjectiveMeasures, row => row.Value == "12").Value = "15";
        using var edited = await SaveDaily(draft);
        edited.EnsureSuccessStatusCode();
        var reloaded = await ReadDaily();
        Assert.DoesNotContain(reloaded.ObjectiveMeasures, row => row.Value == "12");
        var revised = Assert.Single(reloaded.ObjectiveMeasures, row => row.Value == "15");
        var stored = await ReadStoredNoteAsync(note.Id);
        Assert.Equal("15", Assert.Single(stored.ObjectiveMetrics, row => row.Name == "Timed task").Value);
        reloaded.ObjectiveMeasures.Remove(revised);
        using var deleted = await SaveDaily(reloaded);
        deleted.EnsureSuccessStatusCode();

        var after = await ReadStoredNoteAsync(note.Id);
        var expected = withHistory ? new[] { "archived" } : Array.Empty<string>();
        Assert.Equal(expected, (await ReadDaily()).ObjectiveMeasures.Select(row => row.Value));
        Assert.Equal(expected, after.ObjectiveMetrics.Where(m => m.MetricType == MetricType.Other).Select(m => m.Value));
        var saved = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(after.ContentJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(expected, saved.Objective.Metrics.Select(m => m.Value));
        Assert.All(saved.Objective.Metrics, m => Assert.False(m.IsAuthoredOther));
        if (withHistory)
        {
            Assert.Equal("archived", Assert.Single(after.ObjectiveMetrics, m => m.Id == archived.Id).Value);
            Assert.Equal("110", Assert.Single(after.ObjectiveMetrics, m => m.Id == rom.Id).Value);
        }
    }

    [Fact]
    public async Task ExplicitOtherCanBeEditedAndDeletedAlongsideAProtectedHistoricalOther()
    {
        using var client = factory.CreateClientWithRole(Roles.PT);
        var (_, note, historical) = await SeedMeasuredNoteAsync(new()
        {
            Objective = new() { Metrics = [new() { BodyPart = BodyPart.Hip, MetricType = MetricType.Other, Value = "archived" }] }
        });
        var path = $"/api/v1/notes/{note.Id}/objective-metrics";
        using var created = await client.PostAsJsonAsync(path, new CreateObjectiveMetricRequest
        {
            BodyPart = BodyPart.Hip,
            MetricType = MetricType.Other,
            Value = "initial"
        });
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<ObjectiveMetricResponse>())!.Id;
        using var collision = await client.PutAsJsonAsync($"{path}/{id}", new { Value = "archived" });
        Assert.Equal(HttpStatusCode.Conflict, collision.StatusCode);
        using var duplicate = await client.PostAsJsonAsync(path, new CreateObjectiveMetricRequest
        {
            BodyPart = BodyPart.Hip,
            MetricType = MetricType.Other,
            Value = "initial"
        });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using var edited = await client.PutAsJsonAsync($"{path}/{id}", new { Value = "revised" });
        edited.EnsureSuccessStatusCode();
        var saved = await ReadStoredNoteAsync(note.Id);
        Assert.Equal("revised", saved.ObjectiveMetrics.Single(row => row.Id == id).Value);
        var objective = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(saved.ContentJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Objective;
        Assert.Equal("revised", Assert.Single(objective.Metrics, row => row.IsAuthoredOther).Value);
        using var rejectedEdit = await client.PutAsJsonAsync($"{path}/{historical.Id}", new { Value = "changed" });
        Assert.Equal(HttpStatusCode.Conflict, rejectedEdit.StatusCode);
        using var rejectedDelete = await client.DeleteAsync($"{path}/{historical.Id}");
        Assert.Equal(HttpStatusCode.Conflict, rejectedDelete.StatusCode);
        using var deleted = await client.DeleteAsync($"{path}/{id}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        var after = await ReadStoredNoteAsync(note.Id);
        Assert.Equal("archived", Assert.Single(after.ObjectiveMetrics).Value);
        Assert.Single(JsonNode.Parse(after.ContentJson)!["objective"]!["metrics"]!.AsArray());
    }

    [Fact]
    public async Task GradedRowsRequireIdentityOnDirectAndWholeNoteWritesAndPreserveTheSavedSnapshot()
    {
        using var client = factory.CreateClientWithRole(Roles.PT);
        var strength = GradedObservations.New(BodyPart.Knee, MetricType.MMT, "knee:flexion", "Flexion", "Right");
        strength.Value = GradedObservations.Grades(MetricType.MMT)[3];
        var payload = new NoteWorkspaceV2Payload { Objective = new() { MeasurementSchemaVersion = 2, Metrics = [strength] } };
        var (_, note, metric) = await SeedMeasuredNoteAsync(payload);
        // The existing fixture represents a legacy typed row. Populate its actual schema-v2 dimensions.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var stored = await db.ObjectiveMetrics.SingleAsync(m => m.Id == metric.Id);
            stored.Name = strength.Name;
            stored.Side = strength.Side;
            stored.Unit = strength.Unit;
            stored.MovementId = strength.MovementId;
            stored.ReferenceDocumentPath = strength.ReferenceDocumentPath;
            stored.ReferenceVersion = strength.ReferenceVersion;
            await db.SaveChangesAsync();
        }
        var path = $"/api/v1/notes/{note.Id}";
        var wrongGrade = GradedObservations.Grades(MetricType.JointMobility)[2];
        using var invalid = await client.PutAsJsonAsync($"{path}/objective-metrics/{metric.Id}", new { Value = wrongGrade });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var unidentified = await client.PostAsJsonAsync($"{path}/objective-metrics", new CreateObjectiveMetricRequest
        {
            BodyPart = BodyPart.Knee,
            MetricType = MetricType.MMT,
            Value = wrongGrade,
            Side = "Right",
            Unit = "grade"
        });
        Assert.Equal(HttpStatusCode.BadRequest, unidentified.StatusCode);
        strength.MovementId = null;
        using var changed = await client.PutAsJsonAsync(path, new UpdateNoteRequest { ContentJson = JsonSerializer.Serialize(payload) });
        Assert.Equal(HttpStatusCode.BadRequest, changed.StatusCode);
        var after = await ReadStoredNoteAsync(note.Id);
        Assert.Equal(note.ContentJson, after.ContentJson);
        Assert.Equal(strength.Value, Assert.Single(after.ObjectiveMetrics).Value);
    }

    [Fact]
    public async Task TypedOnlyJointSurvivesWorkspacePutAndDailyPromotionChecks()
    {
        using var client = factory.CreateClientWithRole(Roles.PT);
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            Objective = new() { Metrics = [new() { MetricType = MetricType.ROM, BodyPart = BodyPart.Knee, Value = "105" }] }
        };
        var (patient, note, _) = await SeedMeasuredNoteAsync(payload);
        var grades = GradedObservations.Grades(MetricType.JointMobility);
        var joint = new ObjectiveMetric
        {
            NoteId = note.Id,
            MetricType = MetricType.JointMobility,
            BodyPart = BodyPart.Knee,
            MovementId = "joint:1",
            Side = "Right",
            Name = "Patella",
            Unit = "grade",
            Value = grades[2],
            PreviousValue = grades[3],
            ReferenceDocumentPath = "source.md",
            ReferenceVersion = "v1"
        };
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ObjectiveMetrics.Add(joint);
            await db.SaveChangesAsync();
        }

        // Workspace saves replace all typed rows even without a measurement version.
        using var workspace = await client.PostAsJsonAsync("/api/v2/notes/workspace/", new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            NoteType = note.NoteType,
            DateOfService = note.DateOfService,
            Payload = payload
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, workspace.StatusCode);
        payload.Objective.MeasurementSchemaVersion = 2;
        using var put = await client.PutAsJsonAsync($"/api/v1/notes/{note.Id}", new UpdateNoteRequest { ContentJson = JsonSerializer.Serialize(payload) });
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);

        var content = (await client.GetFromJsonAsync<DailyNoteResponse>($"/api/v1/daily-notes/{note.Id}"))!.Content;
        content.MeasurementSchemaVersion = 2;
        var observation = Assert.Single(content.ObjectiveMeasures, m => m.MovementId == joint.MovementId);
        Task<HttpResponseMessage> SaveDaily() =>
            client.PostAsJsonAsync("/api/v1/daily-notes/", new { patientId = patient.Id, note.DateOfService, content });
        content.ObjectiveMeasures.Remove(observation);
        using var incomplete = await SaveDaily();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, incomplete.StatusCode);
        var unchanged = await ReadStoredNoteAsync(note.Id);
        Assert.Equal(note.ContentJson, unchanged.ContentJson);
        Assert.Contains(unchanged.ObjectiveMetrics, row => row.Id == joint.Id);

        content.ObjectiveMeasures.Add(observation);
        using var complete = await SaveDaily();
        complete.EnsureSuccessStatusCode();
        var saved = await ReadStoredNoteAsync(note.Id);
        var typed = Assert.Single(saved.ObjectiveMetrics, m => m.MetricType == MetricType.JointMobility);
        var json = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(saved.ContentJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var recorded = Assert.Single(json.Objective.Metrics, m => m.MetricType == MetricType.JointMobility);
        Assert.Equal(2, json.Objective.MeasurementSchemaVersion);
        foreach (var row in new[] { recorded, ObjectiveMetricInputV2.FromMetric(typed) })
        {
            Assert.Equal(ObjectiveMetricDimensions.Key(joint), ObjectiveMetricDimensions.Key(row));
            Assert.Equal((joint.Value, joint.PreviousValue, joint.ReferenceDocumentPath, joint.ReferenceVersion),
                (row.Value, row.PreviousValue, row.ReferenceDocumentPath, row.ReferenceVersion));
        }

        content.ObjectiveMeasures.Remove(observation);
        using var removal = await SaveDaily();
        removal.EnsureSuccessStatusCode();
        Assert.DoesNotContain((await ReadStoredNoteAsync(note.Id)).ObjectiveMetrics, m => m.MetricType == MetricType.JointMobility);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PutCannotDropJsonOnlyHistoryWithOrWithoutWorkspaceEnvelope(bool withEnvelope)
    {
        using var client = factory.CreateClientWithRole(Roles.PT);
        var row = new ObjectiveMetricInputV2 { MetricType = MetricType.Other, Name = "Original", Value = "archived" };
        var payload = new NoteWorkspaceV2Payload { Objective = new() { Metrics = [row, row] } };
        var (_, note, _) = await SeedMeasuredNoteAsync(payload);
        var original = withEnvelope ? note.ContentJson : JsonSerializer.Serialize(new { objective = payload.Objective });
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var stored = await db.ClinicalNotes.Include(n => n.ObjectiveMetrics).SingleAsync(n => n.Id == note.Id);
            stored.ContentJson = original;
            db.ObjectiveMetrics.RemoveRange(stored.ObjectiveMetrics);
            await db.SaveChangesAsync();
        }

        var path = $"/api/v1/notes/{note.Id}";
        payload.Objective.Metrics.RemoveAt(0);
        using var dropped = await client.PutAsJsonAsync(path, new UpdateNoteRequest { TotalMinutes = 15, ContentJson = JsonSerializer.Serialize(payload) });
        Assert.Equal(HttpStatusCode.BadRequest, dropped.StatusCode);
        Assert.Equal(original, (await ReadStoredNoteAsync(note.Id)).ContentJson);

        using var metadata = await client.PutAsJsonAsync(path, new UpdateNoteRequest { TotalMinutes = 15 });
        metadata.EnsureSuccessStatusCode();
        var saved = await ReadStoredNoteAsync(note.Id);
        Assert.Equal(15, saved.TotalTreatmentMinutes);
        var result = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(saved.ContentJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(2, result.Objective.Metrics.Count);
        Assert.All(result.Objective.Metrics, m => Assert.Equal((MetricType.Other, "Original", "archived", false), (m.MetricType, m.Name, m.Value, m.IsAuthoredOther)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MetadataOnlyPutPreservesMixedLegacyGradesAndStillRejectsIncompletePromotion(bool echoContent)
    {
        using var client = factory.CreateClientWithRole(Roles.PT);
        var (_, note, shared) = await SeedMeasuredNoteAsync(new()
        {
            Objective = new() { Metrics = [new() { MetricType = MetricType.Other, Value = "shared" }] }
        });
        var typed = new ObjectiveMetric { NoteId = note.Id, MetricType = MetricType.MMT, Value = "archived" };
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ObjectiveMetrics.Add(typed);
            await db.SaveChangesAsync();
        }

        var path = $"/api/v1/notes/{note.Id}";
        using var update = await client.PutAsJsonAsync(path, new UpdateNoteRequest
        {
            TotalMinutes = 15,
            ContentJson = echoContent ? note.ContentJson : null
        });
        update.EnsureSuccessStatusCode();
        var saved = await ReadStoredNoteAsync(note.Id);
        Assert.Equal(15, saved.TotalTreatmentMinutes);
        Assert.Equal(2, saved.ObjectiveMetrics.Count);
        Assert.Equal("shared", Assert.Single(saved.ObjectiveMetrics, m => m.Id == shared.Id).Value);
        Assert.Equal("archived", Assert.Single(saved.ObjectiveMetrics, m => m.Id == typed.Id).Value);
        var json = JsonNode.Parse(saved.ContentJson)!;
        Assert.Equal("shared", Assert.Single(json["objective"]!["metrics"]!.AsArray())!["value"]!.GetValue<string>());

        json["objective"]!["measurementSchemaVersion"] = 2;
        using var incomplete = await client.PutAsJsonAsync(path, new UpdateNoteRequest { ContentJson = json.ToJsonString() });
        Assert.Equal(HttpStatusCode.BadRequest, incomplete.StatusCode);
        var unchanged = await ReadStoredNoteAsync(note.Id);
        Assert.Equal(saved.ContentJson, unchanged.ContentJson);
        Assert.Equal("archived", Assert.Single(unchanged.ObjectiveMetrics, m => m.Id == typed.Id).Value);
    }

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
    public async Task PostMetric_EnforcesUnitLimitBeforeChangingTheNote()
    {
        using var client = factory.CreateClientWithRole(Roles.PT);
        var (patient, note, metric) = await SeedMeasuredNoteAsync(new()
        {
            Objective = new() { MeasurementSchemaVersion = 1, Metrics = [new() { MetricType = MetricType.ROM, Value = "42" }] }
        });
        var path = $"/api/v1/notes/{note.Id}/objective-metrics";
        var request = new CreateObjectiveMetricRequest
        {
            BodyPart = BodyPart.Cervical,
            MetricType = MetricType.ROM,
            Value = "35",
            Unit = new string('u', 51)
        };
        using var rejected = await client.PostAsJsonAsync(path, request);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var problem = await rejected.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Contains("50-character limit", problem!["errors"]!["measurement"]![0]!.GetValue<string>());
        var unchanged = await ReadStoredNoteAsync(note.Id);
        Assert.Equal(note.ContentJson, unchanged.ContentJson);
        Assert.Equal(metric.Id, Assert.Single(unchanged.ObjectiveMetrics).Id);

        request.Unit = new string('u', 50);
        using var accepted = await client.PostAsJsonAsync(path, request);
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        var updated = await ReadStoredNoteAsync(note.Id);
        var payload = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(updated.ContentJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(request.Unit, Assert.Single(payload.Objective.Metrics, row => row.BodyPart == BodyPart.Cervical).Unit);
        using var saved = await client.PostAsJsonAsync("/api/v2/notes/workspace/", new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            NoteType = note.NoteType,
            DateOfService = note.DateOfService,
            Payload = payload
        });
        saved.EnsureSuccessStatusCode();
        var stored = await ReadStoredNoteAsync(note.Id);
        Assert.Equal(request.Unit, Assert.Single(stored.ObjectiveMetrics, row => row.BodyPart == BodyPart.Cervical).Unit);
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

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task LegacyMixedMetrics_DirectMutationPreservesOtherRowsThroughWorkspaceSave(string method)
    {
        using var client = factory.CreateClientWithRole(Roles.PT);
        var (patient, note, _) = await SeedMeasuredNoteAsync(new()
        {
            Objective = new() { Metrics = [new() { Name = "Strength", MetricType = MetricType.MMT, Value = "4/5" }] }
        });
        var target = new ObjectiveMetric
        {
            NoteId = note.Id,
            MetricType = MetricType.ROM,
            BodyPart = BodyPart.Knee,
            Value = "42",
            Unit = "degrees"
        };
        var other = new ObjectiveMetric
        {
            NoteId = note.Id,
            MetricType = MetricType.ROM,
            BodyPart = BodyPart.Cervical,
            Value = "55",
            Unit = "degrees",
            Name = "Rotation",
            PreviousValue = "50",
            ReferenceDocumentPath = "fixture.md",
            ReferenceVersion = "v1"
        };
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.AddRange(target, other);
            await db.SaveChangesAsync();
        }

        var path = $"/api/v1/notes/{note.Id}/objective-metrics";
        using var response = method switch
        {
            "POST" => await client.PostAsJsonAsync(path, new CreateObjectiveMetricRequest
            {
                MetricType = MetricType.ROM,
                BodyPart = BodyPart.Hip,
                Value = "60",
                Unit = "degrees"
            }),
            "PUT" => await client.PutAsJsonAsync($"{path}/{target.Id}", new { Value = "44" }),
            _ => await client.DeleteAsync($"{path}/{target.Id}")
        };
        response.EnsureSuccessStatusCode();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var stored = await ReadStoredNoteAsync(note.Id);
        var snapshot = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(stored.ContentJson, json)!;
        var expected = method switch
        {
            "POST" => new[] { "4/5", "42", "55", "60" },
            "PUT" => new[] { "4/5", "44", "55" },
            _ => new[] { "4/5", "55" }
        };
        Assert.Equal(expected, snapshot.Objective.Metrics.Select(m => m.Value).Order(StringComparer.Ordinal));
        Assert.Equal("Strength", Assert.Single(snapshot.Objective.Metrics, m => m.MetricType == MetricType.MMT).Name);

        using var save = await client.PostAsJsonAsync("/api/v2/notes/workspace/", new NoteWorkspaceV2SaveRequest
        {
            PatientId = patient.Id,
            NoteId = note.Id,
            DateOfService = note.DateOfService,
            NoteType = note.NoteType,
            Payload = snapshot
        });
        save.EnsureSuccessStatusCode();
        var saved = await ReadStoredNoteAsync(note.Id);
        Assert.Equal(expected, saved.ObjectiveMetrics.Select(m => m.Value).Order(StringComparer.Ordinal));
        var archived = Assert.Single(saved.ObjectiveMetrics, m => m.Value == "55");
        Assert.Equal(("Rotation", "50", "fixture.md", "v1", "degrees"), (archived.Name, archived.PreviousValue,
            archived.ReferenceDocumentPath, archived.ReferenceVersion, archived.Unit));
        Assert.Null(archived.Side);
        Assert.Null(archived.MotionMode);
    }

    [Fact]
    public async Task LegacyMixedMetrics_PostConflictsWhenTwoTypedRowsClaimOneJsonObservation()
    {
        var (_, note, metric) = await SeedMeasuredNoteAsync(new()
        {
            Objective = new() { Metrics = [new() { Name = "Flexion", BodyPart = BodyPart.Knee, MetricType = MetricType.ROM, Value = "42" }] }
        });
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ObjectiveMetrics.Add(new ObjectiveMetric
            {
                NoteId = note.Id,
                BodyPart = metric.BodyPart,
                MetricType = metric.MetricType,
                Value = metric.Value
            });
            await db.SaveChangesAsync();
        }
        using var client = factory.CreateClientWithRole(Roles.PT);
        using var response = await client.PostAsJsonAsync($"/api/v1/notes/{note.Id}/objective-metrics",
            new CreateObjectiveMetricRequest { BodyPart = BodyPart.Hip, MetricType = MetricType.ROM, Value = "60" });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var stored = await ReadStoredNoteAsync(note.Id);
        Assert.Equal(note.ContentJson, stored.ContentJson);
        Assert.Equal(2, stored.ObjectiveMetrics.Count);
    }

    [Fact]
    public async Task VersionedObjective_DoesNotImportARelationalOnlyRowOnMutation()
    {
        var (_, note, metric) = await SeedMeasuredNoteAsync(new()
        {
            Objective = new() { MeasurementSchemaVersion = 1, Metrics = [new() { MetricType = MetricType.ROM, Value = "42" }] }
        });
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var stored = await db.ClinicalNotes.SingleAsync(n => n.Id == note.Id);
            var root = JsonNode.Parse(stored.ContentJson)!;
            root["objective"]!["metrics"] = new JsonArray();
            stored.ContentJson = root.ToJsonString();
            await db.SaveChangesAsync();
        }
        using var client = factory.CreateClientWithRole(Roles.PT);
        var path = $"/api/v1/notes/{note.Id}/objective-metrics";
        using var rejected = await client.DeleteAsync($"{path}/{metric.Id}");
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        using var added = await client.PostAsJsonAsync(path,
            new CreateObjectiveMetricRequest { MetricType = MetricType.ROM, BodyPart = BodyPart.Hip, Value = "60" });
        added.EnsureSuccessStatusCode();
        var after = await ReadStoredNoteAsync(note.Id);
        var row = Assert.Single(JsonNode.Parse(after.ContentJson)!["objective"]!["metrics"]!.AsArray());
        Assert.Equal("60", (string?)row!["value"]);
        Assert.Contains(after.ObjectiveMetrics, m => m.Id == metric.Id && m.Value == "42");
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
            NoteType = payload.NoteType,
            ContentJson = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        };
        foreach (var row in payload.Objective.Metrics)
            note.ObjectiveMetrics.Add(new ObjectiveMetric { BodyPart = row.BodyPart, MetricType = row.MetricType, Value = row.Value });
        db.AddRange(patient, note);
        await db.SaveChangesAsync();
        return (patient, note, note.ObjectiveMetrics.First());
    }
}
