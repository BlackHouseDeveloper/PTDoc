# PTDoc Enterprise Security Configuration

## Overview
PTDoc implements enterprise-grade security measures suitable for HIPAA-compliant healthcare applications. This document outlines the authentication and session management policies.

## Security Policies

### Web Application (Cookie Authentication)

#### Session Timeouts
- **Inactivity Timeout**: 15 minutes
- **Absolute Session Expiration**: 8 hours maximum
- **Idle Renewal**: Local sessions extend on validated activity using a separate, protected per-sign-in cookie; the identity cookie never slides. OIDC retains framework sliding expiration.

#### Cookie Security
- **HttpOnly**: Enabled (prevents JavaScript access)
- **Secure**: Always (requires HTTPS in production)
- **SameSite**: Strict (CSRF protection)

#### Configuration Location
`src/PTDoc.Web/Program.cs` - Cookie authentication options

```csharp
options.ExpireTimeSpan = TimeSpan.FromMinutes(15);
options.SlidingExpiration = true;
options.Cookie.MaxAge = TimeSpan.FromHours(8);
```

For local sign-in, explicit ticket properties cap the identity ticket at the earlier
API deadline or eight hours and disable refresh. The Web cookie-validation event
enforces 15 minutes since sign-in or the latest valid activity timestamp. The
`__Host-PTDoc.Activity.<session-id>` cookie contains only a Data Protection-protected
timestamp, is bound to the sign-in ID, and uses Secure, HttpOnly, SameSite=Strict,
Path=/ and a maximum 15-minute lifetime capped by the absolute/API deadline.
Activity responses never issue or delete the identity cookie. Activity cookies
cannot authenticate by themselves or renew another sign-in. Old-format cookies
retain their original expiry; activity renewal requires another sign-in.

### Mobile Application (JWT Authentication)

#### Token Lifetimes
- **Access Token**: 15 minutes
- **Refresh Token**: 7 days
- **Token Validation**: On every app startup

#### Token Security
- **Storage**: SecureStorage (encrypted at OS level)
- **Validation**: Automatic expiration check and refresh
- **Cleanup**: Expired tokens automatically cleared on startup

#### Configuration Location
`src/PTDoc.Api/Auth/JwtOptions.cs` — signing key supplied via user-secrets (dev) or env var (production), never committed to `appsettings.json`.

```json
{
  "Jwt": {
    "AccessTokenMinutes": 15,
    "RefreshTokenDays": 7
  }
}
```

## Secrets Management

### Overview
No signing keys, API keys, or credentials are ever committed to tracked configuration files.
All secrets are injected at runtime via:
- **Development**: `dotnet user-secrets` (stored in OS user profile, never in the repo)
- **CI**: Ephemeral secrets generated at workflow runtime (see `.github/workflows/`)
- **Production**: Environment variables or a secrets manager (e.g., Azure Key Vault)

### First-time local setup (required after cloning)

Run the bootstrap script to generate and store dev secrets:

```bash
# macOS / Linux
./setup-dev-secrets.sh

# Windows (PowerShell)
.\setup-dev-secrets.ps1
```

This generates cryptographically strong keys and stores them using `dotnet user-secrets`.
Secrets are **never printed** and are stored in your OS user profile:
- macOS/Linux: `~/.microsoft/usersecrets/`
- Windows: `%APPDATA%\Microsoft\UserSecrets\`

### Secrets required for local development

| Project | Config key | User-secrets project |
|---------|-----------|---------------------|
| PTDoc.Api | `Jwt:SigningKey` | `src/PTDoc.Api/PTDoc.Api.csproj` |
| PTDoc.Api | `IntakeInvite:SigningKey` | `src/PTDoc.Api/PTDoc.Api.csproj` |
| PTDoc.Web | `IntakeInvite:SigningKey` | `src/PTDoc.Web/PTDoc.Web.csproj` |

Both **PTDoc.Api** and **PTDoc.Web** validate intake invite tokens and require `IntakeInvite:SigningKey`
to be present via `dotnet user-secrets`. In CI and production, inject this key via environment
variables or the configured secrets manager.

### Manual secret setup (if not using the bootstrap script)

```bash
# Generate and set JWT signing key
dotnet user-secrets set "Jwt:SigningKey" "$(openssl rand -base64 64)" \
  --project src/PTDoc.Api/PTDoc.Api.csproj

# Generate and set IntakeInvite signing key for PTDoc.Api
dotnet user-secrets set "IntakeInvite:SigningKey" "$(openssl rand -base64 32)" \
  --project src/PTDoc.Api/PTDoc.Api.csproj

# Generate and set IntakeInvite signing key for PTDoc.Web
dotnet user-secrets set "IntakeInvite:SigningKey" "$(openssl rand -base64 32)" \
  --project src/PTDoc.Web/PTDoc.Web.csproj
```

### Fail-fast startup validation
Both PTDoc.Api and PTDoc.Web perform startup validation:
- Missing keys → clear error with setup instructions
- Placeholder values (e.g., `REPLACE_WITH_A_MIN_32_CHAR_SECRET`) → same error
- Keys shorter than 32 characters → length error

### Production secrets
In production, supply secrets via environment variables using ASP.NET Core's `__` separator convention:
```
Jwt__SigningKey=<value>
IntakeInvite__SigningKey=<value>
```
Or configure a secrets manager (Azure Key Vault, AWS Secrets Manager) and wire it into the configuration pipeline.

### CI secrets
CI workflows generate ephemeral signing keys at runtime using `openssl rand`. No committed secrets are needed for CI to pass.

---

## Sprint G — Security Hardening and Compliance Guardrails

Sprint G (March 2026) added the following security controls.

### Security Response Headers (`SecurityHeadersMiddleware`)

Every HTTP response from the API now includes:

| Header | Value | Purpose |
|--------|-------|---------|
| `X-Content-Type-Options` | `nosniff` | Prevents MIME-type sniffing |
| `X-Frame-Options` | `DENY` | Blocks clickjacking via iframe embedding |
| `Referrer-Policy` | `no-referrer` | Suppresses Referer header leakage |
| `Content-Security-Policy` | `default-src 'none'` | Disallows all embedded resources (API only) |
| `Permissions-Policy` | `camera=(), microphone=(), geolocation=(), payment=()` | Disables browser features |

The Web application also applies a subset of these headers (excluding CSP to preserve Blazor Server compatibility):
- `X-Content-Type-Options: nosniff`
- `X-Frame-Options: SAMEORIGIN`
- `Referrer-Policy: strict-origin-when-cross-origin`
- `Permissions-Policy: camera=(), microphone=(), geolocation=(), payment=()`

**Implementation:** `src/PTDoc.Infrastructure/Security/SecurityHeadersMiddleware.cs`

### Safe Exception Handling (API)

`PTDoc.Api` now includes a global exception handler (`app.UseExceptionHandler`) that:
- Returns a generic `500` JSON response (no stack traces, no internal details)
- Logs a fixed HTTP method label, original route template, HTTP status, exception type and support correlation ID. If routing failed, the log uses `unmatched`. Never substitute the raw request path, query, headers or exception message.
- Includes a `correlationId` (ASP.NET Core `TraceIdentifier`) in the response for support tracing

```json
{
  "error": "An unexpected error occurred. Please try again later.",
  "correlationId": "<trace-id>"
}
```

### Authentication Audit Trail

Authentication events are now written to the `AuditLogs` database table via `IAuditService.LogAuthEventAsync` in addition to the structured application logger.

Audit event types:

| Event | Severity | Notes |
|-------|----------|-------|
| `LoginSuccess` | Info | Records `UserId` and IP address. No username. |
| `LoginFailed` | Warning | Records IP address and reason code only. No PIN, password, or username. |
| `Logout` | Info | Records `UserId`. |
| `TokenValidationFailed` | Warning | Records IP address and exception type. No raw token value. |

**CRITICAL constraint:** Auth audit metadata must **never** contain:
- PIN or password values
- Raw bearer token strings
- Patient names or other PHI

### JWT Bearer Token Validation Failures

The JWT bearer middleware now fires an `OnAuthenticationFailed` event that writes a `TokenValidationFailed` audit record when a bearer token is rejected. Only the exception type and IP address are recorded — the raw token is never logged.

**Implementation:** `src/PTDoc.Api/Program.cs` (`AddJwtBearer` → `options.Events`)

### PIN and TOTP Policy

- New, reset, and force-changed staff PINs use the target clinic's configured numeric minimum,
  constrained to 8–12 digits. Existing four-digit credentials are grandfathered for a 14-day
  migration grace period anchored to the clinic security-policy rollout, not to each user's next
  login. Missing policy state fails closed with an already-expired rollout anchor.
- PINs do not expire periodically. First login, reset, suspected compromise, and an audited
  administrator action can require a change.
- Shared `.beta` test accounts are an explicit Beta-only exception. Enabled Beta startup
  restores their Azure-managed shared PIN, clears pending PIN changes, and assigns an unlimited
  legacy migration allowance. Additional fixtures retain their roles, memberships and active
  state. This seeder never runs in Production; other accounts and MFA keep their normal policies.
- TOTP secrets are encrypted at rest. Enrollment must be verified before activation; accepted
  time steps cannot be replayed; enrollment and verification lockouts are enforced; recovery
  codes are BCrypt-hashed, atomically single-use, and replaced as a
  set when regenerated. Self-service regeneration requires an authenticated session plus a fresh
  TOTP code through `POST /api/v1/auth/mfa/recovery-codes/regenerate`; the Web step-up proxy never
  returns the prior set after replacement.
- Web sessions and API/MAUI JWTs are issued only after required PIN-change and MFA steps complete.
  Pre-authentication challenges are short-lived and purpose-bound. A successful required PIN
  change atomically clears the force-change state, so its challenge cannot be replayed. MFA
  authentication-completion challenges are bound to the active credential and backed by a
  single-use pending-session claim before a real session or JWT can be issued.
- Local MFA completion challenges and issued JWTs bind to the exact credential generation
  (credential ID plus a SHA-256 digest of its encrypted secret). Access-token and refresh-token
  validation compare that binding with the active credential even when clinic MFA enforcement
  is off. Reset/re-enrollment cannot revive an older token when the credential row is reused.
  Deployment requires reauthentication for older MFA JWTs, refresh tokens, and pending completion
  challenges without this binding; no schema migration is required. Do not log these claims.
- Primary PIN login rejects unsupported input shapes before BCrypt: only the legacy four-digit
  shape and current 8–12-digit shape reach credential verification; clinic minimum and migration
  grace checks still apply after the PIN matches. This is not a new grace period.
- Local access and refresh tokens also carry an opaque SHA-256 binding to the salted PIN hash.
  Validation requires exactly one matching binding. PIN reset or completed forced change rotates
  that hash and permanently invalidates old tokens even if the PIN text is reused or MFA remains
  active. Deploying this change requires reauthentication for all older unbound local tokens;
  there is no schema migration. Never log credential-binding claims.
- Local bearer validation accepts both raw `amr` and its standard inbound-mapped authentication-
  methods claim. A token asserting MFA must match the current MFA generation even with enforcement
  off. Entra enrichment runs only on server-selected `PTDoc.EntraJwt` / `PTDoc.EntraOidc` identity
  types; enabling Entra does not add external-provider claims to local sessions, cookies or JWTs.
  Reauthenticate existing Entra browser sessions at deployment so cookies carry the new identity
  type. External tenant claims still must match the persisted provisioning mapping.
  External MFA enforcement uses that server-selected identity type, never an issuer-supplied
  `ptdoc_auth_type` marker. Entra normalization replaces all application-owned authentication,
  provider and external-subject marker values using the configured provider and validated subject
  claim; conflicting or duplicate marker values cannot redirect provisioning or disable MFA checks.
- Recovery-code regeneration and administrator MFA reset return conflict on concurrent credential
  writes. Failed regeneration does not expose replacement codes. A concurrent kiosk-station write
  returns tenant-safe not-found and rolls back its relational token claim and check-in transaction.
- Both primary PIN entry points share a fixed-window, client-IP-partitioned rate limit. Rejections
  return a generic `429` response without echoing usernames, PINs, or account state. The Web login
  proxy forwards only its normalized `HttpContext.Connection.RemoteIpAddress`; hosted API
  deployments must enable forwarded headers and trust the Web proxy address/network so distinct
  browser clients retain distinct API rate-limit partitions without trusting arbitrary client
  `X-Forwarded-For` values.
- Kiosk enrollment and appointment check-in credentials are claimed atomically and cannot
  reactivate a revoked station. Kiosk authentication throttling uses a generic, kiosk-specific
  `429` response without station or appointment details.
- The legacy JWT token endpoint returns a non-success response with a purpose-bound challenge when
  step-up is required. Token clients deserialize issued credentials only from `200 OK` responses.
- An Entra External ID token satisfies an enforced clinic MFA policy only when its validated
  `amr` claim explicitly includes `mfa`; otherwise the external request is denied.

### MFA Data Protection key ring

PTDoc.Api uses the stable Data Protection application discriminator `PTDoc.Api`. Development and
automated-test hosts keep the framework's local key-ring behavior. Every other environment,
including Beta and Production, fails startup unless both of these settings are present:

```text
DataProtection__KeyBlobUri=https://<storage-account>.blob.core.windows.net/<container>/ptdoc-api-keys.xml
DataProtection__KeyVaultKeyIdentifier=https://<vault>.vault.azure.net/keys/<key-name>
```

The blob URI must not contain a SAS query. The Key Vault identifier must be versionless so Key
Vault rotation can continue wrapping new Data Protection keys. The API authenticates through
`DefaultAzureCredential`; deployed App Services should use their managed identity with `Storage
Blob Data Contributor` scoped to the key-ring container and Key Vault permissions sufficient to
get, wrap, and unwrap the configured key. Restrict both resources to PTDoc.Api and retain the blob
plus every Key Vault key version still referenced by the ring. Deleting either can make existing
TOTP enrollments and outstanding authentication challenges undecryptable.

### PHI Safety Rules (Logging)

The following rules apply across all logging and telemetry:

1. **No PHI in application logs** — Patient names, DOB, clinical note content, or contact info must not appear in `ILogger<T>` output.
2. **Audit metadata is ID-only** — Audit records use entity IDs and event type codes, never PHI field values.
3. **Auth events use reason codes** — Failure reasons are terse codes (e.g., `InvalidCredentials`, `UserNotFound`) not raw user input.
4. **Keep error details out of telemetry** — Use exception types and controlled status or reason codes. The API filters duplicate exception-handler logs and the EF Core command, update and query categories in both general logging and Application Insights. These categories can include provider exception details. Keep raw provider responses, token values and SQL statements out of all diagnostic sinks.
5. **Check every collection path** — App Service HTTP logs, failed-request traces, debugger snapshots and Application Insights automatic collection operate independently of application logging. Check the [Beta diagnostic settings](deployment/BETA_DEPLOYMENT.md#diagnostic-privacy) before enabling any of them.

---

## Session Management

### Automatic Session Termination
- Web sessions automatically terminate after 15 minutes of inactivity
- Mobile tokens expire after 15 minutes (with automatic refresh)
- Absolute maximum session time: 8 hours (web) / 7 days (mobile with active use)

### Secure Logout
- Logout button available in all authenticated pages
- Local logout revokes the API token and invalidates the original browser sign-in; external-provider logout keeps its cookie/provider sign-out flow.
- Force reload ensures clean authentication state
- Local logout and replacement sign-in revoke the previous opaque API session before completing the change. API revocation is idempotent. Local logout writes a sign-in-specific HttpOnly/Secure/SameSite=Strict denial marker instead of deleting the shared identity cookie, so a delayed response cannot clear a replacement sign-in. Cookie validation rejects the marked sign-in; the marker expires at its session deadline. Pre-activity tickets without an ID use a SHA-256 token digest as the marker key, never the token itself. Removing a marker cannot undo server-side API revocation. If revocation cannot be confirmed, the Web endpoint returns a retryable 503 without claiming successful logout or changing the identity cookie.
- Logout accepts an idle-expired, cryptographically validated local ticket solely to revoke its previous API session; this does not authorize clinical access. The logout endpoint accepts anonymous requests so an idle-expired ticket can be revoked. Cross-site requests are denied; requests without a validated ticket redirect without deleting any cookie.
- Ended/changed circuits block protected API reads and writes and show explicit Sign in/Reload recovery. Automatic expiry handling in an already-ended circuit does not clear a newer browser sign-in. In-memory drafts remain on screen until the user chooses recovery; this does not promise draft persistence across a reload.

- Named Web API clients and UI clients use request/circuit-scoped authentication state over a pooled transport. One user's 401 cannot end another user's scope. Previous-version cookies without the activity-ticket marker do not start the renewal monitor; current tickets use monotonic input throttling.
- A current local circuit retains its original sign-in ID across reconnects. A new authenticated sign-in or anonymous reconnect ends the retained circuit before another protected request can forward credentials; the monitor offers Reload or Sign in without automatically discarding its draft. The forwarding handler rechecks the circuit principal even when an authentication-state notification has not arrived and does not trust a stale handshake HttpContext. An already-dispatched API operation remains subject to API authorization and revocation; this guard does not retroactively cancel it.
- The bound circuit's authentication provider retains the original UI snapshot after termination, preventing authorization-driven editor removal or redirect on an anonymous/changed reconnect. This preserves already-rendered content only; the shared terminal state denies protected API operations until a fresh circuit is established through explicit recovery.

### Token Validation
- Mobile app validates tokens on startup
- Expired tokens automatically cleared
- Failed refresh attempts trigger re-authentication

## User Experience

### Web Application
1. **Login**: User authenticates with PIN/username
2. **Active Session**: Session extends with each action (up to 8 hours)
3. **Inactivity**: Session expires after 15 minutes of no activity
4. **Logout**: User can manually logout anytime
5. **Re-authentication**: Required after session expiration

### Mobile Application
1. **Login**: User authenticates with PIN/username
2. **Token Storage**: Access token (15min) and refresh token (7 days) stored securely
3. **Automatic Refresh**: Access token auto-refreshes when needed
4. **App Restart**: Validates tokens, clears if expired
5. **Logout**: Clears all stored tokens
6. **Re-authentication**: Required after refresh token expiration or explicit logout

## Testing Security Policies

### Web Application Testing
```bash
# Test cookie expiration
1. Login to web application
2. Wait 15 minutes without activity
3. Try to access protected page - should redirect to login

# Test absolute expiration
1. Login and remain active
2. After 8 hours, should be logged out regardless of activity

# Test logout
1. Click logout button
2. Verify redirect to login page
3. Use browser back button - should require re-authentication
```

### Mobile Application Testing
```bash
# Test token expiration
1. Login to mobile app
2. Close app
3. Wait for access token to expire (15+ minutes)
4. Reopen app - should automatically refresh or require login

# Test app restart validation
1. Login to mobile app
2. Manually advance device time by 8+ days
3. Restart app - should clear tokens and require login

# Test logout
1. Click logout button
2. Verify redirect to login page
3. Verify tokens cleared from SecureStorage
```

## Configuration Override

### Development Environment
For development/testing, you may need longer session times:

**Web** - `appsettings.Development.json`:
```json
{
  "CookieAuth": {
    "ExpireMinutes": 60,
    "MaxAgeHours": 24
  }
}
```

**Mobile** - `appsettings.Development.json`:
```json
{
  "Jwt": {
    "AccessTokenMinutes": 60,
    "RefreshTokenDays": 30
  }
}
```

### Production Environment
Production should use stricter timeouts as configured in the code defaults.

## Audit and Compliance

### Logging
All authentication events are logged:
- User login attempts (success/failure) — to `AuditLogs` table and `ILogger`
- Token refresh operations — to `ILogger`
- Session expirations — to `ILogger`
- Logout events — to `AuditLogs` table and `ILogger`
- Token validation failures — to `AuditLogs` table

### Monitoring
Implement monitoring for:
- Failed login attempts (potential security breach)
- Token refresh failures (system issues)
- Unusual session patterns (security anomaly)

## Security Best Practices

1. **Never disable HTTPS** in production
2. **Rotate JWT signing keys** periodically
3. **Monitor authentication logs** for suspicious activity
4. **Implement rate limiting** on login endpoints
5. **Use the clinic PIN policy** (8–12 numeric digits; no periodic expiration)
6. **Enable MFA** for administrative access
7. **Regular security audits** of authentication flow
8. **HIPAA audit trail** for all patient data access
9. **Security response headers** on all HTTP responses (Sprint G)
10. **Generic error responses** to prevent information leakage (Sprint G)

## Troubleshooting

### "Session expired" messages
- Normal behavior after 15 minutes of inactivity
- Users should re-authenticate
- Educate users about timeout policy

### Tokens persist after logout
- Clear browser cookies (web)
- Uninstall/reinstall app (mobile - extreme case)
- Check SecureStorage implementation

### Automatic logout issues
- Verify system time is correct
- Check token expiration configuration
- Review authentication logs

## Support

For security concerns or questions:
1. Review this documentation
2. Check authentication logs
3. Contact development team
4. For security vulnerabilities, use private disclosure
