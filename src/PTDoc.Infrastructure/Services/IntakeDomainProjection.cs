using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PTDoc.Application.Services;
using PTDoc.Application.Intake;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Data;

namespace PTDoc.Infrastructure.Services;

/// <summary>Dual-writes submitted intake care-team and payer data into normalized aggregates.</summary>
public static class IntakeDomainProjection
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };
    private static readonly string[] PrimaryCoverageFields = ["payerType", "adjusterName", "adjusterPhone", "adjusterEmail",
        "adjusterFax", "totalVisitLimit", "visitLimitType", "yearType", "effectiveStartDate", "effectiveEndDate",
        "deductibleAmount", "deductibleMet", "outOfPocketMaximum", "outOfPocketMet", "copayAmount", "coinsurancePercent"];
    private static readonly string[] AuthorizationFields = ["authorizationNumber", "authorizationType", "authorizationStatus",
        "dateAuthorizationReceived", "authorizationStartDate", "authorizationEndDate", "numberOfVisitsOrUnitsAuthorized",
        "visitsUsed", "visitLimitPeriod", "reAuthorizationDueDate", "visitAlertThreshold", "authorizationNotes", "notesComments"];
    private static readonly HashSet<string> PayerTextFields = new(
    [
        .. PrimaryCoverageFields, .. AuthorizationFields,
        "insuranceCompanyName", "memberIdPolicyNumber", "memberOrPolicyNumber", "groupNumber", "secondaryInsuranceCompanyName",
        "secondaryMemberIdPolicyNumber", "secondaryMemberOrPolicyNumber", "secondaryGroupNumber", "providerType", "insurancePriority",
        "visitsRemaining", "dateOfFirstVisitUnderAuthorization", "caseManagerAdjusterContactInfo", "primaryCareProviderName",
        "referringPhysicianName", "physicianNpiNumber", "authorizationRequired", "primaryDoctorName", "primaryDoctorPhone",
        "referringDoctorName", "referringDoctorPhone", "referringDoctorNpi"
    ], StringComparer.OrdinalIgnoreCase);
    private static readonly string[] HistoryValueFields = ["recordType", "referenceNumber", "status", "startDate", "endDate", "visitsOrUnitsAuthorized", "notes"];

    public const string StalePolicySourceMessage = "Saved insurance has changed since this intake was prefilled. Review the current policies before submitting.";

    public static Task<bool> HasCurrentPolicySourcesAsync(ApplicationDbContext db, Guid patientId, Guid? clinicId, string? responseJson, CancellationToken ct)
    {
        IntakeResponseDraft draft;
        try { draft = JsonSerializer.Deserialize<IntakeResponseDraft>(responseJson ?? "{}", JsonOptions) ?? new(); }
        catch (JsonException) { return Task.FromResult(false); }
        return HasCurrentPolicySourcesAsync(db, patientId, clinicId, draft, ct);
    }

    public static async Task<bool> HasCurrentPolicySourcesAsync(ApplicationDbContext db, Guid patientId, Guid? clinicId, IntakeResponseDraft draft, CancellationToken ct)
    {
        var profile = await IntakeProfilePrefillReader.ReadAsync(db, patientId, clinicId, ct);
        if (profile is null) return false;

        static bool IsCurrent(Guid? acceptedId, DateTime? acceptedVersion, string? acceptedLegacy,
            Guid? currentId, DateTime? currentVersion, string? currentLegacy, bool ambiguous)
            => !ambiguous && acceptedId == currentId && (acceptedId.HasValue
                ? acceptedVersion.HasValue && acceptedVersion == currentVersion
                : string.Equals(acceptedLegacy, currentLegacy, StringComparison.Ordinal));

        return (draft.OmitPrimaryPolicy || IsCurrent(draft.PrefilledPrimaryPolicyId, draft.PrefilledPrimaryPolicyModifiedUtc,
                draft.PrefilledPrimaryLegacyPayerFingerprint, profile.PrimaryPolicyId, profile.PrimaryPolicyModifiedUtc,
                profile.PrimaryLegacyPayerFingerprint, profile.PrimaryPolicyAmbiguous))
            && (draft.OmitSecondaryPolicy || IsCurrent(draft.PrefilledSecondaryPolicyId, draft.PrefilledSecondaryPolicyModifiedUtc,
                draft.PrefilledSecondaryLegacyPayerFingerprint, profile.SecondaryPolicyId, profile.SecondaryPolicyModifiedUtc,
                profile.SecondaryLegacyPayerFingerprint, profile.SecondaryPolicyAmbiguous));
    }

    private static bool IsPolicyVersionCurrent(PatientInsurancePolicy policy, DateTime? sourceModifiedUtc)
        => sourceModifiedUtc.HasValue && policy.LastModifiedUtc == sourceModifiedUtc.Value;

    public static Task UpsertAsync(ApplicationDbContext db, Patient patient, string? responseJson, Guid userId, CancellationToken ct)
    {
        IntakeResponseDraft draft;
        try { draft = JsonSerializer.Deserialize<IntakeResponseDraft>(responseJson ?? "{}", JsonOptions) ?? new(); }
        catch (JsonException) { return Task.CompletedTask; }
        return UpsertAsync(db, patient, draft, userId, ct);
    }

    public static async Task UpsertPatientRecordAsync(ApplicationDbContext db, Patient patient, string? payerInfoJson, string? referringProviderName, string? referringProviderNpi, Guid userId, CancellationToken ct, string? previousPayerInfoJson = null, bool refreshLegacyPayerType = false)
    {
        using var before = ReadPreviousPayerObject(previousPayerInfoJson ?? "{}");
        using var after = JsonDocument.Parse(payerInfoJson ?? "{}");
        if (after.RootElement.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Payer details must be a JSON object.");

        var submitted = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in after.RootElement.EnumerateObject())
        {
            if (property.Name.Equals("authorizationReferralHistory", StringComparison.OrdinalIgnoreCase))
            {
                if (property.Value.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null)
                    && (!TryGetHistory(before.RootElement, out var saved) || saved.GetRawText() != property.Value.GetRawText()))
                    throw new ArgumentException("Supply authorization history as a list of entries.");
                continue;
            }
            if (property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null)
                submitted[property.Name] = Trim(property.Value.GetString());
            else if (PayerTextFields.Contains(property.Name)
                && !before.RootElement.EnumerateObject().Any(old => old.Name.Equals(property.Name, StringComparison.OrdinalIgnoreCase)
                    && old.Value.GetRawText() == property.Value.GetRawText()))
                throw new ArgumentException($"Supply {property.Name} as text or null.");
        }
        var fields = submitted.Where(pair => pair.Value != GetJson(before.RootElement, pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

        // The form can emit both names even when only one existed in the saved JSON.
        void ResolveAlias(string name, string alias, bool isPayerType = false, bool useEditedSpelling = false)
        {
            var nameChanged = fields.Remove(name, out var nameValue);
            var aliasChanged = fields.Remove(alias, out var aliasValue);
            if (!submitted.TryGetValue(name, out var current) && !submitted.ContainsKey(alias)) return;
            current ??= submitted.GetValueOrDefault(alias);
            var previous = GetJson(before.RootElement, name) ?? GetJson(before.RootElement, alias);
            if (useEditedSpelling)
            {
                if (nameChanged && nameValue != previous) current = nameValue;
                else if (aliasChanged && aliasValue != previous) current = aliasValue;
                else
                {
                    submitted[name] = current;
                    return;
                }
            }
            if (isPayerType)
            {
                current = IntakeProfilePrefill.NormalizeProviderType(current) ?? current;
                previous = IntakeProfilePrefill.NormalizeProviderType(previous) ?? previous;
            }
            // Unversioned chart clients may also resubmit an existing type to repair prefill.
            if (current != previous || (isPayerType && refreshLegacyPayerType && current is not null))
                fields[name] = current;
            submitted[name] = current;
        }
        ResolveAlias("memberIdPolicyNumber", "memberOrPolicyNumber", useEditedSpelling: true);
        ResolveAlias("secondaryMemberIdPolicyNumber", "secondaryMemberOrPolicyNumber");
        ResolveAlias("payerType", "providerType", isPayerType: true);
        if (previousPayerInfoJson is null && !fields.ContainsKey("authorizationNumber") && Trim(patient.AuthorizationNumber) is { } reference)
            fields["authorizationNumber"] = reference;

        await UpsertProviderAsync(db, patient, fields.GetValueOrDefault("primaryDoctorName"), fields.GetValueOrDefault("primaryDoctorPhone"), null, PatientProviderRole.PrimaryCare, userId, ct);
        await UpsertProviderAsync(db, patient, referringProviderName ?? fields.GetValueOrDefault("referringDoctorName"),
            fields.GetValueOrDefault("referringDoctorPhone"), referringProviderNpi ?? fields.GetValueOrDefault("referringDoctorNpi"), PatientProviderRole.Referring, userId, ct);

        var policies = await db.PatientInsurancePolicies.Where(p => p.PatientId == patient.Id && p.ClinicId == patient.ClinicId).ToListAsync(ct);
        var primaryTarget = FindLegacyPolicy(policies, before.RootElement, InsuranceCoveragePriority.Primary);
        var secondaryTarget = FindLegacyPolicy(policies, before.RootElement, InsuranceCoveragePriority.Secondary);
        var historyEdits = MatchHistoryEntries(before.RootElement, after.RootElement);
        var snapshot = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in before.RootElement.EnumerateObject())
        {
            if (field.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null)
                snapshot[field.Name] = Trim(field.Value.GetString());
        }
        foreach (var field in submitted) snapshot[field.Key] = field.Value;
        if (!snapshot.ContainsKey("payerType") && snapshot.TryGetValue("providerType", out var providerType)) snapshot["payerType"] = providerType;

        var primary = PatchLegacyPolicy(db, patient, fields, snapshot, primaryTarget, userId, historyEdits.Count > 0);
        PatchLegacyPolicy(db, patient, fields, snapshot, secondaryTarget, userId);
        if (primary is not null && primaryTarget.Policy is null)
        {
            // Seed the first normalized policy from the whole chart, including previously saved children.
            var flat = snapshot.Where(pair => pair.Value is not null)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            if (fields.TryGetValue("authorizationNumber", out var number)) flat["authorizationNumber"] = number;
            await PatchLegacyAuthorizationAsync(db, patient, primary, primaryTarget, flat, null, userId, ct);
            var history = TryGetHistory(after.RootElement, out _) ? after.RootElement : before.RootElement;
            await UpsertAuthorizationHistoryAsync(db, patient, primary, history, userId, ct);
        }
        else
        {
            var added = await PatchLegacyAuthorizationAsync(db, patient, primary, primaryTarget, fields, before.RootElement, userId, ct);
            await UpdateAuthorizationHistoryAsync(db, patient, primary, primaryTarget, historyEdits, added, userId, ct);
        }
    }

    private readonly record struct LegacyPolicyTarget(InsuranceCoveragePriority Priority, PatientInsurancePolicy? Policy, bool Ambiguous)
    {
        public void EnsureEditable()
        {
            if (Ambiguous)
                throw new InvalidOperationException("The saved coverage cannot be matched to the current policy at this priority. Select the intended policy in the policy editor.");
        }
    }

    private static LegacyPolicyTarget FindLegacyPolicy(List<PatientInsurancePolicy> policies, JsonElement previous, InsuranceCoveragePriority priority)
    {
        var active = policies.SingleOrDefault(p => p.CoveragePriority == priority && !p.IsArchived && p.Status == InsurancePolicyStatus.Active);
        if (policies.Count == 0) return new(priority, active, false);

        // Older chart records have no policy ID. Compare the saved (pre-edit) identity across
        // all priorities, including historical policies that may have been replaced.
        var primary = priority == InsuranceCoveragePriority.Primary;
        var prefix = primary ? "" : "secondary";
        var previousSelfPay = ParsePayerType(GetJson(previous, "payerType") ?? GetJson(previous, "providerType") ?? "") == InsurancePayerType.SelfPay;
        if (policies.Count == 1 && active is not null)
        {
            var otherPrefix = primary ? "secondary" : "";
            string[] identityFields = ["insuranceCompanyName", "memberIdPolicyNumber", "memberOrPolicyNumber", "groupNumber"];
            var otherCoverage = (!primary && previousSelfPay) || identityFields.Any(field => GetJson(previous, otherPrefix + field) is not null);
            if (!otherCoverage) return new(priority, active, false);
        }
        var carrier = GetJson(previous, prefix + "insuranceCompanyName");
        var member = GetJson(previous, prefix + "memberIdPolicyNumber") ?? GetJson(previous, prefix + "memberOrPolicyNumber");
        var group = GetJson(previous, prefix + "groupNumber");
        bool Matches(string? saved, string? value) => saved is null || string.Equals(saved, value?.Trim(), StringComparison.OrdinalIgnoreCase);
        var hasIdentity = carrier is not null || member is not null || group is not null;
        var matches = policies.Where(p => hasIdentity
            ? Matches(carrier, p.CarrierDisplayName) && Matches(member, p.MemberOrPolicyNumber) && Matches(group, p.GroupNumber)
            : primary && previousSelfPay && p.PayerType == InsurancePayerType.SelfPay).ToList();
        var ambiguous = active is null ? matches.Count != 0 : matches.Count != 1 || matches[0].Id != active.Id;
        return new(priority, active, ambiguous);
    }

    private static PatientInsurancePolicy? PatchLegacyPolicy(ApplicationDbContext db, Patient patient,
        IReadOnlyDictionary<string, string?> changes, IReadOnlyDictionary<string, string?> submitted,
        LegacyPolicyTarget target, Guid userId, bool historyChanged = false)
    {
        var policy = target.Policy;
        var primary = target.Priority == InsuranceCoveragePriority.Primary;
        var prefix = primary ? "" : "secondary";
        var memberKey = prefix + "memberIdPolicyNumber";
        var memberAlias = prefix + "memberOrPolicyNumber";
        string[] identityKeys = [prefix + "insuranceCompanyName", memberKey, memberAlias, prefix + "groupNumber"];
        var identified = identityKeys.Any(key => submitted.GetValueOrDefault(key) is not null)
            || (primary && ParsePayerType(submitted.GetValueOrDefault("payerType") ?? "") == InsurancePayerType.SelfPay);
        var coverageEdited = identityKeys.Any(changes.ContainsKey) || (primary &&
            (historyChanged || PrimaryCoverageFields.Any(changes.ContainsKey) || AuthorizationFields.Any(changes.ContainsKey)));
        var createPolicy = policy is null && identified && coverageEdited;
        // A new row needs the full coverage snapshot. An existing row may have newer corrections.
        var fields = createPolicy ? submitted : changes;
        var visitLimit = primary ? LegacyAmount(fields.GetValueOrDefault("totalVisitLimit")) : null;
        if (primary)
        {
            if (fields.TryGetValue("visitLimitType", out var limitType) && !InsurancePolicyService.IsSupportedVisitLimitType(limitType))
                throw new ArgumentException("Choose a supported visit limit type.");
            if (fields.TryGetValue("coinsurancePercent", out var coinsurance) && LegacyAmount(coinsurance) > 100)
                throw new ArgumentException("Coinsurance percent must be between 0 and 100.");
            if (fields.ContainsKey("effectiveStartDate") || fields.ContainsKey("effectiveEndDate"))
            {
                var start = policy is null || fields.ContainsKey("effectiveStartDate")
                    ? LegacyDate(submitted.GetValueOrDefault("effectiveStartDate")) : policy.EffectiveStartDate;
                var end = policy is null || fields.ContainsKey("effectiveEndDate")
                    ? LegacyDate(submitted.GetValueOrDefault("effectiveEndDate")) : policy.EffectiveEndDate;
                if (start > end) throw new ArgumentException("Policy effective start date must not be after the end date.");
            }
        }
        if (policy is null && !createPolicy && !target.Ambiguous) return null;
        policy ??= new() { PatientId = patient.Id, ClinicId = patient.ClinicId, CoveragePriority = target.Priority, Status = InsurancePolicyStatus.Active };
        var carrierKey = prefix + "insuranceCompanyName";
        if (createPolicy || fields.ContainsKey(carrierKey) || (primary && fields.ContainsKey("payerType")))
        {
            target.EnsureEditable();
            var updatedType = primary && fields.TryGetValue("payerType", out var payerType) ? ParsePayerType(payerType ?? "") : policy.PayerType;
            var updatedCarrier = fields.TryGetValue(carrierKey, out var carrier) ? carrier : policy.CarrierDisplayName;
            InsurancePolicyService.ValidateCarrier(updatedType, updatedCarrier);
        }
        bool touched = false;
        void Apply(string key, Action<string?> set)
        {
            if (!fields.TryGetValue(key, out var value)) return;
            target.EnsureEditable();
            set(value);
            touched = true;
        }
        Apply(prefix + "insuranceCompanyName", v =>
        {
            policy.CarrierDisplayName = v;
            policy.CarrierKey = v is null ? null : string.Join('-', v.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        });
        if (changes.TryGetValue(memberKey, out var member) || changes.TryGetValue(memberAlias, out member))
        {
            target.EnsureEditable();
            policy.MemberOrPolicyNumber = member;
            touched = true;
        }
        else if (createPolicy)
            policy.MemberOrPolicyNumber = submitted.GetValueOrDefault(memberKey) ?? submitted.GetValueOrDefault(memberAlias);
        Apply(prefix + "groupNumber", v => policy.GroupNumber = v);
        if (primary)
        {
            Apply("payerType", v => policy.PayerType = ParsePayerType(v ?? ""));
            Apply("adjusterName", v => policy.AdjusterName = v);
            Apply("adjusterPhone", v => policy.AdjusterPhone = v);
            Apply("adjusterEmail", v => policy.AdjusterEmail = v);
            Apply("adjusterFax", v => policy.AdjusterFax = v);
            Apply("totalVisitLimit", _ => policy.TotalVisitLimit = visitLimit);
            Apply("visitLimitType", v => policy.VisitLimitType = v);
            Apply("yearType", v => policy.PlanYearType = ParseLegacyEnum<InsurancePlanYearType>(v));
            Apply("effectiveStartDate", v => policy.EffectiveStartDate = LegacyDate(v));
            Apply("effectiveEndDate", v => policy.EffectiveEndDate = LegacyDate(v));
            Apply("deductibleAmount", v => policy.DeductibleAmount = LegacyAmount(v));
            Apply("deductibleMet", v => policy.DeductibleMet = LegacyAmount(v));
            Apply("outOfPocketMaximum", v => policy.OutOfPocketMaximum = LegacyAmount(v));
            Apply("outOfPocketMet", v => policy.OutOfPocketMet = LegacyAmount(v));
            Apply("copayAmount", v => policy.CopayAmount = LegacyAmount(v));
            Apply("coinsurancePercent", v => policy.CoinsurancePercent = LegacyAmount(v));
        }
        if (target.Policy is null && !createPolicy) return null;
        if (createPolicy) db.PatientInsurancePolicies.Add(policy);
        if (touched)
        {
            policy.LastModifiedUtc = DateTime.UtcNow;
            policy.ModifiedByUserId = userId;
            policy.SyncState = SyncState.Pending;
        }
        return policy;
    }

    private static async Task<PatientInsuranceAuthorization?> PatchLegacyAuthorizationAsync(ApplicationDbContext db, Patient patient, PatientInsurancePolicy? policy, LegacyPolicyTarget target,
        Dictionary<string, string?> fields, JsonElement? previous, Guid userId, CancellationToken ct)
    {
        // The legacy form also stores "active" and "lifetime", which have no
        // equivalent in the normalized enums. Keep these in the patient JSON.
        if (fields.TryGetValue("authorizationStatus", out var status) && string.Equals(status, "active", StringComparison.OrdinalIgnoreCase))
            fields.Remove("authorizationStatus");
        if (fields.TryGetValue("visitLimitPeriod", out var period) && string.Equals(period, "lifetime", StringComparison.OrdinalIgnoreCase))
            fields.Remove("visitLimitPeriod");
        if (!AuthorizationFields.Any(fields.ContainsKey)) return null;
        target.EnsureEditable();
        if (policy is null) return null;
        var reference = previous.HasValue ? GetJson(previous.Value, "authorizationNumber") : null;
        var rows = await db.PatientInsuranceAuthorizations.Where(a => a.PatientInsurancePolicyId == policy.Id && a.PatientId == patient.Id
            && a.ClinicId == patient.ClinicId && !a.IsArchived && (reference == null || a.ReferenceNumber == reference)).ToListAsync(ct);
        // Without a previous reference, even a sole child might belong to a different referral.
        if (rows.Count != (reference is null ? 0 : 1))
            throw new InvalidOperationException("Select the specific authorization or referral in the policy editor to correct this entry.");
        var row = rows.SingleOrDefault();
        var startChanged = fields.TryGetValue("authorizationStartDate", out var startValue);
        var endChanged = fields.TryGetValue("authorizationEndDate", out var endValue);
        var start = startChanged ? LegacyDate(startValue) : row?.StartDate;
        var end = endChanged ? LegacyDate(endValue) : row?.EndDate;
        if ((startChanged || endChanged) && start > end)
            throw new ArgumentException("Authorization start date must not be after the end date.");

        if (row is null)
        {
            row = new() { PatientId = patient.Id, ClinicId = patient.ClinicId, PatientInsurancePolicyId = policy.Id };
            db.PatientInsuranceAuthorizations.Add(row);
        }
        void Apply(string key, Action<string?> set)
        {
            if (fields.TryGetValue(key, out var value)) set(value);
        }
        Apply("authorizationNumber", v => row.ReferenceNumber = v);
        Apply("authorizationType", v => row.AuthorizationType = v?.Contains("referral", StringComparison.OrdinalIgnoreCase) == true ? InsuranceAuthorizationType.Referral : InsuranceAuthorizationType.Authorization);
        Apply("authorizationStatus", v => row.Status = ParseLegacyEnum<InsuranceAuthorizationStatus>(v));
        Apply("dateAuthorizationReceived", v => row.ReceivedDate = LegacyDate(v));
        row.StartDate = start;
        row.EndDate = end;
        Apply("numberOfVisitsOrUnitsAuthorized", v => row.AuthorizedUnits = LegacyAmount(v));
        Apply("visitsUsed", v => row.UsedUnits = LegacyAmount(v));
        Apply("visitLimitPeriod", v => row.VisitLimitPeriod = ParseLegacyEnum<InsuranceVisitLimitPeriod>(v));
        Apply("reAuthorizationDueDate", v => row.ReauthorizationDueDate = LegacyDate(v));
        Apply("visitAlertThreshold", v => row.VisitAlertThreshold = v is null ? null : int.TryParse(v, out var n) && n >= 0 ? n : throw new ArgumentException("Enter a non-negative visit alert threshold."));
        Apply("authorizationNotes", v => row.Notes = v);
        Apply("notesComments", v => row.Notes = v);
        row.LastModifiedUtc = DateTime.UtcNow;
        row.ModifiedByUserId = userId;
        row.SyncState = SyncState.Pending;
        return rows.Count == 0 ? row : null;
    }

    private static T ParseLegacyEnum<T>(string? value) where T : struct, Enum =>
        value is null ? default : Enum.TryParse<T>(value.Replace("_", ""), true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed : throw new ArgumentException("Choose a supported value in the policy editor.");

    private static decimal? LegacyAmount(string? value) => value is null ? null :
        ParseDecimal(value) is { } amount && amount >= 0 ? amount : throw new ArgumentException("Enter a non-negative insurance amount.");

    private static DateTime? LegacyDate(string? value) => value is null ? null :
        ParseDate(value)?.ToUniversalTime() ?? throw new ArgumentException("Enter a valid insurance date.");

    public static async Task UpsertAsync(ApplicationDbContext db, Patient patient, IntakeResponseDraft draft, Guid userId, CancellationToken ct)
    {
        if (!await HasCurrentPolicySourcesAsync(db, patient.Id, patient.ClinicId, draft, ct))
            throw new InvalidOperationException(StalePolicySourceMessage);

        await UpsertCoreAsync(db, patient, draft, userId, ct, requireAcceptedSource: true);
    }

    internal static string? ValidateVisitLimit(IntakeResponseDraft draft, out decimal? limit)
    {
        var value = draft.OmitPrimaryPolicy ? null : Trim(draft.TotalVisitLimit);
        limit = ParseDecimal(value);
        if (!draft.OmitPrimaryPolicy && !InsurancePolicyService.IsSupportedVisitLimitType(draft.PrefilledPrimaryVisitLimitType))
            return "Choose a supported visit limit type in the policy editor.";
        if (value is not null && limit is null) return "Enter a valid number for the policy visit limit.";
        return limit < 0 ? "The policy visit limit must be zero or greater." : null;
    }

    private static async Task UpsertCoreAsync(ApplicationDbContext db, Patient patient, IntakeResponseDraft draft, Guid userId, CancellationToken ct, bool requireAcceptedSource)
    {
        if (ValidateVisitLimit(draft, out var limit) is { } error)
            throw new InvalidOperationException(error);

        await UpsertProviderAsync(db, patient, draft.PrimaryDoctorName, draft.PrimaryDoctorPhone, null, PatientProviderRole.PrimaryCare, userId, ct);
        await UpsertProviderAsync(db, patient, draft.ReferringDoctorName, draft.ReferringDoctorPhone, draft.ReferringDoctorNpi, PatientProviderRole.Referring, userId, ct);
        if (!draft.OmitPrimaryPolicy) await UpsertPolicyAsync(db, patient, InsuranceCoveragePriority.Primary, draft.InsuranceCompanyName, draft.MemberOrPolicyNumber, draft.GroupNumber, draft.PayerType, draft.AdjusterName, draft.AdjusterPhone, draft.AdjusterEmail, draft.AdjusterFax, userId, ct,
            draft.PrefilledPrimaryPolicyId, draft.PrefilledPrimaryPolicyModifiedUtc, requireAcceptedSource, limit, draft.PrimaryVisitLimitCleared, draft.PrefilledPrimaryVisitLimitType);
        if (!draft.OmitSecondaryPolicy) await UpsertPolicyAsync(db, patient, InsuranceCoveragePriority.Secondary, draft.SecondaryInsuranceCompanyName, draft.SecondaryMemberOrPolicyNumber, draft.SecondaryGroupNumber, null, null, null, null, null, userId, ct,
            draft.PrefilledSecondaryPolicyId, draft.PrefilledSecondaryPolicyModifiedUtc, requireAcceptedSource);
        if (!draft.OmitPrimaryPolicy) await UpsertAuthorizationAsync(db, patient, draft, userId, ct);
    }

    private static async Task UpsertProviderAsync(ApplicationDbContext db, Patient patient, string? displayName, string? phone, string? npi, PatientProviderRole role, Guid userId, CancellationToken ct)
    {
        displayName = Trim(displayName); phone = Trim(phone); npi = Trim(npi);
        if (displayName is null) return;
        var existingRelationship = db.PatientProviderRelationships.Local.FirstOrDefault(r => r.PatientId == patient.Id && r.Role == role && !r.IsArchived)
            ?? await db.PatientProviderRelationships.Include(r => r.Provider).FirstOrDefaultAsync(r => r.PatientId == patient.Id && r.Role == role && !r.IsArchived, ct);
        if (existingRelationship is not null) return;
        ProviderDirectoryEntry? provider = null;
        if (npi is not null) provider = await db.ProviderDirectoryEntries.FirstOrDefaultAsync(e => e.Npi == npi && !e.IsArchived && e.Status == ProviderDirectoryStatus.Active, ct);
        if (provider is null)
        {
            var parts = displayName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var last = parts[^1]; var first = parts.Length > 1 ? string.Join(' ', parts[..^1]) : string.Empty;
            provider = await db.ProviderDirectoryEntries.FirstOrDefaultAsync(e => e.FirstName == first && e.LastName == last && e.Phone == phone && !e.IsArchived && e.Status == ProviderDirectoryStatus.Active, ct);
            var localPatientProviderIds = db.PatientProviderRelationships.Local
                .Where(relationship => relationship.PatientId == patient.Id && !relationship.IsArchived)
                .Select(relationship => relationship.ProviderDirectoryEntryId)
                .ToHashSet();
            provider ??= db.ProviderDirectoryEntries.Local.FirstOrDefault(entry =>
                localPatientProviderIds.Contains(entry.Id) && MatchesProvider(entry, first, last, phone, npi));
            if (provider is null)
            {
                var patientProviders = await db.PatientProviderRelationships
                    .Where(relationship => relationship.PatientId == patient.Id && !relationship.IsArchived)
                    .Select(relationship => relationship.Provider!)
                    .Where(entry => !entry.IsArchived)
                    .ToListAsync(ct);
                provider = patientProviders.FirstOrDefault(entry => MatchesProvider(entry, first, last, phone, npi));
            }
            if (provider is null) { provider = new() { ClinicId = patient.ClinicId, FirstName = first, LastName = last, Npi = npi, Phone = phone, Status = ProviderDirectoryStatus.Pending, SubmissionSource = ProviderSubmissionSource.PatientIntake, SubmittedAtUtc = DateTime.UtcNow, LastModifiedUtc = DateTime.UtcNow, ModifiedByUserId = userId, SyncState = SyncState.Pending }; db.ProviderDirectoryEntries.Add(provider); }
            else if (provider.Status == ProviderDirectoryStatus.Pending && string.IsNullOrWhiteSpace(provider.Npi) && npi is not null) provider.Npi = npi;
        }
        db.PatientProviderRelationships.Add(new() { PatientId = patient.Id, ProviderDirectoryEntryId = provider.Id, ClinicId = patient.ClinicId, Role = role, IsPrimary = true, LastModifiedUtc = DateTime.UtcNow, ModifiedByUserId = userId, SyncState = SyncState.Pending });
    }

    private static bool MatchesProvider(ProviderDirectoryEntry entry, string first, string last, string? phone, string? npi)
        => npi is not null && !string.IsNullOrWhiteSpace(entry.Npi)
            ? string.Equals(Trim(entry.Npi), npi, StringComparison.OrdinalIgnoreCase)
            : string.Equals(Trim(entry.FirstName), first, StringComparison.OrdinalIgnoreCase)
              && string.Equals(Trim(entry.LastName), last, StringComparison.OrdinalIgnoreCase)
              && string.Equals(Trim(entry.Phone), phone, StringComparison.OrdinalIgnoreCase);

    private static async Task UpsertPolicyAsync(ApplicationDbContext db, Patient patient, InsuranceCoveragePriority priority, string? carrier, string? member, string? group, string? payerType, string? adjusterName, string? adjusterPhone, string? adjusterEmail, string? adjusterFax, Guid userId, CancellationToken ct,
        Guid? sourceId, DateTime? sourceModifiedUtc, bool requireAcceptedSource, decimal? totalVisitLimit = null, bool clearVisitLimit = false, string? visitLimitType = null)
    {
        carrier = Trim(carrier); member = Trim(member); group = Trim(group);
        var normalizedPayerType = string.IsNullOrWhiteSpace(payerType) ? InsurancePayerType.Other : ParsePayerType(payerType);
        if (carrier is null && member is null && group is null && normalizedPayerType != InsurancePayerType.SelfPay
            && !(sourceId.HasValue && (totalVisitLimit.HasValue || clearVisitLimit))) return;
        var policy = await db.PatientInsurancePolicies.FirstOrDefaultAsync(p => p.PatientId == patient.Id && p.ClinicId == patient.ClinicId
            && p.CoveragePriority == priority && !p.IsArchived && p.Status == InsurancePolicyStatus.Active
            && (!sourceId.HasValue || p.Id == sourceId.Value), ct);
        if ((requireAcceptedSource && !sourceId.HasValue && policy is not null)
            || (sourceId.HasValue && (policy is null || !IsPolicyVersionCurrent(policy, sourceModifiedUtc))))
            throw new InvalidOperationException(StalePolicySourceMessage);
        if (policy is null) { policy = new() { PatientId = patient.Id, ClinicId = patient.ClinicId, CoveragePriority = priority, Status = InsurancePolicyStatus.Active }; db.PatientInsurancePolicies.Add(policy); }
        if (carrier is not null) { policy.CarrierDisplayName = carrier; policy.CarrierKey = string.Join('-', carrier.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)); }
        if (member is not null) policy.MemberOrPolicyNumber = member; if (group is not null) policy.GroupNumber = group;
        if (!string.IsNullOrWhiteSpace(payerType)) policy.PayerType = normalizedPayerType;
        if (totalVisitLimit.HasValue || clearVisitLimit) policy.TotalVisitLimit = totalVisitLimit;
        if (visitLimitType is not null) policy.VisitLimitType = Trim(visitLimitType);
        if (Trim(adjusterName) is { } name) policy.AdjusterName = name; if (Trim(adjusterPhone) is { } phone) policy.AdjusterPhone = phone; if (Trim(adjusterEmail) is { } email) policy.AdjusterEmail = email; if (Trim(adjusterFax) is { } fax) policy.AdjusterFax = fax;
        policy.LastModifiedUtc = DateTime.UtcNow; policy.ModifiedByUserId = userId; policy.SyncState = SyncState.Pending;
    }

    private static async Task UpsertAuthorizationAsync(ApplicationDbContext db, Patient patient, IntakeResponseDraft draft, Guid userId, CancellationToken ct)
    {
        if (new[] { draft.AuthorizationNumber, draft.AuthorizationStatus, draft.DateAuthorizationReceived, draft.AuthorizationStartDate, draft.AuthorizationEndDate, draft.NumberOfVisitsOrUnitsAuthorized, draft.VisitsUsed, draft.ReAuthorizationDueDate, draft.VisitAlertThreshold, draft.AuthorizationNotes, draft.NotesComments }.All(string.IsNullOrWhiteSpace)) return;
        var policy = db.PatientInsurancePolicies.Local.FirstOrDefault(policy => policy.PatientId == patient.Id && policy.CoveragePriority == InsuranceCoveragePriority.Primary && !policy.IsArchived)
            ?? await db.PatientInsurancePolicies.FirstOrDefaultAsync(policy => policy.PatientId == patient.Id && policy.CoveragePriority == InsuranceCoveragePriority.Primary && !policy.IsArchived, ct);
        if (policy is null) return;
        var authorization = db.PatientInsuranceAuthorizations.Local.FirstOrDefault(value => value.PatientInsurancePolicyId == policy.Id && !value.IsArchived)
            ?? await db.PatientInsuranceAuthorizations.FirstOrDefaultAsync(value => value.PatientInsurancePolicyId == policy.Id && !value.IsArchived, ct);
        if (authorization is null) { authorization = new() { PatientInsurancePolicyId = policy.Id, PatientId = patient.Id, ClinicId = patient.ClinicId }; db.PatientInsuranceAuthorizations.Add(authorization); }
        if (!string.IsNullOrWhiteSpace(draft.AuthorizationType)) authorization.AuthorizationType = draft.AuthorizationType.Contains("referral", StringComparison.OrdinalIgnoreCase) ? InsuranceAuthorizationType.Referral : InsuranceAuthorizationType.Authorization;
        if (Trim(draft.AuthorizationNumber) is { } reference) authorization.ReferenceNumber = reference;
        if (Enum.TryParse<InsuranceAuthorizationStatus>(draft.AuthorizationStatus, true, out var status)) authorization.Status = status;
        if (ParseDate(draft.DateAuthorizationReceived) is { } received) authorization.ReceivedDate = received;
        if (ParseDate(draft.AuthorizationStartDate) is { } start) authorization.StartDate = start;
        if (ParseDate(draft.AuthorizationEndDate) is { } end) authorization.EndDate = end;
        if (ParseDecimal(draft.NumberOfVisitsOrUnitsAuthorized) is { } authorized) authorization.AuthorizedUnits = authorized;
        if (ParseDecimal(draft.VisitsUsed) is { } used) authorization.UsedUnits = used;
        if (Enum.TryParse<InsuranceVisitLimitPeriod>(draft.VisitLimitPeriod, true, out var period)) authorization.VisitLimitPeriod = period;
        if (ParseDate(draft.ReAuthorizationDueDate) is { } reauthorization) authorization.ReauthorizationDueDate = reauthorization;
        if (int.TryParse(draft.VisitAlertThreshold, NumberStyles.Integer, CultureInfo.InvariantCulture, out var threshold)) authorization.VisitAlertThreshold = threshold;
        if ((Trim(draft.AuthorizationNotes) ?? Trim(draft.NotesComments)) is { } notes) authorization.Notes = notes;
        authorization.LastModifiedUtc = DateTime.UtcNow; authorization.ModifiedByUserId = userId; authorization.SyncState = SyncState.Pending;
    }

    private static (DateTime? Start, DateTime? End, decimal? Units) ReadHistoryCoverage(JsonElement item,
        JsonElement previous = default, PatientInsuranceAuthorization? stored = null)
    {
        string? ReadText(string name)
        {
            var field = HistoryField(item, name);
            return field.IsText ? field.Value : throw new ArgumentException($"Enter a valid history value for {name}.");
        }
        bool Changed(string field) => stored is null || HistoryField(previous, field) != HistoryField(item, field);
        var start = Changed("startDate") ? LegacyDate(ReadText("startDate")) : stored!.StartDate;
        var end = Changed("endDate") ? LegacyDate(ReadText("endDate")) : stored!.EndDate;
        var units = Changed("visitsOrUnitsAuthorized") ? LegacyAmount(ReadText("visitsOrUnitsAuthorized")) : stored!.AuthorizedUnits;
        if (start > end) throw new ArgumentException("Authorization start date must not be after the end date.");
        if (units < 0) throw new ArgumentException("Enter a non-negative insurance amount.");
        return (start, end, units);
    }

    private static async Task UpsertAuthorizationHistoryAsync(ApplicationDbContext db, Patient patient, PatientInsurancePolicy? policy,
        JsonElement current, Guid userId, CancellationToken ct)
    {
        if (!TryGetHistory(current, out var history) || history.ValueKind != JsonValueKind.Array) return;
        foreach (var item in history.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.Object))
        {
            var (start, end, units) = ReadHistoryCoverage(item);
            if (policy is null) continue;
            var reference = GetJson(item, "referenceNumber");
            var type = GetJson(item, "recordType")?.Contains("referral", StringComparison.OrdinalIgnoreCase) == true ? InsuranceAuthorizationType.Referral : InsuranceAuthorizationType.Authorization;
            var existing = db.PatientInsuranceAuthorizations.Local.FirstOrDefault(value => value.PatientInsurancePolicyId == policy.Id && value.ClinicId == patient.ClinicId && !value.IsArchived && value.AuthorizationType == type && value.ReferenceNumber == reference && value.StartDate == start && value.EndDate == end)
                ?? await db.PatientInsuranceAuthorizations.FirstOrDefaultAsync(value => value.PatientInsurancePolicyId == policy.Id && value.ClinicId == patient.ClinicId && !value.IsArchived && value.AuthorizationType == type && value.ReferenceNumber == reference && value.StartDate == start && value.EndDate == end, ct);
            if (existing is null) { existing = new() { PatientInsurancePolicyId = policy.Id, PatientId = patient.Id, ClinicId = patient.ClinicId, AuthorizationType = type, ReferenceNumber = reference, StartDate = start, EndDate = end }; db.PatientInsuranceAuthorizations.Add(existing); }
            MergeNewHistoryDetails(existing, item, units);
            existing.LastModifiedUtc = DateTime.UtcNow; existing.ModifiedByUserId = userId; existing.SyncState = SyncState.Pending;
        }
    }

    private static void MergeNewHistoryDetails(PatientInsuranceAuthorization row, JsonElement item, decimal? units)
    {
        var status = ReadHistoryStatus(item);
        var notes = GetJson(item, "notes");
        if ((units.HasValue && row.AuthorizedUnits.HasValue && units != row.AuthorizedUnits)
            || (status.HasValue && row.Status != InsuranceAuthorizationStatus.Unknown && status != row.Status)
            || (notes is not null && row.Notes is not null && notes != row.Notes))
            throw new ArgumentException("Current and historical details for the same authorization or referral must agree.");
        row.AuthorizedUnits ??= units;
        if (status.HasValue) row.Status = status.Value;
        row.Notes ??= notes;
    }

    private static JsonDocument ReadPreviousPayerObject(string previous)
    {
        try
        {
            var document = JsonDocument.Parse(previous);
            if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
            document.Dispose();
        }
        catch (JsonException) { }
        return JsonDocument.Parse("{}");
    }

    private static List<(JsonElement Old, JsonElement Current)> MatchHistoryEntries(JsonElement previous, JsonElement current)
    {
        if (!TryGetHistory(current, out var history) || history.ValueKind != JsonValueKind.Array) return [];
        var hasOldHistory = TryGetHistory(previous, out var oldHistory) && oldHistory.ValueKind == JsonValueKind.Array;
        if (hasOldHistory && oldHistory.GetRawText() == history.GetRawText()) return [];
        var oldRows = hasOldHistory ? oldHistory.EnumerateArray().ToList() : [];
        var rows = history.EnumerateArray().ToArray();
        var previousRows = new JsonElement[rows.Length];
        // Match stable IDs first. Then consume each unchanged id-less row once, regardless of display order.
        for (var i = 0; i < rows.Length; i++)
        {
            if (rows[i].ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Each authorization history entry must be an object.");
            var key = GetJson(rows[i], "entryId");
            if (key is null) continue;
            var index = oldRows.FindIndex(row => row.ValueKind == JsonValueKind.Object && GetJson(row, "entryId") == key);
            if (index < 0) continue;
            previousRows[i] = oldRows[index];
            oldRows.RemoveAt(index);
        }
        for (var i = 0; i < rows.Length; i++)
        {
            if (previousRows[i].ValueKind != JsonValueKind.Undefined) continue;
            var key = GetJson(rows[i], "entryId");
            var index = oldRows.FindIndex(row => row.ValueKind == JsonValueKind.Object
                && (key is null || GetJson(row, "entryId") is null) && SameHistoryValues(row, rows[i]));
            if (index < 0) continue;
            previousRows[i] = oldRows[index];
            oldRows.RemoveAt(index);
        }
        var edits = new List<(JsonElement, JsonElement)>();
        for (var i = 0; i < rows.Length; i++)
        {
            var old = previousRows[i];
            var item = rows[i];
            var newEntry = old.ValueKind == JsonValueKind.Undefined;
            foreach (var field in HistoryValueFields.Append("entryId"))
            {
                var value = HistoryField(item, field);
                if (!value.IsText && (newEntry || HistoryField(old, field) != value))
                    throw new ArgumentException($"Supply history {field} as text or null.");
            }
            if (newEntry && oldRows.Any(row => row.ValueKind == JsonValueKind.Object && GetJson(row, "entryId") is null))
                throw new InvalidOperationException("This older history entry has no stable identifier. Use the policy editor to correct it.");
            if (newEntry || !SameHistoryValues(old, item)) edits.Add((old, item));
        }
        return edits;
    }

    private static async Task UpdateAuthorizationHistoryAsync(ApplicationDbContext db, Patient patient, PatientInsurancePolicy? policy,
        LegacyPolicyTarget target, List<(JsonElement Old, JsonElement Current)> edits, PatientInsuranceAuthorization? addedFlatAuthorization, Guid userId, CancellationToken ct)
    {
        foreach (var (old, item) in edits)
        {
            target.EnsureEditable();
            if (policy is null)
            {
                if (old.ValueKind != JsonValueKind.Undefined)
                    throw new InvalidOperationException("This history entry has no active primary policy. Review its authorization or referral in the policy editor.");
                ReadHistoryCoverage(item);
                continue;
            }
            var lookup = old.ValueKind == JsonValueKind.Undefined ? item : old;
            var type = GetJson(lookup, "recordType")?.Contains("referral", StringComparison.OrdinalIgnoreCase) == true ? InsuranceAuthorizationType.Referral : InsuranceAuthorizationType.Authorization;
            var reference = GetJson(lookup, "referenceNumber");
            var start = ParseDate(GetJson(lookup, "startDate"));
            var end = ParseDate(GetJson(lookup, "endDate"));
            Expression<Func<PatientInsuranceAuthorization, bool>> sameIdentity = value => value.PatientId == patient.Id
                && value.PatientInsurancePolicyId == policy.Id && value.ClinicId == patient.ClinicId && !value.IsArchived
                && value.AuthorizationType == type && value.ReferenceNumber == reference && value.StartDate == start && value.EndDate == end;
            var matches = await db.PatientInsuranceAuthorizations.Where(sameIdentity).ToListAsync(ct);
            if (old.ValueKind == JsonValueKind.Undefined)
            {
                // The flat form or another row in this request may already have staged this identity.
                var staged = db.PatientInsuranceAuthorizations.Local.Where(sameIdentity.Compile(preferInterpretation: true));
                matches = matches.Union(staged).ToList();
            }
            if (matches.Count > 1) throw new InvalidOperationException("This history entry matches multiple authorizations. Select the specific record in the policy editor.");
            var entity = matches.SingleOrDefault();
            if (entity is null && old.ValueKind != JsonValueKind.Undefined)
                throw new InvalidOperationException("This history entry has changed. Use the policy editor to correct the existing authorization or referral.");
            if (entity is not null && old.ValueKind == JsonValueKind.Undefined)
            {
                if (entity != addedFlatAuthorization)
                    throw new InvalidOperationException("This history entry matches a saved authorization or referral. Edit the existing record in the policy editor.");
                MergeNewHistoryDetails(entity, item, ReadHistoryCoverage(item).Units);
                addedFlatAuthorization = null;
                continue;
            }
            var coverage = ReadHistoryCoverage(item, old, entity);
            if (entity is null)
            {
                entity = new() { PatientInsurancePolicyId = policy.Id, PatientId = patient.Id, ClinicId = patient.ClinicId };
                db.PatientInsuranceAuthorizations.Add(entity);
            }
            bool Changed(string field) => old.ValueKind == JsonValueKind.Undefined || HistoryField(old, field) != HistoryField(item, field);
            if (Changed("recordType")) entity.AuthorizationType = GetJson(item, "recordType")?.Contains("referral", StringComparison.OrdinalIgnoreCase) == true ? InsuranceAuthorizationType.Referral : InsuranceAuthorizationType.Authorization;
            if (Changed("referenceNumber")) entity.ReferenceNumber = GetJson(item, "referenceNumber");
            entity.StartDate = coverage.Start;
            entity.EndDate = coverage.End;
            if (Changed("status") && ReadHistoryStatus(item) is { } status) entity.Status = status;
            entity.AuthorizedUnits = coverage.Units;
            if (Changed("notes")) entity.Notes = GetJson(item, "notes");
            entity.LastModifiedUtc = DateTime.UtcNow;
            entity.ModifiedByUserId = userId;
            entity.SyncState = SyncState.Pending;
        }
    }

    private static InsuranceAuthorizationStatus? ReadHistoryStatus(JsonElement item)
    {
        // Text-only legacy labels such as Active and Superseded stay in the chart JSON.
        if (!Enum.TryParse<InsuranceAuthorizationStatus>(GetJson(item, "status"), true, out var status)) return null;
        if (!Enum.IsDefined(status)) throw new ArgumentException("Choose a supported authorization status.");
        return status;
    }

    private static bool TryGetHistory(JsonElement root, out JsonElement history)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name.Equals("authorizationReferralHistory", StringComparison.OrdinalIgnoreCase))
            {
                history = property.Value;
                return true;
            }
        }
        history = default;
        return false;
    }

    private static bool SameHistoryValues(JsonElement left, JsonElement right) =>
        HistoryValueFields.All(field => HistoryField(left, field) == HistoryField(right, field));

    private static (bool IsText, string? Value) HistoryField(JsonElement item, string name)
    {
        var defaultValue = name == "recordType" ? "Authorization" : null;
        foreach (var property in item.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            return property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null
                ? (true, Trim(property.Value.GetString()) ?? defaultValue)
                : (false, property.Value.GetRawText());
        }
        return (true, defaultValue);
    }

    private static InsurancePayerType ParsePayerType(string value) => (IntakeProfilePrefill.NormalizeProviderType(value) ?? value).Trim().ToLowerInvariant() switch { "commercial" => InsurancePayerType.Commercial, "medicare" => InsurancePayerType.Medicare, "medicaid" => InsurancePayerType.Medicaid, "tricare" => InsurancePayerType.Tricare, "workers' compensation" => InsurancePayerType.WorkersCompensation, "motor vehicle" => InsurancePayerType.MotorVehicle, "liability" => InsurancePayerType.Liability, "self pay" => InsurancePayerType.SelfPay, _ => InsurancePayerType.Other };
    private static DateTime? ParseDate(string? value) => DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ? parsed : null;
    private static decimal? ParseDecimal(string? value) => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    private static string? GetJson(JsonElement element, params string[] propertyNames)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (propertyNames.Any(name => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) && property.Value.ValueKind == JsonValueKind.String)
                return Trim(property.Value.GetString());
        }
        return null;
    }
    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
