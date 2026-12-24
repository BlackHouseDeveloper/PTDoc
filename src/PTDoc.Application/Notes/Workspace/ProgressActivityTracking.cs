using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PTDoc.Core.Models;

namespace PTDoc.Application.Notes.Workspace;

public sealed record ProgressActivityReference(string Id, BodyPart BodyPart, string Description,
    string Category, string SourceVersion, Guid? SourceNoteId = null, Guid? SourceIntakeId = null, string? WordingVersion = null);

public sealed class ProgressActivityTrackingV1
{
    public int Version { get; set; } = 1;
    public List<ProgressActivityReference> Baseline { get; set; } = [];
    public HashSet<string> ImprovedIds { get; set; } = new(StringComparer.Ordinal);
    public HashSet<string> SameIds { get; set; } = new(StringComparer.Ordinal);
    public HashSet<string> WorseIds { get; set; } = new(StringComparer.Ordinal);
    public List<ProgressActivityReference> NewlyDifficult { get; set; } = [];
}

public sealed class ProgressIntakeConflictException : InvalidOperationException
{
    public ProgressIntakeConflictException()
        : base("The submitted activity history differs from this Progress note. Reload the latest draft and review the recorded activities before copying. No answers were replaced.") { }
}

public static class ProgressActivityTracking
{
    public static ProgressActivityTrackingV1 Clone(ProgressActivityTrackingV1 value) =>
        JsonSerializer.Deserialize<ProgressActivityTrackingV1>(JsonSerializer.Serialize(value))!;

    public static IReadOnlyList<ProgressActivityReference> CatalogOptions(BodyRegionCatalog catalog)
    {
        var version = catalog.FunctionalLimitations.Provenance?.Version ?? "workspace-catalog";
        return catalog.FunctionalLimitationCategories.SelectMany(c => c.Items.Select(item =>
            new ProgressActivityReference(Key(catalog.BodyPart, c.Name, item), catalog.BodyPart, item, c.Name, version)))
            .DistinctBy(a => a.Id).ToArray();
    }

    public static ProgressActivityReference RecordedActivity(BodyPart region, string description, string category,
        Guid? sourceNoteId = null, Guid? sourceIntakeId = null, string? wordingVersion = null) => new("recorded-" + Key(region, category, description),
            region, description, category, "recorded-limitation", sourceNoteId, sourceIntakeId, wordingVersion);

    private static string Key(BodyPart region, string category, string text) => "activity-v1-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{region}\n{category.Trim()}\n{text.Trim()}"))).ToLowerInvariant();

    public static ProgressActivityTrackingV1 BaselineFrom(NoteWorkspaceV2Payload source, Guid? sourceNoteId) =>
        BuildBaseline(source, sourceNoteId, currentVisit: false);

    public static ProgressActivityTrackingV1 ForCurrentVisit(NoteWorkspaceV2Payload source, Guid noteId) =>
        BuildBaseline(source, noteId, currentVisit: true);

    private static ProgressActivityTrackingV1 BuildBaseline(NoteWorkspaceV2Payload source, Guid? sourceNoteId, bool currentVisit)
    {
        var history = source.ProgressQuestionnaire?.Activities;
        // A draft can contain both carried-forward entries and this visit's additions.
        // Filter by origin before deduplication so a current entry cannot hide prior history.
        var additions = (history?.NewlyDifficult ?? []).Where(a => !currentVisit || a.SourceNoteId != sourceNoteId);
        var baseline = (history?.Baseline ?? []).Concat(additions).ToList();
        baseline.AddRange((source.Subjective?.FunctionalLimitations ?? []).Where(f => !string.IsNullOrWhiteSpace(f.Description))
            .Select(f => RecordedActivity(f.BodyPart, f.Description, f.Category, sourceNoteId, source.SeedContext?.SourceIntakeId, f.WordingVersion)));
        return new() { Baseline = baseline.DistinctBy(a => a.Id).ToList() };
    }

    public static ProgressActivityTrackingV1 MergeReviewed(NoteWorkspaceV2Payload destination, Guid noteId,
        WorkspaceProgressNoteQuestionnaireV2 reviewed, Guid? reviewedIntakeId = null)
    {
        var saved = RecordedHistory(destination.ProgressQuestionnaire?.Activities);
        if (Validate(reviewed).Count != 0 ||
            Validate(new() { Activities = saved, PercentImproved = destination.ProgressQuestionnaire?.PercentImproved }).Count != 0)
            throw new ProgressIntakeConflictException();

        var merged = saved ?? ForCurrentVisit(destination, noteId);
        if (reviewed.Activities is not { } incoming) return merged;

        // Older forms included this visit's new entries. Accept their presence in
        // the snapshot, but only the current issuance rules authorize ratings.
        var recorded = BaselineFrom(destination, noteId).Baseline;
        if (merged.Baseline.Any(a => !incoming.Baseline.Contains(a)))
            throw new ProgressIntakeConflictException();

        var rated = incoming.ImprovedIds.Concat(incoming.SameIds).Concat(incoming.WorseIds).ToHashSet();
        var repeatCopy = reviewedIntakeId.HasValue &&
            destination.SeedContext is { Kind: WorkspaceSeedKind.IntakePrefill, FromLockedSubmittedIntake: true } seed &&
            seed.SourceIntakeId == reviewedIntakeId;
        foreach (var activity in incoming.Baseline)
        {
            if (recorded.Contains(activity)) continue;
            // Copying changes the note's seed ID. Unrated functional limitations are
            // regenerated from that seed, while the locked intake keeps the original ID.
            if (!repeatCopy || rated.Contains(activity.Id) || activity.SourceNoteId != noteId ||
                activity.SourceVersion != "recorded-limitation" ||
                !recorded.Contains(activity with { SourceIntakeId = reviewedIntakeId }))
                throw new ProgressIntakeConflictException();
        }

        // Only move a prior entry when it receives a rating. Unanswered history
        // keeps its original location and this visit's selections stay separate.
        foreach (var activity in ForCurrentVisit(destination, noteId).Baseline)
        {
            if (rated.Contains(activity.Id) && !merged.Baseline.Contains(activity))
                merged.Baseline.Add(activity);
        }
        merged.NewlyDifficult.RemoveAll(a => a.SourceNoteId != noteId && rated.Contains(a.Id));
        foreach (var id in rated)
        {
            if (!merged.Baseline.Any(a => a.Id == id)) throw new ProgressIntakeConflictException();
            merged.ImprovedIds.Remove(id);
            merged.SameIds.Remove(id);
            merged.WorseIds.Remove(id);
        }
        merged.ImprovedIds.UnionWith(incoming.ImprovedIds);
        merged.SameIds.UnionWith(incoming.SameIds);
        merged.WorseIds.UnionWith(incoming.WorseIds);
        merged.NewlyDifficult = merged.NewlyDifficult.Concat(incoming.NewlyDifficult)
            .DistinctBy(a => a.Id).ToList();
        return merged;
    }

    public static IReadOnlyList<string> Validate(WorkspaceProgressNoteQuestionnaireV2 questionnaire)
    {
        var errors = new List<string>();
        if (questionnaire.PercentImproved is < 0 or > 100) errors.Add("Percent improved must be between 0 and 100.");
        var a = questionnaire.Activities;
        if (a is null) return errors;
        if (a.Version != 1) errors.Add("This progress activity version requires a compatible client.");
        if (a.Baseline is null || a.NewlyDifficult is null || a.ImprovedIds is null || a.SameIds is null || a.WorseIds is null)
        { errors.Add("Progress activity data is incomplete."); return errors; }
        if (a.Baseline.Concat(a.NewlyDifficult).Any(r => r is null || string.IsNullOrWhiteSpace(r.Id) || string.IsNullOrWhiteSpace(r.Description)))
        { errors.Add("Progress activities require stable identities and descriptions."); return errors; }
        var ids = a.Baseline.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Count != a.Baseline.Count || a.NewlyDifficult.Select(r => r.Id).Distinct().Count() != a.NewlyDifficult.Count)
            errors.Add("Progress activity identities must be unique.");
        if (a.ImprovedIds.Concat(a.SameIds).Concat(a.WorseIds).Any(id => !ids.Contains(id)))
            errors.Add("Choose change states from the recorded activity baseline.");
        if (a.ImprovedIds.Overlaps(a.SameIds) || a.ImprovedIds.Overlaps(a.WorseIds) || a.SameIds.Overlaps(a.WorseIds))
            errors.Add("An activity may have only one change state per progress visit.");
        return errors;
    }

    // Issuance uses the persisted type, even when an older payload omits noteType.
    // Only that same Progress note can authorize additions to its baseline.
    public static void ValidateNoteWrite(ClinicalNote? note, string? incoming) =>
        ValidateJsonWrite(note?.ContentJson, incoming, note?.NoteType == NoteType.ProgressNote ? note.Id : null);

    public static void ValidateJsonWrite(string? previous, string? incoming) =>
        ValidateJsonWrite(previous, incoming, null);

    private static void ValidateJsonWrite(string? previous, string? incoming, Guid? noteId)
    {
        var before = Read(previous); var after = Read(incoming);
        if (before is not null) before.Activities = RecordedHistory(before.Activities);
        if (before is not null && Validate(before).Count > 0)
            throw new InvalidOperationException("Reload this progress note with a compatible client before changing unsupported or incomplete history.");
        if (after is not null && Validate(after) is { Count: > 0 } errors)
            throw new InvalidOperationException(string.Join(" ", errors));
        if (before?.PercentImproved is not null && after?.PercentImproved is null)
            throw new InvalidOperationException("Reload this progress note with a compatible client before saving its percentage history.");
        if (before?.Activities is not null && after?.Activities is null)
            throw new InvalidOperationException("Reload this progress note with a compatible client before saving its activity history.");
        if (before?.Activities is { } old && after?.Activities is { } updated
            && (old.Baseline.Count != updated.Baseline?.Count || old.Baseline.Any(a => !updated.Baseline!.Contains(a))))
        {
            // Only a persisted note can authorize a larger baseline. Never derive it
            // from client-supplied limitations, source IDs or change-state answers.
            if (noteId.HasValue && updated.Baseline!.Count > old.Baseline.Count && old.Baseline.All(updated.Baseline.Contains))
            {
                try
                {
                    var source = JsonSerializer.Deserialize<NoteWorkspaceV2Payload>(previous!, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    if (source is not null &&
                        updated.Baseline.All(ForCurrentVisit(source, noteId.Value).Baseline.Contains))
                        return;
                }
                catch (JsonException)
                {
                    throw new InvalidOperationException("Reload a compatible progress note before adding activity ratings.");
                }
            }
            throw new InvalidOperationException("Recorded progress activity history cannot be replaced. Reload the saved baseline.");
        }
    }

    // Only collapse exact duplicates. Preserve null lists and conflicting
    // versions of an ID so validation rejects incomplete or ambiguous history.
    private static ProgressActivityTrackingV1? RecordedHistory(ProgressActivityTrackingV1? value)
    {
        if (value is null) return null;
        var copy = Clone(value);
        if (copy.Baseline is not null) copy.Baseline = copy.Baseline.Distinct().ToList();
        if (copy.NewlyDifficult is not null) copy.NewlyDifficult = copy.NewlyDifficult.Distinct().ToList();
        return copy;
    }

    private static WorkspaceProgressNoteQuestionnaireV2? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var p in document.RootElement.EnumerateObject())
                if (p.Name.Equals("progressQuestionnaire", StringComparison.OrdinalIgnoreCase))
                {
                    try { return p.Value.Deserialize<WorkspaceProgressNoteQuestionnaireV2>(new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
                    catch (JsonException) { throw new InvalidOperationException("Progress questionnaire content is invalid."); }
                }
        }
        catch (JsonException) { }
        return null;
    }
}
