using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PTDoc.Application.Compliance;
using PTDoc.Application.Identity;
using PTDoc.Application.Settings;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Data;
using System.Security.Cryptography;
using System.Text;
using BCrypt.Net;

namespace PTDoc.Infrastructure.Identity;

/// <summary>
/// Implementation of IAuthService using EF Core and BCrypt for PIN hashing.
/// Handles session management with 15-minute inactivity timeout.
/// </summary>
public class AuthService : IAuthService
{
    private readonly ApplicationDbContext _context;
    private readonly ILogger<AuthService> _logger;
    private readonly IAuditService _auditService;
    private readonly IMfaAuthenticationService? _mfaAuthenticationService;
    private readonly TimeProvider _timeProvider;
    private readonly ClinicSignInContext _clinicSignIn;

    // HIPAA-compliant session timeouts
    private static readonly TimeSpan AbsoluteTimeout = TimeSpan.FromHours(8);
    private static readonly TimeSpan AuthenticationChallengeLifetime = TimeSpan.FromMinutes(5);

    public AuthService(
        ApplicationDbContext context,
        ILogger<AuthService> logger,
        IAuditService auditService,
        IMfaAuthenticationService? mfaAuthenticationService = null,
        TimeProvider? timeProvider = null,
        ClinicSignInContext? clinicSignIn = null)
    {
        _context = context;
        _logger = logger;
        _auditService = auditService;
        _mfaAuthenticationService = mfaAuthenticationService;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _clinicSignIn = clinicSignIn ?? new ClinicSignInContext();
    }

    public async Task<AuthResult?> AuthenticateAsync(
        string username,
        string pin,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default,
        AuthSessionMode sessionMode = AuthSessionMode.Stateful)
    {
        var attemptedAt = DateTime.UtcNow;
        if (string.IsNullOrWhiteSpace(username) || !PinPolicyRules.IsValidLoginShape(pin))
        {
            return null;
        }

        var normalizedIdentifier = username.Trim();
        var normalizedIdentifierLower = normalizedIdentifier.ToLowerInvariant();
        var identifierCandidates = normalizedIdentifier.Equals(normalizedIdentifierLower, StringComparison.Ordinal)
            ? [normalizedIdentifierLower]
            : new[] { normalizedIdentifier, normalizedIdentifierLower };

        try
        {
            // Query exact identifier candidates so the username/email indexes remain usable.
            var user = await _context.Users
                .Where(u =>
                    identifierCandidates.Contains(u.Username)
                    || (u.Email != null && identifierCandidates.Contains(u.Email)))
                .FirstOrDefaultAsync(cancellationToken);

            if (user == null)
            {
                // Legacy fallback for rows that predate save-time identifier normalization.
                user = await _context.Users
                    .Where(u =>
                        u.Username.ToLower() == normalizedIdentifierLower
                        || (u.Email != null && u.Email.ToLower() == normalizedIdentifierLower))
                    .FirstOrDefaultAsync(cancellationToken);
            }

            if (user == null)
            {
                // Log failed attempt - user not found
                await LogLoginAttemptAsync(normalizedIdentifier, null, false, ipAddress, userAgent,
                    "User not found", attemptedAt, cancellationToken);
                await _context.SaveChangesAsync(cancellationToken);
                // Emit audit event (no username logged to avoid enumeration info leakage)
                await _auditService.LogAuthEventAsync(
                    AuditEvent.LoginFailed(ipAddress, "UserNotFound"), cancellationToken);
                return null;
            }

            // Verify PIN using BCrypt
            bool isValidPin = BCrypt.Net.BCrypt.Verify(pin, user.PinHash);

            if (!isValidPin)
            {
                // Log failed attempt - invalid PIN
                await LogLoginAttemptAsync(normalizedIdentifier, user.Id, false, ipAddress, userAgent,
                    "Invalid PIN", attemptedAt, cancellationToken);
                await _context.SaveChangesAsync(cancellationToken);
                await _auditService.LogAuthEventAsync(
                    AuditEvent.LoginFailed(ipAddress, "InvalidCredentials"), cancellationToken);
                return null;
            }

            if (!user.IsActive)
            {
                // Account state is disclosed only after the caller proves knowledge
                // of the credential; otherwise inactive usernames become enumerable.
                await LogLoginAttemptAsync(normalizedIdentifier, user.Id, false, ipAddress, userAgent,
                    "User account is inactive", attemptedAt, cancellationToken);
                await _context.SaveChangesAsync(cancellationToken);
                await _auditService.LogAuthEventAsync(
                    AuditEvent.LoginFailed(ipAddress, "AccountInactive"), cancellationToken);

                return new AuthResult
                {
                    Status = AuthStatus.PendingApproval,
                    UserId = user.Id,
                    Username = user.Username,
                    Email = user.Email,
                    Token = string.Empty,
                    ExpiresAt = DateTime.UtcNow,
                    Role = user.Role,
                    ClinicId = user.ClinicId
                };
            }

            if (!await SelectClinicAsync(user, cancellationToken)) return null;

            return await ContinueAfterPrimaryAsync(
                user,
                pin,
                ipAddress,
                userAgent,
                attemptedAt,
                sessionMode,
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError("Error during authentication. ExceptionType={ExceptionType}", ex.GetType().Name);
            throw;
        }
    }

    public async Task<AuthResult?> CompletePinChangeAsync(
        string challengeToken,
        string newPin,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default,
        AuthSessionMode sessionMode = AuthSessionMode.Stateful)
    {
        if (_mfaAuthenticationService is null || !_mfaAuthenticationService.TryValidateChallenge(
                challengeToken,
                MfaChallengePurpose.PinChange,
                AuthenticationChallengeLifetime,
                out var principal))
        {
            return null;
        }

        var user = await _context.Users
            .IgnoreQueryFilters()
            .SingleOrDefaultAsync(
                item => item.Id == principal.UserId && item.IsActive && item.MustChangePin,
                cancellationToken);
        if (user is null)
        {
            return null;
        }

        _clinicSignIn.ClinicId = principal.ClinicId;
        if (!await SelectClinicAsync(user, cancellationToken)) return null;

        var expectedPinState = CreatePinCredentialBinding(user.PinHash);
        if (!string.Equals(principal.StateBinding, expectedPinState, StringComparison.Ordinal))
        {
            return null;
        }

        var policy = await GetSecurityPolicyAsync(_clinicSignIn.ClinicId == Guid.Empty ? user.ClinicId : _clinicSignIn.ClinicId ?? user.ClinicId, cancellationToken);
        var minimumPinLength = PinPolicyRules.NormalizeMinimumLength(policy.MinimumPinLength);
        if (string.IsNullOrEmpty(newPin)
            || newPin.Length < minimumPinLength
            || newPin.Length > PinPolicyRules.MaximumLength
            || newPin.Any(character => !char.IsDigit(character)))
        {
            return new AuthResult
            {
                Status = AuthStatus.RequiresPinChange,
                UserId = user.Id,
                Username = user.Username,
                Email = user.Email,
                Role = user.Role,
                ClinicId = user.ClinicId,
                ChallengeToken = challengeToken,
                MinimumPinLength = minimumPinLength
            };
        }

        var newPinHash = HashPin(newPin);
        var currentPinHash = user.PinHash;
        var changedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var attemptNumber = 0;
        var changed = await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (attemptNumber++ > 0)
            {
                // A rolled-back attempt may have accepted tracked user/audit changes.
                // Reload persisted state before retrying the complete transaction.
                _context.ChangeTracker.Clear();
                var persistedUser = await _context.Users.IgnoreQueryFilters()
                    .SingleOrDefaultAsync(item => item.Id == principal.UserId && item.IsActive, cancellationToken);
                if (persistedUser is null) return false;
                user = persistedUser;

                // A lost commit acknowledgement must not report a saved PIN as rejected.
                // Only this invocation knows this exact salted hash; a later replay cannot
                // enter here or treat another credential change as its own success.
                if (!user.MustChangePin && string.Equals(user.PinHash, newPinHash, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(cancellationToken)
                : null;

            if (_context.Database.IsRelational())
            {
                var claimed = await _context.Users
                    .IgnoreQueryFilters()
                    .Where(item => item.Id == principal.UserId
                        && item.IsActive
                        && item.MustChangePin
                        && item.PinHash == currentPinHash)
                    .ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(item => item.PinHash, newPinHash)
                            .SetProperty(item => item.MustChangePin, false)
                            .SetProperty(item => item.PinChangedAtUtc, changedAtUtc)
                            .SetProperty(item => item.LegacyPinGraceEndsAtUtc, (DateTime?)null),
                        cancellationToken);
                if (claimed != 1)
                {
                    return false;
                }

                await _context.Entry(user).ReloadAsync(cancellationToken);
            }
            else
            {
                user.PinHash = newPinHash;
                user.MustChangePin = false;
                user.PinChangedAtUtc = changedAtUtc;
                user.LegacyPinGraceEndsAtUtc = null;
            }

            await _auditService.LogAuthEventAsync(new AuditEvent
            {
                EventType = "PinChanged",
                UserId = user.Id,
                EntityType = nameof(User),
                EntityId = user.Id,
                Metadata = new Dictionary<string, object>
                {
                    ["clinicId"] = user.ClinicId?.ToString() ?? "none",
                    ["reasonCode"] = "authentication_required_change"
                }
            }, cancellationToken);
            await _context.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return true;
        });
        if (!changed)
        {
            return null;
        }

        return await ContinueAfterPinComplianceAsync(
            user,
            policy,
            ipAddress,
            userAgent,
            sessionMode,
            cancellationToken);
    }

    public async Task<AuthResult?> CompleteMfaAsync(
        string completionToken,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default,
        AuthSessionMode sessionMode = AuthSessionMode.Stateful)
    {
        if (_mfaAuthenticationService is null)
        {
            return null;
        }

        await using var transaction = _context.Database.IsRelational()
            ? await _context.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var principal = await _mfaAuthenticationService.ConsumeAuthenticationCompletionChallengeAsync(
            completionToken,
            AuthenticationChallengeLifetime,
            cancellationToken);
        if (principal is null)
        {
            return null;
        }

        var user = await _context.Users
            .IgnoreQueryFilters()
            .SingleOrDefaultAsync(item => item.Id == principal.UserId
                && item.IsActive
                && !item.MustChangePin, cancellationToken);
        if (user is null)
        {
            return null;
        }

        _clinicSignIn.ClinicId = principal.ClinicId;
        if (!await SelectClinicAsync(user, cancellationToken)) return null;

        var credential = await _context.UserMfaCredentials
            .IgnoreQueryFilters()
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == principal.CredentialId
                && item.UserId == principal.UserId
                && item.IsActive,
                cancellationToken);
        if (credential is null
            || principal.StateBinding != MfaCredentialBinding.Create(credential.Id, credential.EncryptedSecret))
        {
            return null;
        }

        var result = await CompleteAuthenticationAsync(
            user,
            ipAddress,
            userAgent,
            sessionMode,
            cancellationToken,
            mfaSatisfied: true,
            mfaCredentialBinding: principal.StateBinding);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
        return result;
    }

    public async Task<SessionInfo?> ValidateSessionAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        var tokenHash = HashToken(token);
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        var session = await _context.Sessions
            .Include(s => s.User)
            .Where(s => s.TokenHash == tokenHash
                && !s.IsRevoked
                && s.ExpiresAt > now
                && s.User != null
                && s.User.IsActive
                && !s.User.MustChangePin)
            .FirstOrDefaultAsync(cancellationToken);

        if (session == null || session.User == null)
        {
            return null;
        }

        if (session.User.ClinicId.HasValue
            && !session.User.PinChangedAtUtc.HasValue
            && (!session.User.LegacyPinGraceEndsAtUtc.HasValue
                || session.User.LegacyPinGraceEndsAtUtc <= now))
        {
            await RevokeSessionAsync(session, now, cancellationToken);
            return null;
        }

        var selectedClinicId = session.ClinicId ?? session.User.ClinicId;
        var selectedRole = await ClinicMembershipAccess.ResolveRoleAsync(_context, session.User, selectedClinicId, cancellationToken);
        if (selectedRole is null)
        {
            await RevokeSessionAsync(session, now, cancellationToken);
            return null;
        }
        ClinicSecurityPolicy? policy = null;
        if ((selectedClinicId == Guid.Empty ? session.User.ClinicId : selectedClinicId) is { } clinicId)
        {
            policy = await _context.ClinicSecurityPolicies
                .IgnoreQueryFilters()
                .AsNoTracking()
                .SingleOrDefaultAsync(item => item.ClinicId == clinicId, cancellationToken);
            if (policy is null)
            {
                await RevokeSessionAsync(session, now, cancellationToken);
                return null;
            }

            if (MfaPolicyRules.RequiresMfa(policy, now))
            {
                var effectiveAtUtc = policy.MfaEffectiveAtUtc;
                var credentialIsActive = await _context.UserMfaCredentials
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .AnyAsync(item => item.UserId == session.UserId && item.IsActive, cancellationToken);
                if (!effectiveAtUtc.HasValue
                    || session.CreatedAt < effectiveAtUtc.Value
                    || !credentialIsActive)
                {
                    await RevokeSessionAsync(session, now, cancellationToken);
                    return null;
                }
            }
        }

        var inactivityMinutes = policy?.SessionInactivityMinutes ?? 15;

        // Check clinic-configured inactivity timeout
        var lastActivity = session.LastActivityAt ?? session.CreatedAt;
        if (now - lastActivity > TimeSpan.FromMinutes(Math.Clamp(inactivityMinutes, 5, 60)))
        {
            // Session expired due to inactivity
            await RevokeSessionAsync(session, now, cancellationToken);

            _logger.LogInformation("Session expired due to inactivity for user {UserId}", session.UserId);
            return null;
        }

        // Update last activity
        session.LastActivityAt = now;
        await _context.SaveChangesAsync(cancellationToken);

        return new SessionInfo
        {
            UserId = session.UserId,
            Username = session.User.Username,
            Role = selectedRole,
            ExpiresAt = session.ExpiresAt,
            LastActivityAt = session.LastActivityAt ?? session.CreatedAt,
            ClinicId = selectedClinicId
        };
    }

    private async Task RevokeSessionAsync(
        Session session,
        DateTime revokedAtUtc,
        CancellationToken cancellationToken)
    {
        session.IsRevoked = true;
        session.RevokedAt = revokedAtUtc;
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task LogoutAsync(string token, CancellationToken cancellationToken = default)
    {
        var tokenHash = HashToken(token);

        var session = await _context.Sessions
            .Where(s => s.TokenHash == tokenHash && !s.IsRevoked)
            .FirstOrDefaultAsync(cancellationToken);

        if (session != null)
        {
            session.IsRevoked = true;
            session.RevokedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("User {UserId} logged out, session revoked", session.UserId);

            // Emit structured audit event for logout
            await _auditService.LogAuthEventAsync(
                AuditEvent.Logout(session.UserId), cancellationToken);
        }
    }

    public async Task<Application.Identity.UserInfo?> GetCurrentUserAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        var sessionInfo = await ValidateSessionAsync(token, cancellationToken);
        if (sessionInfo == null)
        {
            return null;
        }

        var user = await _context.Users
            .Where(u => u.Id == sessionInfo.UserId)
            .FirstOrDefaultAsync(cancellationToken);

        if (user == null)
        {
            return null;
        }

        return new Application.Identity.UserInfo
        {
            Id = user.Id,
            Username = user.Username,
            FirstName = user.FirstName,
            LastName = user.LastName,
            Role = sessionInfo.Role,
            IsActive = user.IsActive,
            ClinicId = sessionInfo.ClinicId
        };
    }

    public async Task CleanupExpiredSessionsAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;

        var expiredSessions = await _context.Sessions
            .Where(s => !s.IsRevoked && s.ExpiresAt < now)
            .ToListAsync(cancellationToken);

        var expiredAuthenticationChallenges = await _context.Sessions
            .Where(s => s.IsRevoked
                && s.RevokedAt == null
                && s.LastActivityAt == null
                && s.ExpiresAt < now)
            .ToListAsync(cancellationToken);

        foreach (var session in expiredSessions)
        {
            session.IsRevoked = true;
            session.RevokedAt = now;
        }

        if (expiredAuthenticationChallenges.Count > 0)
        {
            _context.Sessions.RemoveRange(expiredAuthenticationChallenges);
        }

        if (expiredSessions.Count > 0 || expiredAuthenticationChallenges.Count > 0)
        {
            await _context.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Cleaned up {SessionCount} expired sessions and {ChallengeCount} authentication challenges",
                expiredSessions.Count,
                expiredAuthenticationChallenges.Count);
        }
    }

    private async Task<AuthResult> ContinueAfterPrimaryAsync(
        User user,
        string suppliedPin,
        string? ipAddress,
        string? userAgent,
        DateTime attemptedAt,
        AuthSessionMode sessionMode,
        CancellationToken cancellationToken)
    {
        var policy = await GetSecurityPolicyAsync(_clinicSignIn.ClinicId == Guid.Empty ? user.ClinicId : _clinicSignIn.ClinicId ?? user.ClinicId, cancellationToken);
        var minimumPinLength = PinPolicyRules.NormalizeMinimumLength(policy.MinimumPinLength);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        if (suppliedPin.Length < minimumPinLength)
        {
            if (suppliedPin.Length == PinPolicyRules.LegacyGrandfatheredLength)
            {
                if (!user.LegacyPinGraceEndsAtUtc.HasValue)
                {
                    // Anchor the migration window to the clinic policy rollout, not to
                    // an individual user's next login. Dormant legacy accounts must not
                    // receive a fresh weak-PIN window months after deployment.
                    user.LegacyPinGraceEndsAtUtc = policy.CreatedAtUtc.AddDays(14);
                    await _context.SaveChangesAsync(cancellationToken);
                }

                if (user.LegacyPinGraceEndsAtUtc <= now)
                {
                    user.MustChangePin = true;
                    await _context.SaveChangesAsync(cancellationToken);
                }
            }
            else if (!user.MustChangePin)
            {
                user.MustChangePin = true;
                await _context.SaveChangesAsync(cancellationToken);
            }
        }

        if (user.MustChangePin)
        {
            return ChallengeResult(
                user,
                AuthStatus.RequiresPinChange,
                MfaChallengePurpose.PinChange,
                minimumPinLength);
        }

        return await ContinueAfterPinComplianceAsync(
            user,
            policy,
            ipAddress,
            userAgent,
            sessionMode,
            cancellationToken,
            attemptedAt);
    }

    private async Task<AuthResult> ContinueAfterPinComplianceAsync(
        User user,
        ClinicSecurityPolicy policy,
        string? ipAddress,
        string? userAgent,
        AuthSessionMode sessionMode,
        CancellationToken cancellationToken,
        DateTime? attemptedAt = null)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var isMfaEnforced = MfaPolicyRules.RequiresMfa(
            policy.MfaEnforcementMode,
            policy.MfaEffectiveAtUtc,
            now);
        if (isMfaEnforced)
        {
            var credential = await _context.UserMfaCredentials
                .IgnoreQueryFilters()
                .Where(item => item.UserId == user.Id && item.IsActive)
                .Select(item => new { item.Id, item.EncryptedSecret })
                .SingleOrDefaultAsync(cancellationToken);
            return credential is null
                ? ChallengeResult(user, AuthStatus.RequiresMfaEnrollment, MfaChallengePurpose.Enrollment)
                : ChallengeResult(
                    user,
                    AuthStatus.RequiresMfaVerification,
                    MfaChallengePurpose.Verification,
                    credentialId: credential.Id,
                    credentialState: credential.EncryptedSecret);
        }

        return await CompleteAuthenticationAsync(
            user,
            ipAddress,
            userAgent,
            sessionMode,
            cancellationToken,
            attemptedAt,
            sessionExpiryCapUtc: policy.MfaEnforcementMode != MfaEnforcementMode.Off
                && policy.MfaEffectiveAtUtc > now
                    ? policy.MfaEffectiveAtUtc
                    : null);
    }

    private AuthResult ChallengeResult(
        User user,
        AuthStatus status,
        MfaChallengePurpose purpose,
        int? minimumPinLength = null,
        Guid? credentialId = null,
        string? credentialState = null) => new()
        {
            Status = status,
            UserId = user.Id,
            Username = user.Username,
            Email = user.Email,
            Role = _clinicSignIn.Role ?? user.Role,
            ClinicId = _clinicSignIn.ClinicId ?? user.ClinicId,
            ChallengeToken = CreateChallenge(user, purpose, credentialId, credentialState),
            MinimumPinLength = minimumPinLength
        };

    private string? CreateChallenge(
        User user,
        MfaChallengePurpose purpose,
        Guid? credentialId,
        string? credentialState) => purpose switch
        {
            MfaChallengePurpose.PinChange =>
                _mfaAuthenticationService?.CreatePinChangeChallenge(user.Id, user.PinHash),
            MfaChallengePurpose.Verification when credentialId.HasValue && credentialState is not null =>
                _mfaAuthenticationService?.CreateVerificationChallenge(
                    user.Id,
                    credentialId.Value,
                    credentialState),
            MfaChallengePurpose.Verification => null,
            _ => _mfaAuthenticationService?.CreateChallenge(user.Id, purpose)
        };

    private static string CreatePinCredentialBinding(string pinHash) =>
        PinCredentialBinding.Create(pinHash);

    private async Task<AuthResult> CompleteAuthenticationAsync(
        User user,
        string? ipAddress,
        string? userAgent,
        AuthSessionMode sessionMode,
        CancellationToken cancellationToken,
        DateTime? attemptedAt = null,
        bool mfaSatisfied = false,
        DateTime? sessionExpiryCapUtc = null,
        string? mfaCredentialBinding = null)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        string? token = null;
        DateTime? expiresAt = null;
        if (sessionMode == AuthSessionMode.Stateful)
        {
            token = GenerateSecureToken();
            expiresAt = now + AbsoluteTimeout;
            if (sessionExpiryCapUtc.HasValue && sessionExpiryCapUtc.Value < expiresAt.Value)
            {
                expiresAt = sessionExpiryCapUtc.Value;
            }
            _context.Sessions.Add(new Session
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                ClinicId = _clinicSignIn.ClinicId ?? user.ClinicId,
                TokenHash = HashToken(token),
                CreatedAt = now,
                LastActivityAt = now,
                ExpiresAt = expiresAt.Value,
                IsRevoked = false
            });
        }

        user.LastLoginAt = now;
        await LogLoginAttemptAsync(user.Username, user.Id, true, ipAddress, userAgent, null, attemptedAt ?? now, cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("User {UserId} logged in successfully", user.Id);
        await _auditService.LogAuthEventAsync(AuditEvent.LoginSuccess(user.Id, ipAddress), cancellationToken);

        return new AuthResult
        {
            Status = AuthStatus.Success,
            UserId = user.Id,
            Username = user.Username,
            Email = user.Email,
            Token = token,
            ExpiresAt = expiresAt,
            Role = _clinicSignIn.Role ?? user.Role,
            ClinicId = _clinicSignIn.ClinicId ?? user.ClinicId,
            MfaSatisfied = mfaSatisfied,
            MfaCredentialBinding = mfaCredentialBinding,
            PinCredentialBinding = PinCredentialBinding.Create(user.PinHash)
        };
    }

    private async Task<bool> SelectClinicAsync(User user, CancellationToken cancellationToken)
    {
        var clinicId = _clinicSignIn.ClinicId ?? user.ClinicId;
        var role = await ClinicMembershipAccess.ResolveRoleAsync(_context, user, clinicId, cancellationToken);
        if (role is null) return false;
        _clinicSignIn.ClinicId = clinicId;
        _clinicSignIn.Role = role;
        return true;
    }

    private async Task<ClinicSecurityPolicy> GetSecurityPolicyAsync(Guid? clinicId, CancellationToken cancellationToken)
    {
        if (!clinicId.HasValue)
        {
            // System and legacy users without a clinic cannot have a clinic policy.
            // Preserve their existing authentication behavior; the fail-closed
            // fallback below applies only when a clinic-bound policy is missing.
            return new ClinicSecurityPolicy
            {
                MinimumPinLength = 8,
                SessionInactivityMinutes = 15,
                MfaEnforcementMode = MfaEnforcementMode.Off,
                CreatedAtUtc = DateTime.UnixEpoch
            };
        }

        var stored = await _context.ClinicSecurityPolicies
            .IgnoreQueryFilters()
            .SingleOrDefaultAsync(item => item.ClinicId == clinicId.Value, cancellationToken);
        if (stored is not null)
        {
            return stored;
        }

        return new ClinicSecurityPolicy
        {
            MinimumPinLength = 8,
            SessionInactivityMinutes = 15,
            MfaEnforcementMode = MfaEnforcementMode.Enforced,
            MfaEffectiveAtUtc = DateTime.UnixEpoch,
            // A missing clinic policy is an invalid rollout state. Use an expired
            // anchor so both MFA and legacy credentials fail closed.
            CreatedAtUtc = DateTime.UnixEpoch
        };
    }

    private Task LogLoginAttemptAsync(
        string username,
        Guid? userId,
        bool success,
        string? ipAddress,
        string? userAgent,
        string? failureReason,
        DateTime attemptedAt,
        CancellationToken cancellationToken)
    {
        var attempt = new LoginAttempt
        {
            Id = Guid.NewGuid(),
            Username = username,
            UserId = userId,
            Success = success,
            IpAddress = ipAddress,
            UserAgent = userAgent,
            FailureReason = failureReason,
            AttemptedAt = attemptedAt
        };

        _context.LoginAttempts.Add(attempt);

        // Note: SaveChanges will be called by the caller
        return Task.CompletedTask;
    }

    private static string GenerateSecureToken()
    {
        var tokenBytes = new byte[32]; // 256 bits
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(tokenBytes);
        return Convert.ToBase64String(tokenBytes);
    }

    private static string HashToken(string token)
    {
        using var sha256 = SHA256.Create();
        var hashBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    /// <summary>
    /// Helper method to hash a PIN for storage.
    /// Should be used when creating/updating users.
    /// </summary>
    public static string HashPin(string pin)
    {
        return BCrypt.Net.BCrypt.HashPassword(pin, BCrypt.Net.BCrypt.GenerateSalt(12));
    }
}
