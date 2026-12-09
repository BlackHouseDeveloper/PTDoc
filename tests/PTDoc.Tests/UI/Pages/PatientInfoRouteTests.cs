using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using PTDoc.Application.DTOs;
using PTDoc.Application.Insurance;
using PTDoc.Application.Providers;
using PTDoc.Application.ReferenceData;
using PTDoc.Application.Services;
using PTDoc.Infrastructure.ReferenceData;
using PTDoc.UI.Components.PatientInfo;
using PTDoc.UI.Components.PatientInfo.Models;
using PTDoc.UI.Pages.PatientInfo;
using PTDoc.UI.Services;
using System.Globalization;
using System.Text.Json;

namespace PTDoc.Tests.UI.Pages;

[Trait("Category", "CoreCi")]
public sealed class PatientInfoRouteTests : TestContext
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public PatientInfoRouteTests()
    {
        var providers = new Mock<IProviderDirectoryService>();
        providers.Setup(service => service.ListPatientRelationshipsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var insurance = new Mock<IInsurancePolicyService>();
        insurance.Setup(service => service.ListAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        insurance.Setup(service => service.ListAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Services.AddSingleton(providers.Object);
        Services.AddSingleton(insurance.Object);
        Services.AddSingleton<IIntakeReferenceDataCatalogService, IntakeReferenceDataCatalogService>();
    }

    [Fact]
    public void MalformedPatientInfoId_RedirectsToPatients()
    {
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton<IToastService, ToastService>();

        RenderComponent<PatientInfoPage>(parameters => parameters
            .Add(component => component.Id, "not-a-guid"));

        var navigation = Services.GetRequiredService<NavigationManager>();
        Assert.EndsWith("/patients", navigation.Uri, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingPatientInfoId_RedirectsToPatients()
    {
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton<IToastService, ToastService>();

        RenderComponent<PatientInfoPage>(parameters => parameters
            .Add(component => component.Id, "   "));

        var navigation = Services.GetRequiredService<NavigationManager>();
        Assert.EndsWith("/patients", navigation.Uri, StringComparison.Ordinal);
        patientService.Verify(
            service => service.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public void UnknownPatientId_ShowsPatientNotFoundRecoveryState()
    {
        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        patientService
            .Setup(service => service.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PTDoc.Application.DTOs.PatientResponse?)null);
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton<IToastService, ToastService>();

        var cut = RenderComponent<PatientInfoPage>(parameters => parameters
            .Add(component => component.Id, Guid.NewGuid().ToString()));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Patient not found.", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Back to Patients", cut.Markup, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task AuthorizationReferralHistoryPanel_AddHistoryEntry_RendersEditableRow()
    {
        var entries = new List<AuthorizationReferralHistoryEntryVm>();
        var cut = RenderComponent<AuthorizationReferralHistoryPanel>(parameters => parameters
            .Add(component => component.Model, entries)
            .Add(component => component.ModelChanged, updated => entries = updated));

        await cut.InvokeAsync(() => cut.FindAll("button")
            .Single(button => button.TextContent.Contains("Add history entry", StringComparison.Ordinal))
            .Click());

        cut.WaitForElement("#pi-auth-history-0-start");
        Assert.Equal("list", cut.Find(".pi-history-list").GetAttribute("role"));
        Assert.Equal("listitem", cut.Find(".pi-history-entry").GetAttribute("role"));
        Assert.Single(entries);
    }

    [Fact]
    public void AuthorizationReferralHistoryPanel_NewModelInstance_ReplacesLocalEntries()
    {
        var firstEntries = new List<AuthorizationReferralHistoryEntryVm>
        {
            new()
            {
                EntryId = "first-entry",
                ReferenceNumber = "AUTH-OLD"
            }
        };
        var replacementEntries = new List<AuthorizationReferralHistoryEntryVm>
        {
            new()
            {
                EntryId = "replacement-entry",
                ReferenceNumber = "AUTH-NEW"
            }
        };

        var cut = RenderComponent<AuthorizationReferralHistoryPanel>(parameters => parameters
            .Add(component => component.Model, firstEntries));

        cut.Find("#pi-auth-history-0-number").Input("AUTH-LOCAL");

        Assert.Equal("AUTH-OLD", firstEntries[0].ReferenceNumber);

        cut.SetParametersAndRender(parameters => parameters
            .Add(component => component.Model, replacementEntries));

        Assert.DoesNotContain("AUTH-OLD", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("AUTH-LOCAL", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("AUTH-NEW", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void AuthorizationReferralHistoryPanel_ClonesWhitespaceKeysAndTypesToStableDefaults()
    {
        var entries = new List<AuthorizationReferralHistoryEntryVm>
        {
            new()
            {
                EntryId = " row-id ",
                RecordType = " Authorization ",
                Status = " Active ",
                ReferenceNumber = "AUTH-123"
            }
        };
        List<AuthorizationReferralHistoryEntryVm>? updatedEntries = null;

        var cut = RenderComponent<AuthorizationReferralHistoryPanel>(parameters => parameters
            .Add(component => component.Model, entries)
            .Add(component => component.ModelChanged, updated => updatedEntries = updated));

        cut.WaitForElement(".pi-history-entry");
        Assert.Equal("Authorization", cut.Find("#pi-auth-history-0-type").GetAttribute("value"));
        Assert.Equal("Active", cut.Find("#pi-auth-history-0-status").GetAttribute("value"));
        Assert.Contains("AUTH-123", cut.Markup, StringComparison.Ordinal);

        cut.Find("#pi-auth-history-0-number").Input("AUTH-456");

        Assert.NotNull(updatedEntries);
        Assert.Equal("row-id", updatedEntries![0].EntryId);
        Assert.Equal("Authorization", updatedEntries[0].RecordType);
        Assert.Equal("Active", updatedEntries[0].Status);
        Assert.Equal("AUTH-456", updatedEntries[0].ReferenceNumber);
    }

    [Fact]
    public void PatientInfoPage_DefaultsBlankAuthorizationHistoryTypeToAuthorization()
    {
        var patientId = Guid.NewGuid();
        var payerInfoJson = JsonSerializer.Serialize(new
        {
            authorizationReferralHistory = new[]
            {
                new
                {
                    entryId = " blank-type-entry ",
                    recordType = " Authorization ",
                    status = " Active ",
                    referenceNumber = "AUTH-123"
                }
            }
        }, SerializerOptions);

        var patient = new PatientResponse
        {
            Id = patientId,
            FirstName = "Beta",
            LastName = "Patient",
            DateOfBirth = new DateTime(1990, 1, 1),
            PayerInfoJson = payerInfoJson
        };

        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(patient);
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton<IToastService, ToastService>();

        var cut = RenderComponent<PatientInfoPage>(parameters => parameters
            .Add(component => component.Id, patientId.ToString()));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Authorization", cut.Find("#pi-auth-history-0-type").GetAttribute("value"));
            Assert.Equal("Active", cut.Find("#pi-auth-history-0-status").GetAttribute("value"));
            Assert.Contains("AUTH-123", cut.Markup, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Save_PreservesStructuredAdjusterFieldsFromIntakePayerJson()
    {
        var patientId = Guid.NewGuid();
        var payerInfoJson = JsonSerializer.Serialize(new
        {
            insuranceCompanyName = "Primary Health",
            memberOrPolicyNumber = "PRI-123",
            secondaryInsuranceCompanyName = "Secondary Health",
            secondaryMemberOrPolicyNumber = "SEC-123",
            secondaryGroupNumber = "SEC-GRP",
            adjusterName = "Alex Adjuster",
            adjusterPhone = "555-0200",
            adjusterEmail = "adjuster@example.com",
            adjusterFax = " 555-0201 "
        }, SerializerOptions);
        UpdatePatientRequest? capturedRequest = null;

        var patient = new PatientResponse
        {
            Id = patientId,
            FirstName = "Beta",
            LastName = "Patient",
            DateOfBirth = new DateTime(1990, 1, 1),
            PayerInfoJson = payerInfoJson
        };

        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(patient);
        patientService
            .Setup(service => service.UpdateAsync(patientId, It.IsAny<UpdatePatientRequest>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, UpdatePatientRequest, CancellationToken>((_, request, _) => capturedRequest = request)
            .ReturnsAsync(patient);
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton<IToastService, ToastService>();

        var cut = RenderComponent<PatientInfoPage>(parameters => parameters
            .Add(component => component.Id, patientId.ToString()));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Secondary Health", cut.Markup, StringComparison.Ordinal);
            Assert.Equal("PRI-123", cut.Find("#pi-member-id").GetAttribute("value"));
            Assert.Contains("SEC-123", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Alex Adjuster", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("Fax: 555-0201", cut.Find("#pi-case-manager").TextContent, StringComparison.Ordinal);
            Assert.DoesNotContain("Fax:  555-0201", cut.Find("#pi-case-manager").TextContent, StringComparison.Ordinal);
        });

        cut.Find("#pi-insurance-name").Input("Updated Primary Health");
        cut.Find("button[aria-label='Save Changes']").Click();

        cut.WaitForAssertion(() => Assert.NotNull(capturedRequest?.PayerInfoJson));

        using var savedPayerInfo = JsonDocument.Parse(capturedRequest!.PayerInfoJson!);
        var root = savedPayerInfo.RootElement;
        Assert.Equal("Alex Adjuster", root.GetProperty("adjusterName").GetString());
        Assert.Equal("555-0200", root.GetProperty("adjusterPhone").GetString());
        Assert.Equal("adjuster@example.com", root.GetProperty("adjusterEmail").GetString());
        Assert.Equal("555-0201", root.GetProperty("adjusterFax").GetString());
        Assert.Equal("PRI-123", root.GetProperty("memberIdPolicyNumber").GetString());
        Assert.Equal("PRI-123", root.GetProperty("memberOrPolicyNumber").GetString());
        Assert.Equal("SEC-123", root.GetProperty("secondaryMemberIdPolicyNumber").GetString());
        Assert.Equal("SEC-123", root.GetProperty("secondaryMemberOrPolicyNumber").GetString());
        Assert.Equal("SEC-GRP", root.GetProperty("secondaryGroupNumber").GetString());
        Assert.False(root.TryGetProperty("caseManagerAdjusterContactInfo", out _));
    }

    [Fact]
    public void Save_PreservesPreviousAdjusterContactWithoutDuplicateEntry()
    {
        var patientId = Guid.NewGuid();
        var payerInfoJson = JsonSerializer.Serialize(new
        {
            insuranceCompanyName = "Primary Health",
            adjusterName = "Alex Adjuster",
            adjusterPhone = "555-0200",
            caseManagerAdjusterContactInfo = "Call Alex before re-auth submission.",
            authorizationReferralHistory = new[] { new { entryId = "stable", recordType = "Referral", futureField = new { source = "historical evidence" } } },
            futureCoverageEvidence = new { source = "preserve-me" }
        }, SerializerOptions);
        UpdatePatientRequest? capturedRequest = null;

        var patient = new PatientResponse
        {
            Id = patientId,
            FirstName = "Beta",
            LastName = "Patient",
            DateOfBirth = new DateTime(1990, 1, 1),
            PayerInfoJson = payerInfoJson
        };

        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(patient);
        patientService
            .Setup(service => service.UpdateAsync(patientId, It.IsAny<UpdatePatientRequest>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, UpdatePatientRequest, CancellationToken>((_, request, _) => capturedRequest = request)
            .ReturnsAsync(patient);
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton<IToastService, ToastService>();

        var cut = RenderComponent<PatientInfoPage>(parameters => parameters
            .Add(component => component.Id, patientId.ToString()));

        cut.WaitForAssertion(() =>
            Assert.Contains("Call Alex", cut.Find("#pi-case-manager").TextContent, StringComparison.Ordinal));

        Assert.Empty(cut.FindAll("textarea#pi-case-manager"));
        cut.Find("#pi-insurance-name").Input("Corrected Primary Health");
        cut.Find("button[aria-label='Save Changes']").Click();

        cut.WaitForAssertion(() => Assert.NotNull(capturedRequest?.PayerInfoJson));

        using var savedPayerInfo = JsonDocument.Parse(capturedRequest!.PayerInfoJson!);
        Assert.Equal(
            "Call Alex before re-auth submission.",
            savedPayerInfo.RootElement.GetProperty("caseManagerAdjusterContactInfo").GetString());
        Assert.Equal("historical evidence", savedPayerInfo.RootElement.GetProperty("authorizationReferralHistory")[0].GetProperty("futureField").GetProperty("source").GetString());
        Assert.Equal("preserve-me", savedPayerInfo.RootElement.GetProperty("futureCoverageEvidence").GetProperty("source").GetString());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("Medicare", false)]
    [InlineData("Medicare", true)]
    public void Save_NormalizesLegacyPayerDisplayValuesAndSkipsBlankFaxLabel(string? canonical, bool editType)
    {
        var patientId = Guid.NewGuid();
        var payerInfoJson = JsonSerializer.Serialize(new
        {
            insuranceCompanyName = "Primary Health",
            providerType = "Commercial",
            payerType = canonical,
            insurancePriority = "Primary",
            caseManagerAdjusterContactInfo = "   ",
            adjusterName = " Alex Adjuster ",
            adjusterPhone = " 555-0200 ",
            adjusterEmail = "   ",
            adjusterFax = "   "
        }, SerializerOptions);
        UpdatePatientRequest? capturedRequest = null;

        var patient = new PatientResponse
        {
            Id = patientId,
            FirstName = "Beta",
            LastName = "Patient",
            DateOfBirth = new DateTime(1990, 1, 1),
            PayerInfoJson = payerInfoJson
        };

        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(patient);
        patientService
            .Setup(service => service.UpdateAsync(patientId, It.IsAny<UpdatePatientRequest>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, UpdatePatientRequest, CancellationToken>((_, request, _) => capturedRequest = request)
            .ReturnsAsync(patient);
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton<IToastService, ToastService>();

        var cut = RenderComponent<PatientInfoPage>(parameters => parameters
            .Add(component => component.Id, patientId.ToString()));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(canonical is null ? "commercial" : "medicare", cut.Find("#pi-provider-type").GetAttribute("value"));
            Assert.Equal("primary", cut.Find("#pi-insurance-priority").GetAttribute("value"));
            Assert.Contains("Alex Adjuster", cut.Find("#pi-case-manager").TextContent, StringComparison.Ordinal);
            Assert.DoesNotContain("Fax:", cut.Find("#pi-case-manager").TextContent, StringComparison.Ordinal);
        });

        Assert.Empty(cut.FindAll("textarea#pi-case-manager"));
        if (editType) cut.Find("#pi-provider-type").Change("workers_comp");
        cut.Find("#pi-insurance-name").Input("Updated Primary Health");
        cut.Find("button[aria-label='Save Changes']").Click();

        cut.WaitForAssertion(() => Assert.NotNull(capturedRequest?.PayerInfoJson));

        using var savedPayerInfo = JsonDocument.Parse(capturedRequest!.PayerInfoJson!);
        var root = savedPayerInfo.RootElement;
        Assert.Equal(editType ? "workers_comp" : canonical is null ? "commercial" : "medicare", root.GetProperty("providerType").GetString());
        if (canonical is not null) Assert.Equal(editType ? "Workers' Compensation" : canonical, root.GetProperty("payerType").GetString());
        Assert.Equal("primary", root.GetProperty("insurancePriority").GetString());
        Assert.Equal("Alex Adjuster", root.GetProperty("adjusterName").GetString());
        Assert.Equal("555-0200", root.GetProperty("adjusterPhone").GetString());
        Assert.False(root.TryGetProperty("adjusterEmail", out _));
        Assert.False(root.TryGetProperty("adjusterFax", out _));
        Assert.False(root.TryGetProperty("caseManagerAdjusterContactInfo", out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("\"Unknown\"")]
    [InlineData("\"Yes\"")]
    [InlineData("\"No\"")]
    [InlineData("\"  Pending verification  \"")]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("0")]
    public void RemovedRequirementControl_PreservesStoredStatusAndAuthorizationNumber(string? requirementJson)
    {
        var patientId = Guid.NewGuid();
        var values = new Dictionary<string, object?>
        {
            ["authorizationNumber"] = "AUTH-HISTORY",
            ["insuranceCompanyName"] = "Original Carrier",
            ["legacyExtension"] = new { codes = new[] { 3, 5 } }
        };
        if (requirementJson is not null)
            values["authorizationRequired"] = JsonSerializer.Deserialize<JsonElement>(requirementJson);
        var patient = new PatientResponse
        {
            Id = patientId,
            AuthorizationNumber = "REGISTRATION-HISTORY",
            PayerInfoJson = JsonSerializer.Serialize(values)
        };
        UpdatePatientRequest? captured = null;
        var service = new Mock<IPatientService>();
        service.Setup(value => value.GetByIdAsync(patientId, It.IsAny<CancellationToken>())).ReturnsAsync(patient);
        service.Setup(value => value.UpdateAsync(patientId, It.IsAny<UpdatePatientRequest>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, UpdatePatientRequest, CancellationToken>((_, request, _) => captured = request).ReturnsAsync(patient);
        Services.AddSingleton(service.Object);
        Services.AddSingleton<IToastService, ToastService>();
        var cut = RenderComponent<PatientInfoPage>(parameters => parameters.Add(value => value.Id, patientId.ToString()));
        cut.WaitForAssertion(() => Assert.Equal("AUTH-HISTORY", cut.Find("#pi-auth-number").GetAttribute("value")));
        Assert.Empty(cut.FindAll("#pi-auth-required"));
        cut.Find("#pi-insurance-name").Input("Updated Carrier");
        cut.Find("button[aria-label='Save Changes']").Click();
        cut.WaitForAssertion(() => Assert.NotNull(captured));
        using var saved = JsonDocument.Parse(captured!.PayerInfoJson!);
        Assert.Equal("AUTH-HISTORY", saved.RootElement.GetProperty("authorizationNumber").GetString());
        Assert.Equal("Updated Carrier", saved.RootElement.GetProperty("insuranceCompanyName").GetString());
        Assert.Equal("[3,5]", saved.RootElement.GetProperty("legacyExtension").GetProperty("codes").GetRawText());
        Assert.Contains("REGISTRATION-HISTORY", cut.Markup, StringComparison.Ordinal);
        Assert.Null(captured.AuthorizationNumber);
        if (requirementJson is null)
            Assert.False(saved.RootElement.TryGetProperty("authorizationRequired", out _));
        else
            Assert.Equal(requirementJson, saved.RootElement.GetProperty("authorizationRequired").GetRawText());
    }

    [Fact]
    public void AuthorizationDetailsPanel_DetailsAvailableWithoutRequirementControl()
    {
        var cut = RenderComponent<AuthorizationDetailsPanel>(parameters => parameters
            .Add(component => component.Model, new AuthorizationDetailsVm()));
        Assert.NotEmpty(cut.FindAll("#pi-auth-number"));
        Assert.DoesNotContain("Select Yes", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void AuthorizationDetailsPanel_DateRangeValidation_UsesInvariantCulture()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUICulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-GB");
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-GB");

        try
        {
            var cut = RenderComponent<AuthorizationDetailsPanel>(parameters => parameters
                .Add(component => component.Model, new AuthorizationDetailsVm
                {
                    AuthorizationStartDate = "03/04/2026",
                    AuthorizationEndDate = "04/03/2026"
                }));

            Assert.DoesNotContain(
                "Authorization / Referral Start Date must be on or before Authorization / Referral End Date.",
                cut.Markup,
                StringComparison.Ordinal);

            cut.SetParametersAndRender(parameters => parameters
                .Add(component => component.Model, new AuthorizationDetailsVm
                {
                    AuthorizationStartDate = "04/03/2026",
                    AuthorizationEndDate = "03/04/2026"
                }));

            Assert.Contains(
                "Authorization / Referral Start Date must be on or before Authorization / Referral End Date.",
                cut.Markup,
                StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUICulture;
        }
    }

    [Fact]
    public void AuthorizationDetailsPanel_SuppressesDateSummaryWhenFieldErrorsAreProvided()
    {
        var cut = RenderComponent<AuthorizationDetailsPanel>(parameters => parameters
            .Add(component => component.Model, new AuthorizationDetailsVm
            {
                AuthorizationStartDate = "2026-04-01",
                AuthorizationEndDate = "2026-03-01"
            })
            .Add(component => component.FieldErrors, new Dictionary<string, string>
            {
                ["authStart"] = "Authorization / Referral Start Date must be on or before Authorization / Referral End Date.",
                ["authEnd"] = "Authorization / Referral End Date must be on or after Authorization / Referral Start Date."
            }));

        Assert.Empty(cut.FindAll(".pi-auth-date-range-error"));
        Assert.Contains(
            "Authorization / Referral Start Date must be on or before Authorization / Referral End Date.",
            cut.Markup,
            StringComparison.Ordinal);
    }

    [Fact]
    public void AuthorizationDateRangeValidation_DisablesSaveWhenStartIsAfterEnd()
    {
        var patientId = Guid.NewGuid();
        var patient = new PatientResponse
        {
            Id = patientId,
            FirstName = "Beta",
            LastName = "Patient",
            DateOfBirth = new DateTime(1990, 1, 1),
            PayerInfoJson = """{"legacyRecord":true}"""
        };

        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(patient);
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton<IToastService, ToastService>();

        var cut = RenderComponent<PatientInfoPage>(parameters => parameters
            .Add(component => component.Id, patientId.ToString()));

        cut.WaitForAssertion(() =>
            Assert.NotEmpty(cut.FindAll("#pi-auth-number")));

        cut.Find("#pi-auth-start").Input("2026-04-01");
        cut.Find("#pi-auth-end").Input("2026-03-01");

        cut.WaitForAssertion(() =>
        {
            Assert.Contains(
                "Authorization / Referral Start Date must be on or before Authorization / Referral End Date.",
                cut.Markup,
                StringComparison.Ordinal);
            Assert.True(cut.Find("button[aria-label='Save Changes']").HasAttribute("disabled"));
        });

        patientService.Verify(
            service => service.UpdateAsync(patientId, It.IsAny<UpdatePatientRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public void AuthorizationDateRangeValidation_DisablesSaveWhenDatesAreInvalid()
    {
        var patientId = Guid.NewGuid();
        var patient = new PatientResponse
        {
            Id = patientId,
            FirstName = "Beta",
            LastName = "Patient",
            DateOfBirth = new DateTime(1990, 1, 1),
            PayerInfoJson = """{"legacyRecord":true}"""
        };

        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(patient);
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton<IToastService, ToastService>();

        var cut = RenderComponent<PatientInfoPage>(parameters => parameters
            .Add(component => component.Id, patientId.ToString()));

        cut.WaitForAssertion(() =>
            Assert.NotEmpty(cut.FindAll("#pi-auth-number")));

        cut.Find("#pi-auth-start").Input("not a date");
        cut.Find("#pi-auth-end").Input("also invalid");

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(2, cut.Markup.Split("Use a valid date.").Length - 1);
            Assert.True(cut.Find("button[aria-label='Save Changes']").HasAttribute("disabled"));
        });

        patientService.Verify(
            service => service.UpdateAsync(patientId, It.IsAny<UpdatePatientRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public void AuthorizationDateRangeValidation_DisablesSaveWhenOneProvidedDateIsInvalid()
    {
        var patientId = Guid.NewGuid();
        var patient = new PatientResponse
        {
            Id = patientId,
            FirstName = "Beta",
            LastName = "Patient",
            DateOfBirth = new DateTime(1990, 1, 1),
            PayerInfoJson = """{"legacyRecord":true}"""
        };

        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(patient);
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton<IToastService, ToastService>();

        var cut = RenderComponent<PatientInfoPage>(parameters => parameters
            .Add(component => component.Id, patientId.ToString()));

        cut.WaitForAssertion(() =>
            Assert.NotEmpty(cut.FindAll("#pi-auth-number")));

        cut.Find("#pi-auth-start").Input("not a date");

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Use a valid date.", cut.Markup, StringComparison.Ordinal);
            Assert.True(cut.Find("button[aria-label='Save Changes']").HasAttribute("disabled"));
        });

        patientService.Verify(
            service => service.UpdateAsync(patientId, It.IsAny<UpdatePatientRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public void NumericValidation_UsesInvariantCultureForCostSharingFields()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUICulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");

        try
        {
            var patientId = Guid.NewGuid();
            var patient = new PatientResponse
            {
                Id = patientId,
                FirstName = "Beta",
                LastName = "Patient",
                DateOfBirth = new DateTime(1990, 1, 1),
                PayerInfoJson = """{"legacyRecord":true}"""
            };

            var patientService = new Mock<IPatientService>(MockBehavior.Strict);
            patientService
                .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(patient);
            Services.AddSingleton(patientService.Object);
            Services.AddSingleton<IToastService, ToastService>();

            var cut = RenderComponent<PatientInfoPage>(parameters => parameters
                .Add(component => component.Id, patientId.ToString()));

            cut.WaitForAssertion(() =>
                Assert.Contains("Patient &amp; Payer Information", cut.Markup, StringComparison.Ordinal));

            cut.Find("#pi-copay-amount").Input(" 35.50 ");

            cut.WaitForAssertion(() =>
            {
                Assert.DoesNotContain("Must be a non-negative number.", cut.Markup, StringComparison.Ordinal);
                Assert.False(cut.Find("button[aria-label='Save Changes']").HasAttribute("disabled"));
            });
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUICulture;
        }
    }

    [Fact]
    public async Task Save_PersistsCostSharingVisitLimitsAndAuthorizationReferralHistory()
    {
        var patientId = Guid.NewGuid();
        UpdatePatientRequest? capturedRequest = null;

        var patient = new PatientResponse
        {
            Id = patientId,
            FirstName = "Beta",
            LastName = "Patient",
            DateOfBirth = new DateTime(1990, 1, 1),
            PayerInfoJson = """{"legacyRecord":true}"""
        };

        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(patient);
        patientService
            .Setup(service => service.UpdateAsync(patientId, It.IsAny<UpdatePatientRequest>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, UpdatePatientRequest, CancellationToken>((_, request, _) => capturedRequest = request)
            .ReturnsAsync(patient);
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton<IToastService, ToastService>();

        var cut = RenderComponent<PatientInfoPage>(parameters => parameters
            .Add(component => component.Id, patientId.ToString()));

        cut.WaitForAssertion(() =>
            Assert.NotEmpty(cut.FindAll("#pi-auth-number")));

        cut.Find("#pi-auth-type").Change("pcp_referral");
        cut.Find("#pi-auth-number").Input("REF-123");
        cut.Find("#pi-deductible-amount").Input("1500");
        cut.Find("#pi-deductible-met").Input("250");
        cut.Find("#pi-oop-max").Input("6000");
        cut.Find("#pi-oop-met").Input("750");
        cut.Find("#pi-copay-amount").Input("35");
        cut.Find("#pi-coinsurance-percent").Input("20");
        cut.Find("#pi-visit-limit-type").Change("visits");
        cut.Find("#pi-visit-limit-period").Change("authorization_period");
        cut.Find("#pi-total-visit-limit").Input("20");
        await cut.InvokeAsync(() => cut.FindAll("button")
            .Single(button => button.TextContent.Contains("Add history entry", StringComparison.Ordinal))
            .Click());
        cut.WaitForElement("#pi-auth-history-0-type");
        cut.Find("#pi-auth-history-0-type").Change("PCP Referral");
        cut.Find("#pi-auth-history-0-number").Input("REF-HIST-1");
        cut.Find("#pi-auth-history-0-status").Change("Active");
        cut.Find("#pi-auth-history-0-start").Input("2026-01-01");
        cut.Find("#pi-auth-history-0-end").Input("2026-03-31");
        cut.Find("#pi-auth-history-0-units").Input("12");
        cut.Find("#pi-auth-history-0-notes").Input("Initial PCP referral note.");

        cut.Find("button[aria-label='Save Changes']").Click();

        cut.WaitForAssertion(() => Assert.NotNull(capturedRequest?.PayerInfoJson));

        using var savedPayerInfo = JsonDocument.Parse(capturedRequest!.PayerInfoJson!);
        var root = savedPayerInfo.RootElement;
        Assert.Equal("1500", root.GetProperty("deductibleAmount").GetString());
        Assert.Equal("250", root.GetProperty("deductibleMet").GetString());
        Assert.Equal("6000", root.GetProperty("outOfPocketMaximum").GetString());
        Assert.Equal("750", root.GetProperty("outOfPocketMet").GetString());
        Assert.Equal("35", root.GetProperty("copayAmount").GetString());
        Assert.Equal("20", root.GetProperty("coinsurancePercent").GetString());
        Assert.Equal("visits", root.GetProperty("visitLimitType").GetString());
        Assert.Equal("authorization_period", root.GetProperty("visitLimitPeriod").GetString());
        Assert.Equal("20", root.GetProperty("totalVisitLimit").GetString());

        var history = root.GetProperty("authorizationReferralHistory");
        Assert.Equal("PCP Referral", history[0].GetProperty("recordType").GetString());
        Assert.Equal("REF-HIST-1", history[0].GetProperty("referenceNumber").GetString());
        Assert.Equal("Active", history[0].GetProperty("status").GetString());
        Assert.Equal("2026-01-01", history[0].GetProperty("startDate").GetString());
        Assert.Equal("2026-03-31", history[0].GetProperty("endDate").GetString());
        Assert.Equal("12", history[0].GetProperty("visitsOrUnitsAuthorized").GetString());
        Assert.Equal("Initial PCP referral note.", history[0].GetProperty("notes").GetString());
    }

    [Fact]
    public async Task AuthorizationReferralHistory_OverlappingDates_DisablesSave()
    {
        var patientId = Guid.NewGuid();
        var patient = new PatientResponse
        {
            Id = patientId,
            FirstName = "Beta",
            LastName = "Patient",
            DateOfBirth = new DateTime(1990, 1, 1),
            PayerInfoJson = """{"legacyRecord":true}"""
        };

        var patientService = new Mock<IPatientService>(MockBehavior.Strict);
        patientService
            .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(patient);
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton<IToastService, ToastService>();

        var cut = RenderComponent<PatientInfoPage>(parameters => parameters
            .Add(component => component.Id, patientId.ToString()));

        cut.WaitForAssertion(() =>
            Assert.Contains("Authorization / PCP Referral History", cut.Markup, StringComparison.Ordinal));

        var addButton = cut.FindAll("button").Single(button => button.TextContent.Contains("Add history entry", StringComparison.Ordinal));
        await cut.InvokeAsync(() => addButton.Click());
        cut.WaitForElement("#pi-auth-history-0-start");
        await cut.InvokeAsync(() => cut.FindAll("button")
            .Single(button => button.TextContent.Contains("Add history entry", StringComparison.Ordinal))
            .Click());
        cut.WaitForElement("#pi-auth-history-1-start");
        cut.Find("#pi-auth-history-0-start").Input("2026-01-01");
        cut.Find("#pi-auth-history-0-end").Input("2026-03-31");
        cut.Find("#pi-auth-history-1-start").Input("2026-03-01");
        cut.Find("#pi-auth-history-1-end").Input("2026-04-30");

        Assert.Contains("Authorization / PCP referral history has date or numeric issues", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("History date ranges cannot overlap.", cut.Markup, StringComparison.Ordinal);
        Assert.True(cut.Find("button[aria-label='Save Changes']").HasAttribute("disabled"));
    }

    [Fact]
    public async Task AuthorizationReferralHistory_DateValidation_UsesInvariantCulture()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUICulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-GB");
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-GB");

        try
        {
            var patientId = Guid.NewGuid();
            var patient = new PatientResponse
            {
                Id = patientId,
                FirstName = "Beta",
                LastName = "Patient",
                DateOfBirth = new DateTime(1990, 1, 1),
                PayerInfoJson = """{"legacyRecord":true}"""
            };

            var patientService = new Mock<IPatientService>(MockBehavior.Strict);
            patientService
                .Setup(service => service.GetByIdAsync(patientId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(patient);
            Services.AddSingleton(patientService.Object);
            Services.AddSingleton<IToastService, ToastService>();

            var cut = RenderComponent<PatientInfoPage>(parameters => parameters
                .Add(component => component.Id, patientId.ToString()));

            cut.WaitForAssertion(() =>
                Assert.Contains("Authorization / PCP Referral History", cut.Markup, StringComparison.Ordinal));

            var addButton = cut.FindAll("button")
                .Single(button => button.TextContent.Contains("Add history entry", StringComparison.Ordinal));
            await cut.InvokeAsync(() => addButton.Click());
            cut.WaitForElement("#pi-auth-history-0-start");
            await cut.InvokeAsync(() => cut.FindAll("button")
                .Single(button => button.TextContent.Contains("Add history entry", StringComparison.Ordinal))
                .Click());
            cut.WaitForElement("#pi-auth-history-1-start");

            cut.Find("#pi-auth-history-0-start").Input("2026-03-01");
            cut.Find("#pi-auth-history-0-end").Input("2026-03-31");
            cut.Find("#pi-auth-history-1-start").Input("03/15/2026");
            cut.Find("#pi-auth-history-1-end").Input("04/01/2026");

            Assert.DoesNotContain("Use a valid date.", cut.Markup, StringComparison.Ordinal);
            Assert.Contains("History date ranges cannot overlap.", cut.Markup, StringComparison.Ordinal);
            Assert.True(cut.Find("button[aria-label='Save Changes']").HasAttribute("disabled"));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUICulture;
        }
    }
    [Fact]
    public void LegacySave_UsesLoadedPatientVersion_AndKeepsEditsOnConflict()
    {
        var patient = new PatientResponse
        {
            Id = Guid.NewGuid(),
            FirstName = "Synthetic",
            LastName = "Legacy",
            LastModifiedUtc = DateTime.UtcNow,
            PayerInfoJson = """{"insuranceCompanyName":"Original"}"""
        };
        var patientService = new Mock<IPatientService>();
        patientService.Setup(x => x.GetByIdAsync(patient.Id, It.IsAny<CancellationToken>())).ReturnsAsync(patient);
        UpdatePatientRequest? captured = null;
        patientService.Setup(x => x.UpdateAsync(patient.Id, It.IsAny<UpdatePatientRequest>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, UpdatePatientRequest, CancellationToken>((_, value, _) => captured = value)
            .ThrowsAsync(new HttpRequestException("Conflict", null, System.Net.HttpStatusCode.Conflict));
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton<IToastService, ToastService>();
        var cut = RenderComponent<PatientInfoPage>(parameters => parameters.Add(c => c.Id, patient.Id.ToString()));
        cut.Find("#pi-insurance-name").Input("Retained edit");
        cut.Find("button[aria-label='Save Changes']").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(patient.LastModifiedUtc, captured!.ExpectedLastModifiedUtc);
            Assert.Contains("Your edits are still here", cut.Find(".pi-save-error").TextContent);
            Assert.Equal("Retained edit", cut.Find("#pi-insurance-name").GetAttribute("value"));
        });
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Discard changes and reload").Click();
        cut.WaitForAssertion(() => Assert.Equal("Original", cut.Find("#pi-insurance-name").GetAttribute("value")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WorkflowSave_RefreshesCleanPayerFormAndPreservesDirtyDraft(bool dirty)
    {
        var patientId = Guid.NewGuid();
        var originalVersion = DateTime.UtcNow;
        var savedVersion = originalVersion.AddMinutes(1);
        PatientResponse Snapshot(DateTime version, string carrier) => new()
        {
            Id = patientId,
            LastModifiedUtc = version,
            PayerInfoJson = JsonSerializer.Serialize(new { insuranceCompanyName = carrier })
        };
        var patientService = new Mock<IPatientService>();
        patientService.SetupSequence(x => x.GetByIdAsync(patientId, default))
            .ReturnsAsync(Snapshot(originalVersion, "Original"))
            .ReturnsAsync(Snapshot(savedVersion, "Refreshed"));
        patientService.Setup(x => x.UpdateAsync(patientId, It.IsAny<UpdatePatientRequest>(), default))
            .ReturnsAsync(Snapshot(savedVersion.AddMinutes(1), "Edited"));
        var insurance = new Mock<IInsurancePolicyService>();
        insurance.Setup(x => x.ListAsync(patientId, true, default)).ReturnsAsync([]);
        insurance.Setup(x => x.SaveWorkflowAsync(patientId, null, It.IsAny<SaveInsurancePolicyWorkflowRequest>(), default))
            .ReturnsAsync(new InsurancePolicyDto { Id = Guid.NewGuid(), PatientId = patientId, CarrierDisplayName = "Workflow carrier" });
        Services.AddSingleton(insurance.Object);
        Services.AddSingleton(patientService.Object);
        Services.AddSingleton<IToastService, ToastService>();
        var cut = RenderComponent<PatientInfoPage>(p => p.Add(c => c.Id, patientId.ToString()));
        if (dirty) cut.Find("#pi-insurance-name").Input("Edited");
        cut.FindAll("button").Single(b => b.TextContent == "Add policy").Click();
        cut.Find("input[list='insurance-carrier-options']").Input("Workflow carrier");
        cut.FindAll("button").Single(b => b.TextContent == "Save policy and referrals").Click();
        cut.WaitForAssertion(() => Assert.Equal(dirty ? "Edited" : "Refreshed", cut.Find("#pi-insurance-name").GetAttribute("value")));
        if (!dirty) cut.Find("#pi-insurance-name").Input("Edited");
        cut.Find("button[aria-label='Save Changes']").Click();
        patientService.Verify(x => x.UpdateAsync(patientId, It.Is<UpdatePatientRequest>(r =>
            r.ExpectedLastModifiedUtc == (dirty ? originalVersion : savedVersion)), default), Times.Once);
    }

    [Fact]
    public async Task SwitchingPatientRoute_ClearsLegacyCoverageWhileLoadingNextChart()
    {
        var first = new PatientResponse { Id = Guid.NewGuid(), PayerInfoJson = """{"insuranceCompanyName":"First carrier"}""" };
        var second = new PatientResponse { Id = Guid.NewGuid(), PayerInfoJson = """{"insuranceCompanyName":"Second carrier"}""" };
        var pending = new TaskCompletionSource<PatientResponse?>();
        var patients = new Mock<IPatientService>();
        patients.Setup(x => x.GetByIdAsync(first.Id, default)).ReturnsAsync(first);
        patients.Setup(x => x.GetByIdAsync(second.Id, default)).Returns(pending.Task);
        Services.AddSingleton(patients.Object);
        Services.AddSingleton<IToastService, ToastService>();
        var cut = RenderComponent<PatientInfoPage>(p => p.Add(c => c.Id, first.Id.ToString()));
        Assert.Equal("First carrier", cut.Find("#pi-insurance-name").GetAttribute("value"));
        cut.SetParametersAndRender(p => p.Add(c => c.Id, second.Id.ToString()));
        Assert.Empty(cut.FindAll("#pi-insurance-name"));
        await cut.InvokeAsync(() => pending.SetResult(second));
        cut.WaitForAssertion(() => Assert.Equal("Second carrier", cut.Find("#pi-insurance-name").GetAttribute("value")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("OLD-PATIENT-NUMBER")]
    public void EmptyPayerJson_UsesPolicyEditorAndShowsAnyPatientRecordNumber(string? number)
    {
        var patient = new PatientResponse { Id = Guid.NewGuid(), AuthorizationNumber = number, PayerInfoJson = "{}" };
        var service = new Mock<IPatientService>();
        service.Setup(x => x.GetByIdAsync(patient.Id, It.IsAny<CancellationToken>())).ReturnsAsync(patient);
        Services.AddSingleton(service.Object);
        Services.AddSingleton<IToastService, ToastService>();
        var cut = RenderComponent<PatientInfoPage>(parameters => parameters.Add(c => c.Id, patient.Id.ToString()));
        Assert.Empty(cut.FindAll("#pi-insurance-name"));
        Assert.Equal(number is not null, cut.Markup.Contains("Patient record authorization number", StringComparison.Ordinal));
        if (number is not null)
            Assert.Contains(number, cut.Markup, StringComparison.Ordinal);
        Assert.Single(cut.FindAll("button").Where(b => b.TextContent.Trim() == "Add policy"));
    }

}
