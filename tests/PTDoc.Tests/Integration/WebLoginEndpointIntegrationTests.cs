using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PTDoc.Application.Auth;
using PTDoc.Application.Identity;
using PTDoc.Application.Services;

namespace PTDoc.Tests.Integration;

[Trait("Category", "CoreCi")]
public sealed class WebLoginEndpointIntegrationTests
{
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "auth_rate_limited=1")]
    [InlineData(HttpStatusCode.Unauthorized, "error=1")]
    public async Task AuthLogin_DistinguishesThrottlingFromInvalidCredentials(HttpStatusCode status, string flag)
    {
        var api = new RecordingHttpClientFactory(_ => new HttpResponseMessage(status));
        await using var factory = new PTDocWebFactory(api);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
        const string clinic = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        using var response = await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string?>
        {
            ["username"] = "synthetic.user",
            ["pin"] = "1234",
            ["returnUrl"] = "/patients",
            ["clinicId"] = clinic
        }));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal($"/login?{flag}&ReturnUrl=%2Fpatients&clinicId={clinic}", response.Headers.Location?.OriginalString);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.Single(api.RequestPayloads);
    }

    [Fact]
    public async Task AuthLogin_DoesNotTreatPinAsUsername_WhenUsernameIsMissing()
    {
        var recordingFactory = new RecordingHttpClientFactory(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    Status = "Succeeded",
                    UserId = Guid.NewGuid(),
                    Username = "should-not-be-used",
                    Token = "token",
                    ExpiresAt = DateTime.UtcNow.AddHours(1),
                    Role = "PT"
                })
            });

        await using var factory = new PTDocWebFactory(recordingFactory);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        using var response = await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string?>
        {
            ["username"] = string.Empty,
            ["pin"] = "1234",
            ["returnUrl"] = "/patients"
        }));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(
            $"/login?loginValidation=usernameRequired&ReturnUrl={WebUtility.UrlEncode("/patients")}",
            response.Headers.Location?.OriginalString);
        Assert.Empty(recordingFactory.RequestPayloads);
    }

    [Theory]
    [InlineData("", "pinRequired")]
    [InlineData("12", "pinFormat")]
    [InlineData("abcd", "pinFormat")]
    public async Task AuthLogin_InvalidPin_RedirectsToFieldValidationWithoutCallingApi(string pin, string expectedValidation)
    {
        var recordingFactory = new RecordingHttpClientFactory(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    Status = "Succeeded",
                    UserId = Guid.NewGuid(),
                    Username = "should-not-be-used",
                    Token = "token",
                    ExpiresAt = DateTime.UtcNow.AddHours(1),
                    Role = "PT"
                })
            });

        await using var factory = new PTDocWebFactory(recordingFactory);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        using var response = await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string?>
        {
            ["username"] = "testuser",
            ["pin"] = pin,
            ["returnUrl"] = "/"
        }));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal($"/login?loginValidation={expectedValidation}", response.Headers.Location?.OriginalString);
        Assert.Empty(recordingFactory.RequestPayloads);
    }

    [Fact]
    public async Task AuthLogin_ForwardsSubmittedUsername_AndRedirectsToReturnUrl_OnSuccess()
    {
        var expiresAt = DateTime.UtcNow.AddHours(1);
        var recordingFactory = new RecordingHttpClientFactory(request =>
        {
            Assert.Equal("/api/v1/auth/pin-login", request.RequestUri?.AbsolutePath);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    Status = "Succeeded",
                    UserId = Guid.NewGuid(),
                    Username = "alice",
                    Token = "token",
                    ExpiresAt = expiresAt,
                    Role = "PT"
                })
            };
        });

        await using var factory = new PTDocWebFactory(recordingFactory);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        using var response = await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string?>
        {
            ["username"] = " alice ",
            ["pin"] = "1234",
            ["returnUrl"] = "/patients"
        }));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/patients", response.Headers.Location?.OriginalString);
        Assert.Single(recordingFactory.RequestPayloads);
        Assert.Contains("\"username\":\"alice\"", recordingFactory.RequestPayloads[0], StringComparison.Ordinal);
        Assert.Contains("\"pin\":\"1234\"", recordingFactory.RequestPayloads[0], StringComparison.Ordinal);

        var cookieOptions = factory.Services
            .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(PTDocAuthSchemes.Cookie);
        var cookieName = Assert.IsType<string>(cookieOptions.Cookie.Name);
        var setCookie = response.Headers.GetValues("Set-Cookie")
            .Single(value => value.StartsWith($"{cookieName}=", StringComparison.Ordinal));
        var protectedTicket = setCookie[(cookieName.Length + 1)..].Split(';', 2)[0];
        var ticket = cookieOptions.TicketDataFormat.Unprotect(Uri.UnescapeDataString(protectedTicket));

        Assert.NotNull(ticket);
        Assert.True(Guid.TryParseExact(ticket.Principal.FindFirst("ptdoc_web_session_id")?.Value, "N", out _));
        Assert.True(DateTimeOffset.TryParse(ticket.Principal.FindFirst("ptdoc_web_session_started_at")?.Value, out _));
        Assert.Equal("1", ticket.Principal.FindFirst("ptdoc_web_activity_ticket")?.Value);
        Assert.False(ticket.Properties.AllowRefresh);
        // AuthenticationProperties stores ticket timestamps in RFC1123 format,
        // which truncates fractional seconds; the API expiry claim remains exact.
        var expectedTicketExpiry = DateTimeOffset.FromUnixTimeSeconds(new DateTimeOffset(expiresAt).ToUnixTimeSeconds());
        Assert.Equal(expectedTicketExpiry, ticket.Properties.ExpiresUtc);
        var expiryClaim = ticket.Principal.FindFirst(PTDocClaimTypes.ApiAccessTokenExpiresAt)?.Value;
        Assert.True(DateTimeOffset.TryParse(expiryClaim, out var cookieExpiry));
        Assert.Equal(new DateTimeOffset(expiresAt), cookieExpiry);
    }

    [Fact]
    public async Task AuthLogin_AcceptsCompliantPinAndForwardsTrustedClientAddress()
    {
        var recordingFactory = new RecordingHttpClientFactory(request =>
        {
            Assert.Equal("203.0.113.45", Assert.Single(request.Headers.GetValues("X-Forwarded-For")));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    Status = AuthStatus.Success.ToString(),
                    UserId = Guid.NewGuid(),
                    Username = "alice",
                    Token = "token",
                    ExpiresAt = DateTime.UtcNow.AddHours(1),
                    Role = Roles.PT
                })
            };
        });

        await using var factory = new PTDocWebFactory(
            recordingFactory,
            new Dictionary<string, string?>
            {
                ["ForwardedHeaders:KnownNetworks:0"] = "0.0.0.0/0",
                ["ForwardedHeaders:KnownNetworks:1"] = "::/0"
            });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/auth/login")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string?>
            {
                ["username"] = "alice",
                ["pin"] = "12345678",
                ["returnUrl"] = "/"
            })
        };
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.45");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task AuthLogin_PinChangeStepUp_RendersContinuationWithoutIssuingCookie()
    {
        var recordingFactory = new RecordingHttpClientFactory(_ =>
            new HttpResponseMessage(HttpStatusCode.Accepted)
            {
                Content = JsonContent.Create(new
                {
                    Status = AuthStatus.RequiresPinChange.ToString(),
                    ChallengeToken = "pin-change-challenge",
                    MinimumPinLength = 9
                })
            });

        await using var factory = new PTDocWebFactory(recordingFactory);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        using var response = await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string?>
        {
            ["username"] = "alice",
            ["pin"] = "12345678",
            ["returnUrl"] = "/patients"
        }));
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("action=\"/auth/pin-change\"", html, StringComparison.Ordinal);
        Assert.Contains("minlength=\"9\"", html, StringComparison.Ordinal);
        Assert.Contains("pin-change-challenge", html, StringComparison.Ordinal);
        Assert.DoesNotContain(response.Headers, header => header.Key == "Set-Cookie");
    }

    [Fact]
    public async Task AuthPinChange_PolicyRejectionUsesUpdatedMinimumFromApi()
    {
        var recordingFactory = new RecordingHttpClientFactory(request =>
            request.RequestUri?.AbsolutePath switch
            {
                "/api/v1/auth/pin-login" => new HttpResponseMessage(HttpStatusCode.Accepted)
                {
                    Content = JsonContent.Create(new
                    {
                        Status = AuthStatus.RequiresPinChange.ToString(),
                        ChallengeToken = "pin-change-challenge",
                        MinimumPinLength = 8
                    })
                },
                "/api/v1/auth/pin-change" => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                {
                    Content = JsonContent.Create(new
                    {
                        Error = "pin_policy_failed",
                        Message = "PIN must contain 10 to 12 numeric digits.",
                        ChallengeToken = "refreshed-pin-change-challenge",
                        MinimumPinLength = 10
                    })
                },
                _ => throw new InvalidOperationException($"Unexpected auth request: {request.RequestUri}")
            });
        await using var factory = new PTDocWebFactory(recordingFactory);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });
        using var loginResponse = await client.PostAsync("/auth/login", new FormUrlEncodedContent(
            new Dictionary<string, string?>
            {
                ["username"] = "alice",
                ["pin"] = "12345678",
                ["returnUrl"] = "/patients"
            }));
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);

        using var response = await client.PostAsync("/auth/pin-change", new FormUrlEncodedContent(
            new Dictionary<string, string?>
            {
                ["challengeToken"] = "pin-change-challenge",
                ["newPin"] = "12345678",
                ["confirmPin"] = "12345678",
                ["minimumPinLength"] = "8",
                ["returnUrl"] = "/patients"
            }));
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("minlength=\"10\"", html, StringComparison.Ordinal);
        Assert.Contains("refreshed-pin-change-challenge", html, StringComparison.Ordinal);
        Assert.DoesNotContain(response.Headers, header => header.Key == "Set-Cookie");
    }

    [Fact]
    public async Task AuthLogin_MfaVerification_CompletesBeforeIssuingCookie()
    {
        var requestCount = 0;
        var recordingFactory = new RecordingHttpClientFactory(request =>
        {
            requestCount++;
            return request.RequestUri?.AbsolutePath switch
            {
                "/api/v1/auth/pin-login" => new HttpResponseMessage(HttpStatusCode.Accepted)
                {
                    Content = JsonContent.Create(new
                    {
                        Status = AuthStatus.RequiresMfaVerification.ToString(),
                        ChallengeToken = "mfa-challenge"
                    })
                },
                "/api/v1/auth/mfa/verify" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { Succeeded = true, CompletionToken = "completion-token" })
                },
                "/api/v1/auth/complete" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        Status = AuthStatus.Success.ToString(),
                        UserId = Guid.NewGuid(),
                        Username = "alice",
                        Token = "token",
                        ExpiresAt = DateTime.UtcNow.AddHours(1),
                        Role = Roles.PT
                    })
                },
                _ => throw new InvalidOperationException($"Unexpected auth request: {request.RequestUri}")
            };
        });

        await using var factory = new PTDocWebFactory(recordingFactory);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        using var loginResponse = await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string?>
        {
            ["username"] = "alice",
            ["pin"] = "12345678",
            ["returnUrl"] = "/patients"
        }));
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        Assert.DoesNotContain(loginResponse.Headers, header => header.Key == "Set-Cookie");

        using var verifyResponse = await client.PostAsync("/auth/mfa/verify", new FormUrlEncodedContent(new Dictionary<string, string?>
        {
            ["challengeToken"] = "mfa-challenge",
            ["code"] = "123456",
            ["returnUrl"] = "/patients"
        }));

        Assert.Equal(HttpStatusCode.Redirect, verifyResponse.StatusCode);
        Assert.Equal("/patients", verifyResponse.Headers.Location?.OriginalString);
        Assert.Contains(verifyResponse.Headers, header => header.Key == "Set-Cookie");
        Assert.Equal(3, requestCount);
    }

    [Theory]
    [InlineData("/", null, "/login?pending_approval=1")]
    [InlineData("/organizations", null, "/login?pending_approval=1&ReturnUrl=%2Forganizations")]
    [InlineData("/organizations", "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", "/login?pending_approval=1&ReturnUrl=%2Forganizations&clinicId=aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")]
    [InlineData("/", "00000000-0000-0000-0000-000000000000", "/login?pending_approval=1&clinicId=00000000-0000-0000-0000-000000000000")]
    public async Task AuthLogin_PendingApproval_RedirectsToPendingApprovalNotice(string returnUrl, string? clinicId, string expectedRedirect)
    {
        var recordingFactory = new RecordingHttpClientFactory(_ =>
            new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = JsonContent.Create(new
                {
                    Status = 403,
                    AuthStatus = AuthStatus.PendingApproval.ToString()
                })
            });

        await using var factory = new PTDocWebFactory(recordingFactory);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        using var response = await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string?>
        {
            ["username"] = "pending.user",
            ["pin"] = "1234",
            ["returnUrl"] = returnUrl,
            ["clinicId"] = clinicId
        }));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(expectedRedirect, response.Headers.Location?.OriginalString);
    }

    [Theory]
    [InlineData(Roles.Admin, "/", "/")]
    [InlineData(Roles.PT, "/", "/")]
    [InlineData(Roles.PTA, "/", "/")]
    [InlineData(Roles.Patient, "/", "/intake")]
    [InlineData(Roles.Patient, "/patients", "/intake")]
    [InlineData(Roles.Patient, "/settings", "/intake")]
    [InlineData(Roles.Patient, "/intake", "/intake")]
    public async Task AuthLogin_ResolvesDefaultLandingByRole(
        string role,
        string returnUrl,
        string expectedRedirect)
    {
        var recordingFactory = new RecordingHttpClientFactory(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    Status = "Succeeded",
                    UserId = Guid.NewGuid(),
                    Username = "beta-user",
                    Token = "token",
                    ExpiresAt = DateTime.UtcNow.AddHours(1),
                    Role = role
                })
            });

        await using var factory = new PTDocWebFactory(recordingFactory);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        using var response = await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string?>
        {
            ["username"] = "beta-user",
            ["pin"] = "1234",
            ["returnUrl"] = returnUrl
        }));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(expectedRedirect, response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task AuthChallenge_UsesForwardedHost_ForTrustedProxyRedirects()
    {
        var recordingFactory = new RecordingHttpClientFactory(_ =>
            new HttpResponseMessage(HttpStatusCode.InternalServerError));

        await using var factory = new PTDocWebFactory(
            recordingFactory,
            new Dictionary<string, string?>
            {
                ["ForwardedHeaders:KnownNetworks:0"] = "0.0.0.0/0",
                ["ForwardedHeaders:KnownNetworks:1"] = "::/0"
            });

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("http://localhost:5145")
        });

        using var request = new HttpRequestMessage(HttpMethod.Get, "/diagnostics/runtime");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Host", "0bh3gh9l-5145.use2.devtunnels.ms");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(
            "https://0bh3gh9l-5145.use2.devtunnels.ms/login?ReturnUrl=%2Fdiagnostics%2Fruntime",
            response.Headers.Location?.OriginalString);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task RecoveryCodes_RequiresAuthenticatedWebSession(string method)
    {
        var upstream = new RecordingHttpClientFactory(_ => throw new InvalidOperationException("Anonymous requests must not reach the API."));
        await using var factory = new PTDocWebFactory(upstream);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });
        using var request = new HttpRequestMessage(new HttpMethod(method), "/auth/mfa/recovery-codes");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/login", response.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.Empty(upstream.RequestPayloads);
    }

    [Fact]
    public async Task RecoveryCodes_RejectsMissingAntiforgeryTokenBeforeCallingApi()
    {
        var upstream = new RecordingHttpClientFactory(_ => SuccessfulLogin());
        await using var factory = new PTDocWebFactory(upstream);
        using var client = await CreateRecoveryClientAsync(factory);
        using var response = await client.PostAsync("/auth/mfa/recovery-codes",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = "123456" }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Single(upstream.RequestPayloads); // Only login.
    }

    [Theory]
    [InlineData(200)]
    [InlineData(409)]
    [InlineData(401)]
    [InlineData(0)]
    public async Task RecoveryCodes_UsesAuthenticatedApiAndOnlyDisplaysSuccessfulReplacement(int apiStatus)
    {
        var upstream = new RecordingHttpClientFactory(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/auth/pin-login") return SuccessfulLogin();
            Assert.Equal("/api/v1/auth/mfa/recovery-codes/regenerate", request.RequestUri.AbsolutePath);
            if (apiStatus == 0) throw new HttpRequestException("Offline");
            return new HttpResponseMessage((HttpStatusCode)apiStatus)
            {
                Content = JsonContent.Create(new { RecoveryCodes = new[] { "<replacement-code>" } })
            };
        });
        await using var factory = new PTDocWebFactory(upstream);
        using var client = await CreateRecoveryClientAsync(factory);
        using var formResponse = await client.GetAsync("/auth/mfa/recovery-codes?returnUrl=%2F%2Fevil.example");
        Assert.Equal(HttpStatusCode.OK, formResponse.StatusCode);
        Assert.True(formResponse.Headers.CacheControl?.NoStore);
        var document = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(await formResponse.Content.ReadAsStringAsync());
        var token = document.QuerySelector("input[name='__RequestVerificationToken']")!.GetAttribute("value")!;
        Assert.Equal("/", document.QuerySelector("input[name='returnUrl']")!.GetAttribute("value"));

        using var response = await client.PostAsync("/auth/mfa/recovery-codes", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["code"] = "123456",
            ["userId"] = Guid.NewGuid().ToString(),
            ["returnUrl"] = "//evil.example"
        }));
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Contains("ServerAPI", upstream.ClientNames);
        Assert.Equal("{\"code\":\"123456\"}", upstream.RequestPayloads.Last());
        Assert.DoesNotContain("evil.example", html, StringComparison.Ordinal);
        if (apiStatus == 200)
        {
            Assert.Contains("&lt;replacement-code&gt;", html, StringComparison.Ordinal);
            Assert.DoesNotContain("<replacement-code>", html, StringComparison.Ordinal);
            Assert.Contains("previous codes are invalid", html, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("replacement-code", html, StringComparison.Ordinal);
            Assert.Contains("role=\"alert\"", html, StringComparison.Ordinal);
            Assert.Contains("action=\"/auth/mfa/recovery-codes\"", html, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"recoveryCodes\":null}")]
    [InlineData("{\"recoveryCodes\":[]}")]
    public async Task RecoveryCodes_MissingOrNullCodesReturnRetryableForm(string payload)
    {
        var upstream = new RecordingHttpClientFactory(request =>
            request.RequestUri!.AbsolutePath == "/api/v1/auth/pin-login"
                ? SuccessfulLogin()
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json")
                });
        await using var factory = new PTDocWebFactory(upstream);
        using var client = await CreateRecoveryClientAsync(factory);
        using var formResponse = await client.GetAsync("/auth/mfa/recovery-codes");
        var document = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(await formResponse.Content.ReadAsStringAsync());
        var token = document.QuerySelector("input[name='__RequestVerificationToken']")!.GetAttribute("value")!;
        using var response = await client.PostAsync("/auth/mfa/recovery-codes", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["code"] = "123456"
        }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("response did not include recovery codes", html, StringComparison.Ordinal);
        Assert.Contains("role=\"alert\"", html, StringComparison.Ordinal);
        Assert.Contains("action=\"/auth/mfa/recovery-codes\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Save your new recovery codes", html, StringComparison.Ordinal);
    }

    private static HttpResponseMessage SuccessfulLogin() => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new
        {
            Status = "Succeeded",
            UserId = Guid.NewGuid(),
            Username = "recovery-user",
            Token = "session-token",
            ExpiresAt = DateTime.UtcNow.AddHours(1),
            Role = Roles.Admin
        })
    };

    private static async Task<HttpClient> CreateRecoveryClientAsync(PTDocWebFactory factory)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });
        using var response = await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = "recovery-user",
            ["pin"] = "12345678",
            ["returnUrl"] = "/settings"
        }));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return client;
    }

    private sealed class PTDocWebFactory(
        RecordingHttpClientFactory recordingHttpClientFactory,
        IReadOnlyDictionary<string, string?>? configuration = null)
        : WebApplicationFactory<PTDoc.Web.Components.App>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            if (configuration is not null)
            {
                builder.ConfigureAppConfiguration(config =>
                {
                    config.AddInMemoryCollection(configuration);
                });
            }

            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IHttpClientFactory>(recordingHttpClientFactory);
            });
        }
    }

    private sealed class RecordingHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> responder) : IHttpClientFactory
    {
        public List<string> RequestPayloads { get; } = [];
        public List<string> ClientNames { get; } = [];

        public HttpClient CreateClient(string name)
        {
            ClientNames.Add(name);
            return new HttpClient(new RecordingHandler(RequestPayloads, responder))
            {
                BaseAddress = new Uri("https://localhost")
            };
        }
    }

    private sealed class RecordingHandler(List<string> requestPayloads, Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
            {
                requestPayloads.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }

            return responder(request);
        }
    }
}
