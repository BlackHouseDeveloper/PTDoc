using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using PTDoc.Api.Settings;
using PTDoc.Application.AI;
using PTDoc.Application.Auth;
using PTDoc.Application.Communication;
using PTDoc.Application.Compliance;
using PTDoc.Application.DTOs;
using PTDoc.Application.Identity;
using PTDoc.Application.Intake;
using PTDoc.Application.Integrations;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.Pdf;
using PTDoc.Application.Services;
using PTDoc.Application.Settings;
using PTDoc.Application.Sync;
using PTDoc.Core.Communication;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Data;
using PTDoc.Infrastructure.Data.Interceptors;
using PTDoc.Infrastructure.Identity;

namespace PTDoc.Tests.Integration;

/// <summary>
/// Sprint UC-Omega: End-to-end HTTP API integration tests that validate
/// the full intake → SOAP note → compliance → sync workflow over the real
/// HTTP pipeline (WebApplicationFactory), not just at the policy-evaluation layer.
///
/// These tests address the Codex audit finding that coverage was "backend-centric
/// with no UI/HTTP binding harness." Each test hits a real HTTP endpoint using
/// the production middleware and authorization pipeline, with an in-memory
/// SQLite database and a test auth handler that injects roles via request headers.
///
/// Categories
/// ----------
/// [Category=EndToEnd]  — CI gate: ci-release-gate.yml → e2e-workflow-gate
/// </summary>
[Trait("Category", "EndToEnd")]
public sealed class EndToEndWorkflowTests : IClassFixture<PtDocApiFactory>
{
    private readonly PtDocApiFactory _factory;
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public EndToEndWorkflowTests(PtDocApiFactory factory)
    {
        _factory = factory;
    }

    [Theory]
    [InlineData(Roles.Patient)]
    [InlineData(Roles.FrontDesk)]
    [InlineData(Roles.Billing)]
    public async Task InsuranceWorkflowSave_DirectUnauthorizedRequestsAreForbidden(string role)
    {
        using var client = _factory.CreateClientWithRole(role);
        var patientId = Guid.NewGuid();
        using var create = await client.PostAsync($"/api/v1/patients/{patientId}/insurance-policies/workflow", JsonContent(new { policy = new { carrierDisplayName = "Synthetic" } }));
        using var edit = await client.PutAsync($"/api/v1/patients/{patientId}/insurance-policies/{Guid.NewGuid()}/workflow", JsonContent(new { policy = new { carrierDisplayName = "Synthetic" } }));
        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, edit.StatusCode);
    }

    // ── 401 / 403 gate tests ─────────────────────────────────────────────────

    [Theory]
    [InlineData("/auth/token")]
    [InlineData("/api/v1/auth/pin-login")]
    public async Task PrimaryPinLogin_RejectsUnsupportedShapeBeforeAuthentication(string route)
    {
        var auth = new Mock<IAuthService>();
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddScoped<IAuthService>(_ => auth.Object)));
        using var client = factory.CreateClient();
        foreach (var pin in new[] { "12345", "abcdefgh", "1234567890123", "1234567 " })
        {
            using var response = await client.PostAsync(route,
                JsonContent(new { username = "shape-test", password = pin, pin }));
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        auth.Verify(service => service.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(), It.IsAny<AuthSessionMode>()), Times.Never);
    }

    [Fact]
    public async Task Unauthenticated_Request_Returns_401()
    {
        using var client = _factory.CreateUnauthenticatedClient();

        using var response = await client.GetAsync("/api/v1/sync/status");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task LegacyTokenLogin_Success_WritesAuditWithoutCredentials()
    {
        using var client = _factory.CreateUnauthenticatedClient();
        var userId = Guid.NewGuid();
        var username = $"legacy-login-{Guid.NewGuid():N}";

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var clinic = new Clinic
            {
                Name = "Legacy Login Clinic",
                Slug = $"legacy-login-{Guid.NewGuid():N}"
            };
            db.AddRange(clinic, new User
            {
                Id = userId,
                Username = username,
                Email = $"{username}@example.com",
                PinHash = AuthService.HashPin("2468"),
                FirstName = "Legacy",
                LastName = "Login",
                Role = Roles.PT,
                ClinicId = clinic.Id,
                CreatedAt = DateTime.UtcNow,
                IsActive = true
            });
            await db.SaveChangesAsync();
        }

        using var response = await client.PostAsync("/auth/token", JsonContent(new
        {
            username,
            password = "2468"
        }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var tokens = JsonSerializer.Deserialize<TokenResponse>(
            await response.Content.ReadAsStringAsync(), JsonOpts);
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(tokens!.AccessToken);
        Assert.Equal(
            $"{username}@example.com",
            jwt.Claims.Single(claim => claim.Type == "email" || claim.Type == ClaimTypes.Email).Value);

        await using var verifyScope = _factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var audit = await verifyDb.AuditLogs.SingleAsync(log =>
            log.EventType == "LoginSuccess" &&
            log.UserId == userId);
        Assert.DoesNotContain(username, audit.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("2468", audit.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", audit.MetadataJson, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("{\"username\":null,\"password\":\"2468\"}")]
    [InlineData("{\"username\":\" \" ,\"password\":\"2468\"}")]
    [InlineData("{\"username\":\"staff\",\"password\":null}")]
    public async Task LegacyTokenLogin_BlankCredentials_ReturnUnauthorized(string payload)
    {
        using var client = _factory.CreateUnauthenticatedClient();
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/auth/token", content);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task PinChange_StepUpOmitsIdentityAndPolicyRejectionRefreshesContract()
    {
        using var client = _factory.CreateUnauthenticatedClient();
        var username = $"pin-policy-{Guid.NewGuid():N}";

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var clinic = new Clinic
            {
                Name = "PIN Policy Clinic",
                Slug = $"pin-policy-{Guid.NewGuid():N}"
            };
            var user = new User
            {
                Username = username,
                PinHash = AuthService.HashPin("12345678"),
                FirstName = "PIN",
                LastName = "Policy",
                Role = Roles.PT,
                ClinicId = clinic.Id,
                MustChangePin = true,
                CreatedAt = DateTime.UtcNow,
                IsActive = true
            };
            db.AddRange(clinic, user);
            await db.SaveChangesAsync();
            var policy = await db.ClinicSecurityPolicies.SingleAsync(item => item.ClinicId == clinic.Id);
            policy.MinimumPinLength = 10;
            await db.SaveChangesAsync();
        }

        using var loginResponse = await client.PostAsync("/api/v1/auth/pin-login", JsonContent(new
        {
            username,
            pin = "12345678"
        }));
        Assert.Equal(HttpStatusCode.Accepted, loginResponse.StatusCode);
        using var loginPayload = JsonDocument.Parse(await loginResponse.Content.ReadAsStringAsync());
        AssertJsonPropertyIsNullOrAbsent(loginPayload.RootElement, "userId");
        AssertJsonPropertyIsNullOrAbsent(loginPayload.RootElement, "username");
        AssertJsonPropertyIsNullOrAbsent(loginPayload.RootElement, "token");
        AssertJsonPropertyIsNullOrAbsent(loginPayload.RootElement, "expiresAt");
        AssertJsonPropertyIsNullOrAbsent(loginPayload.RootElement, "role");
        AssertJsonPropertyIsNullOrAbsent(loginPayload.RootElement, "clinicId");
        var challengeToken = loginPayload.RootElement.GetProperty("challengeToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(challengeToken));

        using var response = await client.PostAsync("/api/v1/auth/pin-change", JsonContent(new
        {
            challengeToken,
            newPin = "87654321"
        }));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(AuthStatus.RequiresPinChange.ToString(), payload.RootElement.GetProperty("status").GetString());
        Assert.Equal(10, payload.RootElement.GetProperty("minimumPinLength").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(payload.RootElement.GetProperty("challengeToken").GetString()));
    }

    private static void AssertJsonPropertyIsNullOrAbsent(JsonElement element, string propertyName)
    {
        Assert.False(element.TryGetProperty(propertyName, out var value)
            && value.ValueKind != JsonValueKind.Null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MfaCompletion_JwtRequiresAndCarriesVerifiedCredentialBinding(bool includeBinding)
    {
        const string binding = "test-verified-credential-generation";
        var auth = new Mock<IAuthService>();
        auth.Setup(service => service.CompleteMfaAsync(
                "verified-completion", It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>(), AuthSessionMode.IdentityOnly))
            .ReturnsAsync(new AuthResult
            {
                Status = AuthStatus.Success,
                UserId = Guid.NewGuid(),
                Username = "mfa-binding-user",
                Role = Roles.PT,
                MfaSatisfied = true,
                PinCredentialBinding = "verified-pin-generation",
                MfaCredentialBinding = includeBinding ? binding : null
            });
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddScoped<IAuthService>(_ => auth.Object)));
        // The derived host owns a separate database; the parent fixture only migrates its own.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.Database.MigrateAsync();
        }
        using var client = factory.CreateClient();

        using var response = await client.PostAsync("/auth/complete", JsonContent(new { completionToken = "verified-completion" }));

        Assert.Equal(includeBinding ? HttpStatusCode.OK : HttpStatusCode.InternalServerError, response.StatusCode);
        if (includeBinding)
        {
            using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var jwt = new JwtSecurityTokenHandler().ReadJwtToken(payload.RootElement.GetProperty("accessToken").GetString());
            Assert.Contains(jwt.Claims, claim => claim.Type == PTDocClaimTypes.MfaCredentialBinding && claim.Value == binding);
            Assert.Contains(jwt.Claims, claim => claim.Type == PTDocClaimTypes.PinCredentialBinding && claim.Value == "verified-pin-generation");
        }
    }

    [Fact]
    public async Task LegacyTokenLogin_Failure_WritesAuditWithoutCredentials()
    {
        using var client = _factory.CreateUnauthenticatedClient();
        var username = $"missing-login-{Guid.NewGuid():N}";
        int auditCountBefore;

        await using (var beforeScope = _factory.Services.CreateAsyncScope())
        {
            var beforeDb = beforeScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            auditCountBefore = await beforeDb.AuditLogs.CountAsync(log => log.EventType == "LoginFailed");
        }

        using var response = await client.PostAsync("/auth/token", JsonContent(new
        {
            username,
            password = "2468"
        }));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var auditDb = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(auditCountBefore + 1, await auditDb.AuditLogs.CountAsync(log => log.EventType == "LoginFailed"));
        var audit = await auditDb.AuditLogs
            .Where(log => log.EventType == "LoginFailed" && log.ErrorMessage == "UserNotFound")
            .OrderByDescending(log => log.TimestampUtc)
            .FirstAsync();
        Assert.DoesNotContain(username, audit.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("2468", audit.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", audit.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", audit.MetadataJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LegacyTokenLogin_InactiveAccountStateRequiresValidPin()
    {
        using var client = _factory.CreateUnauthenticatedClient();
        var username = $"inactive-login-{Guid.NewGuid():N}";
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Users.Add(new User
            {
                Id = Guid.NewGuid(),
                Username = username,
                PinHash = AuthService.HashPin("24681357"),
                FirstName = "Inactive",
                LastName = "Login",
                Role = Roles.PT,
                CreatedAt = DateTime.UtcNow,
                IsActive = false
            });
            await db.SaveChangesAsync();
        }

        using var invalidPin = await client.PostAsync("/auth/token", JsonContent(new
        {
            username,
            password = "87654321"
        }));
        using var validPin = await client.PostAsync("/auth/token", JsonContent(new
        {
            username,
            password = "24681357"
        }));

        Assert.Equal(HttpStatusCode.Unauthorized, invalidPin.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, validPin.StatusCode);
    }

    [Fact]
    public async Task LegacyTokenLogin_RequiredStepUp_ReturnsNonSuccessChallenge()
    {
        using var client = _factory.CreateUnauthenticatedClient();
        var username = $"legacy-step-up-{Guid.NewGuid():N}";

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Users.Add(new User
            {
                Id = Guid.NewGuid(),
                Username = username,
                Email = $"{username}@example.com",
                PinHash = AuthService.HashPin("24681357"),
                FirstName = "Legacy",
                LastName = "StepUp",
                Role = Roles.PT,
                CreatedAt = DateTime.UtcNow,
                IsActive = true,
                MustChangePin = true
            });
            await db.SaveChangesAsync();
        }

        using var response = await client.PostAsync("/auth/token", JsonContent(new
        {
            username,
            password = "24681357"
        }));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("RequiresPinChange", document.RootElement.GetProperty("status").GetString());
        Assert.False(string.IsNullOrWhiteSpace(
            document.RootElement.GetProperty("challengeToken").GetString()));
    }

    [Fact]
    public async Task Billing_Cannot_Write_Notes_Returns_403()
    {
        using var client = _factory.CreateClientWithRole(Roles.Billing);

        var body = JsonContent(new CreateNoteRequest
        {
            PatientId = Guid.NewGuid(),
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{}",
            CptCodesJson = "[]"
        });
        using var response = await client.PostAsync("/api/v1/notes", body);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Owner_Cannot_Write_Notes_Returns_403()
    {
        using var client = _factory.CreateClientWithRole(Roles.Owner);

        var body = JsonContent(new CreateNoteRequest
        {
            PatientId = Guid.NewGuid(),
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow
        });
        using var response = await client.PostAsync("/api/v1/notes", body);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Patient_Cannot_Access_Sync_Status_Returns_403()
    {
        // Patient role is not in ClinicalStaff policy
        using var client = _factory.CreateClientWithRole(Roles.Patient);

        using var response = await client.GetAsync("/api/v1/sync/status");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task FrontDesk_Cannot_Write_Notes_Returns_403()
    {
        using var client = _factory.CreateClientWithRole(Roles.FrontDesk);

        var body = JsonContent(new CreateNoteRequest
        {
            PatientId = Guid.NewGuid(),
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow
        });
        using var response = await client.PostAsync("/api/v1/notes", body);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Aide_Cannot_Write_Notes_Returns_403()
    {
        using var client = _factory.CreateClientWithRole(Roles.Aide);

        var body = JsonContent(new CreateNoteRequest
        {
            PatientId = Guid.NewGuid(),
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow
        });
        using var response = await client.PostAsync("/api/v1/notes", body);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // ── PTA domain guard ─────────────────────────────────────────────────────

    [Fact]
    public async Task PTA_Cannot_Create_EvalNote_Returns_403()
    {
        // PTA is NOT permitted to create Eval notes (domain guard in NoteEndpoints returns Forbid).
        using var client = _factory.CreateClientWithRole(Roles.PTA);
        var patient = await CreatePatientAsync(client);

        var body = JsonContent(new CreateNoteRequest
        {
            PatientId = patient,
            NoteType = NoteType.Evaluation,  // blocked for PTA
            DateOfService = DateTime.UtcNow,
            ContentJson = "{}",
            CptCodesJson = "[]"
        });
        using var response = await client.PostAsync("/api/v1/notes", body);

        // NoteEndpoints returns 403 Forbidden when PTA attempts a non-Daily note type
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task PTA_Can_Create_DailyNote_Returns_201()
    {
        using var client = _factory.CreateClientWithRole(Roles.PTA);
        var patientId = await CreatePatientAsync(client);

        var body = JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{}",
            CptCodesJson = "[]"
        });
        using var response = await client.PostAsync("/api/v1/notes", body);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    // ── Intake workflow ───────────────────────────────────────────────────────

    [Fact]
    public async Task Intake_Workflow_FrontDesk_Creates_PT_Reviews()
    {
        // 1. FrontDesk creates an intake form
        using var fdClient = _factory.CreateClientWithRole(Roles.FrontDesk);
        using var ptClientForCreate = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(ptClientForCreate);

        var createBody = JsonContent(new CreateIntakeRequest
        {
            PatientId = patientId,
            PainMapData = "{\"regions\":[\"knee\"]}",
            Consents = "{\"hipaaAcknowledged\":true,\"treatmentConsentAccepted\":true}",
            ResponseJson = "{}"
        });
        using var createResponse = await fdClient.PostAsync("/api/v1/intake", createBody);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var createContent = await createResponse.Content.ReadAsStringAsync();
        var intakeDoc = JsonSerializer.Deserialize<JsonDocument>(createContent, JsonOpts);
        var intakeId = intakeDoc!.RootElement.GetProperty("id").GetGuid();

        // 2. PT submits the intake (sets IsLocked=true AND SubmittedAt — required for review)
        using var ptClient = _factory.CreateClientWithRole(Roles.PT);
        using var submitResp = await ptClient.PostAsync($"/api/v1/intake/{intakeId}/submit", null);
        Assert.Equal(HttpStatusCode.OK, submitResp.StatusCode);

        // 3. PT reviews the submitted intake
        using var reviewResp = await ptClient.PostAsync($"/api/v1/intake/{intakeId}/review", null);
        Assert.Equal(HttpStatusCode.OK, reviewResp.StatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var submitAudit = await db.AuditLogs.SingleAsync(log =>
            log.EventType == "IntakeSubmitted" &&
            log.EntityType == "IntakeForm" &&
            log.EntityId == intakeId);
        Assert.Equal(TestRoleAuthHandler.GetUserIdForRole(Roles.PT), submitAudit.UserId);
        Assert.Contains(intakeId.ToString(), submitAudit.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("knee", submitAudit.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Test Patient", submitAudit.MetadataJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Intake_Billing_Cannot_Create_Returns_403()
    {
        using var billingClient = _factory.CreateClientWithRole(Roles.Billing);
        var patientId = Guid.NewGuid();

        var body = JsonContent(new CreateIntakeRequest { PatientId = patientId });
        using var response = await billingClient.PostAsync("/api/v1/intake", body);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task FrontDesk_Can_Generate_Intake_Delivery_Link_And_Read_Status()
    {
        using var ptClientForCreate = _factory.CreateClientWithRole(Roles.PT);
        using var frontDeskClient = _factory.CreateClientWithRole(Roles.FrontDesk);
        var patientId = await CreatePatientAsync(ptClientForCreate);
        var intakeId = await CreateIntakeAsync(frontDeskClient, patientId);

        using var linkResponse = await frontDeskClient.PostAsync($"/api/v1/intake/{intakeId}/delivery/link", null);
        Assert.Equal(HttpStatusCode.OK, linkResponse.StatusCode);

        var bundle = JsonSerializer.Deserialize<IntakeDeliveryBundleResponse>(
            await linkResponse.Content.ReadAsStringAsync(),
            JsonOpts);
        Assert.NotNull(bundle);
        Assert.Equal(intakeId, bundle!.IntakeId);
        Assert.Equal(patientId, bundle.PatientId);
        Assert.Contains($"/intake/{patientId:D}?mode=patient&invite=", bundle.InviteUrl, StringComparison.Ordinal);
        Assert.Contains("<svg", bundle.QrSvg, StringComparison.OrdinalIgnoreCase);

        using var statusResponse = await frontDeskClient.GetAsync($"/api/v1/intake/{intakeId}/delivery/status");
        Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);

        var status = JsonSerializer.Deserialize<IntakeDeliveryStatusResponse>(
            await statusResponse.Content.ReadAsStringAsync(),
            JsonOpts);
        Assert.NotNull(status);
        Assert.True(status!.InviteActive);
        Assert.NotNull(status.InviteExpiresAt);
        Assert.NotNull(status.LastLinkGeneratedAt);
    }

    [Fact]
    public async Task PT_Can_Send_Intake_Invite_Email()
    {
        using var ptClient = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(ptClient);
        var intakeId = await CreateIntakeAsync(ptClient, patientId);

        using var sendResponse = await ptClient.PostAsync(
            $"/api/v1/intake/{intakeId}/delivery/send",
            JsonContent(new IntakeSendInviteRequest
            {
                Channel = IntakeDeliveryChannel.Email,
                Destination = "updated.patient@example.com"
            }));
        var sendContent = await sendResponse.Content.ReadAsStringAsync();

        Assert.True(sendResponse.StatusCode == HttpStatusCode.OK, sendContent);

        var result = JsonSerializer.Deserialize<IntakeDeliverySendResult>(
            sendContent,
            JsonOpts);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(IntakeDeliveryChannel.Email, result.Channel);
        Assert.Equal("u***t@example.com", result.DestinationMasked);
        Assert.NotNull(result.SentAt);
        Assert.NotNull(result.ExpiresAt);
    }

    [Fact]
    public async Task IntakeDelivery_UnsupportedTemplateReturns422WithFieldError()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);
        var intakeId = await CreateIntakeAsync(client, patientId);

        using var response = await client.PostAsync(
            $"/api/v1/intake/{intakeId}/delivery/send",
            JsonContent(new IntakeSendInviteRequest
            {
                Channel = IntakeDeliveryChannel.Email,
                Destination = "patient@example.com",
                TemplateKey = "unsupported-template"
            }));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(payload.RootElement.GetProperty("errors").TryGetProperty("templateKey", out _));
    }

    [Fact]
    public async Task Admin_Can_Read_Intake_Delivery_Status()
    {
        using var ptClient = _factory.CreateClientWithRole(Roles.PT);
        using var adminClient = _factory.CreateClientWithRole(Roles.Admin);
        var patientId = await CreatePatientAsync(ptClient);
        var intakeId = await CreateIntakeAsync(ptClient, patientId);

        using var seedResponse = await ptClient.PostAsync($"/api/v1/intake/{intakeId}/delivery/link", null);
        Assert.Equal(HttpStatusCode.OK, seedResponse.StatusCode);

        using var statusResponse = await adminClient.GetAsync($"/api/v1/intake/{intakeId}/delivery/status");
        Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
    }

    [Fact]
    public async Task Billing_Cannot_Generate_Intake_Delivery_Link_Returns_403()
    {
        using var ptClient = _factory.CreateClientWithRole(Roles.PT);
        using var billingClient = _factory.CreateClientWithRole(Roles.Billing);
        var patientId = await CreatePatientAsync(ptClient);
        var intakeId = await CreateIntakeAsync(ptClient, patientId);

        using var response = await billingClient.PostAsync($"/api/v1/intake/{intakeId}/delivery/link", null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Standalone_Intake_Invite_Allows_Draft_Load_Update_And_Submit()
    {
        using var frontDeskClient = _factory.CreateClientWithRole(Roles.FrontDesk);
        using var ptClientForCreate = _factory.CreateClientWithRole(Roles.PT);
        using var anonymousClient = _factory.CreateUnauthenticatedClient();
        var patientId = await CreatePatientAsync(ptClientForCreate);
        var intakeId = await CreateIntakeAsync(frontDeskClient, patientId);

        using var bundleResponse = await frontDeskClient.PostAsync($"/api/v1/intake/{intakeId}/delivery/link", null);
        Assert.Equal(HttpStatusCode.OK, bundleResponse.StatusCode);

        var bundle = JsonSerializer.Deserialize<IntakeDeliveryBundleResponse>(
            await bundleResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        var inviteToken = ReadInviteToken(bundle.InviteUrl);
        var patientEmail = await GetPatientEmailAsync(patientId);

        using var validateResponse = await anonymousClient.PostAsync(
            "/api/v1/intake/access/validate-invite",
            JsonContent(new ValidateIntakeInviteRequest { InviteToken = inviteToken }));
        Assert.Equal(HttpStatusCode.OK, validateResponse.StatusCode);

        var validateContent = await validateResponse.Content.ReadAsStringAsync();
        using var validateDocument = JsonSerializer.Deserialize<JsonDocument>(validateContent, JsonOpts)!;
        Assert.False(validateDocument.RootElement.TryGetProperty("accessToken", out _));
        Assert.False(validateDocument.RootElement.TryGetProperty("patientId", out _));
        Assert.False(validateDocument.RootElement.TryGetProperty("intakeId", out _));
        var validatePayload = JsonSerializer.Deserialize<IntakeInviteValidationResponse>(
            validateContent,
            JsonOpts)!;
        Assert.True(validatePayload.IsValid);
        Assert.NotNull(validatePayload.ExpiresAt);

        using var rejectedDraftRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/intake/access/patient/{patientId}/draft");
        rejectedDraftRequest.Headers.Add(IntakeAccessHeaders.AccessToken, inviteToken);
        using var rejectedDraftResponse = await anonymousClient.SendAsync(rejectedDraftRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, rejectedDraftResponse.StatusCode);

        using var sendOtpResponse = await anonymousClient.PostAsync(
            "/api/v1/intake/access/send-otp",
            JsonContent(new SendIntakeOtpRequest
            {
                InviteToken = inviteToken,
                Contact = patientEmail,
                Channel = OtpChannel.Email
            }));
        Assert.Equal(HttpStatusCode.OK, sendOtpResponse.StatusCode);
        var sendOtpPayload = JsonSerializer.Deserialize<SendIntakeOtpResponse>(
            await sendOtpResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        Assert.True(sendOtpPayload.Success);
        Assert.Equal(32, sendOtpPayload.RequestId.Length);
        Assert.False(string.IsNullOrWhiteSpace(_factory.LastIntakeOtpCode));

        using var verifyOtpResponse = await anonymousClient.PostAsync(
            "/api/v1/intake/access/verify-otp",
            JsonContent(new VerifyIntakeOtpRequest
            {
                InviteToken = inviteToken,
                Contact = patientEmail,
                Channel = OtpChannel.Email,
                OtpCode = _factory.LastIntakeOtpCode!
            }));
        Assert.Equal(HttpStatusCode.OK, verifyOtpResponse.StatusCode);
        var accessPayload = JsonSerializer.Deserialize<IntakeInviteResult>(
            await verifyOtpResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        Assert.True(accessPayload.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(accessPayload.AccessToken));

        // A later intake must not change the record selected by an already-issued link.
        var laterIntakeId = await CreateIntakeAsync(frontDeskClient, patientId);
        Assert.NotEqual(intakeId, laterIntakeId);
        using var latestRequest = new HttpRequestMessage(HttpMethod.Get,
            $"/api/v1/intake/access/patient/{patientId}/latest");
        latestRequest.Headers.Add(IntakeAccessHeaders.AccessToken, accessPayload.AccessToken);
        using var latestResponse = await anonymousClient.SendAsync(latestRequest);
        Assert.Equal(HttpStatusCode.OK, latestResponse.StatusCode);
        var linkedLatest = JsonSerializer.Deserialize<IntakeResponse>(await latestResponse.Content.ReadAsStringAsync(), JsonOpts)!;
        Assert.Equal(intakeId, linkedLatest.Id);

        using var draftRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/v1/intake/access/patient/{patientId}/draft");
        draftRequest.Headers.Add(IntakeAccessHeaders.AccessToken, accessPayload.AccessToken);

        using var draftResponse = await anonymousClient.SendAsync(draftRequest);
        Assert.Equal(HttpStatusCode.OK, draftResponse.StatusCode);

        var draft = JsonSerializer.Deserialize<IntakeResponse>(
            await draftResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        Assert.Equal(intakeId, draft.Id);
        Assert.False(draft.Locked);

        using var updateRequest = new HttpRequestMessage(
            HttpMethod.Put,
            $"/api/v1/intake/access/{intakeId}")
        {
            Content = JsonContent(new UpdateIntakeRequest
            {
                PainMapData = """{"regions":["lumbar"]}""",
                Consents = """{"hipaaAcknowledged":true,"treatmentConsentAccepted":true,"termsOfServiceAccepted":true}""",
                ResponseJson = """{"fullName":"Patient Updated Through Invite"}""",
                TemplateVersion = "1.1"
            })
        };
        updateRequest.Headers.Add(IntakeAccessHeaders.AccessToken, accessPayload.AccessToken);

        using var updateResponse = await anonymousClient.SendAsync(updateRequest);
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        var updatedIntake = JsonSerializer.Deserialize<IntakeResponse>(await updateResponse.Content.ReadAsStringAsync(), JsonOpts)!;
        Assert.Equal(draft.TemplateVersion, updatedIntake.TemplateVersion);

        using var submitRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/intake/access/{intakeId}/submit");
        submitRequest.Headers.Add(IntakeAccessHeaders.AccessToken, accessPayload.AccessToken);

        using var submitResponse = await anonymousClient.SendAsync(submitRequest);
        Assert.Equal(HttpStatusCode.OK, submitResponse.StatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var storedIntake = await db.IntakeForms.SingleAsync(form => form.Id == intakeId);
        Assert.True(storedIntake.IsLocked);
        Assert.NotNull(storedIntake.SubmittedAt);
        Assert.Contains("lumbar", storedIntake.PainMapData, StringComparison.OrdinalIgnoreCase);
        using var submittedResponseJson = JsonDocument.Parse(storedIntake.ResponseJson);
        Assert.Equal(intakeId, submittedResponseJson.RootElement.GetProperty("intakeId").GetGuid());
        Assert.Equal(patientId, submittedResponseJson.RootElement.GetProperty("patientId").GetGuid());
        Assert.True(submittedResponseJson.RootElement.GetProperty("isLocked").GetBoolean());
        Assert.True(submittedResponseJson.RootElement.GetProperty("isSubmitted").GetBoolean());
        Assert.True(submittedResponseJson.RootElement.TryGetProperty("submittedAt", out var submittedAt));
        Assert.Equal(JsonValueKind.String, submittedAt.ValueKind);

        var submitAudit = await db.AuditLogs.SingleAsync(log =>
            log.EventType == "IntakeSubmitted" &&
            log.EntityType == "IntakeForm" &&
            log.EntityId == intakeId);
        Assert.Equal(Guid.Empty, submitAudit.UserId);
        Assert.Contains(intakeId.ToString(), submitAudit.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Patient Updated Through Invite", submitAudit.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("lumbar", submitAudit.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("test.", submitAudit.MetadataJson, StringComparison.OrdinalIgnoreCase);
    }

    // ── Note authoring → compliance workflow ─────────────────────────────────

    [Fact]
    public async Task PT_Creates_DailyNote_Returns_201_With_NoteId()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);

        var body = JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{\"subjective\":\"Patient reports improvement\"}",
            // Use proper CptCodeEntry JSON format (Code + Units + IsTimed).
            // Omit TotalMinutes to skip 8-minute rule validation in this basic workflow test.
            CptCodesJson = "[{\"code\":\"97110\",\"units\":2,\"isTimed\":true}]"
        });
        using var response = await client.PostAsync("/api/v1/notes", body);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var content = await response.Content.ReadAsStringAsync();
        var doc = JsonSerializer.Deserialize<JsonDocument>(content, JsonOpts);
        var note = doc!.RootElement.GetProperty("note");
        Assert.NotEqual(Guid.Empty, note.GetProperty("id").GetGuid());
        Assert.Equal(patientId, note.GetProperty("patientId").GetGuid());
    }

    [Fact]
    public async Task ListNotes_Returns_200_With_SeededClinicalNotes()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);

        using var createResponse = await client.PostAsync("/api/v1/notes", JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{\"subjective\":\"Patient reports improvement\"}",
            CptCodesJson = "[]"
        }));
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var createEnvelope = JsonSerializer.Deserialize<NoteOperationResponse>(
            await createResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        var noteId = createEnvelope.Note!.Id;

        using var listResponse = await client.GetAsync("/api/v1/notes?take=50");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);

        var notes = JsonSerializer.Deserialize<List<NoteListItemApiResponse>>(
            await listResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        Assert.Contains(notes, note =>
            note.Id == noteId &&
            note.PatientId == patientId &&
            note.PatientName == "Test Patient" &&
            note.NoteType == nameof(NoteType.Daily));
    }

    [Fact]
    public async Task PT_Creates_DailyNote_WithLegacySoapJson_PersistsCanonicalWorkspaceV2Content()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);

        using var response = await client.PostAsync("/api/v1/notes", JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = new DateTime(2026, 4, 15, 0, 0, 0, DateTimeKind.Utc),
            ContentJson = """
                          {
                            "subjective": "Patient reports improvement",
                            "assessment": "Responding well to treatment",
                            "plan": "Continue current plan of care"
                          }
                          """,
            CptCodesJson = "[]"
        }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var payload = JsonSerializer.Deserialize<NoteOperationResponse>(
            await response.Content.ReadAsStringAsync(),
            JsonOpts)!;
        var noteId = payload.Note!.Id;
        using var responseJson = JsonDocument.Parse(payload.Note.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, responseJson.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Patient reports improvement", responseJson.RootElement.GetProperty("subjective").GetProperty("narrativeContext").GetProperty("chiefComplaint").GetString());
        Assert.Equal("Responding well to treatment", responseJson.RootElement.GetProperty("assessment").GetProperty("assessmentNarrative").GetString());
        Assert.Equal("Continue current plan of care", responseJson.RootElement.GetProperty("plan").GetProperty("clinicalSummary").GetString());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var storedNote = await db.ClinicalNotes.SingleAsync(note => note.Id == noteId);

        using var storedJson = JsonDocument.Parse(storedNote.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, storedJson.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Patient reports improvement", storedJson.RootElement.GetProperty("subjective").GetProperty("narrativeContext").GetProperty("chiefComplaint").GetString());
        Assert.Equal("Responding well to treatment", storedJson.RootElement.GetProperty("assessment").GetProperty("assessmentNarrative").GetString());
        Assert.Equal("Continue current plan of care", storedJson.RootElement.GetProperty("plan").GetProperty("clinicalSummary").GetString());
    }

    [Fact]
    public async Task PT_Creates_DailyNote_WithWarning_Returns422UntilOverrideProvided()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);

        var body = JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{\"subjective\":\"Patient reports improvement\"}",
            TotalMinutes = 6,
            CptCodesJson = "[{\"code\":\"97110\",\"units\":1,\"minutes\":6}]"
        });

        using var response = await client.PostAsync("/api/v1/notes", body);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);

        var envelope = JsonSerializer.Deserialize<NoteOperationResponse>(
            await response.Content.ReadAsStringAsync(),
            JsonOpts)!;

        Assert.False(envelope.IsValid);
        Assert.Null(envelope.Note);
        Assert.True(envelope.RequiresOverride);
        Assert.Equal(ComplianceRuleType.EightMinuteRule, envelope.RuleType);
        Assert.True(envelope.IsOverridable);
        Assert.Single(envelope.OverrideRequirements);
        Assert.Contains(envelope.Warnings, warning => warning.Contains("8-minute threshold", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PT_Creates_DailyNote_WithOverride_PersistsOverrideLogAndAudit()
    {
        using var clinicFactory = await _factory.CreateClinicScopedFactoryAsync();
        using var client = clinicFactory.CreateClient();
        client.DefaultRequestHeaders.Add(TestRoleAuthHandler.RoleHeader, Roles.PT);
        var patientId = await CreatePatientAsync(client);

        var body = JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{\"subjective\":\"Patient reports improvement\"}",
            TotalMinutes = 6,
            CptCodesJson = "[{\"code\":\"97110\",\"units\":1,\"minutes\":6}]",
            Override = new OverrideSubmission
            {
                RuleType = ComplianceRuleType.EightMinuteRule,
                Reason = "Clinical judgment supports additional unit"
            }
        });

        using var response = await client.PostAsync("/api/v1/notes", body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var envelope = JsonSerializer.Deserialize<NoteOperationResponse>(
            await response.Content.ReadAsStringAsync(),
            JsonOpts)!;

        Assert.True(envelope.IsValid);
        Assert.NotNull(envelope.Note);
        Assert.False(envelope.RequiresOverride);
        Assert.Contains(envelope.Warnings, warning => warning.Contains("8-minute threshold", StringComparison.OrdinalIgnoreCase));

        await using var scope = clinicFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var noteId = envelope.Note!.Id;

        Assert.Equal(PtDocApiFactory.AuthorizationClinicId,
            (await db.ClinicalNotes.SingleAsync(note => note.Id == noteId)).ClinicId);
        var overrideLog = await db.RuleOverrides.SingleAsync(row => row.NoteId == noteId);
        Assert.Equal("EightMinuteRule", overrideLog.RuleName);
        Assert.Equal("Clinical judgment supports additional unit", overrideLog.Justification);
        Assert.Equal(TestRoleAuthHandler.GetUserIdForRole(Roles.PT), overrideLog.UserId);

        var audit = await db.AuditLogs.SingleAsync(log => log.EventType == "OVERRIDE_APPLIED" && log.EntityId == noteId);
        Assert.Equal(TestRoleAuthHandler.GetUserIdForRole(Roles.PT), audit.UserId);
        Assert.Contains("\"ruleType\":\"EightMinuteRule\"", audit.MetadataJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"reason\":", audit.MetadataJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PT_Creates_DailyNote_WhenProgressNoteRequired_Returns422_WithStructuredEnvelope()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var patient = await db.Patients.FirstAsync(p => p.Id == patientId);
            patient.PayerInfoJson = """{"PayerType":"Medicare"}""";

            db.ClinicalNotes.Add(new ClinicalNote
            {
                Id = Guid.NewGuid(),
                PatientId = patientId,
                NoteType = NoteType.Evaluation,
                DateOfService = new DateTime(2026, 3, 1),
                SignatureHash = "signed",
                SignedUtc = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc),
                LastModifiedUtc = DateTime.UtcNow
            });

            for (var index = 0; index < 10; index++)
            {
                db.ClinicalNotes.Add(new ClinicalNote
                {
                    Id = Guid.NewGuid(),
                    PatientId = patientId,
                    NoteType = NoteType.Daily,
                    DateOfService = new DateTime(2026, 3, 2).AddDays(index),
                    LastModifiedUtc = DateTime.UtcNow
                });
            }

            await db.SaveChangesAsync();
        }

        var body = JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = new DateTime(2026, 4, 3),
            ContentJson = "{\"subjective\":\"Patient reports improvement\"}",
            CptCodesJson = "[]"
        });

        using var response = await client.PostAsync("/api/v1/notes", body);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);

        var envelope = JsonSerializer.Deserialize<NoteOperationResponse>(
            await response.Content.ReadAsStringAsync(),
            JsonOpts)!;

        Assert.False(envelope.IsValid);
        Assert.Null(envelope.Note);
        Assert.Equal(ComplianceRuleType.ProgressNoteRequired, envelope.RuleType);
        Assert.False(envelope.IsOverridable);
        Assert.Contains(envelope.Errors, error => error.Contains("Progress Note required", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PT_Updates_DailyNote_WithLegacySoapJson_PersistsCanonicalWorkspaceV2Content()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);

        using var createResponse = await client.PostAsync("/api/v1/notes", JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = new DateTime(2026, 4, 16, 0, 0, 0, DateTimeKind.Utc),
            ContentJson = CreateWorkspaceNoteContentWithDiagnosis(NoteType.Daily),
            CptCodesJson = "[]"
        }));
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var created = JsonSerializer.Deserialize<NoteOperationResponse>(
            await createResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        var noteId = created.Note!.Id;

        using var updateResponse = await client.PutAsync(
            $"/api/v1/notes/{noteId}",
            JsonContent(new UpdateNoteRequest
            {
                ContentJson = """
                              {
                                "subjective": "Symptoms improving since last visit",
                                "objective": "Gait is less antalgic",
                                "plan": "Advance exercise challenge next session"
                              }
                              """
            }));

        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);

        var envelope = JsonSerializer.Deserialize<NoteOperationResponse>(
            await updateResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        using var responseJson = JsonDocument.Parse(envelope.Note!.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, responseJson.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Symptoms improving since last visit", responseJson.RootElement.GetProperty("subjective").GetProperty("narrativeContext").GetProperty("chiefComplaint").GetString());
        Assert.Equal("Gait is less antalgic", responseJson.RootElement.GetProperty("objective").GetProperty("clinicalObservationNotes").GetString());
        Assert.Equal("Advance exercise challenge next session", responseJson.RootElement.GetProperty("plan").GetProperty("clinicalSummary").GetString());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var storedNote = await db.ClinicalNotes.SingleAsync(note => note.Id == noteId);

        using var storedJson = JsonDocument.Parse(storedNote.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, storedJson.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Symptoms improving since last visit", storedJson.RootElement.GetProperty("subjective").GetProperty("narrativeContext").GetProperty("chiefComplaint").GetString());
        Assert.Equal("Gait is less antalgic", storedJson.RootElement.GetProperty("objective").GetProperty("clinicalObservationNotes").GetString());
        Assert.Equal("Advance exercise challenge next session", storedJson.RootElement.GetProperty("plan").GetProperty("clinicalSummary").GetString());

        var noteCreatedAudit = await db.AuditLogs.SingleAsync(log =>
            log.EventType == "NoteCreated" &&
            log.EntityType == "ClinicalNote" &&
            log.EntityId == noteId);
        Assert.Contains(noteId.ToString(), noteCreatedAudit.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Symptoms improving", noteCreatedAudit.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Test Patient", noteCreatedAudit.MetadataJson, StringComparison.OrdinalIgnoreCase);

        var noteEditedAudit = await db.AuditLogs.SingleAsync(log =>
            log.EventType == "NoteEdited" &&
            log.EntityType == "ClinicalNote" &&
            log.EntityId == noteId);
        Assert.Contains(noteId.ToString(), noteEditedAudit.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Symptoms improving", noteEditedAudit.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Test Patient", noteEditedAudit.MetadataJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PT_Update_Without_ContentJson_Backfills_Recognized_Legacy_Note_To_WorkspaceV2()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);
        var noteId = Guid.NewGuid();
        var updatedDateOfService = new DateTime(2026, 4, 18, 0, 0, 0, DateTimeKind.Utc);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ClinicalNotes.Add(new ClinicalNote
            {
                Id = noteId,
                PatientId = patientId,
                NoteType = NoteType.Daily,
                DateOfService = new DateTime(2026, 4, 17, 0, 0, 0, DateTimeKind.Utc),
                ContentJson = """{"subjective":"Legacy update without content body"}""",
                LastModifiedUtc = DateTime.UtcNow,
                NoteStatus = NoteStatus.Draft
            });
            await db.SaveChangesAsync();
        }

        using var updateResponse = await client.PutAsync(
            $"/api/v1/notes/{noteId}",
            JsonContent(new UpdateNoteRequest
            {
                DateOfService = updatedDateOfService
            }));
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);

        var envelope = JsonSerializer.Deserialize<NoteOperationResponse>(
            await updateResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        using var responseJson = JsonDocument.Parse(envelope.Note!.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, responseJson.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Legacy update without content body", responseJson.RootElement.GetProperty("subjective").GetProperty("narrativeContext").GetProperty("chiefComplaint").GetString());

        await using var verifyScope = _factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var storedNote = await verifyDb.ClinicalNotes.SingleAsync(note => note.Id == noteId);
        Assert.Equal(updatedDateOfService, storedNote.DateOfService);
        using var storedJson = JsonDocument.Parse(storedNote.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, storedJson.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Legacy update without content body", storedJson.RootElement.GetProperty("subjective").GetProperty("narrativeContext").GetProperty("chiefComplaint").GetString());
    }

    [Fact]
    public async Task PT_Generic_Note_Reads_Return_CanonicalWorkspaceV2Content_For_Legacy_Stored_Notes()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);
        var noteId = Guid.NewGuid();
        var addendumId = Guid.NewGuid();

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ClinicalNotes.Add(new ClinicalNote
            {
                Id = noteId,
                PatientId = patientId,
                NoteType = NoteType.ProgressNote,
                DateOfService = new DateTime(2026, 4, 16, 0, 0, 0, DateTimeKind.Utc),
                ContentJson = """{"subjective":"Legacy read path complaint"}""",
                LastModifiedUtc = DateTime.UtcNow,
                NoteStatus = NoteStatus.Draft
            });
            db.ClinicalNotes.Add(new ClinicalNote
            {
                Id = addendumId,
                PatientId = patientId,
                ParentNoteId = noteId,
                IsAddendum = true,
                NoteType = NoteType.ProgressNote,
                DateOfService = new DateTime(2026, 4, 16, 0, 0, 0, DateTimeKind.Utc),
                ContentJson = """{"assessment":"Legacy linked addendum finding"}""",
                LastModifiedUtc = DateTime.UtcNow,
                NoteStatus = NoteStatus.Draft
            });
            await db.SaveChangesAsync();
        }

        using var detailResponse = await client.GetAsync($"/api/v1/notes/{noteId}");
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        var detail = JsonSerializer.Deserialize<NoteDetailResponse>(
            await detailResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;

        using var detailContent = JsonDocument.Parse(detail.Note!.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, detailContent.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Legacy read path complaint", detailContent.RootElement.GetProperty("subjective").GetProperty("narrativeContext").GetProperty("chiefComplaint").GetString());
        var detailAddendum = Assert.Single(detail.Addendums);
        Assert.Equal(addendumId, detailAddendum.Id);
        using var detailAddendumContent = JsonDocument.Parse(detailAddendum.Content);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, detailAddendumContent.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(
            "Legacy linked addendum finding",
            detailAddendumContent.RootElement.GetProperty("assessment").GetProperty("assessmentNarrative").GetString());

        using var batchResponse = await client.PostAsync(
            "/api/v1/notes/batch-read",
            JsonContent(new BatchNoteReadRequest { NoteIds = [noteId] }));
        Assert.Equal(HttpStatusCode.OK, batchResponse.StatusCode);
        var batch = JsonSerializer.Deserialize<IReadOnlyList<NoteDetailResponse>>(
            await batchResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;

        var batchDetail = Assert.Single(batch);
        using var batchContent = JsonDocument.Parse(batchDetail.Note!.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, batchContent.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Legacy read path complaint", batchContent.RootElement.GetProperty("subjective").GetProperty("narrativeContext").GetProperty("chiefComplaint").GetString());
    }

    [Fact]
    public async Task PT_Generic_Note_Reads_Return_CanonicalWorkspaceV2DryNeedlingContent_For_Legacy_Stored_Notes()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);
        var noteId = Guid.NewGuid();

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ClinicalNotes.Add(new ClinicalNote
            {
                Id = noteId,
                PatientId = patientId,
                NoteType = NoteType.Daily,
                DateOfService = new DateTime(2026, 4, 17, 0, 0, 0, DateTimeKind.Utc),
                ContentJson = """
                              {
                                "workspaceNoteType": "Dry Needling Note",
                                "dryNeedling": {
                                  "dateOfTreatment": "2026-04-17T00:00:00Z",
                                  "location": "Upper trapezius",
                                  "needlingType": "Deep dry needling",
                                  "painBefore": 6,
                                  "painAfter": 2,
                                  "responseDescription": "Improved cervical rotation",
                                  "additionalNotes": "No adverse response"
                                }
                              }
                              """,
                LastModifiedUtc = DateTime.UtcNow,
                NoteStatus = NoteStatus.Draft
            });
            await db.SaveChangesAsync();
        }

        using var detailResponse = await client.GetAsync($"/api/v1/notes/{noteId}");
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        var detail = JsonSerializer.Deserialize<NoteDetailResponse>(
            await detailResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;

        using var detailContent = JsonDocument.Parse(detail.Note!.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, detailContent.RootElement.GetProperty("schemaVersion").GetInt32());
        var dryNeedling = detailContent.RootElement.GetProperty("dryNeedling");
        Assert.Equal("Upper trapezius", dryNeedling.GetProperty("location").GetString());
        Assert.Equal("Deep dry needling", dryNeedling.GetProperty("needlingType").GetString());
        Assert.Equal(6, dryNeedling.GetProperty("painBefore").GetInt32());
        Assert.Equal(2, dryNeedling.GetProperty("painAfter").GetInt32());
        Assert.Equal("Improved cervical rotation", dryNeedling.GetProperty("responseDescription").GetString());
    }

    [Fact]
    public async Task PT_Note_Detail_Returns_Linked_Text_Addendum_As_Text_Content()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);
        var noteId = Guid.NewGuid();
        var addendumId = Guid.NewGuid();

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ClinicalNotes.Add(new ClinicalNote
            {
                Id = noteId,
                PatientId = patientId,
                NoteType = NoteType.ProgressNote,
                DateOfService = new DateTime(2026, 4, 17, 0, 0, 0, DateTimeKind.Utc),
                ContentJson = """{"assessment":"Primary note"}""",
                LastModifiedUtc = DateTime.UtcNow,
                NoteStatus = NoteStatus.Signed,
                SignatureHash = "signed-note-hash"
            });
            db.ClinicalNotes.Add(new ClinicalNote
            {
                Id = addendumId,
                PatientId = patientId,
                ParentNoteId = noteId,
                IsAddendum = true,
                NoteType = NoteType.ProgressNote,
                DateOfService = new DateTime(2026, 4, 17, 0, 0, 0, DateTimeKind.Utc),
                ContentJson = JsonSerializer.Serialize("Plain text addendum"),
                LastModifiedUtc = DateTime.UtcNow,
                NoteStatus = NoteStatus.Draft
            });
            await db.SaveChangesAsync();
        }

        using var detailResponse = await client.GetAsync($"/api/v1/notes/{noteId}");
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);

        var detail = JsonSerializer.Deserialize<NoteDetailResponse>(
            await detailResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;

        var addendum = Assert.Single(detail.Addendums);
        Assert.False(addendum.IsLegacy);
        Assert.Equal("text", addendum.ContentFormat);
        Assert.Equal("Plain text addendum", addendum.Content);
    }

    [Fact]
    public async Task PT_Patient_Note_List_Returns_CanonicalWorkspaceV2Content_For_Legacy_Stored_Notes()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);
        var noteId = Guid.NewGuid();

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ClinicalNotes.Add(new ClinicalNote
            {
                Id = noteId,
                PatientId = patientId,
                NoteType = NoteType.Daily,
                DateOfService = new DateTime(2026, 4, 17, 0, 0, 0, DateTimeKind.Utc),
                ContentJson = """{"subjective":"Legacy patient note list complaint"}""",
                LastModifiedUtc = DateTime.UtcNow,
                NoteStatus = NoteStatus.Draft
            });
            await db.SaveChangesAsync();
        }

        using var response = await client.GetAsync($"/api/v1/patients/{patientId}/notes");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var notes = JsonSerializer.Deserialize<IReadOnlyList<NoteResponse>>(
            await response.Content.ReadAsStringAsync(),
            JsonOpts)!;

        var note = Assert.Single(notes, entry => entry.Id == noteId);
        using var content = JsonDocument.Parse(note.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, content.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Legacy patient note list complaint", content.RootElement.GetProperty("subjective").GetProperty("narrativeContext").GetProperty("chiefComplaint").GetString());
    }

    [Fact]
    public async Task PT_Posts_HardStopOverride_Returns422AndLogsAudit()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);

        using var createResponse = await client.PostAsync("/api/v1/notes", JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{\"subjective\":\"Stable\"}",
            CptCodesJson = "[]"
        }));
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var created = JsonSerializer.Deserialize<NoteOperationResponse>(
            await createResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        var noteId = created.Note!.Id;

        using var overrideResponse = await client.PostAsync(
            $"/api/v1/notes/{noteId}/override",
            JsonContent(new OverrideSubmission
            {
                RuleType = ComplianceRuleType.ProgressNoteRequired,
                Reason = "Attempted hard-stop override"
            }));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, overrideResponse.StatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var audit = await db.AuditLogs.SingleAsync(log => log.EventType == "HARD_STOP_TRIGGERED" && log.EntityId == noteId);
        Assert.Equal(TestRoleAuthHandler.GetUserIdForRole(Roles.PT), audit.UserId);
        Assert.False(audit.Success);
        Assert.Contains("\"ruleType\":\"ProgressNoteRequired\"", audit.MetadataJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PT_Creates_Note_Then_Signs_Successfully()
    {
        using var clinicFactory = await _factory.CreateClinicScopedFactoryAsync();
        using var client = clinicFactory.CreateClient();
        client.DefaultRequestHeaders.Add(TestRoleAuthHandler.RoleHeader, Roles.PT);
        var patientId = await CreatePatientAsync(client);

        // Use a valid Daily note in the PT's clinic to exercise signing authorization.
        var createBody = JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = CreateWorkspaceNoteContentWithDiagnosis(NoteType.Daily),
            CptCodesJson = "[]"
        });
        using var createResp = await client.PostAsync("/api/v1/notes", createBody);
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);

        var createContent = await createResp.Content.ReadAsStringAsync();
        var noteDoc = JsonSerializer.Deserialize<JsonDocument>(createContent, JsonOpts);
        var noteId = noteDoc!.RootElement.GetProperty("note").GetProperty("id").GetGuid();

        await using (var scope = clinicFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(PtDocApiFactory.AuthorizationClinicId,
                (await db.Patients.SingleAsync(patient => patient.Id == patientId)).ClinicId);
            Assert.Equal(PtDocApiFactory.AuthorizationClinicId,
                (await db.ClinicalNotes.SingleAsync(note => note.Id == noteId)).ClinicId);
        }

        // Sign note — Daily notes have no blocking compliance violations, so expect 200 OK.
        using var signResp = await client.PostAsync(
            $"/api/v1/notes/{noteId}/sign",
            JsonContent(new { consentAccepted = true, intentConfirmed = true }));
        Assert.Equal(HttpStatusCode.OK, signResp.StatusCode);
    }

    [Fact]
    public async Task PT_Can_Verify_Signed_Note_Using_Both_Verify_Routes()
    {
        using var clinicFactory = await _factory.CreateClinicScopedFactoryAsync();
        using var client = clinicFactory.CreateClient();
        client.DefaultRequestHeaders.Add(TestRoleAuthHandler.RoleHeader, Roles.PT);
        var patientId = await CreatePatientAsync(client);

        using var createResp = await client.PostAsync("/api/v1/notes", JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = CreateWorkspaceNoteContentWithDiagnosis(NoteType.Daily),
            CptCodesJson = "[]"
        }));
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);

        var createContent = await createResp.Content.ReadAsStringAsync();
        var createDoc = JsonSerializer.Deserialize<JsonDocument>(createContent, JsonOpts);
        var noteId = createDoc!.RootElement.GetProperty("note").GetProperty("id").GetGuid();

        using var signResp = await client.PostAsync(
            $"/api/v1/notes/{noteId}/sign",
            JsonContent(new { consentAccepted = true, intentConfirmed = true }));
        Assert.Equal(HttpStatusCode.OK, signResp.StatusCode);

        using var verifyResp = await client.GetAsync($"/api/v1/notes/{noteId}/verify");
        Assert.Equal(HttpStatusCode.OK, verifyResp.StatusCode);
        var verifyDoc = JsonSerializer.Deserialize<JsonDocument>(await verifyResp.Content.ReadAsStringAsync(), JsonOpts);
        Assert.True(verifyDoc!.RootElement.GetProperty("isValid").GetBoolean());
        Assert.Equal("Verified", verifyDoc.RootElement.GetProperty("message").GetString());

        using var verifyAliasResp = await client.GetAsync($"/api/v1/notes/{noteId}/verify-signature");
        Assert.Equal(HttpStatusCode.OK, verifyAliasResp.StatusCode);
        var verifyAliasDoc = JsonSerializer.Deserialize<JsonDocument>(await verifyAliasResp.Content.ReadAsStringAsync(), JsonOpts);
        Assert.True(verifyAliasDoc!.RootElement.GetProperty("isValid").GetBoolean());
        Assert.Equal("Verified", verifyAliasDoc.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public async Task PT_Cannot_Update_Signed_Note_And_Response_Points_To_Addendum()
    {
        using var clinicFactory = await _factory.CreateClinicScopedFactoryAsync();
        using var client = clinicFactory.CreateClient();
        client.DefaultRequestHeaders.Add(TestRoleAuthHandler.RoleHeader, Roles.PT);
        var patientId = await CreatePatientAsync(client);

        using var createResponse = await client.PostAsync("/api/v1/notes", JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = CreateWorkspaceNoteContentWithDiagnosis(NoteType.Daily),
            CptCodesJson = "[]"
        }));
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var created = JsonSerializer.Deserialize<NoteOperationResponse>(
            await createResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        var noteId = created.Note!.Id;

        using var signResponse = await client.PostAsync(
            $"/api/v1/notes/{noteId}/sign",
            JsonContent(new { consentAccepted = true, intentConfirmed = true }));
        Assert.Equal(HttpStatusCode.OK, signResponse.StatusCode);

        using var updateResponse = await client.PutAsync(
            $"/api/v1/notes/{noteId}",
            JsonContent(new UpdateNoteRequest
            {
                ContentJson = """{"assessment":"Edited after signature"}"""
            }));

        Assert.Equal(HttpStatusCode.Conflict, updateResponse.StatusCode);
        var errorJson = await updateResponse.Content.ReadAsStringAsync();
        Assert.Contains("Signed notes cannot be modified", errorJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("addendum", errorJson, StringComparison.OrdinalIgnoreCase);

        await using var scope = clinicFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var stored = await db.ClinicalNotes.AsNoTracking().SingleAsync(note => note.Id == noteId);
        Assert.Equal(NoteStatus.Signed, stored.NoteStatus);
        Assert.DoesNotContain("Edited after signature", stored.ContentJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PT_Creates_Structured_Addendum_And_Stored_Content_Is_CanonicalWorkspaceV2()
    {
        using var clinicFactory = await _factory.CreateClinicScopedFactoryAsync();
        using var client = clinicFactory.CreateClient();
        client.DefaultRequestHeaders.Add(TestRoleAuthHandler.RoleHeader, Roles.PT);
        var patientId = await CreatePatientAsync(client);

        using var createResp = await client.PostAsync("/api/v1/notes", JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = new DateTime(2026, 4, 17, 0, 0, 0, DateTimeKind.Utc),
            ContentJson = CreateWorkspaceNoteContentWithDiagnosis(NoteType.Daily),
            CptCodesJson = "[]"
        }));
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);

        var createDoc = JsonSerializer.Deserialize<JsonDocument>(
            await createResp.Content.ReadAsStringAsync(),
            JsonOpts);
        var noteId = createDoc!.RootElement.GetProperty("note").GetProperty("id").GetGuid();

        using var signResp = await client.PostAsync(
            $"/api/v1/notes/{noteId}/sign",
            JsonContent(new { consentAccepted = true, intentConfirmed = true }));
        Assert.Equal(HttpStatusCode.OK, signResp.StatusCode);

        using var addendumResp = await client.PostAsync(
            $"/api/v1/notes/{noteId}/addendum",
            JsonContent(new
            {
                content = new
                {
                    assessment = "Legacy structured addendum finding"
                }
            }));
        Assert.Equal(HttpStatusCode.OK, addendumResp.StatusCode);

        var addendumDoc = JsonSerializer.Deserialize<JsonDocument>(
            await addendumResp.Content.ReadAsStringAsync(),
            JsonOpts);
        var addendumId = addendumDoc!.RootElement.GetProperty("addendumId").GetGuid();

        await using var scope = clinicFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var addendum = await db.ClinicalNotes.SingleAsync(note => note.Id == addendumId);
        using var storedJson = JsonDocument.Parse(addendum.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, storedJson.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(
            "Legacy structured addendum finding",
            storedJson.RootElement.GetProperty("assessment").GetProperty("assessmentNarrative").GetString());
    }

    [Fact]
    public async Task PT_Daily_Helper_MedicalNecessity_Accepts_CanonicalWorkspaceV2_Payload()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);

        var payload = new NoteWorkspaceV2Payload
        {
            NoteType = NoteType.Daily,
            Subjective = new WorkspaceSubjectiveV2
            {
                CurrentPainScore = 3,
                FunctionalLimitations =
                [
                    new FunctionalLimitationEntryV2
                    {
                        Description = "Stairs"
                    }
                ]
            },
            Objective = new WorkspaceObjectiveV2
            {
                Metrics =
                [
                    new ObjectiveMetricInputV2
                    {
                        Name = "ROM",
                        BodyPart = BodyPart.Knee,
                        MetricType = MetricType.ROM,
                        Value = "110"
                    }
                ]
            },
            Assessment = new WorkspaceAssessmentV2
            {
                AssessmentNarrative = "Patient tolerated treatment well."
            },
            Plan = new WorkspacePlanV2
            {
                TreatmentFocuses = ["gait training"],
                SelectedCptCodes =
                [
                    new PlannedCptCodeV2
                    {
                        Code = "97110",
                        Units = 1,
                        Minutes = 15
                    }
                ],
                GeneralInterventions =
                [
                    new GeneralInterventionEntryV2
                    {
                        Name = "Strength"
                    }
                ],
                FollowUpInstructions = "Continue plan next visit."
            }
        };

        using var response = await client.PostAsync(
            "/api/v1/daily-notes/check-medical-necessity",
            JsonContent(payload));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var result = JsonSerializer.Deserialize<MedicalNecessityCheckResult>(
            await response.Content.ReadAsStringAsync(),
            JsonOpts)!;
        Assert.False(result.Passes);
        Assert.DoesNotContain(result.MissingElements, m => m.Contains("Functional deficits", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.MissingElements, m => m.Contains("Clinical reasoning", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.MissingElements, m => m.Contains("Goal connection", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Warnings, m => m.Contains("No CPT codes", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.MissingElements, m => m.Contains("Skilled cueing", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PT_DailyNote_SaveEndpoint_Accepts_CanonicalWorkspaceV2_Content()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);

        using var response = await client.PostAsync(
            "/api/v1/daily-notes/",
            JsonContent(new
            {
                patientId,
                dateOfService = new DateTime(2026, 4, 19, 0, 0, 0, DateTimeKind.Utc),
                content = new NoteWorkspaceV2Payload
                {
                    NoteType = NoteType.Daily,
                    Subjective = new WorkspaceSubjectiveV2
                    {
                        CurrentPainScore = 4,
                        FunctionalLimitations =
                        [
                            new FunctionalLimitationEntryV2
                            {
                                Description = "Walking more than 10 minutes"
                            }
                        ]
                    },
                    Assessment = new WorkspaceAssessmentV2
                    {
                        AssessmentNarrative = "Patient tolerated treatment well."
                    },
                    Plan = new WorkspacePlanV2
                    {
                        TreatmentFocuses = ["gait training"]
                    }
                }
            }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var saveResponse = JsonSerializer.Deserialize<DailyNoteSaveResponse>(
            await response.Content.ReadAsStringAsync(),
            JsonOpts)!;
        Assert.True(saveResponse.IsValid);
        Assert.NotNull(saveResponse.DailyNote);
        Assert.Equal(4, saveResponse.DailyNote!.Content.CurrentPainScore);
        Assert.Contains(saveResponse.DailyNote.Content.LimitedActivities, activity => activity.ActivityName == "Walking more than 10 minutes");
        Assert.Contains("gait training", saveResponse.DailyNote.Content.FocusedActivities);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var storedNote = await db.ClinicalNotes.SingleAsync(note => note.Id == saveResponse.DailyNote.NoteId);
        using var storedJson = JsonDocument.Parse(storedNote.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, storedJson.RootElement.GetProperty("schemaVersion").GetInt32());
    }

    [Fact]
    public async Task Billing_Cannot_Sign_Note_Returns_403()
    {
        using var client = _factory.CreateClientWithRole(Roles.Billing);

        using var signResp = await client.PostAsync(
            $"/api/v1/notes/{Guid.NewGuid()}/sign",
            JsonContent(new { consentAccepted = true, intentConfirmed = true }));

        Assert.Equal(HttpStatusCode.Forbidden, signResp.StatusCode);
    }

    [Fact]
    public async Task PTA_Cannot_CoSign_Note_Returns_403()
    {
        // Co-sign is PT-only (NoteCoSign policy).
        using var client = _factory.CreateClientWithRole(Roles.PTA);

        using var coSignResp = await client.PostAsync(
            $"/api/v1/notes/{Guid.NewGuid()}/co-sign",
            JsonContent(new { consentAccepted = true, intentConfirmed = true }));

        Assert.Equal(HttpStatusCode.Forbidden, coSignResp.StatusCode);
    }

    // ── Sync scope tests ─────────────────────────────────────────────────────

    [Fact]
    public async Task PT_Can_Access_Sync_Status_Returns_200()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);

        using var response = await client.GetAsync("/api/v1/sync/status");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Admin_Can_Access_Sync_Queue_And_Health_Return_200()
    {
        using var client = _factory.CreateClientWithRole(Roles.Admin);

        using var queueResponse = await client.GetAsync("/api/v1/sync/queue");
        using var healthResponse = await client.GetAsync("/api/v1/sync/health");

        Assert.Equal(HttpStatusCode.OK, queueResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, healthResponse.StatusCode);
    }

    [Fact]
    public async Task PT_Cannot_Access_Sync_Queue_Or_Health_Returns_403()
    {
        // Sync inspection endpoints are restricted to AdminOnly (Admin, Owner).
        using var client = _factory.CreateClientWithRole(Roles.PT);

        using var queueResponse = await client.GetAsync("/api/v1/sync/queue");
        using var healthResponse = await client.GetAsync("/api/v1/sync/health");
        using var deadLettersResponse = await client.GetAsync("/api/v1/sync/dead-letters");

        Assert.Equal(HttpStatusCode.Forbidden, queueResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, healthResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, deadLettersResponse.StatusCode);
    }

    [Fact]
    public async Task Billing_Cannot_Access_Sync_Returns_403()
    {
        // Billing is NOT in ClinicalStaff policy.
        using var client = _factory.CreateClientWithRole(Roles.Billing);

        using var response = await client.GetAsync("/api/v1/sync/status");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task FrontDesk_Cannot_Access_Sync_Returns_403()
    {
        using var client = _factory.CreateClientWithRole(Roles.FrontDesk);

        using var response = await client.GetAsync("/api/v1/sync/status");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Billing_Cannot_Access_Sync_Queue_Returns_403()
    {
        using var client = _factory.CreateClientWithRole(Roles.Billing);

        using var response = await client.GetAsync("/api/v1/sync/queue");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // ── Export / PDF ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Owner_Cannot_Export_Note_Returns_403()
    {
        // Owner is read-only and cannot trigger PDF export.
        using var client = _factory.CreateClientWithRole(Roles.Owner);

        using var response = await client.PostAsync($"/api/v1/notes/{Guid.NewGuid()}/export/pdf", null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Billing_Cannot_Export_Note_Returns_403()
    {
        using var client = _factory.CreateClientWithRole(Roles.Billing);

        using var response = await client.PostAsync($"/api/v1/notes/{Guid.NewGuid()}/export/pdf", null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Billing_ExportPreviewTarget_Indicates_CannotDownloadPdf()
    {
        using var authoringClient = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(authoringClient);

        using var createResponse = await authoringClient.PostAsync("/api/v1/notes", JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = CreateWorkspaceNoteContentWithDiagnosis(NoteType.Daily),
            CptCodesJson = "[]"
        }));
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        using var billingClient = _factory.CreateClientWithRole(Roles.Billing);
        using var previewResponse = await billingClient.PostAsync(
            "/api/v1/notes/export/preview-target",
            JsonContent(new ExportPreviewTargetRequest
            {
                PatientIds = [patientId],
                NoteTypeFilters = ["daily-note"]
            }));

        Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
        var payload = JsonSerializer.Deserialize<ExportPreviewTargetResponse>(
            await previewResponse.Content.ReadAsStringAsync(),
            JsonOpts);
        Assert.NotNull(payload);
        Assert.False(payload!.CanDownloadPdf);
        Assert.Contains("does not have permission", payload.UnavailableReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExportPreviewTarget_DailyFilter_ReturnsDailyNote()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);
        var dailyNoteId = await CreateNoteAsync(
            client,
            patientId,
            NoteType.Daily,
            DateTime.UtcNow.AddDays(-2));
        await CreateNoteAsync(
            client,
            patientId,
            NoteType.ProgressNote,
            DateTime.UtcNow);

        using var previewResponse = await client.PostAsync(
            "/api/v1/notes/export/preview-target",
            JsonContent(new ExportPreviewTargetRequest
            {
                PatientIds = [patientId],
                NoteTypeFilters = ["daily-note"]
            }));

        Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
        var payload = await ReadJsonAsync<ExportPreviewTargetResponse>(previewResponse);
        Assert.Equal(dailyNoteId, payload.NoteId);
        Assert.True(payload.CanDownloadPdf);
        Assert.Null(payload.UnavailableReason);
    }

    [Fact]
    public async Task ExportPreviewTarget_MultipleFilters_ReturnsMatchingNewestNote()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);
        await CreateNoteAsync(
            client,
            patientId,
            NoteType.Daily,
            DateTime.UtcNow.AddDays(-2));
        var progressNoteId = await CreateNoteAsync(
            client,
            patientId,
            NoteType.ProgressNote,
            DateTime.UtcNow);
        await CreateNoteAsync(
            client,
            patientId,
            NoteType.Evaluation,
            DateTime.UtcNow.AddDays(1));

        using var previewResponse = await client.PostAsync(
            "/api/v1/notes/export/preview-target",
            JsonContent(new ExportPreviewTargetRequest
            {
                PatientIds = [patientId],
                NoteTypeFilters = ["daily-note", "progress-note"]
            }));

        Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
        var payload = await ReadJsonAsync<ExportPreviewTargetResponse>(previewResponse);
        Assert.Equal(progressNoteId, payload.NoteId);
        Assert.True(payload.CanDownloadPdf);
    }

    [Fact]
    public async Task ExportPreviewTarget_ReEvaluationFilter_ExcludesInitialEvaluations()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);
        var reEvaluationNoteId = await CreateNoteAsync(
            client,
            patientId,
            NoteType.Evaluation,
            DateTime.UtcNow.AddDays(-2),
            isReEvaluation: true);
        await CreateNoteAsync(
            client,
            patientId,
            NoteType.Evaluation,
            DateTime.UtcNow,
            isReEvaluation: false);

        using var previewResponse = await client.PostAsync(
            "/api/v1/notes/export/preview-target",
            JsonContent(new ExportPreviewTargetRequest
            {
                PatientIds = [patientId],
                NoteTypeFilters = ["re-eval"]
            }));

        Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
        var payload = await ReadJsonAsync<ExportPreviewTargetResponse>(previewResponse);
        Assert.Equal(reEvaluationNoteId, payload.NoteId);
        Assert.True(payload.CanDownloadPdf);
    }

    [Fact]
    public async Task ExportPreviewTarget_InvalidFilter_ReturnsUnavailableReason()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);

        using var previewResponse = await client.PostAsync(
            "/api/v1/notes/export/preview-target",
            JsonContent(new ExportPreviewTargetRequest
            {
                NoteTypeFilters = ["daily"]
            }));

        Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
        var payload = await ReadJsonAsync<ExportPreviewTargetResponse>(previewResponse);
        Assert.Null(payload.NoteId);
        Assert.False(payload.CanDownloadPdf);
        Assert.Contains("daily", payload.UnavailableReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PT_Can_Export_Draft_Note_Returns_Pdf_File()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);

        var body = JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = CreateWorkspaceNoteContentWithDiagnosis(NoteType.Daily),
            CptCodesJson = "[]"
        });
        using var createResponse = await client.PostAsync("/api/v1/notes", body);
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var createPayload = JsonSerializer.Deserialize<JsonDocument>(await createResponse.Content.ReadAsStringAsync(), JsonOpts);
        var noteId = createPayload!.RootElement.GetProperty("note").GetProperty("id").GetGuid();

        using var exportResponse = await client.PostAsync($"/api/v1/notes/{noteId}/export/pdf", null);

        Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode);
        Assert.Equal("application/pdf", exportResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal(noteId, _factory.LastPdfExportNoteId);
        var exportedNote = Assert.IsType<NoteExportDto>(_factory.LastPdfExportNote);
        Assert.Equal(NoteStatus.Draft, exportedNote.NoteStatus);
        Assert.Equal("Draft", exportedNote.ExportStatusLabel);
        Assert.Equal("DRAFT", exportedNote.ExportStatusWatermark);
    }

    [Fact]
    public async Task PTA_Can_Export_PendingCoSign_Note_WithPendingStatus()
    {
        using var clinicFactory = await _factory.CreateClinicScopedFactoryAsync();
        using var client = clinicFactory.CreateClient();
        client.DefaultRequestHeaders.Add(TestRoleAuthHandler.RoleHeader, Roles.PTA);
        var patientId = await CreatePatientAsync(client);

        using var createResponse = await client.PostAsync("/api/v1/notes", JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = CreateWorkspaceNoteContentWithDiagnosis(NoteType.Daily),
            CptCodesJson = "[]"
        }));
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var createPayload = JsonSerializer.Deserialize<JsonDocument>(
            await createResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        var noteId = createPayload.RootElement.GetProperty("note").GetProperty("id").GetGuid();

        using var signResponse = await client.PostAsync(
            $"/api/v1/notes/{noteId}/sign",
            JsonContent(new { consentAccepted = true, intentConfirmed = true }));
        Assert.Equal(HttpStatusCode.OK, signResponse.StatusCode);

        await using (var scope = clinicFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var savedNote = await db.ClinicalNotes.SingleAsync(note => note.Id == noteId);
            Assert.Equal(NoteStatus.PendingCoSign, savedNote.NoteStatus);
            Assert.Equal(PtDocApiFactory.AuthorizationClinicId, savedNote.ClinicId);
        }

        using var exportResponse = await client.PostAsync($"/api/v1/notes/{noteId}/export/pdf", null);

        Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode);
        Assert.Equal("application/pdf", exportResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal(noteId, _factory.LastPdfExportNoteId);
        var exportedNote = Assert.IsType<NoteExportDto>(_factory.LastPdfExportNote);
        Assert.Equal(NoteStatus.PendingCoSign, exportedNote.NoteStatus);
        Assert.Equal("Pending co-sign", exportedNote.ExportStatusLabel);
        Assert.Equal("PENDING CO-SIGN", exportedNote.ExportStatusWatermark);
    }

    [Fact]
    public async Task PT_Cannot_Export_ClinicallyEmpty_Note_Returns_422()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);

        using var createResponse = await client.PostAsync("/api/v1/notes", JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{}",
            CptCodesJson = "[]"
        }));
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var createPayload = JsonSerializer.Deserialize<JsonDocument>(
            await createResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        var noteId = createPayload.RootElement.GetProperty("note").GetProperty("id").GetGuid();

        using var exportResponse = await client.PostAsync($"/api/v1/notes/{noteId}/export/pdf", null);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, exportResponse.StatusCode);
        var errorBody = await exportResponse.Content.ReadAsStringAsync();
        Assert.Contains("does not contain clinical documentation", errorBody, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PT_Can_Export_Note_With_ExplicitFalse_ClinicalBoolean()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);

        using var createResponse = await client.PostAsync("/api/v1/notes", JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{\"takingMedications\":false}",
            CptCodesJson = "[]"
        }));
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var createPayload = JsonSerializer.Deserialize<JsonDocument>(
            await createResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        var noteId = createPayload.RootElement.GetProperty("note").GetProperty("id").GetGuid();

        using var exportResponse = await client.PostAsync($"/api/v1/notes/{noteId}/export/pdf", null);

        Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode);
        Assert.Equal("application/pdf", exportResponse.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task PT_Can_Export_Note_With_PainLevel_Numeric_Field()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);

        using var createResponse = await client.PostAsync("/api/v1/notes", JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{\"currentPainLevel\":4}",
            CptCodesJson = "[]"
        }));
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var createPayload = JsonSerializer.Deserialize<JsonDocument>(
            await createResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        var noteId = createPayload.RootElement.GetProperty("note").GetProperty("id").GetGuid();

        using var exportResponse = await client.PostAsync($"/api/v1/notes/{noteId}/export/pdf", null);

        Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode);
        Assert.Equal("application/pdf", exportResponse.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task PT_Can_Export_Note_With_Zero_PainLevel_Numeric_Field()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);

        using var createResponse = await client.PostAsync("/api/v1/notes", JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{\"currentPainLevel\":0}",
            CptCodesJson = "[]"
        }));
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var createPayload = JsonSerializer.Deserialize<JsonDocument>(
            await createResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        var noteId = createPayload.RootElement.GetProperty("note").GetProperty("id").GetGuid();

        using var exportResponse = await client.PostAsync($"/api/v1/notes/{noteId}/export/pdf", null);

        Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode);
        Assert.Equal("application/pdf", exportResponse.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task PT_Cannot_Export_Progress_Note_With_Default_Questionnaire_PainLevels()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);

        using var createResponse = await client.PostAsync("/api/v1/notes", JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.ProgressNote,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{\"progressQuestionnaire\":{\"currentPainLevel\":0,\"bestPainLevel\":0,\"worstPainLevel\":0}}",
            CptCodesJson = "[]"
        }));
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var createPayload = JsonSerializer.Deserialize<JsonDocument>(
            await createResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        var noteId = createPayload.RootElement.GetProperty("note").GetProperty("id").GetGuid();

        using var exportResponse = await client.PostAsync($"/api/v1/notes/{noteId}/export/pdf", null);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, exportResponse.StatusCode);
        var errorBody = await exportResponse.Content.ReadAsStringAsync();
        Assert.Contains("does not contain clinical documentation", errorBody, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PT_Can_Export_Progress_Note_With_Documented_Questionnaire_PainLevel()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);

        using var createResponse = await client.PostAsync("/api/v1/notes", JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.ProgressNote,
            DateOfService = DateTime.UtcNow,
            ContentJson = "{\"progressQuestionnaire\":{\"currentPainLevel\":4,\"bestPainLevel\":0,\"worstPainLevel\":0}}",
            CptCodesJson = "[]"
        }));
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var createPayload = JsonSerializer.Deserialize<JsonDocument>(
            await createResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        var noteId = createPayload.RootElement.GetProperty("note").GetProperty("id").GetGuid();

        using var exportResponse = await client.PostAsync($"/api/v1/notes/{noteId}/export/pdf", null);

        Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode);
        Assert.Equal("application/pdf", exportResponse.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task PT_Cannot_Export_BrokenContent_Note_Returns_422()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);
        var noteId = Guid.NewGuid();

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ClinicalNotes.Add(new ClinicalNote
            {
                Id = noteId,
                PatientId = patientId,
                NoteType = NoteType.Daily,
                DateOfService = DateTime.UtcNow,
                ContentJson = "{broken-json",
                NoteStatus = NoteStatus.Draft,
                LastModifiedUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var exportResponse = await client.PostAsync($"/api/v1/notes/{noteId}/export/pdf", null);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, exportResponse.StatusCode);
        var errorBody = await exportResponse.Content.ReadAsStringAsync();
        Assert.Contains("not valid JSON", errorBody, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PT_Can_Export_Addendum_IncludesAddendumContext()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);
        var parentNoteId = Guid.NewGuid();
        var addendumId = Guid.NewGuid();

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ClinicalNotes.Add(new ClinicalNote
            {
                Id = parentNoteId,
                PatientId = patientId,
                NoteType = NoteType.Daily,
                DateOfService = DateTime.UtcNow.AddDays(-1),
                ContentJson = CreateWorkspaceNoteContentWithDiagnosis(NoteType.Daily),
                NoteStatus = NoteStatus.Signed,
                SignatureHash = "signed-parent",
                SignedUtc = DateTime.UtcNow.AddDays(-1),
                LastModifiedUtc = DateTime.UtcNow.AddDays(-1)
            });
            db.ClinicalNotes.Add(new ClinicalNote
            {
                Id = addendumId,
                PatientId = patientId,
                ParentNoteId = parentNoteId,
                IsAddendum = true,
                NoteType = NoteType.Daily,
                DateOfService = DateTime.UtcNow,
                ContentJson = """{"content":"Clarified signed-note treatment response."}""",
                NoteStatus = NoteStatus.Signed,
                SignatureHash = "signed-addendum",
                SignedUtc = DateTime.UtcNow,
                LastModifiedUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var exportResponse = await client.PostAsync($"/api/v1/notes/{addendumId}/export/pdf", null);

        Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode);
        Assert.Equal(addendumId, _factory.LastPdfExportNoteId);
        var exportedNote = Assert.IsType<NoteExportDto>(_factory.LastPdfExportNote);
        Assert.True(exportedNote.IsAddendum);
        Assert.Equal(parentNoteId, exportedNote.ParentNoteId);
        Assert.Contains("Clarified signed-note treatment response", exportedNote.ContentJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PT_Can_Export_Signed_Note_Returns_Pdf_File()
    {
        using var clinicFactory = await _factory.CreateClinicScopedFactoryAsync();
        using var client = clinicFactory.CreateClient();
        client.DefaultRequestHeaders.Add(TestRoleAuthHandler.RoleHeader, Roles.PT);
        var patientId = await CreatePatientAsync(client);

        using var createResponse = await client.PostAsync("/api/v1/notes", JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = NoteType.Daily,
            DateOfService = DateTime.UtcNow,
            ContentJson = CreateWorkspaceNoteContentWithDiagnosis(NoteType.Daily),
            CptCodesJson = "[]"
        }));
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var createPayload = JsonSerializer.Deserialize<JsonDocument>(
            await createResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        var noteId = createPayload.RootElement.GetProperty("note").GetProperty("id").GetGuid();

        using var signResponse = await client.PostAsync(
            $"/api/v1/notes/{noteId}/sign",
            JsonContent(new { consentAccepted = true, intentConfirmed = true }));
        Assert.Equal(HttpStatusCode.OK, signResponse.StatusCode);

        using var exportResponse = await client.PostAsync($"/api/v1/notes/{noteId}/export/pdf", null);
        Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode);
        Assert.Equal("application/pdf", exportResponse.Content.Headers.ContentType?.MediaType);

        var bytes = await exportResponse.Content.ReadAsByteArrayAsync();
        Assert.NotEmpty(bytes);
        Assert.StartsWith("%PDF", Encoding.UTF8.GetString(bytes));

        await using var scope = clinicFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var exportAudits = await db.AuditLogs
            .Where(log => log.EventType == "PdfExport")
            .ToListAsync();
        var audit = Assert.Single(exportAudits.Where(log =>
            log.MetadataJson.Contains(noteId.ToString(), StringComparison.OrdinalIgnoreCase)));
        Assert.Equal("ClinicalNote", audit.EntityType);
        Assert.Equal(noteId, audit.EntityId);
        Assert.Contains(noteId.ToString(), audit.MetadataJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Test", audit.MetadataJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PT_Export_Pdf_Normalizes_Recognized_Legacy_Note_Content_Before_Rendering()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);
        var noteId = Guid.NewGuid();
        _factory.ResetPdfExportCapture();

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ClinicalNotes.Add(new ClinicalNote
            {
                Id = noteId,
                PatientId = patientId,
                NoteType = NoteType.Daily,
                DateOfService = DateTime.UtcNow,
                ContentJson = """{"subjective":"Legacy export chief complaint","assessment":"Legacy export assessment"}""",
                NoteStatus = NoteStatus.Signed,
                SignatureHash = "signed-hash",
                SignedUtc = DateTime.UtcNow,
                LastModifiedUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var exportResponse = await client.PostAsync($"/api/v1/notes/{noteId}/export/pdf", null);

        Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode);
        Assert.Equal(noteId, _factory.LastPdfExportNoteId);
        Assert.False(string.IsNullOrWhiteSpace(_factory.LastPdfExportContentJson));

        using var exportedJson = JsonDocument.Parse(_factory.LastPdfExportContentJson!);
        Assert.Equal(
            WorkspaceSchemaVersions.EvalReevalProgressV2,
            exportedJson.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(
            "Legacy export chief complaint",
            exportedJson.RootElement
                .GetProperty("subjective")
                .GetProperty("narrativeContext")
                .GetProperty("chiefComplaint")
                .GetString());
        Assert.Equal(
            "Legacy export assessment",
            exportedJson.RootElement
                .GetProperty("assessment")
                .GetProperty("assessmentNarrative")
                .GetString());
    }

    [Fact]
    public async Task PT_Can_Accept_Ai_Suggestion_Into_V2_Workspace_Note()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);

        var saveBody = JsonContent(new NoteWorkspaceV2SaveRequest
        {
            PatientId = patientId,
            DateOfService = DateTime.UtcNow,
            NoteType = NoteType.ProgressNote,
            Payload = new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.ProgressNote,
                Assessment = new WorkspaceAssessmentV2
                {
                    AssessmentNarrative = "Original narrative"
                }
            }
        });

        using var saveResponse = await client.PostAsync("/api/v2/notes/workspace/", saveBody);
        Assert.Equal(HttpStatusCode.OK, saveResponse.StatusCode);

        var savedWorkspaceResponse = JsonSerializer.Deserialize<NoteWorkspaceV2SaveResponse>(
            await saveResponse.Content.ReadAsStringAsync(),
            JsonOpts)!;
        var savedWorkspace = Assert.IsType<NoteWorkspaceV2LoadResponse>(savedWorkspaceResponse.Workspace);

        var acceptBody = JsonContent(new AiSuggestionAcceptanceRequest
        {
            Section = "assessment",
            GeneratedText = "Accepted assessment narrative",
            GenerationType = "Assessment"
        });
        using var acceptResponse = await client.PostAsync(
            $"/api/v1/notes/{savedWorkspace.NoteId}/accept-ai-suggestion",
            acceptBody);

        Assert.Equal(HttpStatusCode.OK, acceptResponse.StatusCode);

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var storedNote = await db.ClinicalNotes.SingleAsync(note => note.Id == savedWorkspace.NoteId);
        using var storedJson = JsonDocument.Parse(storedNote.ContentJson);
        Assert.True(storedJson.RootElement.TryGetProperty("assessment", out var assessment));
        Assert.Equal("Accepted assessment narrative", assessment.GetProperty("assessmentNarrative").GetString());
    }

    [Fact]
    public async Task PT_Can_Accept_Ai_Suggestion_Into_LegacySoapNote_And_Backfill_To_WorkspaceV2()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);
        var noteId = Guid.NewGuid();

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ClinicalNotes.Add(new ClinicalNote
            {
                Id = noteId,
                PatientId = patientId,
                NoteType = NoteType.Daily,
                DateOfService = DateTime.UtcNow,
                ContentJson = """{"subjective":"Legacy chief complaint"}""",
                LastModifiedUtc = DateTime.UtcNow,
                NoteStatus = NoteStatus.Draft
            });
            await db.SaveChangesAsync();
        }

        var acceptBody = JsonContent(new AiSuggestionAcceptanceRequest
        {
            Section = "assessment",
            GeneratedText = "Accepted assessment narrative",
            GenerationType = "Assessment"
        });
        using var acceptResponse = await client.PostAsync(
            $"/api/v1/notes/{noteId}/accept-ai-suggestion",
            acceptBody);

        Assert.Equal(HttpStatusCode.OK, acceptResponse.StatusCode);

        await using var verifyScope = _factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var storedNote = await verifyDb.ClinicalNotes.SingleAsync(note => note.Id == noteId);
        using var storedJson = JsonDocument.Parse(storedNote.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, storedJson.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Legacy chief complaint", storedJson.RootElement.GetProperty("subjective").GetProperty("narrativeContext").GetProperty("chiefComplaint").GetString());
        Assert.Equal("Accepted assessment narrative", storedJson.RootElement.GetProperty("assessment").GetProperty("assessmentNarrative").GetString());
    }

    [Fact]
    public async Task PT_Can_Accept_Ai_Suggestion_Into_LegacyWorkspaceNote_And_Backfill_To_WorkspaceV2()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);
        var noteId = Guid.NewGuid();

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ClinicalNotes.Add(new ClinicalNote
            {
                Id = noteId,
                PatientId = patientId,
                NoteType = NoteType.ProgressNote,
                DateOfService = new DateTime(2026, 4, 17, 0, 0, 0, DateTimeKind.Utc),
                ContentJson = """
                              {
                                "assessment": {
                                  "diagnosisCodes": [
                                    {
                                      "code": "M62.89",
                                      "description": "Other specified disorders of muscle"
                                    }
                                  ],
                                  "goals": [
                                    {
                                      "description": "Return to lifting overhead"
                                    }
                                  ]
                                },
                                "plan": {
                                  "selectedCptCodes": [
                                    {
                                      "code": "97110",
                                      "description": "Therapeutic exercise",
                                      "units": 1
                                    }
                                  ]
                                }
                              }
                              """,
                LastModifiedUtc = DateTime.UtcNow,
                NoteStatus = NoteStatus.Draft
            });
            await db.SaveChangesAsync();
        }

        var acceptBody = JsonContent(new AiSuggestionAcceptanceRequest
        {
            Section = "assessment",
            GeneratedText = "Accepted AI progress assessment",
            GenerationType = "Assessment"
        });
        using var acceptResponse = await client.PostAsync(
            $"/api/v1/notes/{noteId}/accept-ai-suggestion",
            acceptBody);

        Assert.Equal(HttpStatusCode.OK, acceptResponse.StatusCode);

        await using var verifyScope = _factory.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var storedNote = await verifyDb.ClinicalNotes.SingleAsync(note => note.Id == noteId);
        using var storedJson = JsonDocument.Parse(storedNote.ContentJson);
        Assert.Equal(WorkspaceSchemaVersions.EvalReevalProgressV2, storedJson.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(
            "Accepted AI progress assessment",
            storedJson.RootElement.GetProperty("assessment").GetProperty("assessmentNarrative").GetString());
        Assert.Equal(
            "M62.89",
            storedJson.RootElement.GetProperty("assessment").GetProperty("diagnosisCodes")[0].GetProperty("code").GetString());
        Assert.Equal(
            "Return to lifting overhead",
            storedJson.RootElement.GetProperty("assessment").GetProperty("goals")[0].GetProperty("description").GetString());
        Assert.Equal(
            "97110",
            storedJson.RootElement.GetProperty("plan").GetProperty("selectedCptCodes")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task PT_Cannot_Accept_Ai_Suggestion_On_Signed_Note_Returns_409()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(client);
        var noteId = Guid.NewGuid();

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ClinicalNotes.Add(new ClinicalNote
            {
                Id = noteId,
                PatientId = patientId,
                NoteType = NoteType.ProgressNote,
                DateOfService = DateTime.UtcNow,
                ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
                {
                    NoteType = NoteType.ProgressNote
                }, JsonOpts),
                SignatureHash = "signed-hash",
                SignedUtc = DateTime.UtcNow,
                SignedByUserId = Guid.NewGuid(),
                LastModifiedUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var acceptBody = JsonContent(new AiSuggestionAcceptanceRequest
        {
            Section = "assessment",
            GeneratedText = "Accepted assessment narrative",
            GenerationType = "Assessment"
        });
        using var acceptResponse = await client.PostAsync($"/api/v1/notes/{noteId}/accept-ai-suggestion", acceptBody);

        Assert.Equal(HttpStatusCode.Conflict, acceptResponse.StatusCode);
    }

    [Fact]
    public async Task PT_Can_Run_Sync_Returns_200_With_CompletedAt()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);

        using var response = await client.PostAsync("/api/v1/sync/run", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var payload = JsonSerializer.Deserialize<JsonDocument>(await response.Content.ReadAsStringAsync(), JsonOpts);
        Assert.True(payload!.RootElement.GetProperty("success").GetBoolean());
        Assert.True(payload.RootElement.TryGetProperty("completedAt", out _));
    }

    // ── Patient demographics ─────────────────────────────────────────────────

    [Fact]
    public async Task PatientDemographics_ContactUpdateReloadPreservesOmittedFieldsAndRejectsStaleVersion()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var id = await CreatePatientAsync(client);
        using var beforeResponse = await client.GetAsync($"/api/v1/patients/{id}");
        var before = JsonSerializer.Deserialize<PatientResponse>(await beforeResponse.Content.ReadAsStringAsync(), JsonOpts)!;
        using var saved = await client.PutAsync($"/api/v1/patients/{id}", JsonContent(new UpdatePatientRequest
        {
            ExpectedLastModifiedUtc = before.LastModifiedUtc,
            Phone = "2025550191",
            AddressLine1 = "123 Synthetic Street",
            AddressLine2 = "Unit 4",
            City = "Test City",
            State = "MD",
            ZipCode = "20001",
            EmergencyContactName = "Synthetic Contact",
            EmergencyContactPhone = "2025550192"
        }));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        using var reloadedResponse = await client.GetAsync($"/api/v1/patients/{id}");
        var reloaded = JsonSerializer.Deserialize<PatientResponse>(await reloadedResponse.Content.ReadAsStringAsync(), JsonOpts)!;
        Assert.Equal(before.Email, reloaded.Email);
        Assert.Equal(before.FirstName, reloaded.FirstName);
        Assert.Equal(before.DateOfBirth, reloaded.DateOfBirth);
        Assert.Equal(before.PayerInfoJson, reloaded.PayerInfoJson);
        Assert.Equal("2025550191", reloaded.Phone);
        Assert.Equal("123 Synthetic Street", reloaded.AddressLine1);
        Assert.Equal("Unit 4", reloaded.AddressLine2);
        Assert.Equal("Test City", reloaded.City);
        Assert.Equal("MD", reloaded.State);
        Assert.Equal("20001", reloaded.ZipCode);
        Assert.Equal("Synthetic Contact", reloaded.EmergencyContactName);
        Assert.Equal("2025550192", reloaded.EmergencyContactPhone);
        using var stale = await client.PutAsync($"/api/v1/patients/{id}", JsonContent(new UpdatePatientRequest { ExpectedLastModifiedUtc = before.LastModifiedUtc, Phone = "2025550000" }));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var clear = await client.PutAsync($"/api/v1/patients/{id}", JsonContent(new UpdatePatientRequest { ExpectedLastModifiedUtc = reloaded.LastModifiedUtc, AddressLine2 = "", Email = "" }));
        Assert.Equal(HttpStatusCode.OK, clear.StatusCode);
        var cleared = JsonSerializer.Deserialize<PatientResponse>(await clear.Content.ReadAsStringAsync(), JsonOpts)!;
        Assert.Equal("", cleared.AddressLine2);
        Assert.Equal("", cleared.Email);
        Assert.Equal("2025550191", cleared.Phone);
    }

    [Fact]
    public async Task PatientDemographics_EditAfterSyncAcknowledgementPersistsAsPending()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var id = await CreatePatientAsync(client);
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var identity = scope.ServiceProvider.GetRequiredService<IIdentityContextAccessor>();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(db.Database.GetConnectionString())
            .AddInterceptors(new SyncMetadataInterceptor(identity)).Options;
        await using var chart = new ApplicationDbContext(options);
        await using var worker = new ApplicationDbContext(options);
        var editing = await chart.Patients.SingleAsync(p => p.Id == id);
        Assert.Equal(SyncState.Pending, editing.SyncState);
        var loadedVersion = editing.LastModifiedUtc;

        var acknowledged = await worker.Patients.SingleAsync(p => p.Id == id);
        acknowledged.SyncState = SyncState.Synced;
        await worker.SaveChangesAsync();
        var stored = await db.Patients.AsNoTracking().SingleAsync(p => p.Id == id);
        Assert.Equal(SyncState.Synced, stored.SyncState);
        Assert.Equal(loadedVersion, stored.LastModifiedUtc);

        editing.Phone = "2025550111";
        await chart.SaveChangesAsync();
        stored = await db.Patients.AsNoTracking().SingleAsync(p => p.Id == id);
        Assert.Equal("2025550111", stored.Phone);
        Assert.True(stored.LastModifiedUtc > loadedVersion);
        Assert.Equal(SyncState.Pending, stored.SyncState);
    }

    [Fact]
    public async Task PatientDemographics_UnchangedSavePreservesSyncStateAndOtherEditorsVersion()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var id = await CreatePatientAsync(client);
        var route = $"/api/v1/patients/{id}";
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var rows = db.Patients.Where(p => p.Id == id);
        await rows.ExecuteUpdateAsync(set => set.SetProperty(p => p.SyncState, SyncState.Synced));
        var loaded = (await client.GetFromJsonAsync<PatientResponse>(route))!;

        using var unchanged = await client.PutAsJsonAsync(route, new UpdatePatientRequest { ExpectedLastModifiedUtc = loaded.LastModifiedUtc });
        Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);
        var response = (await unchanged.Content.ReadFromJsonAsync<PatientResponse>())!;
        Assert.Equal(loaded.LastModifiedUtc, response.LastModifiedUtc);
        var stored = await rows.AsNoTracking().SingleAsync();
        Assert.Equal(loaded.LastModifiedUtc, stored.LastModifiedUtc);
        Assert.Equal(SyncState.Synced, stored.SyncState);

        using var edited = await client.PutAsJsonAsync(route, new UpdatePatientRequest { ExpectedLastModifiedUtc = loaded.LastModifiedUtc, Phone = "2025550112" });
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        stored = await rows.AsNoTracking().SingleAsync();
        Assert.Equal("2025550112", stored.Phone);
        Assert.True(stored.LastModifiedUtc > loaded.LastModifiedUtc);
        Assert.Equal(SyncState.Pending, stored.SyncState);
    }

    [Fact]
    public async Task PatientDemographics_DatabaseRejectsAWriteRacingAfterTheVersionCheck()
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var id = await CreatePatientAsync(client);
        await using var leftScope = _factory.Services.CreateAsyncScope();
        await using var rightScope = _factory.Services.CreateAsyncScope();
        var left = leftScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var right = rightScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var first = await left.Patients.SingleAsync(row => row.Id == id);
        var second = await right.Patients.SingleAsync(row => row.Id == id);
        first.Phone = "2025550111";
        first.LastModifiedUtc = first.LastModifiedUtc.AddSeconds(1);
        await left.SaveChangesAsync();
        second.Phone = "2025550222";
        second.LastModifiedUtc = second.LastModifiedUtc.AddSeconds(2);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => right.SaveChangesAsync());
        using var response = await client.GetAsync($"/api/v1/patients/{id}");
        var saved = JsonSerializer.Deserialize<PatientResponse>(await response.Content.ReadAsStringAsync(), JsonOpts)!;
        Assert.Equal("2025550111", saved.Phone);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("dob")]
    [InlineData("email")]
    [InlineData("phone")]
    public async Task PatientDemographics_RejectsInvalidProvidedFields(string field)
    {
        using var client = _factory.CreateClientWithRole(Roles.PT);
        var id = await CreatePatientAsync(client);
        var update = new UpdatePatientRequest();
        if (field == "name") update.LastName = " ";
        if (field == "dob") update.DateOfBirth = default(DateTime);
        if (field == "email") update.Email = "not-an-email";
        if (field == "phone") update.Phone = new string('1', 21);
        using var response = await client.PutAsync($"/api/v1/patients/{id}", JsonContent(update));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PatientDemographics_SelectedClinicOwnsCreationAndScopesReadAndUpdate()
    {
        using var factory = await _factory.CreateClinicScopedFactoryAsync();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestRoleAuthHandler.RoleHeader, Roles.PT);
        var id = await CreatePatientAsync(client);
        var own = await client.GetFromJsonAsync<PatientResponse>($"/api/v1/patients/{id}");
        Assert.Equal(PtDocApiFactory.AuthorizationClinicId, own!.ClinicId);
        using var updated = await client.PutAsJsonAsync($"/api/v1/patients/{id}",
            new UpdatePatientRequest { ExpectedLastModifiedUtc = own.LastModifiedUtc, Phone = "2025550199" });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var clinic = new Clinic { Name = "Other synthetic clinic", Slug = $"other-{Guid.NewGuid():N}" };
        var other = new Patient { ClinicId = clinic.Id, FirstName = "Other", LastName = "Synthetic", DateOfBirth = DateTime.UtcNow.Date };
        db.AddRange(clinic, other);
        await db.SaveChangesAsync();
        using var read = await client.GetAsync($"/api/v1/patients/{other.Id}");
        using var write = await client.PutAsJsonAsync($"/api/v1/patients/{other.Id}", new UpdatePatientRequest { Phone = "2025550000" });
        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, write.StatusCode);
        Assert.Null(await db.Patients.AsNoTracking().Where(p => p.Id == other.Id).Select(p => p.Phone).SingleAsync());
    }

    [Theory]
    [InlineData("documents")]
    [InlineData("communications")]
    public async Task PatientDemographics_ConcurrentChartActivityReturnsConflictAndRollsBack(string route)
    {
        using var setup = _factory.CreateClientWithRole(Roles.PT);
        var id = await CreatePatientAsync(setup);
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(db.Database.GetConnectionString()).Options;
        var racingOptions = new DbContextOptionsBuilder<ApplicationDbContext>(options)
            .AddInterceptors(new CompetingPatientSave(id, options)).Options;
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddScoped<ApplicationDbContext>(_ => new ApplicationDbContext(racingOptions))));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestRoleAuthHandler.RoleHeader, Roles.PT);
        var content = route == "documents"
            ? JsonContent(new { documentType = "Other", fileName = "synthetic.txt", base64Content = "YQ==" })
            : JsonContent(new { channel = "Phone", direction = "Outbound", summary = "Synthetic" });
        using var response = await client.PostAsync($"/api/v1/patients/{id}/{route}", content);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("2025550111", await db.Patients.Where(p => p.Id == id).Select(p => p.Phone).SingleAsync());
        Assert.False(await db.PatientDocuments.AnyAsync(d => d.PatientId == id));
        Assert.False(await db.PatientCommunicationLogEntries.AnyAsync(e => e.PatientId == id));
    }

    private sealed class CompetingPatientSave(Guid patientId, DbContextOptions<ApplicationDbContext> options) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<Patient>().Any(e => e.Entity.Id == patientId && e.State == EntityState.Modified))
            {
                await using var writer = new ApplicationDbContext(options);
                var patient = await writer.Patients.SingleAsync(p => p.Id == patientId, cancellationToken);
                patient.Phone = "2025550111";
                patient.LastModifiedUtc = patient.LastModifiedUtc.AddSeconds(1);
                await writer.SaveChangesAsync(cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task Owner_Cannot_Edit_Patient_Demographics_Returns_403()
    {
        using var client = _factory.CreateClientWithRole(Roles.Owner);
        using var ptClientForCreate = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(ptClientForCreate);

        var body = JsonContent(new UpdatePatientRequest { FirstName = "ModifiedName" });
        using var response = await client.PutAsync($"/api/v1/patients/{patientId}", body);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Billing_Cannot_Edit_Patient_Demographics_Returns_403()
    {
        using var client = _factory.CreateClientWithRole(Roles.Billing);
        using var ptClientForCreate = _factory.CreateClientWithRole(Roles.PT);
        var patientId = await CreatePatientAsync(ptClientForCreate);

        var body = JsonContent(new UpdatePatientRequest { FirstName = "BillingEdited" });
        using var response = await client.PutAsync($"/api/v1/patients/{patientId}", body);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // ── Health probes — intentionally unauthenticated ─────────────────────────

    [Fact]
    public async Task HealthLive_Returns_200_Without_Auth()
    {
        using var client = _factory.CreateUnauthenticatedClient();

        using var response = await client.GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>Creates a patient via the API and returns the new patient ID.</summary>
    internal static async Task<Guid> CreatePatientAsync(HttpClient client)
    {
        var body = JsonContent(new CreatePatientRequest
        {
            FirstName = "Test",
            LastName = "Patient",
            DateOfBirth = new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Email = $"test.{Guid.NewGuid():N}@example.com"
        });
        using var response = await client.PostAsync("/api/v1/patients", body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var content = await response.Content.ReadAsStringAsync();
        var doc = JsonSerializer.Deserialize<JsonDocument>(content, JsonOpts);
        var patientId = doc!.RootElement.GetProperty("id").GetGuid();

        // Keep chart-level diagnoses populated for patient workflows that still surface them,
        // even though note signing now validates diagnosis codes on the note payload itself.
        var diagBody = JsonContent(new { icdCode = "M54.5", description = "Low back pain", isPrimary = true });
        await client.PostAsync($"/api/v1/patients/{patientId}/diagnoses", diagBody);

        return patientId;
    }

    private static async Task<Guid> CreateIntakeAsync(HttpClient client, Guid patientId)
    {
        using var response = await client.PostAsync("/api/v1/intake", JsonContent(new CreateIntakeRequest
        {
            PatientId = patientId,
            PainMapData = """{"regions":["knee"]}""",
            Consents = """{"hipaaAcknowledged":true,"treatmentConsentAccepted":true}""",
            ResponseJson = """{"status":"draft"}"""
        }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var content = await response.Content.ReadAsStringAsync();
        var doc = JsonSerializer.Deserialize<JsonDocument>(content, JsonOpts);
        return doc!.RootElement.GetProperty("id").GetGuid();
    }

    private static async Task<Guid> CreateNoteAsync(
        HttpClient client,
        Guid patientId,
        NoteType noteType,
        DateTime dateOfService,
        bool isReEvaluation = false)
    {
        using var response = await client.PostAsync("/api/v1/notes", JsonContent(new CreateNoteRequest
        {
            PatientId = patientId,
            NoteType = noteType,
            IsReEvaluation = isReEvaluation,
            DateOfService = dateOfService,
            ContentJson = CreateWorkspaceNoteContentWithDiagnosis(noteType),
            CptCodesJson = "[]"
        }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var payload = await ReadJsonAsync<JsonDocument>(response);
        return payload.RootElement.GetProperty("note").GetProperty("id").GetGuid();
    }

    private static string CreateWorkspaceNoteContentWithDiagnosis(
        NoteType noteType,
        string code = "M54.5",
        string description = "Low back pain")
    {
        return JsonSerializer.Serialize(new NoteWorkspaceV2Payload
        {
            NoteType = noteType,
            Assessment = new WorkspaceAssessmentV2
            {
                DiagnosisCodes =
                [
                    new DiagnosisCodeV2
                    {
                        Code = code,
                        Description = description
                    }
                ]
            }
        }, JsonOpts);
    }

    private static string ReadInviteToken(string inviteUrl)
    {
        var inviteQueryPart = new Uri(inviteUrl).Query
            .TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(part => part.StartsWith("invite=", StringComparison.OrdinalIgnoreCase));

        Assert.False(string.IsNullOrWhiteSpace(inviteQueryPart), $"Invite token was not found in invite URL: {inviteUrl}");
        return Uri.UnescapeDataString(inviteQueryPart!["invite=".Length..]);
    }

    private async Task<string> GetPatientEmailAsync(Guid patientId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.Patients
            .Where(patient => patient.Id == patientId)
            .Select(patient => patient.Email!)
            .SingleAsync();
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response)
    {
        var payload = JsonSerializer.Deserialize<T>(
            await response.Content.ReadAsStringAsync(),
            JsonOpts);
        return Assert.IsType<T>(payload);
    }

    private static StringContent JsonContent<T>(T value) =>
        new(JsonSerializer.Serialize(value, JsonOpts), Encoding.UTF8, "application/json");
}

/// <summary>
/// WebApplicationFactory for PTDoc.Api that configures an isolated test environment:
///   - Isolated temporary SQLite database (per-factory instance) with migrations applied once
///   - Test authentication scheme that reads the role from the X-Test-Role header
///   - External service dependencies (AI, PDF, Payment, Fax, HEP) replaced with no-op mocks
/// </summary>
public sealed class PtDocApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private const string TestEnv = "Testing";
    internal static readonly Guid AuthorizationClinicId = new("00000000-0000-0000-0002-000000000001");

    public Guid? LastPdfExportNoteId { get; private set; }
    public string? LastPdfExportContentJson { get; private set; }
    public NoteExportDto? LastPdfExportNote { get; private set; }
    public string? LastIntakeOtpCode { get; private set; }

    public void ResetPdfExportCapture()
    {
        LastPdfExportNoteId = null;
        LastPdfExportContentJson = null;
        LastPdfExportNote = null;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(TestEnv);

        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                // Provide a valid 64-char signing key so startup validation passes.
                // The actual JWT scheme is replaced with TestRoleAuthHandler below, so this
                // key is never used to validate real tokens.
                ["Jwt:SigningKey"] = "integration-test-signing-key-do-not-use-in-prod-min-64-chars!",
                ["Jwt:Issuer"] = "ptdoc-integration-tests",
                ["Jwt:Audience"] = "ptdoc-api-tests",
                ["IntakeInvite:SigningKey"] = "integration-test-intake-invite-key-do-not-use-in-prod-64-chars!",
                ["IntakeInvite:PublicWebBaseUrl"] = "http://localhost",
                ["IntakeInvite:InviteExpiryMinutes"] = "1440",
                ["Communication:PublicBaseUrl"] = "http://localhost",
                ["Communication:RecipientHashSalt"] = "integration-test-recipient-hash-salt",
                ["Communication:TokenExpiryMinutes:PasswordReset"] = "30",
                ["Communication:TokenExpiryMinutes:Intake"] = "10080",
                ["Cors:AllowedOrigins:0"] = "https://ptdoc.bhdevsites.com",
                ["ForwardedHeaders:Enabled"] = "true",
                ["ForwardedHeaders:KnownNetworks:0"] = "0.0.0.0/0",
                ["ForwardedHeaders:KnownNetworks:1"] = "::/0",
                // Dummy values that satisfy non-null guards without triggering Azure calls
                ["AzureBlobStorage:ConnectionString"] = "UseDevelopmentStorage=true",
                ["AzureOpenAi:Endpoint"] = "https://test.openai.azure.com/",
                ["AzureOpenAi:ApiKey"] = "test-api-key-for-unit-tests-only",
                ["AzureOpenAi:Deployment"] = "test-deployment",
                // Disable database encryption for test simplicity
                ["Database:Encryption:Enabled"] = "false",
                ["Database:Provider"] = "Sqlite",
            });
        });

        builder.ConfigureTestServices(services =>
        {
            // ── Suppress background hosted services to prevent race conditions ─────────
            // Background schedulers can mutate the shared test database while assertions
            // and HTTP workflows are in progress. Integration tests do not depend on
            // background sync processing — the manual /api/v1/sync/run endpoint exercises
            // the full push path without the scheduler.
            var hostedServices = services
                .Where(d => d.ServiceType == typeof(IHostedService))
                .ToList();
            foreach (var d in hostedServices)
                services.Remove(d);

            // ── Replace ApplicationDbContext with an isolated SQLite database ────────
            // Each scoped context gets its own connection so concurrent HTTP requests
            // can execute safely. The DI-owned lifetime deletes the temporary database
            // when this factory's service provider is disposed.
            var descriptors = services
                .Where(d => d.ServiceType == typeof(DbContextOptions<ApplicationDbContext>) ||
                            d.ServiceType == typeof(ApplicationDbContext))
                .ToList();
            foreach (var d in descriptors)
                services.Remove(d);

            services.AddSingleton<TestSqliteDatabase>();
            services.AddDbContext<ApplicationDbContext>((provider, options) =>
            {
                options.UseSqlite(provider.GetRequiredService<TestSqliteDatabase>().ConnectionString,
                    x => x.MigrationsAssembly("PTDoc.Infrastructure.Migrations.Sqlite"));
            });

            // ── Replace external service dependencies with no-op mocks ───────────────
            ReplaceWithMock<IAiService>(services);
            ReplaceWithMock<IPaymentService>(services);
            ReplaceWithMock<IFaxService>(services);
            ReplaceWithMock<IHomeExerciseProgramService>(services);
            ReplaceWithMock<IAiClinicalGenerationService>(services);

            var communicationMock = new Mock<ICommunicationService>();
            communicationMock
                .Setup(service => service.SendIntakeLinkEmailAsync(It.IsAny<IntakeLinkDeliveryRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IntakeLinkDeliveryRequest request, CancellationToken cancellationToken) => new DeliveryResult
                {
                    Succeeded = true,
                    Status = DeliveryStatus.Sent,
                    Provider = "TestCommunication",
                    ProviderMessageId = $"test-link-{Guid.NewGuid():N}",
                    SentAtUtc = DateTimeOffset.UtcNow,
                    Channel = DeliveryChannel.Email,
                    Purpose = DeliveryPurpose.IntakeLink
                });
            communicationMock
                .Setup(service => service.SendIntakeLinkSmsAsync(It.IsAny<IntakeLinkDeliveryRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IntakeLinkDeliveryRequest request, CancellationToken cancellationToken) => new DeliveryResult
                {
                    Succeeded = true,
                    Status = DeliveryStatus.Sent,
                    Provider = "TestCommunication",
                    ProviderMessageId = $"test-link-{Guid.NewGuid():N}",
                    SentAtUtc = DateTimeOffset.UtcNow,
                    Channel = DeliveryChannel.Sms,
                    Purpose = DeliveryPurpose.IntakeLink
                });
            communicationMock
                .Setup(service => service.SendIntakeOtpEmailAsync(It.IsAny<IntakeOtpDeliveryRequest>(), It.IsAny<CancellationToken>()))
                .Callback<IntakeOtpDeliveryRequest, CancellationToken>((request, _) => LastIntakeOtpCode = request.OtpCode)
                .ReturnsAsync((IntakeOtpDeliveryRequest request, CancellationToken cancellationToken) => new DeliveryResult
                {
                    Succeeded = true,
                    Status = DeliveryStatus.Sent,
                    Provider = "TestCommunication",
                    ProviderMessageId = $"test-otp-{Guid.NewGuid():N}",
                    SentAtUtc = DateTimeOffset.UtcNow,
                    Channel = DeliveryChannel.Email,
                    Purpose = DeliveryPurpose.IntakeOtp
                });
            communicationMock
                .Setup(service => service.SendIntakeOtpSmsAsync(It.IsAny<IntakeOtpDeliveryRequest>(), It.IsAny<CancellationToken>()))
                .Callback<IntakeOtpDeliveryRequest, CancellationToken>((request, _) => LastIntakeOtpCode = request.OtpCode)
                .ReturnsAsync((IntakeOtpDeliveryRequest request, CancellationToken cancellationToken) => new DeliveryResult
                {
                    Succeeded = true,
                    Status = DeliveryStatus.Sent,
                    Provider = "TestCommunication",
                    ProviderMessageId = $"test-otp-{Guid.NewGuid():N}",
                    SentAtUtc = DateTimeOffset.UtcNow,
                    Channel = DeliveryChannel.Sms,
                    Purpose = DeliveryPurpose.IntakeOtp
                });
            ReplaceWithInstance(services, communicationMock.Object);

            var pdfRendererMock = new Mock<IPdfRenderer>();
            pdfRendererMock
                .Setup(renderer => renderer.ExportNoteToPdfAsync(It.IsAny<NoteExportDto>()))
                .ReturnsAsync((NoteExportDto note) =>
                {
                    LastPdfExportNoteId = note.NoteId;
                    LastPdfExportContentJson = note.ContentJson;
                    LastPdfExportNote = note;
                    var content = Encoding.UTF8.GetBytes($"%PDF-1.4 test export {note.NoteId:D}");
                    return new PdfExportResult
                    {
                        PdfBytes = content,
                        FileName = $"note_{note.NoteId}_{DateTime.UtcNow:yyyyMMdd}.pdf",
                        ContentType = "application/pdf",
                        FileSizeBytes = content.Length
                    };
                });
            ReplaceWithInstance(services, pdfRendererMock.Object);

            // ── Replace ITenantContextAccessor with a null-returning stub ────────────
            // This prevents HttpTenantContextAccessor from throwing when there's no
            // clinic_id claim, and avoids FK constraint failures on Clinic entities.
            // Returning null from GetCurrentClinicId() disables per-tenant DB filters so
            // all records are visible (matches "system" context behavior per ARCHITECTURE.md).
            var existingTenant = services.FirstOrDefault(d => d.ServiceType == typeof(ITenantContextAccessor));
            if (existingTenant != null)
                services.Remove(existingTenant);
            var tenantMock = new Mock<ITenantContextAccessor>();
            tenantMock.Setup(x => x.GetCurrentClinicId()).Returns((Guid?)null);
            services.AddScoped(_ => tenantMock.Object);

            // ── Override authentication to use a header-driven test handler ──────────
            // The TestRoleAuthHandler issues a PTDocClaimTypes.InternalUserId claim (Guid)
            // so that PrincipalRecordResolver.EnsureProvisioned() succeeds without a DB lookup.
            services.AddAuthentication(options =>
                {
                    options.DefaultScheme = TestRoleAuthHandler.SchemeName;
                    options.DefaultAuthenticateScheme = TestRoleAuthHandler.SchemeName;
                    options.DefaultChallengeScheme = TestRoleAuthHandler.SchemeName;
                })
                .AddScheme<AuthenticationSchemeOptions, TestRoleAuthHandler>(
                    TestRoleAuthHandler.SchemeName, _ => { });

            // Keep the data context in system mode for this broad workflow fixture, but
            // exercise the production dynamic authorization handler against an explicit
            // clinic instead of bypassing it with a static test handler.
            var dynamicHandlers = services
                .Where(descriptor => descriptor.ServiceType == typeof(IAuthorizationHandler)
                    && descriptor.ImplementationType == typeof(DynamicCapabilityAuthorizationHandler))
                .ToArray();
            foreach (var descriptor in dynamicHandlers)
            {
                services.Remove(descriptor);
            }

            services.AddScoped<IAuthorizationHandler>(provider =>
                new DynamicCapabilityAuthorizationHandler(
                    new FixedTenantContextAccessor(AuthorizationClinicId),
                    provider.GetRequiredService<IPermissionEvaluator>()));
        });
    }

    protected override void ConfigureClient(HttpClient client)
    {
        // No per-client setup needed; database is initialized once in InitializeAsync.
    }

    /// <summary>
    /// Called once by xUnit before any test in the class uses this factory.
    /// Applies EF Core migrations to the shared in-memory SQLite connection.
    /// </summary>
    public async Task InitializeAsync()
    {
        // EnsureServer() triggers WebApplicationFactory to build the host,
        // which in turn calls ConfigureWebHost/ConfigureTestServices.
        // Calling CreateClient() forces the host to be built before we migrate.
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.MigrateAsync();
        await SeedTestUsersAsync(db);
    }

    internal async Task<WebApplicationFactory<Program>> CreateClinicScopedFactoryAsync()
    {
        var clinicFactory = WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ITenantContextAccessor>();
                services.AddScoped<ITenantContextAccessor, HttpTenantContextAccessor>();
            }));
        await using var scope = clinicFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.MigrateAsync();
        await SeedTestUsersAsync(db);
        return clinicFactory;
    }

    /// <summary>Returns an <see cref="HttpClient"/> that sends no authentication headers.</summary>
    public HttpClient CreateUnauthenticatedClient() =>
        CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    /// <summary>
    /// Returns an <see cref="HttpClient"/> that authenticates as a user with the given role.
    /// The <see cref="TestRoleAuthHandler"/> reads <c>X-Test-Role</c> from each request.
    /// </summary>
    public HttpClient CreateClientWithRole(string role) => CreateClientWithRole(this, role);

    internal static HttpClient CreateClientWithRole(WebApplicationFactory<Program> factory, string role)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(TestRoleAuthHandler.RoleHeader, role);
        return client;
    }

    private static void ReplaceWithMock<TService>(IServiceCollection services) where TService : class
    {
        var existing = services.FirstOrDefault(d => d.ServiceType == typeof(TService));
        if (existing != null)
            services.Remove(existing);

        var mock = new Mock<TService>();
        services.AddScoped(_ => mock.Object);
    }

    private static void ReplaceWithInstance<TService>(IServiceCollection services, TService instance) where TService : class
    {
        var existing = services.FirstOrDefault(d => d.ServiceType == typeof(TService));
        if (existing != null)
            services.Remove(existing);

        services.AddScoped(_ => instance);
    }

    internal static async Task SeedTestUsersAsync(ApplicationDbContext db)
    {
        if (!await db.Clinics.AnyAsync(clinic => clinic.Id == AuthorizationClinicId))
        {
            db.Clinics.Add(new Clinic
            {
                Id = AuthorizationClinicId,
                Name = "Integration Authorization Clinic",
                Slug = "integration-authorization-clinic"
            });
            await db.SaveChangesAsync();
        }

        var organizationId = await db.Clinics
            .Where(clinic => clinic.Id == AuthorizationClinicId)
            .Select(clinic => clinic.OrganizationId)
            .SingleAsync()
            ?? throw new InvalidOperationException("The integration clinic must belong to an organization.");

        var roles = new[]
        {
            Roles.PT,
            Roles.PTA,
            Roles.Admin,
            Roles.Owner,
            Roles.Billing,
            Roles.FrontDesk,
            Roles.Aide,
            Roles.Patient
        };

        foreach (var role in roles)
        {
            var userId = TestRoleAuthHandler.GetUserIdForRole(role);
            var exists = await db.Users.AnyAsync(user => user.Id == userId);
            if (exists)
            {
                continue;
            }

            db.Users.Add(new User
            {
                Id = userId,
                Username = $"integration-{role.ToLowerInvariant()}",
                PinHash = "integration-test-pin-hash",
                FirstName = "Integration",
                LastName = role,
                Role = role,
                ClinicId = AuthorizationClinicId,
                CreatedAt = DateTime.UtcNow,
                IsActive = true
            });
            // Clinical roles and organization authority are separate. Do not
            // depend on tracked-user ordering to choose the fixture's owner.
            db.OrganizationMemberships.Add(new OrganizationMembership
            {
                OrganizationId = organizationId,
                UserId = userId,
                Role = role switch
                {
                    Roles.Owner => OrganizationRole.Owner,
                    Roles.Admin => OrganizationRole.Administrator,
                    _ => OrganizationRole.Member
                }
            });
        }

        await db.SaveChangesAsync();
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
    }
}

file sealed class TestSqliteDatabase : IDisposable
{
    private readonly string databasePath = Path.Combine(
        Path.GetTempPath(),
        $"ptdoc-integration-{Guid.NewGuid():N}.db");

    public string ConnectionString => $"Data Source={databasePath};Pooling=False";

    public void Dispose()
    {
        if (File.Exists(databasePath))
        {
            File.Delete(databasePath);
        }
    }
}

/// <summary>
/// Test authentication handler.
/// When the <c>X-Test-Role</c> header is present the handler authenticates the request
/// as a user with that role. When the header is absent no identity is set, causing
/// authorization middleware to return 401.
/// </summary>
file sealed class TestRoleAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "TestRole";
    public const string RoleHeader = "X-Test-Role";

    public TestRoleAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(RoleHeader, out var roleValues) ||
            string.IsNullOrWhiteSpace(roleValues.ToString()))
        {
            // No role header → treat request as unauthenticated
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var role = roleValues.ToString();
        var claims = new List<Claim>
        {
            // Use a deterministic but valid Guid so PrincipalRecordResolver.EnsureProvisioned
            // treats this as an already-provisioned internal user without a DB lookup.
            // PTDocClaimTypes.InternalUserIdAliases() includes ClaimTypes.NameIdentifier.
            new(PTDocClaimTypes.InternalUserId, GetUserIdForRole(role).ToString()),
            new(ClaimTypes.NameIdentifier, GetUserIdForRole(role).ToString()),
            new(ClaimTypes.Name, $"Test User ({role})"),
            new(ClaimTypes.Role, role),
            new(HttpTenantContextAccessor.ClinicIdClaimType, PtDocApiFactory.AuthorizationClinicId.ToString()),
            // Auth type claim prevents ProvisioningGuardMiddleware from triggering a
            // "missing_external_identity" failure on non-Guid NameIdentifier values.
            new(PTDocClaimTypes.AuthenticationType, "integration-test"),
        };

        if (Request.Headers.TryGetValue("X-Test-Patient-Id", out var patientId)
            && Guid.TryParse(patientId.ToString(), out var parsedPatientId))
        {
            claims.Add(new Claim(HttpPatientContextAccessor.PatientIdClaimType, parsedPatientId.ToString()));
        }

        var identity = new ClaimsIdentity(claims, SchemeName);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, SchemeName);

        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    /// <summary>
    /// Maps a role name to a deterministic Guid for use as the internal user ID.
    /// Each role gets a stable Guid so tests can rely on consistent identity across requests.
    /// </summary>
    internal static Guid GetUserIdForRole(string role) => role switch
    {
        Roles.PT => new Guid("00000000-0000-0000-0001-000000000001"),
        Roles.PTA => new Guid("00000000-0000-0000-0001-000000000002"),
        Roles.Admin => new Guid("00000000-0000-0000-0001-000000000003"),
        Roles.Owner => new Guid("00000000-0000-0000-0001-000000000004"),
        Roles.Billing => new Guid("00000000-0000-0000-0001-000000000005"),
        Roles.FrontDesk => new Guid("00000000-0000-0000-0001-000000000006"),
        Roles.Aide => new Guid("00000000-0000-0000-0001-000000000007"),
        Roles.Patient => new Guid("00000000-0000-0000-0001-000000000008"),
        _ => Guid.NewGuid(),
    };
}

file sealed class FixedTenantContextAccessor(Guid clinicId) : ITenantContextAccessor
{
    public Guid? GetCurrentClinicId() => clinicId;
}
