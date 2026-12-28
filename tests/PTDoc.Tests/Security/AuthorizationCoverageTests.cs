using System.Collections.Generic;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using PTDoc.Api.Identity;
using PTDoc.Application.Identity;
using PTDoc.Application.Services;
using PTDoc.Core.Models;
using PTDoc.Tests.Integration;
using Xunit;

namespace PTDoc.Tests.Security;

/// <summary>
/// Sprint UC-Alpha: Authorization coverage inventory gate.
///
/// This test class is the single authoritative inventory of every API route and
/// its required authorization policy (or intentional AllowAnonymous status).
/// It acts as the CI gate mandated by the Sprint UC-Alpha acceptance criteria:
///
///   "A single 'authorization coverage' inventory exists (route list + required policy)
///    and CI gates on it."
///
/// When a developer adds a new route to PTDoc.Api they MUST add a corresponding
/// entry to <see cref="BuildInventory"/>. CI will fail the [Category=RBAC] gate
/// if the inventory references unknown policy names, ensuring every new route
/// receives a conscious authorization decision.
///
/// Intentionally-anonymous endpoints (auth flows, liveness probes, webhook receivers,
/// and the identity /me endpoint which performs manual token validation in-handler)
/// are explicitly listed with <c>isIntentionallyAnonymous=true</c> so the absence
/// of an entry is immediately visible rather than silently uncovered.
/// </summary>
[Trait("Category", "RBAC")]
public class AuthorizationCoverageTests(PtDocApiFactory factory) : IClassFixture<PtDocApiFactory>
{
    /// <summary>
    /// Verifies that every route in the inventory references a policy that is actually
    /// registered via <see cref="AuthorizationPolicies.AddPTDocAuthorizationPolicies"/>.
    /// Catching a typo or an unregistered policy prevents a misconfigured authorization
    /// decorator from silently becoming a no-op at runtime.
    /// </summary>
    [Fact]
    public void AllInventoryEntries_ReferenceKnownPolicies()
    {
        // Build the live authorization options using the same registration as Program.cs.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorizationCore(options => options.AddPTDocAuthorizationPolicies());
        var sp = services.BuildServiceProvider();
        var authOptions = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AuthorizationOptions>>().Value;

        var inventory = BuildInventory();
        Assert.NotEmpty(inventory);

        foreach (var entry in inventory)
        {
            if (entry.IsIntentionallyAnonymous)
            {
                Assert.Null(entry.RequiredPolicy);
                continue;
            }

            if (entry.RequiresDefaultAuthentication)
            {
                Assert.Null(entry.RequiredPolicy);
                Assert.False(string.IsNullOrWhiteSpace(entry.ServiceAuthorization));
                Assert.Contains(authOptions.DefaultPolicy.Requirements,
                    requirement => requirement is Microsoft.AspNetCore.Authorization.Infrastructure.DenyAnonymousAuthorizationRequirement);
                continue;
            }

            Assert.False(string.IsNullOrWhiteSpace(entry.RequiredPolicy),
                $"Route [{entry.Method}] {entry.Route} is not marked anonymous but has no RequiredPolicy. " +
                "Add an authorization policy or mark it IsIntentionallyAnonymous.");

            foreach (var requiredPolicy in new[] { entry.RequiredPolicy, entry.AdditionalRequiredPolicy }.OfType<string>())
            {
                var policy = authOptions.GetPolicy(requiredPolicy);
                Assert.True(policy is not null,
                    $"Route [{entry.Method}] {entry.Route} references policy '{requiredPolicy}' " +
                    "which is not registered by AddPTDocAuthorizationPolicies(). " +
                    "Correct the policy name or add it to the registration.");
            }
        }
    }

    [Theory]
    [InlineData("/api/v1/intake/patient/{patientId:guid}/note/{noteId:guid}", AuthorizationPolicies.IntakeRead, null)]
    [InlineData("/api/v2/notes/workspace/{patientId:guid}/{noteId:guid}/intake-seed", AuthorizationPolicies.NoteRead, AuthorizationPolicies.IntakeRead)]
    [InlineData("/api/v2/notes/workspace/{patientId:guid}/re-evaluation-comparison", AuthorizationPolicies.NoteRead, null)]
    public void EncounterIntakeInventory_MatchesLiveEndpointPolicies(string route, string primary, string? additional)
    {
        using var client = factory.CreateClient();
        var entry = Assert.Single(BuildInventory(), item => item.Method == "GET" && item.Route == route);
        Assert.Equal(primary, entry.RequiredPolicy);
        Assert.Equal(additional, entry.AdditionalRequiredPolicy);
        var endpoint = Assert.Single(factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>(), item => item.RoutePattern.RawText == route &&
                item.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains("GET"));
        Assert.Null(endpoint.Metadata.GetMetadata<IAllowAnonymous>());
        var actual = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>()
            .Select(data => data.Policy).Where(policy => !string.IsNullOrEmpty(policy)).OrderBy(policy => policy);
        Assert.Equal(new[] { primary, additional }.OfType<string>().OrderBy(policy => policy), actual);
    }

    [Fact]
    public async Task OrganizationInventory_MatchesMappedRoutesAndAuthenticationMetadata()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(Moq.Mock.Of<IOrganizationAdministrationService>());
        await using var app = builder.Build();
        app.MapOrganizationEndpoints();
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>().ToArray();
        var inventory = BuildInventory().Where(entry => entry.Route.StartsWith("/api/v1/organizations", StringComparison.Ordinal)).ToArray();
        var mapped = endpoints.SelectMany(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods
            .Select(method => (method, endpoint.RoutePattern.RawText!))).ToHashSet();
        Assert.Equal(mapped.OrderBy(item => item), inventory.Select(entry => (entry.Method, entry.Route)).OrderBy(item => item));
        Assert.All(endpoints, endpoint =>
        {
            Assert.Null(endpoint.Metadata.GetMetadata<IAllowAnonymous>());
            Assert.Contains(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(),
                data => string.IsNullOrEmpty(data.Policy) && string.IsNullOrEmpty(data.Roles));
        });
        Assert.All(inventory, entry =>
        {
            Assert.True(entry.RequiresDefaultAuthentication);
            Assert.False(string.IsNullOrWhiteSpace(entry.ServiceAuthorization));
        });
    }

    [Fact]
    public void AppointmentWritePolicies_RequireTheirMutationCapabilitiesAndExcludeAideBaseline()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorizationCore(options => options.AddPTDocAuthorizationPolicies());
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<AuthorizationOptions>>().Value;

        var create = Assert.Single(options.GetPolicy(AuthorizationPolicies.AppointmentsCreate)!
            .Requirements.OfType<DynamicCapabilityRequirement>());
        var modify = Assert.Single(options.GetPolicy(AuthorizationPolicies.AppointmentsModify)!
            .Requirements.OfType<DynamicCapabilityRequirement>());

        Assert.Equal(CapabilityKey.AppointmentsCreate, Assert.Single(create.CapabilityKeys));
        Assert.Equal(CapabilityKey.AppointmentsModify, Assert.Single(modify.CapabilityKeys));
        Assert.Equal(PermissionLevel.Edit, create.RequiredLevel);
        Assert.Equal(PermissionLevel.Edit, modify.RequiredLevel);
        Assert.DoesNotContain(Roles.Aide, create.StaticAllowedRoles);
        Assert.DoesNotContain(Roles.Aide, modify.StaticAllowedRoles);
    }

    [Fact]
    public void RolePermissionWritePolicy_RequiresDedicatedFullCapability()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorizationCore(options => options.AddPTDocAuthorizationPolicies());
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<AuthorizationOptions>>().Value;

        var requirement = Assert.Single(options.GetPolicy(AuthorizationPolicies.RolesPermissionsWrite)!
            .Requirements.OfType<DynamicCapabilityRequirement>());

        Assert.Equal(CapabilityKey.RolesPermissionsManage, Assert.Single(requirement.CapabilityKeys));
        Assert.Equal(PermissionLevel.Full, requirement.RequiredLevel);
        Assert.Equal(Roles.Admin, Assert.Single(requirement.StaticAllowedRoles));
    }

    [Fact]
    public void SecurityAdministrationWritePolicy_RequiresAdminRoleAndFullSettingsCapability()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorizationCore(options => options.AddPTDocAuthorizationPolicies());
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<AuthorizationOptions>>().Value;
        var policy = options.GetPolicy(AuthorizationPolicies.SecurityAdministrationWrite)!;

        var roleRequirement = Assert.Single(policy.Requirements
            .OfType<Microsoft.AspNetCore.Authorization.Infrastructure.RolesAuthorizationRequirement>());
        var capabilityRequirement = Assert.Single(policy.Requirements
            .OfType<DynamicCapabilityRequirement>());

        Assert.Equal(Roles.Admin, Assert.Single(roleRequirement.AllowedRoles));
        Assert.Equal(CapabilityKey.ClinicSettingsManage, Assert.Single(capabilityRequirement.CapabilityKeys));
        Assert.Equal(PermissionLevel.Full, capabilityRequirement.RequiredLevel);
        Assert.Equal(Roles.Admin, Assert.Single(capabilityRequirement.StaticAllowedRoles));
    }

    /// <summary>
    /// Validates that the inventory contains at least one entry for every major
    /// resource area (patients, intake, notes, compliance, sync, AI, PDF, diagnostics).
    /// This is a structural sanity check — if an entire area is accidentally omitted
    /// from the inventory the test will catch it.
    /// </summary>
    [Fact]
    public void Inventory_CoversAllMajorResourceAreas()
    {
        var inventory = BuildInventory();
        var routes = new HashSet<string>();
        foreach (var e in inventory)
            routes.Add(e.Route);

        // Patients
        Assert.Contains(routes, r => r.StartsWith("/api/v1/patients"));
        // Intake
        Assert.Contains(routes, r => r.StartsWith("/api/v1/intake"));
        // Notes (draft CRUD)
        Assert.Contains(routes, r => r == "/api/v1/notes" || r == "/api/v1/notes/{id:guid}");
        // Compliance / signatures
        Assert.Contains(routes, r => r == "/api/v1/notes/{noteId:guid}/sign" || r == "/api/v1/notes/{noteId:guid}/co-sign" || r == "/api/v1/notes/{noteId:guid}/addendum");
        // Sync
        Assert.Contains(routes, r => r.StartsWith("/api/v1/sync"));
        // AI generation
        Assert.Contains(routes, r => r.StartsWith("/api/v1/ai"));
        // PDF export
        Assert.Contains(routes, r => r == "/api/v1/notes/{noteId:guid}/export/pdf");
        // Daily Treatment Note workflow
        Assert.Contains(routes, r => r.StartsWith("/api/v1/daily-notes"));
        // Diagnostics
        Assert.Contains(routes, r => r.StartsWith("/diagnostics"));
        // Auth (intentionally anonymous)
        Assert.Contains(routes, r => r == "/auth/token" || r == "/api/v1/auth/pin-login");
        // Organizations
        Assert.Contains(routes, r => r.StartsWith("/api/v1/organizations", StringComparison.Ordinal));
        // Settings administration
        Assert.Contains(routes, r => r.StartsWith("/api/v1/admin/security-policy", StringComparison.Ordinal));
        // Health probes (intentionally anonymous)
        Assert.Contains(routes, r => r.StartsWith("/health/"));
    }

    /// <summary>
    /// Verifies that the set of intentionally-anonymous endpoints is exactly the
    /// expected set, including public subscription signup and the signed billing
    /// webhook. Any addition to or removal from this set is a
    /// conscious security decision that must be reviewed.
    /// </summary>
    [Fact]
    public void IntentionallyAnonymousEndpoints_MatchExpectedSet()
    {
        var actualAnonymous = new HashSet<string>();
        foreach (var e in BuildInventory())
        {
            if (e.IsIntentionallyAnonymous)
                actualAnonymous.Add($"{e.Method} {e.Route}");
        }

        var expectedAnonymous = new HashSet<string>
        {
            // JWT auth flow
            "POST /auth/token",
            "POST /auth/pin-change",
            "POST /auth/complete",
            "POST /auth/refresh",
            "POST /auth/logout",
            // PIN auth flow
            "POST /api/v1/auth/pin-login",
            "POST /api/v1/auth/pin-change",
            "POST /api/v1/auth/complete",
            "POST /api/v1/auth/logout",
            // MFA challenge endpoints validate purpose-bound challenge tokens in-handler.
            "POST /api/v1/auth/mfa/enroll",
            "POST /api/v1/auth/mfa/verify-enrollment",
            "POST /api/v1/auth/mfa/verify",
            "POST /api/v1/auth/mfa/recovery",
            // Kiosk endpoints validate scoped one-time/device credentials in-handler.
            "POST /api/v1/kiosk/enroll",
            "POST /api/v1/kiosk/check-in",
            // /me performs manual token validation in-handler; AllowAnonymous lets the
            // request reach the handler so it can return 401 with a body when no token is present.
            "GET /api/v1/auth/me",
            // Public offer and account creation precede authentication.
            "GET /api/v1/subscriptions/offer",
            "POST /api/v1/subscriptions/individual",
            // Provider webhook validates HMAC and re-verifies payment details in-handler.
            "POST /api/v1/subscriptions/authorize-net/webhook",
            // Health probes (liveness + readiness)
            "GET /health",
            "GET /health/live",
            "GET /health/ready",
            // Standalone intake access flow uses signed invite / session tokens in the payload or header.
            "POST /api/v1/intake/access/validate-invite",
            "POST /api/v1/intake/access/send-otp",
            "POST /api/v1/intake/access/verify-otp",
            "POST /api/v1/intake/access/validate-session",
            "POST /api/v1/intake/access/revoke-session",
            "GET /api/v1/intake/access/patient/{patientId:guid}/draft",
            "GET /api/v1/intake/access/patient/{patientId:guid}/latest",
            "PUT /api/v1/intake/access/{id:guid}",
            "POST /api/v1/intake/access/{id:guid}/submit",
            // Provider callbacks and one-time launch broker validate opaque route tokens in-handler.
            "GET /api/v1/integrations/hep/launch/{launchToken}",
            "POST /api/v1/integrations/webhooks/humblefax/{connectionToken}",
        };

        Assert.True(expectedAnonymous.SetEquals(actualAnonymous),
            $"Missing anonymous endpoints: {string.Join(", ", expectedAnonymous.Except(actualAnonymous).OrderBy(route => route))}. " +
            $"Unexpected anonymous endpoints: {string.Join(", ", actualAnonymous.Except(expectedAnonymous).OrderBy(route => route))}.");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Authorization inventory
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Canonical route → required-policy map for every endpoint in PTDoc.Api.
    ///
    /// <b>Maintenance rule:</b> when adding a new endpoint to PTDoc.Api, add a
    /// corresponding entry here. CI ([Category=RBAC]) gates on this inventory.
    /// </summary>
    private static IReadOnlyList<InventoryEntry> BuildInventory() =>
    [
        // ── JWT auth flow (Auth/AuthEndpoints.cs) ─────────────────────────────
        new("POST", "/auth/token",   null, IsIntentionallyAnonymous: true),
        new("POST", "/auth/pin-change", null, IsIntentionallyAnonymous: true),
        new("POST", "/auth/complete", null, IsIntentionallyAnonymous: true),
        new("POST", "/auth/refresh", null, IsIntentionallyAnonymous: true),
        new("POST", "/auth/logout",  null, IsIntentionallyAnonymous: true),

        // ── PIN auth flow (Identity/AuthEndpoints.cs) ─────────────────────────
        new("POST", "/api/v1/auth/pin-login", null, IsIntentionallyAnonymous: true),
        new("POST", "/api/v1/auth/pin-change", null, IsIntentionallyAnonymous: true),
        new("POST", "/api/v1/auth/complete", null, IsIntentionallyAnonymous: true),
        new("POST", "/api/v1/auth/logout",    null, IsIntentionallyAnonymous: true),
        new("POST", "/api/v1/auth/mfa/enroll", null, IsIntentionallyAnonymous: true),
        new("POST", "/api/v1/auth/mfa/verify-enrollment", null, IsIntentionallyAnonymous: true),
        new("POST", "/api/v1/auth/mfa/verify", null, IsIntentionallyAnonymous: true),
        new("POST", "/api/v1/auth/mfa/recovery", null, IsIntentionallyAnonymous: true),
        new("POST", "/api/v1/auth/mfa/recovery-codes/regenerate", AuthorizationPolicies.Authenticated),
        // /me performs manual token validation; AllowAnonymous lets it return 401+body.
        new("GET",  "/api/v1/auth/me",        null, IsIntentionallyAnonymous: true),

        // Individual subscription routes: billing owner only; webhooks require HMAC and server re-verification.
        new("GET", "/api/v1/subscriptions/offer", null, IsIntentionallyAnonymous: true),
        new("POST", "/api/v1/subscriptions/individual", null, IsIntentionallyAnonymous: true),
        new("POST", "/api/v1/subscriptions/authorize-net/webhook", null, IsIntentionallyAnonymous: true),
        new("GET", "/api/v1/subscriptions/account", null, RequiresDefaultAuthentication: true, ServiceAuthorization: "Own subscription only."),
        new("POST", "/api/v1/subscriptions/payment", null, RequiresDefaultAuthentication: true, ServiceAuthorization: "Own subscription, recurring consent, server price and pending-operation guard."),
        new("POST", "/api/v1/subscriptions/repair", null, RequiresDefaultAuthentication: true, ServiceAuthorization: "Own subscription; server provider reconciliation."),
        new("POST", "/api/v1/subscriptions/cancel", null, RequiresDefaultAuthentication: true, ServiceAuthorization: "Own subscription; verified provider cancellation."),

        // Organization routes use default authentication plus live resource checks in OrganizationAdministrationService.
        new("GET", "/api/v1/organizations/", null, RequiresDefaultAuthentication: true,
            ServiceAuthorization: "Active non-patient account; own active organization memberships."),
        new("GET", "/api/v1/organizations/my-clinics", null, RequiresDefaultAuthentication: true,
            ServiceAuthorization: "Active non-patient account; own active organization and clinic memberships."),
        new("GET", "/api/v1/organizations/{organizationId:guid}/clinics", null, RequiresDefaultAuthentication: true,
            ServiceAuthorization: "Active organization Owner or Administrator."),
        new("POST", "/api/v1/organizations/{organizationId:guid}/clinics", null, RequiresDefaultAuthentication: true,
            ServiceAuthorization: "Active organization Owner."),
        new("GET", "/api/v1/organizations/{organizationId:guid}/staff", null, RequiresDefaultAuthentication: true,
            ServiceAuthorization: "Active organization Owner or Administrator; non-patient targets."),
        new("GET", "/api/v1/organizations/{organizationId:guid}/staff/{userId:guid}/clinics", null, RequiresDefaultAuthentication: true,
            ServiceAuthorization: "Active organization Owner or Administrator; staff target in this organization."),
        new("PUT", "/api/v1/organizations/{organizationId:guid}/staff/{userId:guid}", null, RequiresDefaultAuthentication: true,
            ServiceAuthorization: "Active organization Owner; staff target, expected version and last-owner check."),
        new("PUT", "/api/v1/organizations/{organizationId:guid}/clinics/{clinicId:guid}/staff/{userId:guid}", null, RequiresDefaultAuthentication: true,
            ServiceAuthorization: "Active organization Owner or Administrator; same-organization clinic/staff; ordinary self-grants allowed; privileged grants require Owner."),
        new("POST", "/api/v1/organizations/{organizationId:guid}/invitations", null, RequiresDefaultAuthentication: true,
            ServiceAuthorization: "Active organization Owner or Administrator; eligible staff email."),
        new("POST", "/api/v1/organizations/accept-invitation", null, RequiresDefaultAuthentication: true,
            ServiceAuthorization: "Active non-patient account; matching email, unexpired single-use code and authorized inviter."),

        // ── Settings administration (Settings/SettingsAdministrationEndpoints.cs) ──
        new("GET", "/api/v1/admin/roles/permissions", AuthorizationPolicies.SettingsRead),
        new("PUT", "/api/v1/admin/roles/{roleKey}/permissions", AuthorizationPolicies.RolesPermissionsWrite),
        new("POST", "/api/v1/admin/roles/{targetRoleKey}/clone", AuthorizationPolicies.RolesPermissionsWrite),
        new("GET", "/api/v1/admin/security-policy", AuthorizationPolicies.SettingsRead),
        new("PUT", "/api/v1/admin/security-policy", AuthorizationPolicies.SecurityAdministrationWrite),
        new("GET", "/api/v1/admin/security-policy/mfa-readiness", AuthorizationPolicies.SettingsRead),
        new("POST", "/api/v1/admin/users/{userId:guid}/force-pin-change", AuthorizationPolicies.SecurityAdministrationWrite),
        new("POST", "/api/v1/admin/users/{userId:guid}/reset-mfa", AuthorizationPolicies.SecurityAdministrationWrite),
        new("GET", "/api/v1/admin/scheduling/preferences", AuthorizationPolicies.SettingsRead),
        new("PUT", "/api/v1/admin/scheduling/preferences", AuthorizationPolicies.SettingsWrite),
        new("GET", "/api/v1/admin/scheduling/visit-types", AuthorizationPolicies.SettingsRead),
        new("POST", "/api/v1/admin/scheduling/visit-types", AuthorizationPolicies.SettingsWrite),
        new("PUT", "/api/v1/admin/scheduling/visit-types/{visitTypeId:guid}", AuthorizationPolicies.SettingsWrite),
        new("DELETE", "/api/v1/admin/scheduling/visit-types/{visitTypeId:guid}", AuthorizationPolicies.SettingsWrite),
        new("GET", "/api/v1/admin/scheduling/blocks", AuthorizationPolicies.SettingsRead),
        new("POST", "/api/v1/admin/scheduling/blocks", AuthorizationPolicies.SettingsWrite),
        new("PUT", "/api/v1/admin/scheduling/blocks/{blockId:guid}", AuthorizationPolicies.SettingsWrite),
        new("DELETE", "/api/v1/admin/scheduling/blocks/{blockId:guid}", AuthorizationPolicies.SettingsWrite),
        new("GET", "/api/v1/admin/scheduling/clinic-hours", AuthorizationPolicies.SettingsRead),
        new("PUT", "/api/v1/admin/scheduling/clinic-hours", AuthorizationPolicies.SettingsWrite),
        new("GET", "/api/v1/appointments/visit-types", AuthorizationPolicies.SchedulingAccess),
        new("GET", "/api/v1/admin/auto-check-in", AuthorizationPolicies.SettingsRead),
        new("PUT", "/api/v1/admin/auto-check-in", AuthorizationPolicies.SettingsWrite),
        new("GET", "/api/v1/admin/kiosk/stations", AuthorizationPolicies.SettingsRead),
        new("POST", "/api/v1/admin/kiosk/stations", AuthorizationPolicies.SettingsWrite),
        new("PUT", "/api/v1/admin/kiosk/stations/{stationId:guid}", AuthorizationPolicies.SettingsWrite),
        new("POST", "/api/v1/admin/kiosk/stations/{stationId:guid}/rotate", AuthorizationPolicies.SettingsWrite),
        new("DELETE", "/api/v1/admin/kiosk/stations/{stationId:guid}", AuthorizationPolicies.SettingsWrite),
        new("POST", "/api/v1/admin/kiosk/stations/appointments/{appointmentId:guid}/token", AuthorizationPolicies.SettingsWrite),
        new("POST", "/api/v1/kiosk/enroll", null, IsIntentionallyAnonymous: true),
        new("POST", "/api/v1/kiosk/check-in", null, IsIntentionallyAnonymous: true),

        // ── Health probes (Program.cs MapHealthChecks) ─────────────────────────
        new("GET", "/health",       null, IsIntentionallyAnonymous: true),
        new("GET", "/health/live",  null, IsIntentionallyAnonymous: true),
        new("GET", "/health/ready", null, IsIntentionallyAnonymous: true),

        // ── Patients (Patients/PatientEndpoints.cs) ──────────────────────────
        new("POST", "/api/v1/patients",                    AuthorizationPolicies.PatientWrite),
        new("GET",  "/api/v1/patients",                    AuthorizationPolicies.PatientRead),
        new("GET",  "/api/v1/patients/{id:guid}",          AuthorizationPolicies.PatientRead),
        new("PUT",  "/api/v1/patients/{id:guid}",          AuthorizationPolicies.PatientWrite),
        new("GET",  "/api/v1/patients/{id:guid}/notes",    AuthorizationPolicies.NoteRead),
        new("GET",  "/api/v1/patients/{id:guid}/diagnoses",  AuthorizationPolicies.PatientRead),
        new("POST", "/api/v1/patients/{id:guid}/diagnoses",  AuthorizationPolicies.PatientWrite),
        new("DELETE", "/api/v1/patients/{id:guid}/diagnoses/{code}", AuthorizationPolicies.PatientWrite),

        // ── External provider directory ─────────────────────────────────────
        new("GET", "/api/v1/providers", AuthorizationPolicies.ProviderDirectorySearch),
        new("GET", "/api/v1/providers/{providerId:guid}", AuthorizationPolicies.ProviderDirectoryRead),
        new("GET", "/api/v1/providers/patients/{patientId:guid}", AuthorizationPolicies.ProviderDirectoryRead),
        new("POST", "/api/v1/providers/candidates", AuthorizationPolicies.ProviderDirectorySubmit),
        new("PUT", "/api/v1/providers/candidates/{providerId:guid}", AuthorizationPolicies.ProviderDirectorySubmit),
        new("POST", "/api/v1/providers/patients/{patientId:guid}", AuthorizationPolicies.ProviderDirectorySubmit),
        new("PUT", "/api/v1/providers/patients/{patientId:guid}/{relationshipId:guid}", AuthorizationPolicies.ProviderDirectorySubmit),
        new("DELETE", "/api/v1/providers/patients/{patientId:guid}/{relationshipId:guid}", AuthorizationPolicies.ProviderDirectorySubmit),
        new("GET", "/api/v1/admin/providers/", AuthorizationPolicies.ProviderDirectoryAdmin),
        new("POST", "/api/v1/admin/providers/{providerId:guid}/approve", AuthorizationPolicies.ProviderDirectoryAdmin),
        new("POST", "/api/v1/admin/providers/{providerId:guid}/reject", AuthorizationPolicies.ProviderDirectoryAdmin),
        new("POST", "/api/v1/admin/providers/{providerId:guid}/archive", AuthorizationPolicies.ProviderDirectoryAdmin),

        // ── Normalized insurance policies ───────────────────────────────────
        new("GET", "/api/v1/patients/{patientId:guid}/insurance-policies/", AuthorizationPolicies.InsurancePolicyRead),
        new("POST", "/api/v1/patients/{patientId:guid}/insurance-policies/workflow", AuthorizationPolicies.InsurancePolicyWrite),
        new("PUT", "/api/v1/patients/{patientId:guid}/insurance-policies/{policyId:guid}/workflow", AuthorizationPolicies.InsurancePolicyWrite),
        new("POST", "/api/v1/patients/{patientId:guid}/insurance-policies/", AuthorizationPolicies.InsurancePolicyWrite),
        new("PUT", "/api/v1/patients/{patientId:guid}/insurance-policies/{policyId:guid}", AuthorizationPolicies.InsurancePolicyWrite),
        new("DELETE", "/api/v1/patients/{patientId:guid}/insurance-policies/{policyId:guid}", AuthorizationPolicies.InsurancePolicyWrite),
        new("PUT", "/api/v1/patients/{patientId:guid}/insurance-policies/priority", AuthorizationPolicies.InsurancePolicyWrite),
        new("POST", "/api/v1/patients/{patientId:guid}/insurance-policies/{policyId:guid}/authorizations", AuthorizationPolicies.InsurancePolicyWrite),
        new("PUT", "/api/v1/patients/{patientId:guid}/insurance-policies/{policyId:guid}/authorizations/{authorizationId:guid}", AuthorizationPolicies.InsurancePolicyWrite),
        new("DELETE", "/api/v1/patients/{patientId:guid}/insurance-policies/{policyId:guid}/authorizations/{authorizationId:guid}", AuthorizationPolicies.InsurancePolicyWrite),
        new("POST", "/api/v1/admin/insurance-policies/backfill", AuthorizationPolicies.ProviderDirectoryAdmin),

        // ── Note template administration ────────────────────────────────────
        new("GET", "/api/v1/admin/note-templates/", AuthorizationPolicies.NoteTemplateDraftManage),
        new("GET", "/api/v1/admin/note-templates/versions/{versionId:guid}", AuthorizationPolicies.NoteTemplateDraftManage),
        new("POST", "/api/v1/admin/note-templates/drafts", AuthorizationPolicies.NoteTemplateDraftManage),
        new("POST", "/api/v1/admin/note-templates/validate", AuthorizationPolicies.NoteTemplateDraftManage),
        new("PUT", "/api/v1/admin/note-templates/versions/{versionId:guid}", AuthorizationPolicies.NoteTemplateDraftManage),
        new("POST", "/api/v1/admin/note-templates/versions/{versionId:guid}/submit", AuthorizationPolicies.NoteTemplateDraftManage),
        new("GET", "/api/v1/clinical/note-templates/", AuthorizationPolicies.NoteTemplateClinicalPublish),
        new("GET", "/api/v1/clinical/note-templates/versions/{versionId:guid}", AuthorizationPolicies.NoteTemplateClinicalPublish),
        new("POST", "/api/v1/clinical/note-templates/versions/{versionId:guid}/publish", AuthorizationPolicies.NoteTemplateClinicalPublish),
        new("POST", "/api/v1/clinical/note-templates/versions/{versionId:guid}/reject", AuthorizationPolicies.NoteTemplateClinicalPublish),
        new("POST", "/api/v1/clinical/note-templates/versions/{versionId:guid}/retire", AuthorizationPolicies.NoteTemplateClinicalPublish),
        new("GET", "/api/v1/note-templates/resolve", AuthorizationPolicies.NoteRead),
        new("GET", "/api/v1/note-templates/versions/{versionId:guid}", AuthorizationPolicies.NoteRead),
        new("GET", "/api/v1/note-templates/{templateId:guid}/versions", AuthorizationPolicies.NoteRead),

        // ── Intake (Intake/IntakeEndpoints.cs) ────────────────────────────────
        new("POST", "/api/v1/intake",                                             AuthorizationPolicies.IntakeWrite),
        new("POST", "/api/v1/intake/drafts/{patientId:guid}",                     AuthorizationPolicies.IntakeWrite),
        new("GET",  "/api/v1/intake/patients/eligible",                           AuthorizationPolicies.IntakeRead),
        new("GET",  "/api/v1/intake/{id:guid}",                                   AuthorizationPolicies.IntakeRead),
        new("GET",  "/api/v1/intake/patient/{patientId:guid}/draft",              AuthorizationPolicies.IntakeRead),
        new("GET",  "/api/v1/intake/patient/{patientId:guid}/latest",             AuthorizationPolicies.IntakeRead),
        new("PUT",  "/api/v1/intake/{id:guid}",                                   AuthorizationPolicies.IntakeWrite),
        new("POST", "/api/v1/intake/{id:guid}/submit",                            AuthorizationPolicies.IntakeRead),
        new("POST", "/api/v1/intake/{id:guid}/lock",                              AuthorizationPolicies.IntakeWrite),
        new("POST", "/api/v1/intake/{id:guid}/review",                            AuthorizationPolicies.ClinicalStaff),
        new("POST", "/api/v1/intake/{id:guid}/delivery/link",                     AuthorizationPolicies.IntakeWrite),
        new("POST", "/api/v1/intake/{id:guid}/delivery/send",                     AuthorizationPolicies.IntakeWrite),
        new("GET",  "/api/v1/intake/{id:guid}/delivery/status",                   AuthorizationPolicies.IntakeRead),

        new("GET", "/api/v1/intake/patient/{patientId:guid}/note/{noteId:guid}", AuthorizationPolicies.IntakeRead),

        // ── Standalone intake access (Intake/IntakeAccessEndpoints.cs) ───────
        // These endpoints are intentionally anonymous because they perform token/header validation in-handler.
        new("POST", "/api/v1/intake/access/validate-invite",                      null, IsIntentionallyAnonymous: true),
        new("POST", "/api/v1/intake/access/send-otp",                             null, IsIntentionallyAnonymous: true),
        new("POST", "/api/v1/intake/access/verify-otp",                           null, IsIntentionallyAnonymous: true),
        new("POST", "/api/v1/intake/access/validate-session",                     null, IsIntentionallyAnonymous: true),
        new("POST", "/api/v1/intake/access/revoke-session",                       null, IsIntentionallyAnonymous: true),
        new("GET",  "/api/v1/intake/access/patient/{patientId:guid}/draft",       null, IsIntentionallyAnonymous: true),
        new("GET",  "/api/v1/intake/access/patient/{patientId:guid}/latest",      null, IsIntentionallyAnonymous: true),
        new("PUT",  "/api/v1/intake/access/{id:guid}",                            null, IsIntentionallyAnonymous: true),
        new("POST", "/api/v1/intake/access/{id:guid}/submit",                     null, IsIntentionallyAnonymous: true),

        // ── Intake reference data (ReferenceData/IntakeReferenceDataEndpoints.cs) ─
        new("GET",  "/api/v1/reference-data/intake/",                             AuthorizationPolicies.IntakeRead),
        new("GET",  "/api/v1/reference-data/intake/body-parts",                   AuthorizationPolicies.IntakeRead),
        new("GET",  "/api/v1/reference-data/intake/medications",                  AuthorizationPolicies.IntakeRead),
        new("GET",  "/api/v1/reference-data/intake/pain-descriptors",             AuthorizationPolicies.IntakeRead),

        // ── Treatment taxonomy reference data (ReferenceData/TreatmentTaxonomyEndpoints.cs) ─
        new("GET",  "/api/v1/reference-data/treatment-taxonomy/",                 AuthorizationPolicies.ClinicalStaff),
        new("GET",  "/api/v1/reference-data/treatment-taxonomy/{categoryId}",     AuthorizationPolicies.ClinicalStaff),

        // ── Notes draft CRUD (Notes/NoteEndpoints.cs) ─────────────────────────
        new("GET",  "/api/v1/notes",            AuthorizationPolicies.NoteRead),
        new("GET",  "/api/v1/notes/{id:guid}",  AuthorizationPolicies.NoteRead),
        new("GET", "/api/v1/notes/{noteId:guid}/handoffs", AuthorizationPolicies.NoteWrite),
        new("POST", "/api/v1/notes/{noteId:guid}/handoffs", AuthorizationPolicies.NoteWrite),
        new("POST", "/api/v1/notes",            AuthorizationPolicies.NoteWrite),
        new("PUT",  "/api/v1/notes/{id:guid}",  AuthorizationPolicies.NoteWrite),

        // Sprint UC-Gamma: AI output acceptance gate — clinician must explicitly accept AI content
        new("POST", "/api/v1/notes/{noteId:guid}/accept-ai-suggestion", AuthorizationPolicies.NoteWrite),

        // Sprint O: Objective metrics CRUD
        new("GET",    "/api/v1/notes/{noteId:guid}/objective-metrics",             AuthorizationPolicies.NoteRead),
        new("POST",   "/api/v1/notes/{noteId:guid}/objective-metrics",             AuthorizationPolicies.NoteWrite),
        new("PUT",    "/api/v1/notes/{noteId:guid}/objective-metrics/{metricId:guid}", AuthorizationPolicies.NoteWrite),
        new("DELETE", "/api/v1/notes/{noteId:guid}/objective-metrics/{metricId:guid}", AuthorizationPolicies.NoteWrite),

        // Sprint UC-Gamma: carry-forward read endpoint — NoteRead (broader access than NoteWrite)
        new("GET",  "/api/v1/notes/carry-forward", AuthorizationPolicies.NoteRead),

        // ── Typed note workspace v2 (Notes/NoteWorkspaceV2Endpoints.cs) ──────
        new("GET", "/api/v2/notes/workspace/{patientId:guid}/{noteId:guid}/intake-seed", AuthorizationPolicies.NoteRead, AdditionalRequiredPolicy: AuthorizationPolicies.IntakeRead),
        new("GET", "/api/v2/notes/workspace/{patientId:guid}/re-evaluation-comparison", AuthorizationPolicies.NoteRead),
        new("GET",  "/api/v2/notes/workspace/{patientId:guid}/{noteId:guid}", AuthorizationPolicies.NoteRead),
        new("POST", "/api/v2/notes/workspace/", AuthorizationPolicies.NoteWrite),
        new("GET",  "/api/v2/notes/workspace/catalogs/body-regions/{bodyPart}", AuthorizationPolicies.ClinicalStaff),
        new("GET",  "/api/v2/notes/workspace/catalogs/interventions", AuthorizationPolicies.ClinicalStaff),
        new("GET",  "/api/v2/notes/workspace/lookup/icd10", AuthorizationPolicies.ClinicalStaff),
        new("GET",  "/api/v2/notes/workspace/lookup/cpt", AuthorizationPolicies.ClinicalStaff),

        // ── Compliance rule evaluation (Compliance/ComplianceEndpoints.cs) ────
        new("POST", "/api/v1/compliance/evaluate/pn-frequency/{patientId:guid}",    AuthorizationPolicies.ClinicalStaff),
        new("POST", "/api/v1/compliance/evaluate/8-minute-rule",                    AuthorizationPolicies.ClinicalStaff),
        new("POST", "/api/v1/compliance/evaluate/signature-eligible/{noteId:guid}", AuthorizationPolicies.ClinicalStaff),
        new("POST", "/api/v1/compliance/evaluate/immutability/{noteId:guid}",       AuthorizationPolicies.ClinicalStaff),
        new("GET",  "/api/v1/compliance/validate/clinical/{noteId:guid}",           AuthorizationPolicies.ClinicalStaff),

        // ── Note signatures and addendums (Compliance/ComplianceEndpoints.cs) ─
        new("POST", "/api/v1/notes/{noteId:guid}/sign",             AuthorizationPolicies.NoteWrite),
        new("POST", "/api/v1/notes/{noteId:guid}/co-sign",          AuthorizationPolicies.NoteCoSign),
        new("POST", "/api/v1/notes/{noteId:guid}/addendum",         AuthorizationPolicies.NoteWrite),
        new("GET",  "/api/v1/notes/{noteId:guid}/verify",           AuthorizationPolicies.NoteRead),
        new("GET",  "/api/v1/notes/{noteId:guid}/verify-signature", AuthorizationPolicies.NoteRead),

        // ── Sync (Sync/SyncEndpoints.cs) ──────────────────────────────────────
        new("POST", "/api/v1/sync/run",          AuthorizationPolicies.ClinicalStaff),
        new("POST", "/api/v1/sync/push",         AuthorizationPolicies.ClinicalStaff),
        new("GET",  "/api/v1/sync/pull",         AuthorizationPolicies.ClinicalStaff),
        new("GET",  "/api/v1/sync/status",       AuthorizationPolicies.ClinicalStaff),
        new("GET",  "/api/v1/sync/queue",        AuthorizationPolicies.AdminOnly),
        new("GET",  "/api/v1/sync/dead-letters", AuthorizationPolicies.AdminOnly),
        new("GET",  "/api/v1/sync/health",       AuthorizationPolicies.AdminOnly),
        new("POST", "/api/v1/sync/client/push",  AuthorizationPolicies.ClinicalStaff),
        new("GET",  "/api/v1/sync/client/pull",  AuthorizationPolicies.ClinicalStaff),

        // ── AI generation (AI/AiEndpoints.cs) ────────────────────────────────
        new("POST", "/api/v1/ai/assessment",  AuthorizationPolicies.ClinicalStaff),
        new("POST", "/api/v1/ai/plan",        AuthorizationPolicies.ClinicalStaff),
        new("POST", "/api/v1/ai/goals",       AuthorizationPolicies.ClinicalStaff),

        // ── PDF export (Pdf/PdfEndpoints.cs) ─────────────────────────────────
        new("GET",  "/api/v1/notes/{noteId:guid}/export/hierarchy", AuthorizationPolicies.NoteExport),
        new("POST", "/api/v1/notes/{noteId:guid}/export/pdf", AuthorizationPolicies.NoteExport),

        // ── Daily Treatment Note workflow (Notes/DailyNoteEndpoints.cs) ───────
        new("GET",  "/api/v1/daily-notes/patient/{patientId:guid}",        AuthorizationPolicies.NoteRead),
        new("GET",  "/api/v1/daily-notes/{noteId:guid}",                   AuthorizationPolicies.NoteRead),
        new("POST", "/api/v1/daily-notes/",                                AuthorizationPolicies.NoteWrite),
        new("POST", "/api/v1/daily-notes/generate-assessment",             AuthorizationPolicies.NoteWrite),
        new("POST", "/api/v1/daily-notes/cpt-time",                        AuthorizationPolicies.ClinicalStaff),
        new("POST", "/api/v1/daily-notes/check-medical-necessity",         AuthorizationPolicies.ClinicalStaff),
        new("GET",  "/api/v1/daily-notes/eval-carry-forward/{patientId:guid}", AuthorizationPolicies.NoteRead),

        // ── Dashboard (Dashboard/DashboardEndpoints.cs) ──────────────────────
        new("GET", "/api/v1/dashboard/alerts", AuthorizationPolicies.ClinicalStaff),
        new("GET", "/api/v1/dashboard/snapshot", AuthorizationPolicies.ClinicalStaff),
        new("GET", "/api/v1/navigation/badges", AuthorizationPolicies.PatientRead),

        // ── Appointments (Appointments/AppointmentEndpoints.cs) ──────────────
        new("GET", "/api/v1/appointments/", AuthorizationPolicies.SchedulingAccess),
        new("GET", "/api/v1/appointments/by-patient/{patientId:guid}", AuthorizationPolicies.SchedulingAccess),
        new("GET", "/api/v1/appointments/clinicians", AuthorizationPolicies.SchedulingAccess),
        new("POST", "/api/v1/appointments/", AuthorizationPolicies.AppointmentsCreate),
        new("PUT", "/api/v1/appointments/{id:guid}", AuthorizationPolicies.AppointmentsModify),
        new("PATCH", "/api/v1/appointments/{id:guid}/appointment-type", AuthorizationPolicies.AppointmentsModify),
        new("POST", "/api/v1/appointments/{id:guid}/check-in", AuthorizationPolicies.AppointmentsModify),
        new("POST", "/api/v1/appointments/{id:guid}/check-in-payment", AuthorizationPolicies.AppointmentsModify),

        // ── Diagnostics (Diagnostics/DiagnosticsEndpoints.cs) ─────────────────
        new("GET", "/diagnostics/db", AuthorizationPolicies.AdminOnly),
        new("GET", "/diagnostics/runtime", AuthorizationPolicies.AdminOnly),
        new("GET", "/diagnostics/intake-otp", AuthorizationPolicies.AdminOnly),
        new("GET", "/diagnostics/ai-faults", AuthorizationPolicies.AdminOnly),
        new("GET", "/diagnostics/development/communications", AuthorizationPolicies.AdminOnly),
        new("PUT", "/diagnostics/ai-faults", AuthorizationPolicies.AdminOnly),
        new("DELETE", "/diagnostics/ai-faults", AuthorizationPolicies.AdminOnly),

        // ── Integrations (Integrations/IntegrationEndpoints.cs) ───────────────
        new("GET",  "/api/v1/integrations/payment/configuration",                 AuthorizationPolicies.SchedulingAccess),
        new("POST", "/api/v1/integrations/payment/process",                         AuthorizationPolicies.ClinicalStaff),
        new("POST", "/api/v1/integrations/fax/send",                                AuthorizationPolicies.FaxSend),
        new("POST", "/api/v1/integrations/fax/transmissions",                       AuthorizationPolicies.FaxSend),
        new("GET",  "/api/v1/integrations/fax/transmissions",                       AuthorizationPolicies.FaxRead),
        new("GET",  "/api/v1/integrations/fax/transmissions/{id:guid}",             AuthorizationPolicies.FaxRead),
        new("POST", "/api/v1/integrations/fax/transmissions/{id:guid}/resend",      AuthorizationPolicies.FaxSend),
        new("GET",  "/api/v1/integrations/fax/inbox",                               AuthorizationPolicies.FaxRead),
        new("GET",  "/api/v1/integrations/fax/inbox/{id:guid}",                     AuthorizationPolicies.FaxRead),
        new("GET",  "/api/v1/integrations/fax/inbox/{id:guid}/content",             AuthorizationPolicies.FaxRead),
        new("POST", "/api/v1/integrations/fax/inbox/{id:guid}/assign",              AuthorizationPolicies.FaxTriage),
        new("POST", "/api/v1/integrations/fax/inbox/{id:guid}/reassign",            AuthorizationPolicies.FaxTriage),
        new("POST", "/api/v1/integrations/hep/assign",                              AuthorizationPolicies.ClinicalStaff),
        new("GET",  "/api/v1/integrations/hep/patient-launch",                      AuthorizationPolicies.PatientHepAccess),
        new("POST", "/api/v1/integrations/hep/patient-launch-ticket",               AuthorizationPolicies.PatientHepAccess),
        new("GET",  "/api/v1/integrations/hep/patient-programs",                    AuthorizationPolicies.PatientHepAccess),
        new("GET",  "/api/v1/integrations/hep/catalog/exercises",                   AuthorizationPolicies.HepAuthor),
        new("GET",  "/api/v1/integrations/hep/patients/{patientId:guid}/programs", AuthorizationPolicies.HepRead),
        new("POST", "/api/v1/integrations/hep/patients/{patientId:guid}/programs", AuthorizationPolicies.HepAuthor),
        new("PUT",  "/api/v1/integrations/hep/programs/{programId:guid}",           AuthorizationPolicies.HepAuthor),
        new("POST", "/api/v1/integrations/hep/programs/{programId:guid}/publish",  AuthorizationPolicies.HepAuthor),
        new("GET",  "/api/v1/integrations/hep/programs/{programId:guid}/tracking", AuthorizationPolicies.HepRead),
        new("POST", "/api/v1/integrations/hep/programs/{programId:guid}/clinician-launch", AuthorizationPolicies.HepAuthor),
        new("POST", "/api/v1/integrations/hep/programs/{programId:guid}/flowsheet-launch", AuthorizationPolicies.HepAuthor),
        new("GET",  "/api/v1/integrations/connections",                              AuthorizationPolicies.HepAdmin),
        new("PUT",  "/api/v1/integrations/connections/{provider}/{clinicId:guid}", AuthorizationPolicies.HepAdmin),
        new("POST", "/api/v1/integrations/connections/{provider}/{clinicId:guid}/verify", AuthorizationPolicies.HepAdmin),
        new("POST", "/api/v1/integrations/connections/{provider}/{clinicId:guid}/rotate", AuthorizationPolicies.FaxAdmin),
        new("GET",  "/api/v1/integrations/connections/{provider}/{clinicId:guid}/health", AuthorizationPolicies.HepAdmin),
        new("GET",  "/api/v1/integrations/operations/dead-letters",                    AuthorizationPolicies.HepAdmin),
        new("POST", "/api/v1/integrations/operations/dead-letters/{jobId:guid}/replay", AuthorizationPolicies.HepAdmin),
        new("GET",  "/api/v1/integrations/hep/launch/{launchToken}",                null, IsIntentionallyAnonymous: true),
        new("POST", "/api/v1/integrations/webhooks/humblefax/{connectionToken}",   null, IsIntentionallyAnonymous: true),
        new("POST", "/api/v1/integrations/mappings/{patientId:guid}",               AuthorizationPolicies.ClinicalStaff),
        new("GET",  "/api/v1/integrations/mappings/patient/{patientId:guid}",       AuthorizationPolicies.ClinicalStaff),
    ];

    // ─────────────────────────────────────────────────────────────────────────
    // Inventory entry type
    // ─────────────────────────────────────────────────────────────────────────

    private sealed record InventoryEntry(
        string Method,
        string Route,
        string? RequiredPolicy,
        bool IsIntentionallyAnonymous = false,
        bool RequiresDefaultAuthentication = false,
        string? ServiceAuthorization = null,
        string? AdditionalRequiredPolicy = null);
}
