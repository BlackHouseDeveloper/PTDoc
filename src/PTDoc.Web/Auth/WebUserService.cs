namespace PTDoc.Web.Auth;

using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using Microsoft.Extensions.Logging;
using PTDoc.Application.Auth;
using PTDoc.Application.Identity;
using PTDoc.UI.Components;
using PTDoc.UI.Services;

public sealed class WebUserService : IUserService
{
    private const string ExternalLoginPath = "/auth/external/start";

    private readonly IJSRuntime jsRuntime;
    private readonly ILogger<WebUserService> logger;
    private readonly NavigationManager navigationManager;
    private readonly EntraExternalIdOptions entraExternalIdOptions;
    private readonly SignupApiClient signupApiClient;
    private readonly PasswordResetApiClient passwordResetApiClient;
    private readonly WebCircuitSessionState sessionState;
    private readonly IIntakeSessionStore intakeSessions;
    private readonly IntakeInviteRenewal intakeInviteRenewal;
    private int logoutTriggered;

    public WebUserService(
        IJSRuntime jsRuntime,
        ILogger<WebUserService> logger,
        NavigationManager navigationManager,
        SignupApiClient signupApiClient,
        PasswordResetApiClient passwordResetApiClient,
        IOptions<EntraExternalIdOptions> entraExternalIdOptions,
        WebCircuitSessionState sessionState,
        IIntakeSessionStore intakeSessions,
        IntakeInviteRenewal intakeInviteRenewal)
    {
        this.jsRuntime = jsRuntime;
        this.logger = logger;
        this.navigationManager = navigationManager;
        this.signupApiClient = signupApiClient;
        this.passwordResetApiClient = passwordResetApiClient;
        this.entraExternalIdOptions = entraExternalIdOptions.Value;
        this.sessionState = sessionState;
        this.intakeSessions = intakeSessions;
        this.intakeInviteRenewal = intakeInviteRenewal;
    }

    public bool IsAuthenticated => false;

    // Hybrid web auth keeps PFPT local login as the primary path.
    public bool UsesExternalIdentityProvider => false;

    public string IdentityProviderDisplayName => string.IsNullOrWhiteSpace(entraExternalIdOptions.DisplayName)
        ? "Microsoft"
        : entraExternalIdOptions.DisplayName;

    public bool SupportsExternalIdentityLogin => entraExternalIdOptions.Enabled;

    public bool SupportsSelfServiceRegistration => true;

    public ClaimsPrincipal? CurrentUser => null;

    public string? UserEmail => null;

    public string? UserDisplayName => null;

    public async Task<bool> LoginAsync(
        string username,
        string password,
        string? returnUrl = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveReturnUrl = string.IsNullOrWhiteSpace(returnUrl)
            ? ReturnUrlValidator.ExtractFromUri(navigationManager.Uri)
            : ReturnUrlValidator.Normalize(returnUrl).Value;

        await ClearIntakeBeforeSignInAsync(cancellationToken);
        await jsRuntime.InvokeVoidAsync(
            "ptdocAuth.submitLogin",
            cancellationToken,
            username,
            password,
            effectiveReturnUrl);

        return true;
    }

    public async Task<bool> BeginExternalLoginAsync(
        string? returnUrl = null,
        CancellationToken cancellationToken = default)
    {
        if (!SupportsExternalIdentityLogin)
        {
            return false;
        }

        var effectiveReturnUrl = string.IsNullOrWhiteSpace(returnUrl)
            ? ReturnUrlValidator.ExtractFromUri(navigationManager.Uri)
            : ReturnUrlValidator.Normalize(returnUrl).Value;

        var encodedReturnUrl = Uri.EscapeDataString(effectiveReturnUrl);
        await ClearIntakeBeforeSignInAsync(cancellationToken);
        navigationManager.NavigateTo($"{ExternalLoginPath}?returnUrl={encodedReturnUrl}", forceLoad: true);
        return true;
    }

    private Task ClearIntakeBeforeSignInAsync(CancellationToken cancellationToken)
    {
        intakeInviteRenewal.Clear();
        return intakeSessions.ClearAsync(cancellationToken);
    }

    public async Task<bool> RequestPasswordResetAsync(
        string contact,
        string channel,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await passwordResetApiClient.RequestAsync(contact, channel, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Password reset request failed. ExceptionType={ExceptionType}", ex.GetType().Name);
            return false;
        }
    }

    public async Task<PinResetCompletionResult> CompletePasswordResetAsync(
        string token,
        string newPin,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await passwordResetApiClient.CompleteAsync(token, newPin, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Password reset completion failed. ExceptionType={ExceptionType}", ex.GetType().Name);
            return new PinResetCompletionResult(
                PinResetCompletionStatus.InvalidToken,
                "The reset link is invalid or expired.");
        }
    }

    public async Task<PinResetTokenValidationResult> ValidatePasswordResetTokenAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await passwordResetApiClient.ValidateAsync(token, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Password reset token validation failed. ExceptionType={ExceptionType}", ex.GetType().Name);
            return new PinResetTokenValidationResult(false);
        }
    }

    public async Task<RegistrationResult> RegisterAsync(
        string fullName,
        string email,
        DateTime dateOfBirth,
        string roleKey,
        Guid? clinicId,
        string pin,
        string licenseNumber,
        string licenseState,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await signupApiClient.RegisterAsync(
                fullName,
                email,
                dateOfBirth,
                roleKey,
                clinicId,
                pin,
                licenseNumber,
                licenseState,
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError("Sign up request failed. ExceptionType={ExceptionType}", ex.GetType().Name);
            return new RegistrationResult(RegistrationStatus.ServerError, null, "Unable to submit registration right now.");
        }
    }

    public async Task<IReadOnlyList<ClinicSummary>> GetClinicsForSignupAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await signupApiClient.GetClinicsAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Could not load clinic list for signup. ExceptionType={ExceptionType}", ex.GetType().Name);
            return [];
        }
    }

    public async Task<IReadOnlyList<RoleSummary>> GetRolesForSignupAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await signupApiClient.GetRolesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Could not load role list for signup. ExceptionType={ExceptionType}", ex.GetType().Name);
            return [];
        }
    }

    public Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        // Navigation-time expiry checks in an ended circuit must not log out a
        // newer browser session. On /logout, let WebLogout clear the tab's intake
        // credentials before it navigates to the server sign-out endpoint.
        if (sessionState.EndedReason is not null || Routes.IsExplicitLogout(navigationManager.Uri))
        {
            return Task.CompletedTask;
        }

        if (Interlocked.Exchange(ref logoutTriggered, 1) != 0)
        {
            return Task.CompletedTask;
        }

        navigationManager.NavigateTo("/auth/logout", forceLoad: true);
        return Task.CompletedTask;
    }

    public Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<string?>(null);

    public Task<bool> RefreshTokenAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(false);

}
