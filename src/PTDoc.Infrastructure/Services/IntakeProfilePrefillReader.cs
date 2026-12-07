using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PTDoc.Application.Intake;
using PTDoc.Application.Services;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Data;

namespace PTDoc.Infrastructure.Services;

/// <summary>Reads profile values using both patient and clinic identity; never mutates an intake on read.</summary>
public static class IntakeProfilePrefillReader
{
    public static async Task<IntakeProfilePrefill?> ReadAsync(
        ApplicationDbContext db, Guid patientId, Guid? clinicId, CancellationToken cancellationToken = default)
    {
        var patient = await db.Patients.AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == patientId && p.ClinicId == clinicId && !p.IsArchived, cancellationToken);
        if (patient is null) return null;

        return await ReadAsync(db, patient, cancellationToken);
    }

    // Also initializes a newly created patient's source before its atomic patient/intake save.
    internal static async Task<IntakeProfilePrefill> ReadAsync(
        ApplicationDbContext db, Patient patient, CancellationToken cancellationToken = default)
    {
        var patientId = patient.Id;
        var clinicId = patient.ClinicId;
        var policies = await db.PatientInsurancePolicies.AsNoTracking()
            .Where(p => p.PatientId == patientId && p.ClinicId == clinicId && !p.IsArchived
                && p.Status == InsurancePolicyStatus.Active)
            .ToListAsync(cancellationToken);
        var profile = new IntakeProfilePrefill
        {
            FullName = $"{patient.FirstName} {patient.LastName}".Trim(),
            DateOfBirth = patient.DateOfBirth == default ? null : patient.DateOfBirth,
            EmailAddress = patient.Email,
            PhoneNumber = patient.Phone,
            AddressLine1 = patient.AddressLine1,
            AddressLine2 = patient.AddressLine2,
            City = patient.City,
            StateOrProvince = patient.State,
            PostalCode = patient.ZipCode,
            EmergencyContactName = patient.EmergencyContactName,
            EmergencyContactPhone = patient.EmergencyContactPhone,
            SourceModifiedUtc = patient.LastModifiedUtc
        };
        // Only unambiguous normalized policies are used. Legacy payer values are a fallback
        // only when that coverage priority has no normalized record, including archived history.
        var allPriorities = await db.PatientInsurancePolicies.AsNoTracking()
            .Where(p => p.PatientId == patientId && p.ClinicId == clinicId)
            .Select(p => p.CoveragePriority).Distinct().ToListAsync(cancellationToken);
        IntakeResponseDraft legacy;
        string? legacyLimitType = null;
        try
        {
            legacy = JsonSerializer.Deserialize<IntakeResponseDraft>(patient.PayerInfoJson,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new();
            using var json = JsonDocument.Parse(patient.PayerInfoJson);
            if (json.RootElement.ValueKind == JsonValueKind.Object)
            {
                legacyLimitType = ReadAlias(json.RootElement, "visitLimitType")?.Trim();
                legacy.MemberOrPolicyNumber ??= ReadAlias(json.RootElement, "memberIdPolicyNumber");
                legacy.SecondaryMemberOrPolicyNumber ??= ReadAlias(json.RootElement, "secondaryMemberIdPolicyNumber");
                legacy.PayerType ??= ReadAlias(json.RootElement, "providerType");
                legacy.PayerType = IntakeProfilePrefill.NormalizeProviderType(legacy.PayerType) ?? legacy.PayerType;
            }
        }
        catch (JsonException) { legacy = new(); }

        var primary = policies.Where(p => p.CoveragePriority == InsuranceCoveragePriority.Primary).ToArray();
        if (primary.Length == 1)
        {
            var p = primary[0];
            profile.PrimaryPolicyId = p.Id;
            profile.PrimaryPolicyModifiedUtc = p.LastModifiedUtc;
            profile.InsuranceCompanyName = p.CarrierDisplayName;
            profile.MemberOrPolicyNumber = p.MemberOrPolicyNumber;
            profile.GroupNumber = p.GroupNumber;
            profile.VisitLimitType = p.VisitLimitType;
            profile.TotalVisitLimit = p.TotalVisitLimit?.ToString("G29", CultureInfo.InvariantCulture);
            profile.PayerType = p.PayerType switch
            {
                InsurancePayerType.WorkersCompensation => "Workers' Compensation",
                InsurancePayerType.MotorVehicle => "Motor Vehicle",
                InsurancePayerType.SelfPay => "Self Pay",
                InsurancePayerType.Tricare => "TRICARE",
                InsurancePayerType.Other => null,
                _ => p.PayerType.ToString()
            };
            profile.AdjusterName = p.AdjusterName;
            profile.AdjusterPhone = p.AdjusterPhone;
            profile.AdjusterEmail = p.AdjusterEmail;
            profile.AdjusterFax = p.AdjusterFax;
            if (p.LastModifiedUtc > profile.SourceModifiedUtc) profile.SourceModifiedUtc = p.LastModifiedUtc;
        }
        else if (!allPriorities.Contains(InsuranceCoveragePriority.Primary))
        {
            profile.InsuranceCompanyName = legacy.InsuranceCompanyName;
            profile.MemberOrPolicyNumber = legacy.MemberOrPolicyNumber;
            profile.GroupNumber = legacy.GroupNumber;
            profile.TotalVisitLimit = legacy.TotalVisitLimit;
            profile.VisitLimitType = legacyLimitType;
            profile.PayerType = legacy.PayerType;
            profile.AdjusterName = legacy.AdjusterName;
            profile.AdjusterPhone = legacy.AdjusterPhone;
            profile.AdjusterEmail = legacy.AdjusterEmail;
            profile.AdjusterFax = legacy.AdjusterFax;
            List<string?> sourceFields = [legacy.InsuranceCompanyName, legacy.MemberOrPolicyNumber, legacy.GroupNumber,
                legacy.PayerType, legacy.AdjusterName, legacy.AdjusterPhone, legacy.AdjusterEmail, legacy.AdjusterFax];
            // Keep legacy fingerprints stable when the type is absent. With a type, reserve
            // the amount's position even when there is no amount (for example, "none").
            if (!string.IsNullOrWhiteSpace(legacy.TotalVisitLimit) || !string.IsNullOrWhiteSpace(legacyLimitType))
                sourceFields.Add(legacy.TotalVisitLimit);
            if (!string.IsNullOrWhiteSpace(legacyLimitType)) sourceFields.Add(legacyLimitType);
            profile.PrimaryLegacyPayerFingerprint = LegacyFingerprint(sourceFields.ToArray());
        }
        var secondary = policies.Where(p => p.CoveragePriority == InsuranceCoveragePriority.Secondary).ToArray();
        if (secondary.Length == 1)
        {
            var p = secondary[0];
            profile.SecondaryPolicyId = p.Id;
            profile.SecondaryPolicyModifiedUtc = p.LastModifiedUtc;
            profile.SecondaryInsuranceCompanyName = p.CarrierDisplayName;
            profile.SecondaryMemberOrPolicyNumber = p.MemberOrPolicyNumber;
            profile.SecondaryGroupNumber = p.GroupNumber;
            if (p.LastModifiedUtc > profile.SourceModifiedUtc) profile.SourceModifiedUtc = p.LastModifiedUtc;
        }
        else if (!allPriorities.Contains(InsuranceCoveragePriority.Secondary))
        {
            profile.SecondaryInsuranceCompanyName = legacy.SecondaryInsuranceCompanyName;
            profile.SecondaryMemberOrPolicyNumber = legacy.SecondaryMemberOrPolicyNumber;
            profile.SecondaryGroupNumber = legacy.SecondaryGroupNumber;
            profile.SecondaryLegacyPayerFingerprint = LegacyFingerprint(legacy.SecondaryInsuranceCompanyName,
                legacy.SecondaryMemberOrPolicyNumber, legacy.SecondaryGroupNumber);
        }
        profile.PrimaryPolicyAmbiguous = primary.Length > 1;
        profile.SecondaryPolicyAmbiguous = secondary.Length > 1;
        profile.Fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(profile)));
        return profile;
    }

    private static string? LegacyFingerprint(params string?[] fields)
    {
        var normalized = fields.Select(value => string.IsNullOrWhiteSpace(value) ? null : value.Trim()).ToArray();
        // Missing provenance is safe only when there is no accepted legacy payer data.
        return normalized.All(value => value is null) ? null : Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(normalized)));
    }

    private static string? ReadAlias(JsonElement value, string key) => value.EnumerateObject()
        .Where(property => string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase)
            && property.Value.ValueKind == JsonValueKind.String)
        .Select(property => property.Value.GetString()).FirstOrDefault();
}
