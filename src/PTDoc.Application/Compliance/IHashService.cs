using PTDoc.Core.Models;

namespace PTDoc.Application.Compliance;

/// <summary>
/// Produces deterministic document hashes for signed clinical notes.
/// </summary>
public interface IHashService
{
    /// <summary>
    /// Generates a deterministic SHA-256 hash for the persisted note state.
    /// </summary>
    string GenerateHash(ClinicalNote note);

    /// <summary>Verify current or historical signature evidence against the persisted note.</summary>
    HashVerificationStatus VerifyHash(ClinicalNote note, string expectedHash);
}

public enum HashVerificationStatus
{
    Altered,
    Verified,
    HistoricalMetadataUnverified
}
