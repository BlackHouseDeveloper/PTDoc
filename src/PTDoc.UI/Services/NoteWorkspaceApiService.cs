using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using PTDoc.Application.Compliance;
using PTDoc.Application.DTOs;
using PTDoc.Application.Pdf;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.Outcomes;
using PTDoc.Application.ReferenceData;
using PTDoc.Core.Models;
using PTDoc.UI.Components.Notes.Models;

namespace PTDoc.UI.Services;

public sealed class NoteWorkspaceApiService(
    HttpClient httpClient,
    IIntakeReferenceDataCatalogService intakeReferenceData,
    IOutcomeMeasureRegistry outcomeMeasureRegistry) : INoteWorkspaceService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };
    private readonly NoteWorkspacePayloadMapper _payloadMapper = new(intakeReferenceData, outcomeMeasureRegistry);
    private InterventionLibraryCatalog? _interventionLibraryCatalog;

    public async Task<ReEvaluationComparison> GetReEvaluationComparisonAsync(
        Guid patientId, DateOnly serviceDate, CancellationToken cancellationToken = default)
    {
        var route = FormattableString.Invariant($"/api/v2/notes/workspace/{patientId}/re-evaluation-comparison?serviceDate={serviceDate:yyyy-MM-dd}");
        return await httpClient.GetFromJsonAsync<ReEvaluationComparison>(route, SerializerOptions, cancellationToken)
            ?? throw new HttpRequestException("Signed comparison could not be loaded.");
    }

    public async Task<NoteWorkspaceLoadResult> LoadAsync(
        Guid patientId,
        Guid noteId,
        CancellationToken cancellationToken = default)
    {
        var response = await httpClient.GetAsync($"/api/v2/notes/workspace/{patientId}/{noteId}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new NoteWorkspaceLoadResult
            {
                Success = false,
                ErrorMessage = "Note was not found for this patient."
            };
        }

        if (!response.IsSuccessStatusCode)
        {
            return new NoteWorkspaceLoadResult
            {
                Success = false,
                ErrorMessage = await ReadErrorAsync(response, cancellationToken)
            };
        }

        var workspace = await response.Content.ReadFromJsonAsync<NoteWorkspaceV2LoadResponse>(SerializerOptions, cancellationToken);
        if (workspace is null)
        {
            return new NoteWorkspaceLoadResult
            {
                Success = false,
                ErrorMessage = "Workspace payload was empty."
            };
        }

        return new NoteWorkspaceLoadResult
        {
            Success = true,
            NoteId = workspace.NoteId,
            LastModifiedUtc = workspace.LastModifiedUtc,
            WorkspaceNoteType = WorkspaceNoteTypeMapper.ResolveWorkspaceNoteType(workspace.Payload),
            DateOfService = workspace.DateOfService,
            IsReEvaluation = workspace.IsReEvaluation,
            HasEncounterIntake = workspace.HasEncounterIntake,
            Status = workspace.NoteStatus,
            TemplateVersion = workspace.TemplateVersion,
            Payload = _payloadMapper.MapToUiPayload(workspace.Payload)
        };
    }

    public async Task<NoteWorkspaceEvaluationSeedResult> GetEncounterEvaluationSeedAsync(
        Guid patientId,
        Guid noteId,
        CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.GetAsync(
            $"/api/v2/notes/workspace/{patientId}/{noteId}/intake-seed",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new NoteWorkspaceEvaluationSeedResult
            {
                Success = true,
                HasSeed = false
            };
        }

        if (!response.IsSuccessStatusCode)
        {
            return new NoteWorkspaceEvaluationSeedResult
            {
                Success = false,
                ErrorMessage = await ReadErrorAsync(response, cancellationToken)
            };
        }

        var seed = await response.Content.ReadFromJsonAsync<NoteWorkspaceV2EvaluationSeedResponse>(SerializerOptions, cancellationToken);
        if (seed is null)
        {
            return new NoteWorkspaceEvaluationSeedResult
            {
                Success = false,
                ErrorMessage = "Evaluation seed payload was empty."
            };
        }

        return new NoteWorkspaceEvaluationSeedResult
        {
            Success = true,
            HasSeed = true,
            FromLockedSubmittedIntake = seed.FromLockedSubmittedIntake,
            Payload = _payloadMapper.MapToUiPayload(seed.Payload)
        };
    }

    public async Task<NoteWorkspaceEvaluationSeedResult> GetEvaluationSeedAsync(
        Guid patientId,
        CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.GetAsync(
            $"/api/v2/notes/workspace/{patientId}/evaluation-seed",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new NoteWorkspaceEvaluationSeedResult
            {
                Success = true,
                HasSeed = false
            };
        }

        if (!response.IsSuccessStatusCode)
        {
            return new NoteWorkspaceEvaluationSeedResult
            {
                Success = false,
                ErrorMessage = await ReadErrorAsync(response, cancellationToken)
            };
        }

        var seed = await response.Content.ReadFromJsonAsync<NoteWorkspaceV2EvaluationSeedResponse>(SerializerOptions, cancellationToken);
        if (seed is null)
        {
            return new NoteWorkspaceEvaluationSeedResult
            {
                Success = false,
                ErrorMessage = "Evaluation seed payload was empty."
            };
        }

        return new NoteWorkspaceEvaluationSeedResult
        {
            Success = true,
            HasSeed = true,
            FromLockedSubmittedIntake = seed.FromLockedSubmittedIntake,
            Payload = _payloadMapper.MapToUiPayload(seed.Payload)
        };
    }

    public async Task<NoteWorkspaceCarryForwardSeedResult> GetCarryForwardSeedAsync(
        Guid patientId,
        string workspaceNoteType,
        CancellationToken cancellationToken = default)
    {
        var noteType = WorkspaceNoteTypeMapper.ToApiNoteType(workspaceNoteType);
        using var response = await httpClient.GetAsync(
            $"/api/v2/notes/workspace/{patientId}/carry-forward?noteType={Uri.EscapeDataString(noteType.ToString())}",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new NoteWorkspaceCarryForwardSeedResult
            {
                Success = true,
                HasSeed = false
            };
        }

        if (!response.IsSuccessStatusCode)
        {
            return new NoteWorkspaceCarryForwardSeedResult
            {
                Success = false,
                ErrorMessage = await ReadErrorAsync(response, cancellationToken)
            };
        }

        var seed = await response.Content.ReadFromJsonAsync<NoteWorkspaceV2CarryForwardResponse>(SerializerOptions, cancellationToken);
        if (seed is null)
        {
            return new NoteWorkspaceCarryForwardSeedResult
            {
                Success = false,
                ErrorMessage = "Carry-forward seed payload was empty."
            };
        }

        return new NoteWorkspaceCarryForwardSeedResult
        {
            Success = true,
            HasSeed = true,
            SourceNoteType = WorkspaceNoteTypeMapper.ToWorkspaceNoteType(seed.SourceNoteType),
            SourceNoteDateOfService = seed.SourceNoteDateOfService,
            Payload = _payloadMapper.MapToUiPayload(seed.Payload)
        };
    }

    public async Task<NoteWorkspaceSaveResult> SaveDraftAsync(
        NoteWorkspaceDraft draft,
        CancellationToken cancellationToken = default)
    {
        var noteType = WorkspaceNoteTypeMapper.ToApiNoteType(draft.WorkspaceNoteType);
        // Associate only rows emitted by the mapper with editor IDs. The IDs stay in this call.
        var editorIds = new Dictionary<object, Guid>();
        var request = new NoteWorkspaceV2SaveRequest
        {
            NoteId = draft.IsExistingNote ? draft.NoteId : null,
            ExpectedLastModifiedUtc = draft.IsExistingNote ? draft.ExpectedLastModifiedUtc : null,
            PatientId = draft.PatientId,
            AppointmentId = draft.AppointmentId,
            DateOfService = draft.DateOfService,
            NoteType = noteType,
            IsReEvaluation = draft.IsReEvaluation,
            Payload = _payloadMapper.MapToV2Payload(draft.Payload, noteType, editorIds),
            Override = draft.Override
        };

        var response = await httpClient.PostAsJsonAsync("/api/v2/notes/workspace/", request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var failurePayload = await response.Content.ReadAsStringAsync(cancellationToken);
            var failedSave = TryDeserialize<NoteWorkspaceV2SaveResponse>(failurePayload);
            if (failedSave is not null)
            {
                return new NoteWorkspaceSaveResult
                {
                    Success = false,
                    IsConflict = response.StatusCode == HttpStatusCode.Conflict,
                    ErrorMessage = BuildValidationMessage(failedSave.Errors, failedSave.Warnings)
                        ?? ApiErrorReader.ReadMessage(failurePayload, response.StatusCode),
                    Errors = failedSave.Errors,
                    Warnings = failedSave.Warnings,
                    RequiresOverride = failedSave.RequiresOverride,
                    RuleType = failedSave.RuleType,
                    IsOverridable = failedSave.IsOverridable,
                    OverrideRequirements = failedSave.OverrideRequirements
                };
            }

            return new NoteWorkspaceSaveResult
            {
                Success = false,
                IsConflict = response.StatusCode == HttpStatusCode.Conflict,
                ErrorMessage = ApiErrorReader.ReadMessage(failurePayload, response.StatusCode)
            };
        }

        var saved = await response.Content.ReadFromJsonAsync<NoteWorkspaceV2SaveResponse>(SerializerOptions, cancellationToken);
        if (saved?.Workspace is null)
        {
            return new NoteWorkspaceSaveResult
            {
                Success = false,
                ErrorMessage = "Save completed but workspace payload was empty."
            };
        }

        var savedPayload = _payloadMapper.MapToUiPayload(saved.Workspace.Payload);
        var sent = request.Payload.Objective;
        var received = saved.Workspace.Payload.Objective;
        RestoreEditorIds(sent.Metrics, received.Metrics, savedPayload.Objective.Metrics, editorIds, row =>
            (ObjectiveMetricDimensions.Key(row), row.Value, row.IsWithinNormalLimits, row.NormValue, row.ReferenceDocumentPath, row.ReferenceVersion,
                row.MetricType == MetricType.ROM && row.MotionMode is null ? row.PreviousValue : null));
        RestoreEditorIds(sent.SpecialTests, received.SpecialTests, savedPayload.Objective.SpecialTests, editorIds,
            row => (row.Name, row.Side, row.Result, row.Notes));
        // Match the submitted copies in the same form the server returned, including
        // occurrence order when two rows differ only by whitespace.
        foreach (var row in sent.ExerciseRows)
        {
            row.Notes = NormalizeExerciseText(row.Notes);
            row.Category = NormalizeExerciseText(row.Category);
            row.SetsRepsDuration = NormalizeExerciseText(row.SetsRepsDuration);
            row.AssistanceLevel = NormalizeExerciseText(row.AssistanceLevel);
            row.Cueing = NormalizeExerciseText(row.Cueing);
            if (row.Prescription is not null)
                row.Prescription.Frequency = NormalizeExerciseText(row.Prescription.Frequency);
        }
        RestoreEditorIds(sent.ExerciseRows, received.ExerciseRows, savedPayload.Objective.ExerciseRows, editorIds, row =>
            (row.SourceItemId?.ToUpperInvariant(), row.SourceItemId is null ? row.SuggestedExercise : null,
                row.SourceItemId is null ? row.ActualExercisePerformed : null, row.Notes, row.SetsRepsDuration,
                row.ResistanceOrWeight, row.CptCode, row.CptDescription, row.TimeMinutes, row.AssistanceLevel, row.Cueing,
                row.IncludeInHomeExerciseProgram, row.IsCheckedSuggestedExercise));

        return new NoteWorkspaceSaveResult
        {
            Success = true,
            NoteId = saved.Workspace.NoteId,
            LastModifiedUtc = saved.Workspace.LastModifiedUtc,
            IsReEvaluation = saved.Workspace.IsReEvaluation,
            HasEncounterIntake = saved.Workspace.HasEncounterIntake,
            Status = saved.Workspace.NoteStatus,
            TemplateVersion = saved.Workspace.TemplateVersion,
            Errors = saved.Errors,
            Warnings = saved.Warnings,
            RequiresOverride = saved.RequiresOverride,
            RuleType = saved.RuleType,
            IsOverridable = saved.IsOverridable,
            OverrideRequirements = saved.OverrideRequirements,
            Payload = savedPayload
        };
    }

    private static string? NormalizeExerciseText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static void RestoreEditorIds<TRow, TEditor, TKey>(List<TRow> sent, List<TRow> received, List<TEditor> editors,
        Dictionary<object, Guid> ids, Func<TRow, TKey> clinicalKey)
        where TRow : class where TEditor : ObjectiveEditorRow where TKey : notnull
    {
        var pending = received.Zip(editors).ToList();
        // Match complete snapshots first, including reordered legacy duplicates. The server may also
        // fill a prior value or refresh a catalog entry. Match those rows by clinical key in submission order.
        Match(row => JsonSerializer.Serialize(row, SerializerOptions));
        Match(clinicalKey);

        void Match<TKeyPart>(Func<TRow, TKeyPart> key) where TKeyPart : notnull
        {
            if (pending.Count == 0) return;
            var candidates = sent.Where(row => ids.ContainsKey(row)).GroupBy(key)
                .ToDictionary(group => group.Key, group => new Queue<TRow>(group));
            var remaining = new List<(TRow First, TEditor Second)>();
            foreach (var (row, editor) in pending)
            {
                if (candidates.TryGetValue(key(row), out var queue) && queue.TryDequeue(out var original))
                {
                    editor.EditorRowId = ids[original];
                    ids.Remove(original);
                }
                else
                {
                    remaining.Add((row, editor));
                }
            }
            pending = remaining;
        }
    }

    public async Task<NoteWorkspaceSubmitResult> SubmitAsync(
        Guid noteId,
        bool consentAccepted,
        bool intentConfirmed,
        CancellationToken cancellationToken = default)
    {
        var request = JsonContent.Create(new SubmitNoteRequest
        {
            ConsentAccepted = consentAccepted,
            IntentConfirmed = intentConfirmed
        });

        var response = await httpClient.PostAsync($"/api/v1/notes/{noteId}/sign", request, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            var payload = await response.Content.ReadFromJsonAsync<SubmitNoteResponse>(SerializerOptions, cancellationToken);
            var status = NoteStatus.Signed;
            if (!string.IsNullOrWhiteSpace(payload?.Status) &&
                Enum.TryParse<NoteStatus>(payload.Status, ignoreCase: true, out var parsedStatus))
            {
                status = parsedStatus;
            }
            else if (payload?.RequiresCoSign == true)
            {
                status = NoteStatus.PendingCoSign;
            }

            return new NoteWorkspaceSubmitResult
            {
                Success = true,
                RequiresCoSign = payload?.RequiresCoSign ?? false,
                Status = status
            };
        }

        var failurePayload = await response.Content.ReadAsStringAsync(cancellationToken);
        var failedSubmit = TryDeserialize<SubmitNoteErrorResponse>(failurePayload);
        return new NoteWorkspaceSubmitResult
        {
            Success = false,
            ErrorMessage = ApiErrorReader.ReadMessage(failurePayload, response.StatusCode),
            ValidationFailures = (IReadOnlyList<RuleEvaluationResult>?)failedSubmit?.ValidationFailures ?? Array.Empty<RuleEvaluationResult>()
        };
    }

    public async Task<NoteWorkspaceAiAcceptanceResult> AcceptAiSuggestionAsync(
        Guid noteId,
        string section,
        string generatedText,
        string generationType,
        CancellationToken cancellationToken = default)
    {
        if (noteId == Guid.Empty)
        {
            return new NoteWorkspaceAiAcceptanceResult
            {
                Success = false,
                ErrorMessage = "Save the note before accepting AI-generated content."
            };
        }

        var response = await httpClient.PostAsJsonAsync(
            $"/api/v1/notes/{noteId}/accept-ai-suggestion",
            new AiSuggestionAcceptanceRequest
            {
                Section = section,
                GeneratedText = generatedText,
                GenerationType = generationType
            },
            cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            return new NoteWorkspaceAiAcceptanceResult { Success = true };
        }

        return new NoteWorkspaceAiAcceptanceResult
        {
            Success = false,
            ErrorMessage = await ReadErrorAsync(response, cancellationToken)
        };
    }

    public async Task<NoteWorkspacePdfExportResult> ExportPdfAsync(
        Guid noteId,
        CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.PostAsync($"/api/v1/notes/{noteId}/export/pdf", content: null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return new NoteWorkspacePdfExportResult
            {
                Success = false,
                ErrorMessage = await ReadErrorAsync(response, cancellationToken)
            };
        }

        var fileName = response.Content.Headers.ContentDisposition?.FileNameStar
            ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"')
            ?? $"note-{noteId:N}.pdf";

        var contentType = response.Content.Headers.ContentType?.MediaType;
        var content = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (!string.Equals(contentType, "application/pdf", StringComparison.OrdinalIgnoreCase) ||
            !content.AsSpan().StartsWith("%PDF-"u8))
        {
            return new NoteWorkspacePdfExportResult
            {
                Success = false,
                ErrorMessage = "The export did not return a PDF. Retry Export PDF."
            };
        }

        return new NoteWorkspacePdfExportResult
        {
            Success = true,
            FileName = fileName,
            ContentType = "application/pdf",
            Content = content
        };
    }

    public async Task<NoteWorkspaceDocumentHierarchyResult> GetDocumentHierarchyAsync(
        Guid noteId,
        CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.GetAsync($"/api/v1/notes/{noteId}/export/hierarchy", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return new NoteWorkspaceDocumentHierarchyResult
            {
                Success = false,
                ErrorMessage = await ReadErrorAsync(response, cancellationToken)
            };
        }

        var hierarchy = await response.Content.ReadFromJsonAsync<ClinicalDocumentHierarchy>(SerializerOptions, cancellationToken);
        if (hierarchy is null)
        {
            return new NoteWorkspaceDocumentHierarchyResult
            {
                Success = false,
                ErrorMessage = "Preview hierarchy payload was empty."
            };
        }

        return new NoteWorkspaceDocumentHierarchyResult
        {
            Success = true,
            Hierarchy = hierarchy
        };
    }

    public async Task<IReadOnlyList<CodeLookupEntry>> SearchIcd10Async(
        string? query,
        int take = 20,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<CodeLookupEntry>();
        }

        using var response = await httpClient.GetAsync(
            $"/api/v2/notes/workspace/lookup/icd10?q={Uri.EscapeDataString(query.Trim())}&take={Math.Clamp(take, 1, 100)}",
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                await ApiErrorReader.ReadMessageAsync(response, cancellationToken) ?? "Unable to search ICD-10 codes.",
                inner: null,
                response.StatusCode);
        }

        var results = await response.Content.ReadFromJsonAsync<List<CodeLookupEntry>>(SerializerOptions, cancellationToken);
        return NormalizeLookupResults(results);
    }

    public async Task<BodyRegionCatalog> GetBodyRegionCatalogAsync(
        BodyPart bodyPart,
        CancellationToken cancellationToken = default)
    {
        using var response = await httpClient.GetAsync(
            $"/api/v2/notes/workspace/catalogs/body-regions/{bodyPart}",
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                await ApiErrorReader.ReadMessageAsync(response, cancellationToken) ?? "Unable to load the body-region catalog.",
                inner: null,
                response.StatusCode);
        }

        return await response.Content.ReadFromJsonAsync<BodyRegionCatalog>(SerializerOptions, cancellationToken)
            ?? new BodyRegionCatalog { BodyPart = bodyPart };
    }

    public async Task<InterventionLibraryCatalog> GetInterventionLibraryCatalogAsync(
        CancellationToken cancellationToken = default)
    {
        if (_interventionLibraryCatalog is not null)
        {
            return _interventionLibraryCatalog;
        }

        using var response = await httpClient.GetAsync(
            "/api/v2/notes/workspace/catalogs/interventions",
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                await ApiErrorReader.ReadMessageAsync(response, cancellationToken) ?? "Unable to load the intervention library.",
                inner: null,
                response.StatusCode);
        }

        _interventionLibraryCatalog = await response.Content.ReadFromJsonAsync<InterventionLibraryCatalog>(SerializerOptions, cancellationToken)
            ?? throw new InvalidOperationException("Intervention library response was empty.");
        return _interventionLibraryCatalog;
    }

    public async Task<IReadOnlyList<CodeLookupEntry>> SearchCptAsync(
        string? query,
        int take = 20,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<CodeLookupEntry>();
        }

        using var response = await httpClient.GetAsync(
            $"/api/v2/notes/workspace/lookup/cpt?q={Uri.EscapeDataString(query.Trim())}&take={Math.Clamp(take, 1, 100)}",
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                await ApiErrorReader.ReadMessageAsync(response, cancellationToken) ?? "Unable to search CPT codes.",
                inner: null,
                response.StatusCode);
        }

        var results = await response.Content.ReadFromJsonAsync<List<CodeLookupEntry>>(SerializerOptions, cancellationToken);
        return NormalizeLookupResults(results);
    }

    private static IReadOnlyList<CodeLookupEntry> NormalizeLookupResults(List<CodeLookupEntry>? results)
    {
        if (results is null || results.Count == 0)
        {
            return Array.Empty<CodeLookupEntry>();
        }

        foreach (var entry in results)
        {
            entry.Source = ReferenceDataProvenanceNormalizer.NormalizeDocumentPathOrEmpty(entry.Source);
            entry.Provenance = ReferenceDataProvenanceNormalizer.Normalize(entry.Provenance);
            entry.ModifierSource = ReferenceDataProvenanceNormalizer.NormalizeDocumentPath(entry.ModifierSource);
        }

        return results;
    }

    private static async Task<string?> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        return await ApiErrorReader.ReadMessageAsync(response, cancellationToken);
    }

    private static T? TryDeserialize<T>(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(payload, SerializerOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static string? BuildValidationMessage(IEnumerable<string>? errors, IEnumerable<string>? warnings)
    {
        var errorMessages = (errors ?? [])
            .Where(message => !string.IsNullOrWhiteSpace(message))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (errorMessages.Count > 0)
        {
            return string.Join(" ", errorMessages);
        }

        var warningMessages = (warnings ?? [])
            .Where(message => !string.IsNullOrWhiteSpace(message))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return warningMessages.Count > 0 ? string.Join(" ", warningMessages) : null;
    }

    private sealed class SubmitNoteResponse
    {
        public bool Success { get; set; }
        public bool RequiresCoSign { get; set; }
        public string? Status { get; set; }
    }

    private sealed class SubmitNoteErrorResponse
    {
        public string? Error { get; set; }
        public List<RuleEvaluationResult>? ValidationFailures { get; set; }
    }

    private sealed class SubmitNoteRequest
    {
        public bool ConsentAccepted { get; set; }
        public bool IntentConfirmed { get; set; }
    }
}
