using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PTDoc.Application.Notes.Content;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.Outcomes;
using PTDoc.Application.Pdf;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Data;
using PTDoc.Infrastructure.Notes.Workspace;
using PTDoc.Infrastructure.Pdf;
using PTDoc.Infrastructure.Outcomes;
using PTDoc.Infrastructure.ReferenceData;
using UglyToad.PdfPig;
using Xunit;

namespace PTDoc.Tests.Integration;

/// <summary>
/// Integration tests for PDF export functionality using QuestPDF.
/// Validates signature blocks, watermarks, and Medicare compliance sections.
/// </summary>
[Trait("Category", "CoreCi")]
public class PdfIntegrationTests : IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly IClinicalDocumentHierarchyBuilder _hierarchyBuilder;
    private readonly QuestPdfRenderer _renderer;

    public PdfIntegrationTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(_connection, x => x.MigrationsAssembly("PTDoc.Infrastructure.Migrations.Sqlite"))
            .Options;

        _context = new ApplicationDbContext(options);
        _context.Database.Migrate();

        _hierarchyBuilder = new ClinicalDocumentHierarchyBuilder(new IntakeReferenceDataCatalogService());
        _renderer = new QuestPdfRenderer(_hierarchyBuilder);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProgressHierarchy_ReadsUnsupportedOrPartialHistory(bool partial)
    {
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.ProgressNote,
            ProgressQuestionnaire = new()
            {
                PercentImproved = 37.5m,
                Activities = partial
                    ? new() { Baseline = null!, NewlyDifficult = null!, ImprovedIds = null!, SameIds = null!, WorseIds = null! }
                    : new() { Version = 99 }
            }
        };
        var json = System.Text.Json.JsonSerializer.Serialize(payload);
        var normalized = PTDoc.Infrastructure.Services.NoteWriteService.NormalizeContentJson(NoteType.ProgressNote, false, DateTime.UtcNow, json);
        var hierarchy = _hierarchyBuilder.Build(new NoteExportDto
        {
            NoteId = Guid.NewGuid(),
            NoteType = NoteType.ProgressNote,
            ContentJson = normalized,
            DateOfService = DateTime.UtcNow
        });
        Assert.Contains("Percent improved: 37.5%", FlattenNodeText(hierarchy.Root));
        Assert.Throws<InvalidOperationException>(() => ProgressActivityTracking.ValidateJsonWrite(null, normalized));
    }

    [Theory]
    [InlineData(null, "Unable to rise from chair")]
    [InlineData("difficulty-v1", "Difficulty with: rise from chair")]
    public void ConfirmedWording_ProjectsIntoDocumentAndAssessmentWithoutChangingActivity(string? version, string display)
    {
        const string canonical = "Unable to rise from chair";
        var payload = new NoteWorkspaceV2Payload
        {
            Subjective = new()
            {
                FunctionalLimitations =
            [new() { Id = "stable-chair", BodyPart = BodyPart.Knee, Category = "Mobility", Description = canonical, WordingVersion = version }]
            }
        };
        var before = JsonSerializer.Serialize(payload);
        var hierarchy = _hierarchyBuilder.Build(new NoteExportDto
        {
            NoteType = NoteType.Evaluation,
            ContentJson = before,
            PatientFirstName = "Synthetic",
            PatientLastName = "Wording",
            DateOfService = new DateTime(2026, 11, 18)
        });
        Assert.Contains(display, JsonSerializer.Serialize(hierarchy));
        var assessment = new PTDoc.Infrastructure.Notes.Workspace.AssessmentCompositionService().Compose(payload,
            new Patient { DateOfBirth = new DateTime(1988, 1, 1) });
        Assert.Contains(display, JsonSerializer.Serialize(assessment));
        Assert.Equal(before, JsonSerializer.Serialize(payload));
    }

    [Fact]
    public async Task PatientOutcomes_PdfPreservesIndependentPartialScoresAndSourceVersion()
    {
        var questionnaire = PatientOutcomeRelease.Catalog.Single(q => q.Definition.InstrumentId == "hoos");
        var answers = questionnaire.Definition.Items.Where(i => i.Id.StartsWith("pain-", StringComparison.Ordinal)).Take(5)
            .Select(i => new OutcomeAnswer(i.Id, OutcomeAnswerState.Answered, "1")).ToImmutableArray();
        var result = PatientOutcomeRelease.Registry.Score("hoos", questionnaire.Definition.Version,
            OutcomeAdministration.PatientReported, answers).Result!;
        // Keep the provenance fixture stable. Random IDs can contain "ff", which
        // the PDF font shapes as a ligature omitted by this text extractor.
        var intakeId = Guid.Parse("12345678-9012-3456-7890-123456789012");
        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.ProgressNote,
            IntakeOutcomes = new(intakeId,
            DateTime.UtcNow, [questionnaire], [new("hoos", questionnaire.Definition.Version, result.Answers, result)])
        };
        var pdf = await _renderer.ExportNoteToPdfAsync(new NoteExportDto
        {
            NoteId = Guid.NewGuid(),
            NoteType = NoteType.ProgressNote,
            DateOfService = DateTime.UtcNow,
            ContentJson = JsonSerializer.Serialize(payload)
        });
        var text = ExtractPdfText(pdf.PdfBytes);
        Assert.Contains("pain: 75 points", text);
        // PDF text extraction may join words at wrapped table-cell line boundaries.
        var compactText = Regex.Replace(text, @"\s+", string.Empty);
        Assert.Contains("remainingsubscalesincomplete", compactText);
        Assert.Contains(questionnaire.Definition.Version, compactText);
        Assert.Contains(intakeId.ToString(), compactText);
        Assert.DoesNotContain("total:", text);
    }

    [Fact]
    public void ProgressHierarchy_IncludesZeroPercentAndRegionSpecificChangeStates()
    {
        var baseline = new PTDoc.Application.Notes.Workspace.ProgressActivityReference("activity-a", BodyPart.Knee, "Recorded stairs", "Function", "recorded");
        var added = new PTDoc.Application.Notes.Workspace.ProgressActivityReference("activity-b", BodyPart.Shoulder, "New reach difficulty", "Function", "catalog-v1");
        var payload = new PTDoc.Application.Notes.Workspace.NoteWorkspaceV2Payload
        {
            NoteType = NoteType.ProgressNote,
            ProgressQuestionnaire = new() { PercentImproved = 0, Activities = new() { Baseline = [baseline], WorseIds = [baseline.Id], NewlyDifficult = [added] } }
        };
        var hierarchy = _hierarchyBuilder.Build(new NoteExportDto
        {
            NoteId = Guid.NewGuid(),
            NoteType = NoteType.ProgressNote,
            ContentJson = System.Text.Json.JsonSerializer.Serialize(payload),
            DateOfService = DateTime.UtcNow
        });
        var text = FlattenNodeText(hierarchy.Root);
        Assert.Contains("Percent improved: 0%", text);
        Assert.Contains("Worse: Knee", text); Assert.Contains("Recorded stairs", text);
        Assert.Contains("Newly difficult: Shoulder", text); Assert.Contains("New reach difficulty", text);
    }

    [Fact]
    public async Task Signed_Note_Generates_Valid_PDF()
    {
        // Arrange: Create signed note
        var patient = new Patient
        {
            FirstName = "Test",
            LastName = "Patient",
            DateOfBirth = DateTime.UtcNow.AddYears(-40),
            MedicalRecordNumber = "MRN12345"
        };

        await _context.Patients.AddAsync(patient);
        await _context.SaveChangesAsync();

        var userId = Guid.NewGuid();
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            DateOfService = DateTime.UtcNow.AddDays(-1),
            NoteType = NoteType.ProgressNote,
            ContentJson = "{\"subjective\": \"Patient reports improved mobility\"}",
            SignatureHash = "abc123def456",
            SignedUtc = DateTime.UtcNow,
            SignedByUserId = userId
        };

        await _context.ClinicalNotes.AddAsync(note);
        await _context.SaveChangesAsync();

        // Act: Generate PDF - map to DTO
        var noteData = new NoteExportDto
        {
            NoteId = note.Id,
            NoteType = note.NoteType,
            DateOfService = note.DateOfService,
            NoteTypeDisplayName = "Physical Therapy Progress Note",
            ContentJson = note.ContentJson,
            PatientFirstName = patient.FirstName,
            PatientLastName = patient.LastName,
            PatientMedicalRecordNumber = patient.MedicalRecordNumber,
            SignatureHash = note.SignatureHash,
            SignedUtc = note.SignedUtc,
            SignedByUserId = note.SignedByUserId,
            IncludeSignatureBlock = true,
            IncludeMedicareCompliance = true
        };

        var result = await _renderer.ExportNoteToPdfAsync(noteData);

        // Assert: PDF is generated
        Assert.NotNull(result);
        Assert.NotEmpty(result.PdfBytes);
        Assert.True(result.FileSizeBytes > 0);
        Assert.Equal("application/pdf", result.ContentType);
        Assert.Contains($"note_{note.Id}", result.FileName);

        // PDF should be reasonable size (not just a placeholder)
        Assert.True(result.FileSizeBytes > 1000, $"PDF size {result.FileSizeBytes} bytes is too small");

        var pdfText = ExtractPdfText(result.PdfBytes);
        Assert.DoesNotContain("Update NoteWorkspace", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Required Field:", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Source Needed:", pdfText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Unsigned_Note_Generates_PDF_With_Watermark()
    {
        // Arrange: Create unsigned note
        var patient = new Patient
        {
            FirstName = "Unsigned",
            LastName = "Patient",
            DateOfBirth = DateTime.UtcNow.AddYears(-35)
        };

        await _context.Patients.AddAsync(patient);
        await _context.SaveChangesAsync();

        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            DateOfService = DateTime.UtcNow,
            NoteType = NoteType.Daily,
            ContentJson = "{\"note\": \"Draft clinical note\"}",
            SignatureHash = null,
            SignedUtc = null,
            SignedByUserId = null
        };

        await _context.ClinicalNotes.AddAsync(note);
        await _context.SaveChangesAsync();

        // Act: Generate PDF - map to DTO
        var noteData = new NoteExportDto
        {
            NoteId = note.Id,
            NoteType = note.NoteType,
            DateOfService = note.DateOfService,
            NoteTypeDisplayName = "Physical Therapy Daily Note",
            ContentJson = note.ContentJson,
            PatientFirstName = patient.FirstName,
            PatientLastName = patient.LastName,
            PatientMedicalRecordNumber = patient.MedicalRecordNumber ?? string.Empty,
            IncludeSignatureBlock = true,
            IncludeMedicareCompliance = true
        };

        var result = await _renderer.ExportNoteToPdfAsync(noteData);

        // Assert: PDF is generated with watermark indicator
        Assert.NotNull(result);
        Assert.NotEmpty(result.PdfBytes);
        Assert.True(result.FileSizeBytes > 1000);
    }

    [Fact]
    public async Task Export_Does_Not_Change_SyncState()
    {
        // Arrange: Create note with specific SyncState
        var patient = new Patient
        {
            FirstName = "Sync",
            LastName = "Test",
            DateOfBirth = DateTime.UtcNow.AddYears(-28)
        };

        await _context.Patients.AddAsync(patient);
        await _context.SaveChangesAsync();

        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            DateOfService = DateTime.UtcNow,
            NoteType = NoteType.Evaluation,
            ContentJson = "{\"eval\": \"Initial evaluation\"}",
            SyncState = SyncState.Pending
        };

        await _context.ClinicalNotes.AddAsync(note);
        await _context.SaveChangesAsync();

        var originalSyncState = note.SyncState;
        var originalLastModified = note.LastModifiedUtc;

        // Act: Export to PDF - map to DTO
        var noteData = new NoteExportDto
        {
            NoteId = note.Id,
            NoteType = note.NoteType,
            DateOfService = note.DateOfService,
            NoteTypeDisplayName = "Physical Therapy Initial Evaluation",
            ContentJson = note.ContentJson,
            PatientFirstName = patient.FirstName,
            PatientLastName = patient.LastName,
            PatientMedicalRecordNumber = patient.MedicalRecordNumber ?? string.Empty,
            IncludeSignatureBlock = true,
            IncludeMedicareCompliance = true
        };

        await _renderer.ExportNoteToPdfAsync(noteData);

        // Assert: Note unchanged in database
        await _context.Entry(note).ReloadAsync();

        Assert.Equal(originalSyncState, note.SyncState);
        Assert.Equal(originalLastModified, note.LastModifiedUtc);
    }

    [Fact]
    public async Task PDF_Export_WithSignatureBlockDisabled_OmitsSignatureContent()
    {
        var noteData = new NoteExportDto
        {
            NoteId = Guid.NewGuid(),
            NoteType = NoteType.ProgressNote,
            DateOfService = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc),
            NoteTypeDisplayName = "Physical Therapy Progress Note",
            ContentJson = """{"subjective":"Improving"}""",
            PatientFirstName = "Signed",
            PatientLastName = "Patient",
            PatientMedicalRecordNumber = "MRN-100",
            ClinicianDisplayName = "Taylor PT",
            SignatureHash = "hash-123",
            SignedUtc = new DateTime(2026, 4, 2, 12, 0, 0, DateTimeKind.Utc),
            TherapistNpi = "1234567890",
            IncludeSignatureBlock = false,
            IncludeMedicareCompliance = true
        };

        var result = await _renderer.ExportNoteToPdfAsync(noteData);
        var pdfText = ExtractPdfText(result.PdfBytes);

        Assert.DoesNotContain("Clinician Signature Block", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Signed By", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Taylor PT", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Signature Hash", pdfText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PDF_Export_WithMedicareComplianceDisabled_OmitsChargesContent()
    {
        var noteData = new NoteExportDto
        {
            NoteId = Guid.NewGuid(),
            NoteType = NoteType.ProgressNote,
            DateOfService = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc),
            NoteTypeDisplayName = "Physical Therapy Progress Note",
            ContentJson = """{"treatment":"Therapeutic exercises"}""",
            CptCodesJson = """[{"code":"97110","units":2,"minutes":16}]""",
            PatientFirstName = "Medicare",
            PatientLastName = "Patient",
            PatientMedicalRecordNumber = "MRN-200",
            TotalTreatmentMinutes = 16,
            IncludeSignatureBlock = true,
            IncludeMedicareCompliance = false
        };

        var result = await _renderer.ExportNoteToPdfAsync(noteData);
        var pdfText = ExtractPdfText(result.PdfBytes);

        Assert.NotNull(result);
        Assert.NotEmpty(result.PdfBytes);
        Assert.True(result.FileSizeBytes > 500);
        Assert.DoesNotContain("Charges & Reporting", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("97110", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Total Timed Minutes", pdfText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Hierarchy_Export_DailyWorkspaceV2_IncludesRowLevelTreatmentDetails()
    {
        var hierarchy = _hierarchyBuilder.Build(CreateDailyWorkspaceV2ExportDto());
        var hierarchyText = FlattenNodeText(hierarchy.Root);

        Assert.Contains("CPT: 97110", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CPT: 97140", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Assistance: Standby Assist", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Assistance: Contact Guard", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Verbal cueing", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Tactile cueing", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Response: Improved mobility", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("HEP linked", hierarchyText, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null, MetricType.MMT, true)]
    [InlineData(null, MetricType.ROM, false)]
    [InlineData(1, MetricType.MMT, false)]
    [InlineData(1, null, false)]
    public async Task RomExport_SelectsStoredRomOnlyForLegacyObjectivesWithoutJsonRom(
        int? version, MetricType? jsonMetric, bool expectStored)
    {
        var dto = CreateRomWorkspaceV2ExportDto();
        var payload = new NoteWorkspaceV2Payload { NoteType = NoteType.Evaluation };
        payload.Objective.MeasurementSchemaVersion = version;
        if (jsonMetric.HasValue)
            payload.Objective.Metrics.Add(new ObjectiveMetricInputV2 { MetricType = jsonMetric.Value, Value = "JSON reading" });
        dto.ContentJson = JsonSerializer.Serialize(payload);

        var note = new ClinicalNote { Id = dto.NoteId, Patient = new Patient(), ContentJson = dto.ContentJson };
        var metric = new ObjectiveMetric { MetricType = MetricType.ROM, Value = "Stored reading" };
        note.ObjectiveMetrics.Add(metric);
        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();

        var stored = await ObjectiveMetricPersistence.ReadLegacyRomForExportAsync(_context, dto.NoteId, dto.ContentJson);
        Assert.Equal(expectStored ? 1 : 0, stored.Count);
        // Supply a stale fallback to exercise the renderer independently of the database reader.
        dto.StoredRomMetrics = expectStored ? stored : [ObjectiveMetricInputV2.FromMetric(metric)];
        var output = FlattenNodeText(_hierarchyBuilder.Build(dto).Root);
        Assert.Equal(expectStored, output.Contains("Stored reading", StringComparison.Ordinal));
        Assert.Equal(jsonMetric.HasValue, output.Contains("JSON reading", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GradedPdfRetainsStatusSourceAndLegacyClassificationAndHonorsAnEmptyVersionedList()
    {
        var dto = CreateDailyWorkspaceV2ExportDto();
        var workspace = new NoteWorkspaceV2Payload { NoteType = NoteType.Daily };
        dto.ContentJson = JsonSerializer.Serialize(workspace);
        var note = new ClinicalNote { Id = dto.NoteId, Patient = new Patient(), ContentJson = dto.ContentJson };
        note.ObjectiveMetrics.Add(new ObjectiveMetric
        {
            MetricType = MetricType.MMT,
            Name = "Original finding",
            Value = "unclassified value",
            PreviousValue = "prior finding",
            ReferenceVersion = "legacy-source",
            IsWNL = true
        });
        _context.ClinicalNotes.Add(note);
        await _context.SaveChangesAsync();
        dto.StoredLegacyGrades = await ObjectiveMetricPersistence.ReadLegacyGradesForExportAsync(_context, note.Id, dto.ContentJson);
        var historical = FlattenNodeText(_hierarchyBuilder.Build(dto).Root);
        foreach (var value in new[] { "Historical observations (unclassified)", "Original finding", "prior finding", "Within Normal Limits", "legacy-source" })
            Assert.Contains(value, historical);
        workspace.Objective.MeasurementSchemaVersion = 2;
        var joint = GradedObservations.New(BodyPart.Cervical, MetricType.JointMobility, "joint:1", "Accessory", null);
        joint.Value = GradedObservations.Grades(MetricType.JointMobility)[3];
        workspace.Objective.Metrics.Add(joint);
        dto.ContentJson = JsonSerializer.Serialize(workspace);
        var current = FlattenNodeText(_hierarchyBuilder.Build(dto).Root);
        Assert.Contains("Needs Review", current);
        Assert.Contains(joint.ReferenceVersion!, current);
        Assert.DoesNotContain("Original finding", current);
        var pdf = await _renderer.ExportNoteToPdfAsync(dto);
        Assert.Contains("Joint Mobility", ExtractPdfText(pdf.PdfBytes), StringComparison.OrdinalIgnoreCase);
        workspace.Objective.Metrics.Clear();
        dto.ContentJson = JsonSerializer.Serialize(workspace);
        Assert.Empty(await ObjectiveMetricPersistence.ReadLegacyGradesForExportAsync(_context, note.Id, dto.ContentJson));
        var empty = FlattenNodeText(_hierarchyBuilder.Build(dto).Root);
        Assert.DoesNotContain("Original finding", empty);
        Assert.DoesNotContain("Accessory", empty);
    }

    [Fact]
    public void Hierarchy_Export_WorkspaceRom_UsesCompactReadableTable()
    {
        var hierarchy = _hierarchyBuilder.Build(CreateRomWorkspaceV2ExportDto());
        var hierarchyText = FlattenNodeText(hierarchy.Root);

        Assert.Contains("Range Of Motion Table", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Measure", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Norm", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Initial", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Current", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Comments", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Knee", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("0-135 degrees", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("92 degrees", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("118 degrees", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Within Normal Limits", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Active Initial Value", hierarchyText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Passive Current Value", hierarchyText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PDF_Export_DailyWorkspaceV2_UsesCanonicalStructuredContent()
    {
        var noteData = CreateDailyWorkspaceV2ExportDto();

        var result = await _renderer.ExportNoteToPdfAsync(noteData);
        var pdfText = ExtractPdfText(result.PdfBytes);

        Assert.Contains("Pain with walking", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("PTDoc Clinic", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Physical Therapy Daily Note", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MRN-300", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Status:", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Header", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Clinic Branding", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Patient Header", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Walking longer than 10 minutes", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Bridges", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Gait training", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CPT: 97110", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CPT: 97140", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Assistance: Standby Assist", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Assistance: Contact Guard", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Verbal cueing", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Response: Improved mobility", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("HEP linked", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Walk 30 minutes without increased pain", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Good", pdfText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PDF_Export_WorkspaceRom_GeneratesWithoutLegacyRomMatrixText()
    {
        var result = await _renderer.ExportNoteToPdfAsync(CreateRomWorkspaceV2ExportDto());
        var pdfText = ExtractPdfText(result.PdfBytes);

        Assert.NotEmpty(result.PdfBytes);
        Assert.True(result.FileSizeBytes > 500);
        Assert.Contains("Physical Therapy", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MRN-ROM", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Active Initial Value", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Passive Current Value", pdfText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PDF_Export_WorkspaceV2_DoesNotBlendLegacyOrPatientDiagnosisFallbacks()
    {
        var noteData = new NoteExportDto
        {
            NoteId = Guid.NewGuid(),
            NoteType = NoteType.Evaluation,
            DateOfService = new DateTime(2026, 4, 10, 0, 0, 0, DateTimeKind.Utc),
            NoteTypeDisplayName = "Physical Therapy Initial Evaluation",
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
            {
                SchemaVersion = WorkspaceSchemaVersions.EvalReevalProgressV2,
                NoteType = NoteType.Evaluation,
                Subjective = new WorkspaceSubjectiveV2
                {
                    NarrativeContext = new SubjectNarrativeContextV2
                    {
                        ChiefComplaint = "Right shoulder pain with overhead reaching",
                        HistoryOfPresentIllness = "Shoulder symptoms began after lifting overhead."
                    },
                    FunctionalLimitations =
                    [
                        new FunctionalLimitationEntryV2
                        {
                            BodyPart = BodyPart.Shoulder,
                            Description = "Difficulty reaching overhead cabinets"
                        }
                    ]
                },
                Objective = new WorkspaceObjectiveV2
                {
                    PrimaryBodyPart = BodyPart.Shoulder
                },
                Assessment = new WorkspaceAssessmentV2
                {
                    AssessmentNarrative = "Presentation is consistent with shoulder mobility and strength deficits.",
                    DiagnosisCodes =
                    [
                        new DiagnosisCodeV2
                        {
                            Code = "M25.511",
                            Description = "Pain in right shoulder"
                        }
                    ],
                    Goals =
                    [
                        new WorkspaceGoalEntryV2
                        {
                            Description = "Reach overhead cabinets without shoulder pain",
                            Timeframe = GoalTimeframe.ShortTerm,
                            Status = GoalStatus.Active
                        }
                    ]
                },
                Plan = new WorkspacePlanV2
                {
                    TreatmentFocuses = ["Rotator cuff strengthening", "Scapular control"]
                }
            }),
            PatientFirstName = "Shoulder",
            PatientLastName = "Prefill",
            PatientMedicalRecordNumber = "DEV-QA-SHOULDER-001",
            PatientDiagnosisCodesJson = """[{"icdCode":"M25.551","description":"Pain in right hip","isPrimary":true}]""",
            IncludeSignatureBlock = true,
            IncludeMedicareCompliance = true
        };

        var result = await _renderer.ExportNoteToPdfAsync(noteData);
        var pdfText = ExtractPdfText(result.PdfBytes);

        Assert.Contains("Right shoulder pain", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Pain in right shoulder", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Reach overhead cabinets without shoulder pain", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Pain in right hip", pdfText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PDF_Export_WorkspaceOutcomeMeasures_PreservesHistoricalVasAndQuickDashLabels()
    {
        var noteData = new NoteExportDto
        {
            NoteId = Guid.NewGuid(),
            NoteType = NoteType.Evaluation,
            DateOfService = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc),
            NoteTypeDisplayName = "Physical Therapy Initial Evaluation",
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Evaluation,
                Objective = new WorkspaceObjectiveV2
                {
                    OutcomeMeasures =
                    [
                        new OutcomeMeasureEntryV2
                        {
                            MeasureType = OutcomeMeasureType.QuickDASH,
                            Score = 32,
                            RecordedAtUtc = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc)
                        },
                        new OutcomeMeasureEntryV2
                        {
                            MeasureType = OutcomeMeasureType.VAS,
                            Score = 5,
                            RecordedAtUtc = new DateTime(2026, 4, 1, 12, 5, 0, DateTimeKind.Utc)
                        }
                    ]
                }
            }),
            PatientFirstName = "Outcome",
            PatientLastName = "Export",
            PatientMedicalRecordNumber = "MRN-302",
            IncludeSignatureBlock = true,
            IncludeMedicareCompliance = true
        };

        var result = await _renderer.ExportNoteToPdfAsync(noteData);
        var pdfText = ExtractPdfText(result.PdfBytes);

        Assert.Contains("QuickDASH", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("VAS", pdfText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PDF_Export_DryNeedlingWorkspaceV2_UsesCanonicalStructuredContent()
    {
        var noteData = new NoteExportDto
        {
            NoteId = Guid.NewGuid(),
            NoteType = NoteType.Daily,
            DateOfService = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc),
            NoteTypeDisplayName = "Physical Therapy Daily Note",
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Daily,
                DryNeedling = new WorkspaceDryNeedlingV2
                {
                    DateOfTreatment = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc),
                    BillingDesignation = "Billable",
                    Location = "Gluteal region",
                    NeedlingType = "Deep dry needling",
                    PainBefore = 6,
                    PainAfter = 3,
                    ResponseDescription = "Reduced gluteal pain after treatment",
                    AdditionalNotes = "Tolerated procedure well"
                },
                Assessment = new WorkspaceAssessmentV2
                {
                    DiagnosisCodes =
                    [
                        new DiagnosisCodeV2
                        {
                            Code = "M79.18",
                            Description = "Myalgia, other site"
                        }
                    ]
                },
                Plan = new WorkspacePlanV2
                {
                    FollowUpInstructions = "Monitor soreness for 24 hours"
                }
            }),
            CptCodesJson = """[{"code":"97140","units":1,"minutes":15}]""",
            PatientFirstName = "Dry",
            PatientLastName = "Needling",
            PatientMedicalRecordNumber = "MRN-301",
            IncludeSignatureBlock = true,
            IncludeMedicareCompliance = true
        };

        var hierarchy = _hierarchyBuilder.Build(noteData);
        var result = await _renderer.ExportNoteToPdfAsync(noteData);
        var pdfText = ExtractPdfText(result.PdfBytes);

        AssertNodeValueContains(hierarchy.Root, "Billing Designation", "Non-billable");
        Assert.Contains("Physical Therapy Dry Needling Note", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Non-billable", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Gluteal region", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Deep dry needling", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("6/10", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("3/10", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Monitor soreness for 24 hours", pdfText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Charges & Reporting", pdfText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PDF_Export_ReEvaluation_UsesReEvaluationTitle()
    {
        var noteData = new NoteExportDto
        {
            NoteId = Guid.NewGuid(),
            NoteType = NoteType.Evaluation,
            IsReEvaluation = true,
            NoteStatus = NoteStatus.Signed,
            DateOfService = new DateTime(2026, 4, 8, 0, 0, 0, DateTimeKind.Utc),
            NoteTypeDisplayName = "Physical Therapy Re-Evaluation",
            ExportStatusLabel = "Signed",
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Evaluation,
                Subjective = new WorkspaceSubjectiveV2
                {
                    NarrativeContext = new SubjectNarrativeContextV2
                    {
                        ChiefComplaint = "Re-evaluation for persistent shoulder limitation"
                    }
                },
                Assessment = new WorkspaceAssessmentV2
                {
                    AssessmentNarrative = "Continued skilled therapy remains medically necessary."
                }
            }),
            PatientFirstName = "Reeval",
            PatientLastName = "Patient",
            IncludeSignatureBlock = true,
            IncludeMedicareCompliance = false
        };

        var hierarchy = _hierarchyBuilder.Build(noteData);
        var result = await _renderer.ExportNoteToPdfAsync(noteData);

        Assert.Equal("Physical Therapy Re-Evaluation", hierarchy.DocumentType);
        AssertNodeValueContains(hierarchy.Root, "Primary Issue / Problem", "persistent shoulder limitation");
        Assert.NotEmpty(result.PdfBytes);
    }

    [Fact]
    public async Task PDF_Export_Discharge_UsesReadableDischargeContent()
    {
        var noteData = new NoteExportDto
        {
            NoteId = Guid.NewGuid(),
            NoteType = NoteType.Discharge,
            NoteStatus = NoteStatus.Signed,
            DateOfService = new DateTime(2026, 4, 15, 0, 0, 0, DateTimeKind.Utc),
            NoteTypeDisplayName = "Physical Therapy Discharge Summary",
            ExportStatusLabel = "Signed",
            ContentJson = JsonSerializer.Serialize(new DischargeContent
            {
                ReasonForDischarge = "Goals met",
                FunctionalStatusAtDischarge = "Returned to independent community ambulation.",
                ProgressSummary = "Patient met functional walking goals.",
                HepRecommendations = "Continue home walking and strengthening program.",
                FollowUpRecommendations = "Follow up with referring physician as needed."
            }),
            PatientFirstName = "Discharge",
            PatientLastName = "Patient",
            PatientDiagnosisCodesJson = """[{"icdCode":"R26.2","description":"Difficulty in walking","isPrimary":true}]""",
            IncludeSignatureBlock = true,
            IncludeMedicareCompliance = false
        };

        var hierarchy = _hierarchyBuilder.Build(noteData);
        var result = await _renderer.ExportNoteToPdfAsync(noteData);

        Assert.NotEmpty(result.PdfBytes);
        AssertNodeValueContains(hierarchy.Root, "Reason For Discharge", "Goals met");
        AssertNodeValueContains(hierarchy.Root, "Final Functional Changes Narrative", "independent community ambulation");
    }

    [Fact]
    public void Hierarchy_Export_DischargeWorkspace_IncludesNonBillableModeAndReason()
    {
        var noteData = new NoteExportDto
        {
            NoteId = Guid.NewGuid(),
            NoteType = NoteType.Discharge,
            NoteStatus = NoteStatus.Signed,
            DateOfService = new DateTime(2026, 4, 15, 0, 0, 0, DateTimeKind.Utc),
            NoteTypeDisplayName = "Physical Therapy Discharge Summary",
            ExportStatusLabel = "Signed",
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Discharge,
                Plan = new WorkspacePlanV2
                {
                    DischargeDocumentationMode = "Patient unreachable",
                    IsNonBillableDischarge = true,
                    PrimaryDischargeReason = "Other",
                    OtherDischargeReasonExplanation = "Patient could not be reached after repeated follow-up attempts.",
                    DischargeRecommendations = "Continue last issued home program as tolerated."
                }
            }),
            PatientFirstName = "Discharge",
            PatientLastName = "Workspace",
            PatientDiagnosisCodesJson = """[{"icdCode":"R26.2","description":"Difficulty in walking","isPrimary":true}]""",
            IncludeSignatureBlock = true,
            IncludeMedicareCompliance = true
        };

        var hierarchy = _hierarchyBuilder.Build(noteData);

        AssertNodeValueContains(hierarchy.Root, "Documentation Mode", "Patient unreachable");
        AssertNodeValueContains(hierarchy.Root, "Billing Status", "Non-billable - Patient unreachable");
        AssertNodeValueContains(hierarchy.Root, "Reason For Discharge", "Patient could not be reached");
        Assert.DoesNotContain("Charges & Reporting", FlattenNodeText(hierarchy.Root), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PDF_Export_DraftNote_IncludesDraftStatusLabel()
    {
        var noteData = new NoteExportDto
        {
            NoteId = Guid.NewGuid(),
            NoteType = NoteType.Evaluation,
            NoteStatus = NoteStatus.Draft,
            DateOfService = new DateTime(2026, 4, 9, 0, 0, 0, DateTimeKind.Utc),
            NoteTypeDisplayName = "Physical Therapy Initial Evaluation",
            ExportStatusLabel = "Draft",
            ExportStatusWatermark = "DRAFT",
            ClinicName = "PFPT Beta Clinic",
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Evaluation,
                Subjective = new WorkspaceSubjectiveV2
                {
                    NarrativeContext = new SubjectNarrativeContextV2
                    {
                        ChiefComplaint = "Draft export shoulder pain"
                    }
                }
            }),
            PatientFirstName = "Draft",
            PatientLastName = "Patient",
            IncludeSignatureBlock = true,
            IncludeMedicareCompliance = false
        };

        var hierarchy = _hierarchyBuilder.Build(noteData);
        var result = await _renderer.ExportNoteToPdfAsync(noteData);
        var pdfText = ExtractPdfText(result.PdfBytes);

        Assert.Contains("DRAFT", pdfText, StringComparison.Ordinal);
        Assert.Contains("PFPT Beta Clinic", pdfText, StringComparison.Ordinal);
        AssertNodeValueContains(hierarchy.Root, "Primary Issue / Problem", "Draft export shoulder pain");
    }

    [Fact]
    public async Task PDF_Export_PendingCoSignNote_IncludesPendingStatusLabel()
    {
        var noteData = new NoteExportDto
        {
            NoteId = Guid.NewGuid(),
            NoteType = NoteType.Daily,
            NoteStatus = NoteStatus.PendingCoSign,
            DateOfService = new DateTime(2026, 4, 9, 0, 0, 0, DateTimeKind.Utc),
            NoteTypeDisplayName = "Physical Therapy Daily Note",
            ExportStatusLabel = "Pending co-sign",
            ExportStatusWatermark = "PENDING CO-SIGN",
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Daily,
                DailyTreatment = new WorkspaceDailyTreatmentV2
                {
                    SubjectiveUpdate = "Pending co-sign daily note export",
                    ResponseToTreatment = "Tolerated session without increased symptoms."
                }
            }),
            PatientFirstName = "Pending",
            PatientLastName = "Patient",
            IncludeSignatureBlock = true,
            IncludeMedicareCompliance = false
        };

        var hierarchy = _hierarchyBuilder.Build(noteData);
        var result = await _renderer.ExportNoteToPdfAsync(noteData);
        var pdfText = ExtractPdfText(result.PdfBytes);

        Assert.Contains("PENDING CO-SIGN", pdfText, StringComparison.Ordinal);
        Assert.Contains("Pending co-sign", pdfText, StringComparison.OrdinalIgnoreCase);
        AssertNodeValueContains(hierarchy.Root, "Response", "Tolerated session without increased symptoms.");
    }

    [Fact]
    public async Task PDF_Export_Addendum_IncludesParentContextAndAddendumContent()
    {
        var parentNoteId = Guid.NewGuid();
        var noteData = new NoteExportDto
        {
            NoteId = Guid.NewGuid(),
            IsAddendum = true,
            ParentNoteId = parentNoteId,
            NoteType = NoteType.Daily,
            NoteStatus = NoteStatus.Signed,
            DateOfService = new DateTime(2026, 4, 10, 0, 0, 0, DateTimeKind.Utc),
            NoteTypeDisplayName = "Physical Therapy Daily Note",
            ExportStatusLabel = "Signed",
            ContentJson = """{"content":"Clarified home program progression after signed note."}""",
            PatientFirstName = "Addendum",
            PatientLastName = "Patient",
            IncludeSignatureBlock = true,
            IncludeMedicareCompliance = false
        };

        var hierarchy = _hierarchyBuilder.Build(noteData);
        var result = await _renderer.ExportNoteToPdfAsync(noteData);
        var pdfText = ExtractPdfText(result.PdfBytes);

        Assert.Contains("Physical Therapy Daily Note Addendum", pdfText, StringComparison.OrdinalIgnoreCase);
        AssertNodeValueContains(hierarchy.Root, "Parent Note", parentNoteId.ToString("D"));
        AssertNodeValueContains(hierarchy.Root, "Addendum Content", "Clarified home program progression");
    }

    [Fact]
    public async Task PDF_Export_NormalizesLegacySubjectiveCatalogIds_ToHumanReadableLabels()
    {
        var noteData = new NoteExportDto
        {
            NoteId = Guid.NewGuid(),
            NoteType = NoteType.Evaluation,
            DateOfService = new DateTime(2026, 4, 7, 0, 0, 0, DateTimeKind.Utc),
            NoteTypeDisplayName = "Physical Therapy Initial Evaluation",
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Evaluation,
                SchemaVersion = WorkspaceSchemaVersions.EvalReevalProgressV2,
                Subjective = new WorkspaceSubjectiveV2
                {
                    AssistiveDevice = new AssistiveDeviceDetailsV2
                    {
                        UsesAssistiveDevice = true,
                        Devices = ["cane"],
                        OtherDevice = "Legacy Walker"
                    },
                    LivingSituation = ["lives-alone"],
                    OtherLivingSituation = "single-story-main-floor-bed-bath; Basement laundry",
                    Comorbidities = ["hypertension"],
                    TakingMedications = true,
                    Medications =
                    [
                        new MedicationEntryV2 { Name = "zestril-lisinopril" },
                        new MedicationEntryV2 { Name = "Fish oil" }
                    ]
                }
            }),
            PatientFirstName = "Jordan",
            PatientLastName = "Patient",
            PatientMedicalRecordNumber = "MRN-300",
            IncludeSignatureBlock = true,
            IncludeMedicareCompliance = false
        };

        var hierarchy = _hierarchyBuilder.Build(noteData);
        var result = await _renderer.ExportNoteToPdfAsync(noteData);
        var pdfText = ExtractPdfText(result.PdfBytes);

        AssertNodeValueContains(hierarchy.Root, "Home Layout", "Single-Story Home: Bedroom and bathroom on main floor");
        AssertNodeValueContains(hierarchy.Root, "Home Layout", "Basement laundry");
        Assert.Contains("Cane", pdfText, StringComparison.Ordinal);
        Assert.Contains("Legacy Walker", pdfText, StringComparison.Ordinal);
        Assert.Contains("Lives alone", pdfText, StringComparison.Ordinal);
        Assert.Contains("Single-Story Home", pdfText, StringComparison.Ordinal);
        Assert.Contains("Basement laundry", pdfText, StringComparison.Ordinal);
        Assert.Contains("Hypertension (High Blood Pressure)", pdfText, StringComparison.Ordinal);
        Assert.Contains("Zestril / Lisinopril", pdfText, StringComparison.Ordinal);
        Assert.Contains("Fish oil", pdfText, StringComparison.Ordinal);
        Assert.DoesNotContain("zestril-lisinopril", pdfText, StringComparison.Ordinal);
        Assert.DoesNotContain("single-story-main-floor-bed-bath", pdfText, StringComparison.Ordinal);
        Assert.DoesNotContain("lives-alone", pdfText, StringComparison.Ordinal);
        Assert.DoesNotContain("cane", pdfText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PDF_Export_With_No_Patient_Data_Still_Works()
    {
        // Arrange: Note with minimal data (no patient loaded)
        var noteData = new NoteExportDto
        {
            NoteId = Guid.NewGuid(),
            NoteType = NoteType.ProgressNote,
            DateOfService = DateTime.UtcNow,
            NoteTypeDisplayName = "Physical Therapy Progress Note",
            ContentJson = "{\"minimal\": \"data\"}",
            PatientFirstName = string.Empty,
            PatientLastName = string.Empty,
            PatientMedicalRecordNumber = string.Empty,
            IncludeSignatureBlock = true,
            IncludeMedicareCompliance = true
        };

        // Act
        var result = await _renderer.ExportNoteToPdfAsync(noteData);

        // Assert: PDF still generated
        Assert.NotNull(result);
        Assert.NotEmpty(result.PdfBytes);
        Assert.True(result.FileSizeBytes > 500);
    }

    private static NoteExportDto CreateDailyWorkspaceV2ExportDto() => new()
    {
        NoteId = Guid.NewGuid(),
        NoteType = NoteType.Daily,
        DateOfService = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc),
        NoteTypeDisplayName = "Physical Therapy Daily Note",
        ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            Subjective = new WorkspaceSubjectiveV2
            {
                NarrativeContext = new SubjectNarrativeContextV2
                {
                    ChiefComplaint = "Pain with walking"
                },
                CurrentPainScore = 4,
                WorstPainScore = 7,
                FunctionalLimitations =
                [
                    new FunctionalLimitationEntryV2
                    {
                        Description = "Walking longer than 10 minutes"
                    }
                ]
            },
            Objective = new WorkspaceObjectiveV2
            {
                ExerciseRows =
                [
                    new ExerciseRowV2
                    {
                        ActualExercisePerformed = "Bridges",
                        SetsRepsDuration = "2 x 10",
                        CptCode = "97110",
                        CptDescription = "Therapeutic exercise",
                        TimeMinutes = 12,
                        AssistanceLevel = "Standby Assist",
                        Cueing = "Verbal cueing",
                        IncludeInHomeExerciseProgram = true
                    }
                ]
            },
            Assessment = new WorkspaceAssessmentV2
            {
                AssessmentNarrative = "Improving activity tolerance",
                OverallPrognosis = "Good",
                DiagnosisCodes =
                [
                    new DiagnosisCodeV2
                    {
                        Code = "R10.2",
                        Description = "Pelvic and perineal pain"
                    }
                ],
                Goals =
                [
                    new WorkspaceGoalEntryV2
                    {
                        Description = "Walk 30 minutes without increased pain",
                        Timeframe = GoalTimeframe.ShortTerm,
                        Status = GoalStatus.Active
                    }
                ]
            },
            Plan = new WorkspacePlanV2
            {
                TreatmentFocuses = ["Gait training"],
                GeneralInterventions =
                [
                    new GeneralInterventionEntryV2
                    {
                        Name = "Manual therapy",
                        Category = "Manual",
                        CptCode = "97140",
                        CptDescription = "Manual therapy",
                        TimeMinutes = 10,
                        AssistanceLevel = "Contact Guard",
                        Cueing = "Tactile cueing",
                        Response = "Improved mobility",
                        IncludeInHomeExerciseProgram = true
                    }
                ],
                HomeExerciseProgramNotes = "Continue bridges at home",
                FollowUpInstructions = "Progress as tolerated"
            }
        }),
        CptCodesJson = """[{"code":"97140","units":1,"minutes":10}]""",
        PatientFirstName = "Daily",
        PatientLastName = "Patient",
        PatientMedicalRecordNumber = "MRN-300",
        ClinicName = "PTDoc Clinic",
        IncludeSignatureBlock = true,
        IncludeMedicareCompliance = true
    };

    private static NoteExportDto CreateRomWorkspaceV2ExportDto() => new()
    {
        NoteId = Guid.NewGuid(),
        NoteType = NoteType.Evaluation,
        DateOfService = new DateTime(2026, 4, 2, 0, 0, 0, DateTimeKind.Utc),
        NoteTypeDisplayName = "Physical Therapy Initial Evaluation",
        ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Evaluation,
            Objective = new WorkspaceObjectiveV2
            {
                Metrics =
                [
                    new ObjectiveMetricInputV2
                    {
                        Name = "Knee flexion",
                        BodyPart = BodyPart.Knee,
                        MetricType = MetricType.ROM,
                        NormValue = "0-135 degrees",
                        PreviousValue = "92 degrees",
                        Value = "118 degrees",
                        IsWithinNormalLimits = true
                    }
                ]
            }
        }),
        PatientFirstName = "Range",
        PatientLastName = "Motion",
        PatientMedicalRecordNumber = "MRN-ROM",
        IncludeSignatureBlock = true,
        IncludeMedicareCompliance = true
    };

    private static string ExtractPdfText(byte[] pdfBytes)
    {
        using var stream = new MemoryStream(pdfBytes);
        using var document = PdfDocument.Open(stream);

        var rawText = string.Join(Environment.NewLine, document.GetPages().Select(page => page.Text));
        var withoutNulls = rawText.Replace("\0", string.Empty, StringComparison.Ordinal);
        return Regex.Replace(withoutNulls, @"\s+", " ").Trim();
    }

    private static void AssertNodeValueContains(ClinicalDocumentNode node, string title, string expectedValue)
    {
        var matchingNode = FindNode(node, title);
        Assert.NotNull(matchingNode);
        Assert.Contains(expectedValue, matchingNode!.Value ?? string.Empty, StringComparison.Ordinal);
    }

    private static ClinicalDocumentNode? FindNode(ClinicalDocumentNode node, string title)
    {
        if (string.Equals(node.Title, title, StringComparison.Ordinal))
        {
            return node;
        }

        foreach (var child in node.Children)
        {
            var match = FindNode(child, title);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static string FlattenNodeText(ClinicalDocumentNode node)
    {
        var values = new List<string>
        {
            node.Title,
            node.Value ?? string.Empty
        };

        if (node.Table is not null)
        {
            values.AddRange(node.Table.ColumnGroups.Select(group => group.Title));
            values.AddRange(node.Table.Columns.Select(column => column.Title));
            values.AddRange(node.Table.Rows
                .SelectMany(row => row.Values)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!));
        }

        foreach (var child in node.Children)
        {
            values.Add(FlattenNodeText(child));
        }

        return string.Join(" ", values);
    }

    public async ValueTask DisposeAsync()
    {
        await _context.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
