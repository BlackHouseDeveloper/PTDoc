using System;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PTDoc.Api.Patients;
using PTDoc.Application.Compliance;
using PTDoc.Application.DTOs;
using PTDoc.Application.Integrations;
using PTDoc.Application.Identity;
using PTDoc.Application.Intake;
using PTDoc.Application.Notes.Workspace;
using PTDoc.Application.Services;
using PTDoc.Application.Settings;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Compliance;
using PTDoc.Infrastructure.Data;
using PTDoc.Infrastructure.Data.Interceptors;
using PTDoc.Infrastructure.Data.Migrations;
using PTDoc.Infrastructure.Outcomes;
using PTDoc.Infrastructure.ReferenceData;
using PTDoc.Infrastructure.Services;
using PTDoc.Infrastructure.Settings;
using Xunit;

namespace PTDoc.Tests.Integration;

[Trait("Category", "DatabaseProvider")]
public sealed class DatabaseProviderSmokeTests : IDisposable
{
    private const string PreviousSettingsMigration = "AddClinicalVisitOrdinal";
    private const string MigrationsAlreadyAppliedVariable = "CI_DB_MIGRATIONS_ALREADY_APPLIED";
    private const string ProviderVariable = "DB_PROVIDER";
    private SqliteConnection? _sqliteConnection;

    [SkippableFact]
    public async Task VisitLimitUpgrade_ImportsOnlyUnambiguousValidCoverage_AndLaterClearsStayCleared()
    {
        await using var db = await CreateConfiguredContextAsync();
        if (ShouldApplyRuntimeMigrations()) await db.Database.MigrateAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var clinic = new Clinic { Name = "Limit migration", Slug = $"limit-migration-{Guid.NewGuid():N}" };
        db.Clinics.Add(clinic);
        PatientInsurancePolicy Seed(string json)
        {
            var patient = new Patient { ClinicId = clinic.Id, FirstName = "Synthetic", LastName = "Limit", DateOfBirth = DateTime.UnixEpoch, PayerInfoJson = json };
            var policy = new PatientInsurancePolicy { ClinicId = clinic.Id, PatientId = patient.Id, CarrierDisplayName = "Carrier", MemberOrPolicyNumber = "M1" };
            db.AddRange(patient, policy);
            return policy;
        }
        const string legacy = """{"insuranceCompanyName":"Carrier","memberOrPolicyNumber":"M1","TotalVisitLimit":"20.50","visitLimitType":"visits"}""";
        var matched = Seed(legacy);
        var typeOnly = Seed("""{"insuranceCompanyName":"Carrier","visitLimitType":"none"}""");
        var otherMember = Seed(legacy.Replace("M1", "different"));
        var malformed = Seed("invalid json");
        var noIdentity = Seed("""{"totalVisitLimit":"12"}""");
        var selfPay = Seed("""{"providerType":"self_pay","totalVisitLimit":"8"}""");
        selfPay.PayerType = InsurancePayerType.SelfPay;
        selfPay.CarrierDisplayName = null;
        var invalidAmount = Seed(legacy.Replace("20.50", "20x"));
        var invalidType = Seed(legacy.Replace("visits", "per year"));
        var ambiguous = Seed(legacy);
        var archived = new PatientInsurancePolicy
        {
            ClinicId = clinic.Id,
            PatientId = ambiguous.PatientId,
            CarrierDisplayName = "Carrier",
            MemberOrPolicyNumber = "M1",
            IsArchived = true
        };
        db.PatientInsurancePolicies.Add(archived);
        var secondary = Seed(legacy);
        secondary.CoveragePriority = InsuranceCoveragePriority.Secondary;
        await db.SaveChangesAsync();

        var builder = new MigrationBuilder(db.Database.ProviderName!);
        PolicyVisitLimitBackfill.Apply(builder);
        foreach (var operation in builder.Operations.Cast<SqlOperation>())
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = operation.Sql;
            await command.ExecuteNonQueryAsync();
        }
        db.ChangeTracker.Clear();
        var profile = await IntakeProfilePrefillReader.ReadAsync(db, matched.PatientId, clinic.Id);
        Assert.Equal("20.5", profile!.TotalVisitLimit);
        Assert.Equal("visits", profile.VisitLimitType);
        Assert.True(profile.PrimaryPolicyModifiedUtc > matched.LastModifiedUtc);
        Assert.Equal(8m, (await db.PatientInsurancePolicies.FindAsync(selfPay.Id))!.TotalVisitLimit);
        var typeOnlyPolicy = await db.PatientInsurancePolicies.FindAsync(typeOnly.Id);
        Assert.Null(typeOnlyPolicy!.TotalVisitLimit);
        Assert.Equal("none", typeOnlyPolicy.VisitLimitType);
        foreach (var skipped in new[] { otherMember, malformed, noIdentity, invalidAmount, invalidType, ambiguous, archived, secondary })
        {
            var row = await db.PatientInsurancePolicies.FindAsync(skipped.Id);
            Assert.Null(row!.TotalVisitLimit);
            Assert.Null(row.VisitLimitType);
        }
        var imported = await db.PatientInsurancePolicies.FindAsync(matched.Id);
        imported!.TotalVisitLimit = null;
        imported.VisitLimitType = null;
        await db.SaveChangesAsync();
        var cleared = await IntakeProfilePrefillReader.ReadAsync(db, matched.PatientId, clinic.Id);
        Assert.Null(cleared!.TotalVisitLimit);
        Assert.Null(cleared.VisitLimitType);
    }

    [SkippableFact]
    public async Task PostgresInsuranceWorkflow_ReturnsReusablePolicyAndChildVersions()
    {
        Skip.If(!string.Equals(Environment.GetEnvironmentVariable(ProviderVariable), "postgres", StringComparison.OrdinalIgnoreCase),
            "This regression exercises PostgreSQL timestamp storage.");
        var identity = new Mock<IIdentityContextAccessor>();
        identity.Setup(accessor => accessor.GetCurrentUserId()).Returns(Guid.NewGuid());
        var clock = new Mock<TimeProvider>();
        clock.Setup(provider => provider.GetUtcNow()).Returns(new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero).AddTicks(7));
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("Database__ConnectionString"), provider => provider.MigrationsAssembly("PTDoc.Infrastructure.Migrations.Postgres"))
            .AddInterceptors(new SyncMetadataInterceptor(identity.Object, clock.Object)).Options;
        await using var db = new ApplicationDbContext(options);
        if (ShouldApplyRuntimeMigrations()) await db.Database.MigrateAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var clinic = new Clinic { Name = "Insurance precision", Slug = $"insurance-precision-{Guid.NewGuid():N}" };
        var patient = new Patient { ClinicId = clinic.Id, FirstName = "Synthetic", LastName = "Coverage", DateOfBirth = DateTime.UnixEpoch };
        db.AddRange(clinic, patient);
        await db.SaveChangesAsync();
        var tenant = new Mock<ITenantContextAccessor>();
        tenant.Setup(accessor => accessor.GetCurrentClinicId()).Returns(clinic.Id);
        var service = new InsurancePolicyService(db, tenant.Object, identity.Object);
        var created = await service.SaveWorkflowAsync(patient.Id, null, new()
        {
            Policy = new() { CarrierDisplayName = "Synthetic payer", EffectiveStartDate = new(2026, 1, 1) },
            Authorizations = [new() { Values = new() { ReferenceNumber = "Original", StartDate = new(2026, 1, 2) } }]
        }, default);
        var child = Assert.Single(created.Authorizations);
        db.ChangeTracker.Clear();
        var saved = await service.SaveWorkflowAsync(patient.Id, created.Id, new()
        {
            Policy = new() { CarrierDisplayName = "Synthetic payer", ExpectedLastModifiedUtc = created.LastModifiedUtc },
            Authorizations = [new() { Id = child.Id, Values = new() { ReferenceNumber = "Corrected", ExpectedLastModifiedUtc = child.LastModifiedUtc } }]
        }, default);
        Assert.True(saved.LastModifiedUtc > created.LastModifiedUtc);
        Assert.True(Assert.Single(saved.Authorizations).LastModifiedUtc > child.LastModifiedUtc);
        db.ChangeTracker.Clear();
        var reloaded = Assert.Single(await service.ListAsync(patient.Id, default));
        Assert.Equal(saved.LastModifiedUtc, reloaded.LastModifiedUtc);
        Assert.Equal(saved.Authorizations[0].LastModifiedUtc, Assert.Single(reloaded.Authorizations).LastModifiedUtc);
    }

    [SkippableFact]
    public async Task PostgresPatientCreateAndUpdates_ReturnUsableVersionsAndRejectStaleSave()
    {
        Skip.If(!string.Equals(Environment.GetEnvironmentVariable(ProviderVariable), "postgres", StringComparison.OrdinalIgnoreCase),
            "This regression exercises PostgreSQL timestamp storage.");
        var identity = new Mock<IIdentityContextAccessor>();
        identity.Setup(accessor => accessor.GetCurrentUserId()).Returns(Guid.NewGuid());
        var clock = new Mock<TimeProvider>();
        clock.Setup(provider => provider.GetUtcNow()).Returns(new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero).AddTicks(7));
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("Database__ConnectionString"), provider => provider.MigrationsAssembly("PTDoc.Infrastructure.Migrations.Postgres"))
            .AddInterceptors(new SyncMetadataInterceptor(identity.Object, clock.Object)).Options;
        await using var db = new ApplicationDbContext(options);
        if (ShouldApplyRuntimeMigrations()) await db.Database.MigrateAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var clinic = new Clinic { Name = "Patient precision", Slug = $"patient-precision-{Guid.NewGuid():N}" };
        db.Clinics.Add(clinic);
        await db.SaveChangesAsync();
        var tenant = new Mock<ITenantContextAccessor>();
        tenant.Setup(accessor => accessor.GetCurrentClinicId()).Returns(clinic.Id);
        var integrations = Mock.Of<IIntegrationOperationsService>();
        var create = await PatientEndpoints.CreatePatient(new CreatePatientRequest
        {
            FirstName = "Synthetic",
            LastName = "Precision",
            DateOfBirth = new DateTime(1990, 1, 15)
        }, db, tenant.Object, identity.Object, integrations, default);
        var patient = Assert.IsType<Created<PatientResponse>>(create).Value!;
        var createdVersion = patient.LastModifiedUtc;

        // A sync-only acknowledgement between chart requests must preserve the issued version.
        var tracked = await db.Patients.SingleAsync(p => p.Id == patient.Id);
        tracked.SyncState = SyncState.Synced;
        await db.SaveChangesAsync();
        foreach (var phone in new[] { "2025550101", "2025550102" })
        {
            db.ChangeTracker.Clear();
            var expected = patient.LastModifiedUtc;
            var result = await PatientEndpoints.UpdatePatient(patient.Id, new UpdatePatientRequest
            {
                ExpectedLastModifiedUtc = expected,
                Phone = phone
            }, db, identity.Object, integrations, default);
            patient = Assert.IsType<Ok<PatientResponse>>(result).Value!;
            Assert.True(patient.LastModifiedUtc > expected);
            Assert.Equal(patient.LastModifiedUtc, await db.Patients.Where(p => p.Id == patient.Id).Select(p => p.LastModifiedUtc).SingleAsync());
        }

        db.ChangeTracker.Clear();
        var stale = await PatientEndpoints.UpdatePatient(patient.Id, new UpdatePatientRequest
        {
            ExpectedLastModifiedUtc = createdVersion,
            Phone = "stale"
        }, db, identity.Object, integrations, default);
        Assert.Equal(StatusCodes.Status409Conflict, ((IStatusCodeHttpResult)stale).StatusCode);
        Assert.Equal("2025550102", await db.Patients.Where(p => p.Id == patient.Id).Select(p => p.Phone).SingleAsync());
    }

    [SkippableFact]
    public async Task PostgresEncounterSaveSaveSubmit_ReturnedVersionsMatchStorage_AndStaleWritesStillFail()
    {
        Skip.If(!string.Equals(Environment.GetEnvironmentVariable("DB_PROVIDER"), "postgres", StringComparison.OrdinalIgnoreCase),
            "Set DB_PROVIDER=postgres and Database__ConnectionString to run this PostgreSQL regression.");
        var connectionString = Environment.GetEnvironmentVariable("Database__ConnectionString");
        Assert.False(string.IsNullOrWhiteSpace(connectionString));
        var identity = new Mock<IIdentityContextAccessor>();
        identity.Setup(value => value.GetCurrentUserId()).Returns(Guid.NewGuid());
        var clock = new Mock<TimeProvider>();
        var now = new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero).AddTicks(7);
        clock.Setup(value => value.GetUtcNow()).Returns(() => now);
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(connectionString, provider => provider.MigrationsAssembly("PTDoc.Infrastructure.Migrations.Postgres"))
            .AddInterceptors(new SyncMetadataInterceptor(identity.Object, clock.Object)).Options;
        await using var db = new ApplicationDbContext(options);
        if (!string.Equals(Environment.GetEnvironmentVariable("CI_DB_MIGRATIONS_ALREADY_APPLIED"), "true", StringComparison.OrdinalIgnoreCase))
            await db.Database.MigrateAsync();
        // This test only writes disposable records and rolls them back even on failure.
        await using var transaction = await db.Database.BeginTransactionAsync();
        var clinic = new Clinic { Name = "Synthetic intake precision", Slug = $"intake-precision-{Guid.NewGuid():N}" };
        var patient = new Patient { ClinicId = clinic.Id, FirstName = "Synthetic", LastName = "Precision", DateOfBirth = new DateTime(1990, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        var note = new ClinicalNote { ClinicId = clinic.Id, PatientId = patient.Id, NoteType = NoteType.Evaluation };
        db.AddRange(clinic, patient, note);
        await db.SaveChangesAsync();
        var tenant = new Mock<ITenantContextAccessor>();
        tenant.Setup(value => value.GetCurrentClinicId()).Returns(clinic.Id);
        var catalog = new IntakeReferenceDataCatalogService();
        var canonicalizer = new IntakeDraftCanonicalizer(new OutcomeMeasureRegistry(), new IntakeBodyPartMapper(catalog), catalog);
        var service = new IntakeService(db, tenant.Object, identity.Object, catalog, canonicalizer);
        var draft = (await service.EnsureDraftAsync(patient.Id, new IntakeResponseDraft { PatientId = patient.Id, EncounterNoteId = note.Id })).Draft!;
        var issuedVersion = draft.LastModifiedUtc;

        for (var save = 0; save < 2; save++)
        {
            db.ChangeTracker.Clear(); // Simulate the next request reading the stored version.
            now = now.AddSeconds(1); // Retain a deliberate sub-microsecond remainder.
            draft.MedicalHistoryNotes = $"Synthetic answer {save}";
            await service.SaveDraftAsync(draft);
            var stored = await db.IntakeForms.AsNoTracking().SingleAsync(form => form.Id == draft.IntakeId);
            Assert.Equal(draft.LastModifiedUtc, stored.LastModifiedUtc);
            Assert.Equal(0L, draft.LastModifiedUtc!.Value.Ticks % TimeSpan.TicksPerMicrosecond);
        }

        var currentVersion = draft.LastModifiedUtc;
        db.ChangeTracker.Clear();
        draft.LastModifiedUtc = issuedVersion;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveDraftAsync(draft));
        draft.LastModifiedUtc = currentVersion;
        db.ChangeTracker.Clear();
        now = now.AddSeconds(1);
        draft.HipaaAcknowledged = true;
        draft.ConsentToTreatAcknowledged = true;
        draft.TermsOfServiceAccepted = true;
        draft.AccuracyConfirmed = true;
        draft.ConsentPacket = new IntakeConsentPacket { HipaaAcknowledged = true, TreatmentConsentAccepted = true, FinalAttestationAccepted = true };
        await service.SubmitAsync(draft);
        var submitted = await db.IntakeForms.AsNoTracking().SingleAsync(form => form.Id == draft.IntakeId);
        Assert.True(submitted.IsLocked);
        Assert.Equal(draft.LastModifiedUtc, submitted.LastModifiedUtc);
    }

    [SkippableFact]
    public async Task ReEvaluationSigning_HoldsConsentAgainstConcurrentRevocationUntilCommit()
    {
        await using var db = await CreateConfiguredContextAsync();
        Skip.If(db.Database.IsSqlite(), "The two-connection row lock check requires SQL Server or PostgreSQL.");
        if (ShouldApplyRuntimeMigrations()) await db.Database.MigrateAsync();

        var (signer, patient, note, intake) = await SeedReEvaluationAsync(db);
        try
        {
            var service = CreateSigningService(db, Mock.Of<IAuditService>());
            using var writer = CreateSiblingProviderContext(db);

            // Probe after the consent read, both before the note update and before the signature insert.
            var checkedNote = false;
            var checkedSignature = false;
            db.SavingChanges += (_, _) =>
            {
                checkedNote |= db.ChangeTracker.Entries<ClinicalNote>().Any(e => e.State == EntityState.Modified);
                checkedSignature |= db.ChangeTracker.Entries<Signature>().Any(e => e.State == EntityState.Added);
                Assert.NotNull(db.Database.CurrentTransaction);
                using var transaction = writer.Database.BeginTransaction();
                var isSqlServer = writer.Database.IsSqlServer();
                if (isSqlServer)
                    writer.Database.ExecuteSqlRaw("SET LOCK_TIMEOUT 0");
                else
                    writer.Database.ExecuteSqlRaw("SET LOCAL lock_timeout = '250ms'");

                // EF can wrap a provider lock timeout as a transient failure.
                var failure = Record.Exception(() => RevokeTreatment(writer, intake));
                Assert.NotNull(failure);
                var error = failure is InvalidOperationException ? failure.InnerException : failure;
                if (isSqlServer)
                    Assert.Equal(1222, Assert.IsType<Microsoft.Data.SqlClient.SqlException>(error).Number);
                else
                    Assert.Equal(Npgsql.PostgresErrorCodes.LockNotAvailable, Assert.IsType<Npgsql.PostgresException>(error).SqlState);
            };

            var result = await service.SignNoteAsync(note.Id, signer.Id, Roles.PT, true, true);
            Assert.True(result.Success, result.ErrorMessage);
            Assert.True(checkedNote);
            Assert.True(checkedSignature);
            Assert.Equal(1, await db.Signatures.CountAsync(s => s.NoteId == note.Id));
            Assert.Equal(intake.Consents, (await db.IntakeForms.AsNoTracking().SingleAsync(i => i.Id == intake.Id)).Consents);
            Assert.Equal(1, RevokeTreatment(writer, intake));
        }
        finally
        {
            await db.Signatures.Where(s => s.NoteId == note.Id).ExecuteDeleteAsync();
            await db.IntakeForms.Where(i => i.Id == intake.Id).ExecuteDeleteAsync();
            await db.ClinicalNotes.Where(n => n.Id == note.Id).ExecuteDeleteAsync();
            await db.Patients.Where(p => p.Id == patient.Id).ExecuteDeleteAsync();
            await db.Users.Where(u => u.Id == signer.Id).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task ReEvaluationSigning_RetryRechecksRevocationAfterRollback()
    {
        await using var writer = await CreateSqliteContextAsync();
        await writer.Database.EnsureCreatedAsync();
        var (signer, _, note, intake) = await SeedReEvaluationAsync(writer);

        // The retry callback runs after the failed transaction has released the intake.
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(writer.Database.GetDbConnection(), provider => provider.ExecutionStrategy(dependencies =>
                new SigningRetryStrategy(dependencies, () => Assert.Equal(1, RevokeTreatment(writer, intake)))))
            .Options;
        await using var signing = new ApplicationDbContext(options);
        var audit = new Mock<IAuditService>();
        var service = CreateSigningService(signing, audit.Object);
        var signatureWrites = 0;
        signing.SavingChanges += (_, _) =>
        {
            if (!signing.ChangeTracker.Entries<Signature>().Any(e => e.State == EntityState.Added)) return;
            if (++signatureWrites == 1)
                throw new TimeoutException("Simulated transient failure after the note write.");
        };

        var result = await service.SignNoteAsync(note.Id, signer.Id, Roles.PT, true, true);

        Assert.Equal(1, signatureWrites);
        Assert.False(result.Success);
        Assert.Contains("submitted full intake", result.ErrorMessage);
        var stored = await writer.ClinicalNotes.AsNoTracking().SingleAsync(n => n.Id == note.Id);
        Assert.Equal(NoteStatus.Draft, stored.NoteStatus);
        Assert.Equal(note.ContentJson, stored.ContentJson);
        Assert.Null(stored.SignatureHash);
        Assert.Null(stored.SignedUtc);
        Assert.Null(stored.SignedByUserId);
        Assert.False(await writer.Signatures.AnyAsync(s => s.NoteId == note.Id));
        var current = await writer.IntakeForms.AsNoTracking().SingleAsync(i => i.Id == intake.Id);
        Assert.True(IntakeConsentJson.TryParse(current.Consents, out var consent, out _));
        Assert.True(IntakeConsentJson.IsRevoked(consent, "treatmentConsentAccepted"));
        audit.Verify(a => a.LogSignatureEventAsync(It.IsAny<AuditEvent>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private sealed class SigningRetryStrategy(ExecutionStrategyDependencies dependencies, Action afterRollback)
        : ExecutionStrategy(dependencies, maxRetryCount: 1, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TimeoutException;

        protected override void OnRetry()
        {
            base.OnRetry();
            afterRollback();
        }
    }

    private static SignatureService CreateSigningService(ApplicationDbContext db, IAuditService audit)
    {
        var rules = new Mock<IClinicalRulesEngine>();
        rules.Setup(r => r.RunClinicalValidationAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RuleEvaluationResult>());
        return new SignatureService(db, audit, rules.Object, new HashService(), new AddendumService(db, audit));
    }

    private static int RevokeTreatment(ApplicationDbContext writer, IntakeForm intake)
    {
        Assert.True(IntakeConsentJson.TryParse(intake.Consents, out var consent, out _));
        Assert.True(IntakeConsentJson.ApplyWrittenRevocation(consent, ["treatmentConsentAccepted"], DateTime.UtcNow).IsValid);
        var revoked = IntakeConsentJson.Serialize(consent);
        return writer.IntakeForms.Where(i => i.Id == intake.Id)
            .ExecuteUpdate(update => update.SetProperty(i => i.Consents, revoked)
                .SetProperty(i => i.LastModifiedUtc, intake.LastModifiedUtc.AddSeconds(1)));
    }

    private static async Task<(User Signer, Patient Patient, ClinicalNote Note, IntakeForm Intake)> SeedReEvaluationAsync(ApplicationDbContext db)
    {
        var signer = new User
        {
            Username = $"signer-{Guid.NewGuid():N}",
            FirstName = "Synthetic",
            LastName = "Signer",
            PinHash = "synthetic",
            Role = Roles.PT,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };
        var patient = new Patient
        {
            FirstName = "Synthetic",
            LastName = "Consent",
            DateOfBirth = DateTime.UtcNow.AddYears(-30),
            LastModifiedUtc = DateTime.UtcNow
        };
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            NoteType = NoteType.Evaluation,
            IsReEvaluation = true,
            NoteStatus = NoteStatus.Draft,
            DateOfService = DateTime.UtcNow,
            LastModifiedUtc = DateTime.UtcNow,
            ContentJson = JsonSerializer.Serialize(new NoteWorkspaceV2Payload
            {
                NoteType = NoteType.Evaluation,
                Assessment = new() { DiagnosisCodes = [new() { Code = "M54.5", Description = "Low back pain" }] }
            })
        };
        var consent = new IntakeConsentPacket
        {
            HipaaAcknowledged = true,
            TreatmentConsentAccepted = true,
            FinalAttestationAccepted = true
        };
        var intake = new IntakeForm
        {
            PatientId = patient.Id,
            EncounterNoteId = note.Id,
            EncounterIsReEvaluation = true,
            QuestionnaireDefinitionId = IntakeQuestionnaireDefinitions.EvaluationFullV1,
            AccessToken = Guid.NewGuid().ToString("N"),
            TemplateVersion = "1.0",
            ResponseJson = JsonSerializer.Serialize(new IntakeResponseDraft
            {
                IntakeFlowVersion = IntakeQuestionnaireDefinitions.EvaluationFlowVersion,
                ConsentPacket = consent
            }),
            Consents = IntakeConsentJson.Serialize(consent),
            IsLocked = true,
            SubmittedAt = DateTime.UtcNow,
            LastModifiedUtc = DateTime.UtcNow
        };
        db.AddRange(signer, patient, note, intake);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (signer, patient, note, intake);
    }

    [SkippableFact]
    public async Task DatabaseProvider_Migrations_Queryability_AndCrud_Succeed()
    {
        using var context = await CreateConfiguredContextAsync();

        if (ShouldApplyRuntimeMigrations())
        {
            await context.Database.MigrateAsync();
        }

        if (!context.Database.IsSqlite())
        {
            await AssertProviderDowngradeAndExistingClinicSeedParityAsync(context);
        }

        await AssertOrganizationRoleRollbackGuardAsync(context);
        await AssertRomUpgradeCycleAsync(context);
        await AssertSchemaQueryableAsync(context);
        await AssertCrudRoundTripAsync(context);
    }

    private static async Task AssertRomUpgradeCycleAsync(ApplicationDbContext db)
    {
        // This suite owns a disposable provider database. Downgrade intentionally drops the new dimensions.
        const string previousMigration = "20261209010000_AddNoteHandoffs";
        const string romMigration = "20261210010000_AddObjectiveMetricDimensions";
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(previousMigration);
        var patient = new Patient { FirstName = "Synthetic", LastName = "ROM", DateOfBirth = DateTime.UnixEpoch };
        var note = new ClinicalNote { PatientId = patient.Id, DateOfService = DateTime.UtcNow.Date };
        db.AddRange(patient, note);
        await db.SaveChangesAsync();
        var id = Guid.NewGuid();
        var timestamp = DateTime.UnixEpoch;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ObjectiveMetrics" ("Id","NoteId","BodyPart","MetricType","Value","IsWNL","LastModifiedUtc","Side","Unit")
            VALUES ({id},{note.Id},{(int)BodyPart.Knee},{(int)MetricType.ROM},'81',{false},{timestamp},'Left','degrees')
            """);
        await migrator.MigrateAsync(romMigration);
        var row = await db.ObjectiveMetrics.SingleAsync(m => m.Id == id);
        Assert.Null(row.MotionMode);
        Assert.Null(row.MovementId);
        row.MotionMode = RomMotionMode.Passive;
        row.MovementId = "synthetic-flexion";
        row.PreviousValue = "76";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await migrator.MigrateAsync(previousMigration);
        await migrator.MigrateAsync(romMigration);
        var upgraded = await db.ObjectiveMetrics.AsNoTracking().SingleAsync(m => m.Id == id);
        Assert.Equal(note.Id, upgraded.NoteId);
        Assert.Equal(BodyPart.Knee, upgraded.BodyPart);
        Assert.Equal(MetricType.ROM, upgraded.MetricType);
        Assert.Equal("81", upgraded.Value);
        Assert.Equal("Left", upgraded.Side);
        Assert.Equal("degrees", upgraded.Unit);
        Assert.Equal(timestamp, upgraded.LastModifiedUtc);
        Assert.False(upgraded.IsWNL);
        Assert.Null(upgraded.MotionMode);
        Assert.Null(upgraded.MovementId);
        Assert.Null(upgraded.PreviousValue);
        Assert.Null(upgraded.Name);
        Assert.Null(upgraded.NormValue);
        Assert.Null(upgraded.ReferenceDocumentPath);
        Assert.Null(upgraded.ReferenceVersion);
        // Deleting the parent with no tracked dependent exercises the database FK after rollback.
        await db.ClinicalNotes.Where(n => n.Id == note.Id).ExecuteDeleteAsync();
        Assert.False(await db.ObjectiveMetrics.AnyAsync(m => m.Id == id));
        await db.Patients.Where(p => p.Id == patient.Id).ExecuteDeleteAsync();
    }

    private static async Task AssertOrganizationRoleRollbackGuardAsync(ApplicationDbContext context)
    {
        var clinic = new Clinic { Name = "Rollback role guard", Slug = $"rollback-role-{Guid.NewGuid():N}" };
        var staff = new User { Username = $"rollback-pt-{Guid.NewGuid():N}", Role = Roles.PT, ClinicId = clinic.Id, IsActive = true };
        var owner = new User { Username = $"rollback-owner-{Guid.NewGuid():N}", Role = Roles.Owner, ClinicId = clinic.Id, IsActive = true };
        context.AddRange(clinic, staff, owner);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        var applied = await context.Database.GetAppliedMigrationsAsync();
        // Rehearse the real dependency order: newer migrations must go down before
        // the organization tables they reference. Roll back the entire rehearsal.
        var commands = GenerateOrganizationRollbackCommands(context, applied);
        Assert.NotEmpty(commands);
        Assert.All(commands, command => Assert.False(command.TransactionSuppressed));

        async Task ExecuteDownAsync()
        {
            foreach (var command in commands)
                await context.Database.ExecuteSqlRawAsync(command.CommandText);
        }

        // Establish that no other rollback predicate rejects this fixture.
        await using (var baseline = await context.Database.BeginTransactionAsync())
        {
            await ExecuteDownAsync();
            await baseline.RollbackAsync();
        }
        Assert.Empty(await context.IndividualSubscriptions.ToListAsync());
        Assert.Empty(await context.SubscriptionPayments.ToListAsync());

        // Paid-account enforcement must not disappear during an older migration's
        // rollback either. The newer subscription guard runs first on every provider.
        var subscription = new IndividualSubscription
        {
            UserId = staff.Id,
            ClinicId = clinic.Id,
            OrganizationId = clinic.Id,
            Amount = 49,
            IntervalMonths = 1,
            CreatedAtUtc = new DateTime(2026, 11, 4, 0, 0, 0, DateTimeKind.Utc),
            PaidThroughUtc = new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc)
        };
        context.IndividualSubscriptions.Add(subscription);
        await context.SaveChangesAsync();
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAnyAsync<DbException>(ExecuteDownAsync);
            Assert.Contains(context.Database.IsSqlite() ? "CHECK constraint failed" : "Reconcile subscriptions", error.Message);
            await transaction.RollbackAsync();
        }
        context.ChangeTracker.Clear();
        Assert.Equal(subscription.PaidThroughUtc,
            (await context.IndividualSubscriptions.SingleAsync(item => item.Id == subscription.Id)).PaidThroughUtc);
        context.IndividualSubscriptions.Remove(await context.IndividualSubscriptions.SingleAsync(item => item.Id == subscription.Id));
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        foreach (var (userId, changedRole, originalRole) in new[]
        {
            (staff.Id, OrganizationRole.Administrator, OrganizationRole.Member),
            (staff.Id, OrganizationRole.Owner, OrganizationRole.Member),
            (owner.Id, OrganizationRole.Member, OrganizationRole.Owner),
            (owner.Id, OrganizationRole.Administrator, OrganizationRole.Owner)
        })
        {
            await using (var transaction = await context.Database.BeginTransactionAsync())
            {
                var membership = await context.OrganizationMemberships.SingleAsync(item => item.OrganizationId == clinic.Id && item.UserId == userId);
                membership.Role = changedRole;
                await context.SaveChangesAsync();
                var error = await Assert.ThrowsAnyAsync<DbException>(ExecuteDownAsync);
                Assert.Contains(context.Database.IsSqlite() ? "CHECK constraint failed" : "Reconcile organization memberships", error.Message);
                await transaction.RollbackAsync();
            }
            context.ChangeTracker.Clear();
            Assert.Empty(await context.IndividualSubscriptions.ToListAsync());
            Assert.Empty(await context.SubscriptionPayments.ToListAsync());
            Assert.Equal(originalRole, (await context.OrganizationMemberships.SingleAsync(item => item.OrganizationId == clinic.Id && item.UserId == userId)).Role);
        }
    }

    internal static IReadOnlyList<MigrationCommand> GenerateOrganizationRollbackCommands(
        ApplicationDbContext context, IEnumerable<string> applied)
    {
        var assembly = context.GetService<IMigrationsAssembly>();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        var initializer = context.GetService<IModelRuntimeInitializer>();
        var ordered = applied.OrderBy(id => id, StringComparer.Ordinal).ToArray();
        var commands = new List<MigrationCommand>();
        for (var index = ordered.Length - 1; index >= 0
            && string.CompareOrdinal(ordered[index], "20261103030000_AddOrganizationMemberships") >= 0; index--)
        {
            var migration = assembly.CreateMigration(assembly.Migrations[ordered[index]], context.Database.ProviderName!);
            var previous = index > 0
                ? assembly.CreateMigration(assembly.Migrations[ordered[index - 1]], context.Database.ProviderName!)
                : null;
            // Match EF's Migrator.GenerateDownSql: SQL Server needs initialized
            // relational metadata for the model that remains after this downgrade.
            var model = previous is null ? null : initializer.Initialize(previous.TargetModel, designTime: true);
            commands.AddRange(generator.Generate(migration.DownOperations, model));
        }
        return commands;
    }

    private static async Task AssertProviderDowngradeAndExistingClinicSeedParityAsync(
        ApplicationDbContext context)
    {
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousSettingsMigration);
        await AssertLegacySettingsSchemaAsync(context);

        var clinicId = Guid.NewGuid();
        var clinicName = $"Migration parity {clinicId:N}";
        var clinicSlug = $"migration-parity-{clinicId:N}";
        if (context.Database.IsSqlServer())
        {
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO [Clinics] ([Id], [Name], [Slug], [IsActive], [CreatedAt])
                VALUES ({clinicId}, {clinicName}, {clinicSlug}, {true}, {DateTime.UtcNow});
                """);
        }
        else
        {
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "Clinics" ("Id", "Name", "Slug", "IsActive", "CreatedAt")
                VALUES ({clinicId}, {clinicName}, {clinicSlug}, {true}, {DateTime.UtcNow});
                """);
        }

        await migrator.MigrateAsync();
        context.ChangeTracker.Clear();
        await AssertExistingClinicSeedParityAsync(context, clinicId);
    }

    private static async Task AssertLegacySettingsSchemaAsync(ApplicationDbContext context)
    {
        var connection = context.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync();
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = context.Database.IsSqlServer()
                ? """
                  SELECT CASE WHEN
                      COL_LENGTH('dbo.Appointments', 'AuthorizedOverlap') IS NULL
                      AND COL_LENGTH('dbo.Appointments', 'VisitTypeId') IS NULL
                      AND OBJECT_ID(N'[dbo].[VisitTypes]', N'U') IS NULL
                      AND OBJECT_ID(N'[dbo].[TR_Appointments_PreventOverlap]', N'TR') IS NOT NULL
                      AND CHARINDEX('AuthorizedOverlap', OBJECT_DEFINITION(OBJECT_ID(N'[dbo].[TR_Appointments_PreventOverlap]'))) = 0
                  THEN 1 ELSE 0 END;
                  """
                : """
                  SELECT CASE WHEN
                      NOT EXISTS (
                          SELECT 1 FROM information_schema.columns
                          WHERE table_name = 'Appointments' AND column_name IN ('AuthorizedOverlap', 'VisitTypeId'))
                      AND to_regclass('"VisitTypes"') IS NULL
                      AND EXISTS (
                          SELECT 1 FROM pg_trigger
                          WHERE tgname = 'TR_Appointments_PreventOverlap' AND NOT tgisinternal)
                      AND NOT EXISTS (
                          SELECT 1 FROM pg_proc
                          WHERE proname = 'PreventAppointmentOverlap'
                            AND pg_get_functiondef(oid) LIKE '%AuthorizedOverlap%')
                  THEN 1 ELSE 0 END;
                  """;
            Assert.Equal(1, Convert.ToInt32(await command.ExecuteScalarAsync()));
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync();
            }
        }
    }

    internal static async Task AssertExistingClinicSeedParityAsync(
        ApplicationDbContext context,
        Guid clinicId)
    {
        var clinic = await context.Clinics.AsNoTracking().SingleAsync(row => row.Id == clinicId);
        Assert.Equal("America/Los_Angeles", clinic.TimeZoneId);
        Assert.Equal(1, clinic.Version);

        var visitTypes = await context.VisitTypes.AsNoTracking()
            .Where(row => row.ClinicId == clinicId)
            .OrderBy(row => row.DisplayOrder)
            .ToListAsync();
        Assert.Equal(SchedulingDefaults.VisitTypes.Count, visitTypes.Count);
        foreach (var expected in SchedulingDefaults.VisitTypes)
        {
            var actual = Assert.Single(visitTypes, row => row.Code == expected.Code);
            Assert.Equal(expected.Name, actual.Name);
            Assert.Equal(expected.DurationMinutes, actual.DurationMinutes);
            Assert.Equal(expected.RequiresIntake, actual.RequiresIntake);
            Assert.Equal(expected.PtaAllowed, actual.PtaAllowed);
            Assert.Equal(expected.IsBillable, actual.IsBillable);
            Assert.Equal(expected.DisplayOrder, actual.DisplayOrder);
            Assert.True(actual.IsActive);
            Assert.Equal(1, actual.Version);
        }

        var hours = await context.ClinicBusinessHours.AsNoTracking()
            .Where(row => row.ClinicId == clinicId)
            .ToListAsync();
        Assert.Equal(SchedulingDefaults.WeeklyHours.Count, hours.Count);
        foreach (var expected in SchedulingDefaults.WeeklyHours)
        {
            var actual = Assert.Single(hours, row => row.DayOfWeek == expected.Day);
            Assert.Equal(expected.IsOpen, actual.IsOpen);
            Assert.Equal(expected.IsOpen ? new TimeOnly(8, 0) : null, actual.StartLocalTime);
            Assert.Equal(expected.IsOpen ? new TimeOnly(17, 0) : null, actual.EndLocalTime);
            Assert.Equal(expected.IsOpen ? new TimeOnly(12, 0) : null, actual.LunchStartLocalTime);
            Assert.Equal(expected.IsOpen ? new TimeOnly(13, 0) : null, actual.LunchEndLocalTime);
            Assert.Equal(1, actual.Version);
        }

        var permissions = await context.RoleCapabilityPermissions.AsNoTracking()
            .Where(row => row.ClinicId == clinicId)
            .ToListAsync();
        Assert.Equal(
            RolePermissionCatalog.Roles.Count * RolePermissionCatalog.Capabilities.Count,
            permissions.Count);
        foreach (var role in RolePermissionCatalog.Roles)
        {
            foreach (var capability in RolePermissionCatalog.Capabilities)
            {
                var actual = Assert.Single(
                    permissions,
                    row => row.RoleKey == role.Key && row.CapabilityKey == capability.Key);
                Assert.Equal(RolePermissionCatalog.GetCanonicalLevel(role.Key, capability.Key), actual.Level);
                Assert.Equal(RolePermissionCatalog.GetLockedMinimum(role.Key, capability.Key), actual.LockedMinimum);
                Assert.Equal(1, actual.Version);
            }
        }

        var security = await context.ClinicSecurityPolicies.AsNoTracking()
            .SingleAsync(row => row.ClinicId == clinicId);
        var expectedSecurity = new ClinicSecurityPolicy();
        Assert.Equal(expectedSecurity.MfaEnforcementMode, security.MfaEnforcementMode);
        Assert.Equal(expectedSecurity.MfaEffectiveAtUtc, security.MfaEffectiveAtUtc);
        Assert.Equal(expectedSecurity.RequirePinChangeOnFirstLogin, security.RequirePinChangeOnFirstLogin);
        Assert.Equal(expectedSecurity.MinimumPinLength, security.MinimumPinLength);
        Assert.Equal(expectedSecurity.SessionInactivityMinutes, security.SessionInactivityMinutes);
        Assert.Equal(expectedSecurity.AllowRoleCustomization, security.AllowRoleCustomization);
        Assert.Equal(expectedSecurity.RestrictCliniciansToOwnSchedules, security.RestrictCliniciansToOwnSchedules);
        Assert.Equal(expectedSecurity.AuthorizationMode, security.AuthorizationMode);
        Assert.Equal(expectedSecurity.Version, security.Version);

        var scheduling = await context.SchedulingPreferences.AsNoTracking()
            .SingleAsync(row => row.ClinicId == clinicId);
        var expectedScheduling = new SchedulingPreferences();
        Assert.Equal(expectedScheduling.DefaultAppointmentDurationMinutes, scheduling.DefaultAppointmentDurationMinutes);
        Assert.Equal(expectedScheduling.AppointmentBufferMinutes, scheduling.AppointmentBufferMinutes);
        Assert.Equal(expectedScheduling.AllowDoubleBooking, scheduling.AllowDoubleBooking);
        Assert.Equal(expectedScheduling.AutoConfirmAppointments, scheduling.AutoConfirmAppointments);
        Assert.Equal(expectedScheduling.EnableClickToCreate, scheduling.EnableClickToCreate);
        Assert.Equal(expectedScheduling.ShowIntakeStatus, scheduling.ShowIntakeStatus);
        Assert.Equal(expectedScheduling.AllowCancelFromWeekView, scheduling.AllowCancelFromWeekView);
        Assert.Equal(expectedScheduling.AllowRescheduleFromWeekView, scheduling.AllowRescheduleFromWeekView);
        Assert.Equal(expectedScheduling.DefaultClinicianView, scheduling.DefaultClinicianView);
        Assert.Equal(expectedScheduling.DefaultAdminView, scheduling.DefaultAdminView);
        Assert.Equal(expectedScheduling.IntakeSentColor, scheduling.IntakeSentColor);
        Assert.Equal(expectedScheduling.IntakeIncompleteColor, scheduling.IntakeIncompleteColor);
        Assert.Equal(expectedScheduling.IntakeCompleteColor, scheduling.IntakeCompleteColor);
        Assert.Equal(expectedScheduling.SendAppointmentReminders, scheduling.SendAppointmentReminders);
        Assert.Equal(expectedScheduling.ReminderLeadHours, scheduling.ReminderLeadHours);
        Assert.Equal(expectedScheduling.Version, scheduling.Version);

        var autoCheckIn = await context.AutoCheckInPolicies.AsNoTracking()
            .SingleAsync(row => row.ClinicId == clinicId);
        var expectedAutoCheckIn = new AutoCheckInPolicy();
        Assert.Equal(expectedAutoCheckIn.IsEnabled, autoCheckIn.IsEnabled);
        Assert.Equal(expectedAutoCheckIn.LeadHours, autoCheckIn.LeadHours);
        Assert.Equal(expectedAutoCheckIn.EnableEmail, autoCheckIn.EnableEmail);
        Assert.Equal(expectedAutoCheckIn.EnableSms, autoCheckIn.EnableSms);
        Assert.Equal(expectedAutoCheckIn.TemplateKey, autoCheckIn.TemplateKey);
        Assert.Equal(expectedAutoCheckIn.MaxAttempts, autoCheckIn.MaxAttempts);
        Assert.Equal(expectedAutoCheckIn.EligibleVisitTypeIdsJson, autoCheckIn.EligibleVisitTypeIdsJson);
        Assert.Equal(expectedAutoCheckIn.Version, autoCheckIn.Version);
    }

    private static bool ShouldApplyRuntimeMigrations()
    {
        return !string.Equals(
            Environment.GetEnvironmentVariable(MigrationsAlreadyAppliedVariable),
            "true",
            StringComparison.OrdinalIgnoreCase);
    }

    private async Task<ApplicationDbContext> CreateConfiguredContextAsync()
    {
        var provider = (Environment.GetEnvironmentVariable(ProviderVariable) ?? "sqlite").ToLowerInvariant();
        var connectionString = Environment.GetEnvironmentVariable("Database__ConnectionString");

        return provider switch
        {
            "sqlserver" => CreateSqlServerContext(connectionString),
            "postgres" => CreatePostgresContext(connectionString),
            "sqlite" => await CreateSqliteContextAsync(),
            _ => throw new InvalidOperationException(
                $"Unsupported {ProviderVariable} value '{provider}'. Expected 'sqlite', 'sqlserver', or 'postgres'.")
        };
    }

    private static ApplicationDbContext CreateSqlServerContext(string? connectionString)
    {
        Skip.If(
            string.IsNullOrWhiteSpace(connectionString),
            "SQL Server provider not configured — set DB_PROVIDER=sqlserver and Database__ConnectionString.");

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlServer(
                connectionString,
                builder => builder.MigrationsAssembly("PTDoc.Infrastructure.Migrations.SqlServer"))
            .Options;

        return new ApplicationDbContext(options);
    }

    private static ApplicationDbContext CreatePostgresContext(string? connectionString)
    {
        Skip.If(
            string.IsNullOrWhiteSpace(connectionString),
            "PostgreSQL provider not configured — set DB_PROVIDER=postgres and Database__ConnectionString.");

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(
                connectionString,
                builder => builder.MigrationsAssembly("PTDoc.Infrastructure.Migrations.Postgres"))
            .Options;

        return new ApplicationDbContext(options);
    }

    private async Task<ApplicationDbContext> CreateSqliteContextAsync()
    {
        _sqliteConnection = new SqliteConnection("Data Source=:memory:");
        await _sqliteConnection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(
                _sqliteConnection,
                builder => builder.MigrationsAssembly("PTDoc.Infrastructure.Migrations.Sqlite"))
            .Options;

        return new ApplicationDbContext(options);
    }

    private static async Task AssertCrudRoundTripAsync(ApplicationDbContext context)
    {
        var clinic = new Clinic
        {
            Name = "CI Provider Smoke",
            Slug = $"ci-provider-{Guid.NewGuid():N}"
        };
        context.Clinics.Add(clinic);

        var patient = new Patient
        {
            FirstName = "Provider",
            LastName = "Smoke",
            DateOfBirth = new DateTime(1990, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            ClinicId = clinic.Id
        };

        var user = new User
        {
            Username = $"provider-user-{Guid.NewGuid():N}",
            PinHash = "provider-smoke-pin-hash",
            FirstName = "Provider",
            LastName = "User",
            Role = Roles.PT,
            CreatedAt = DateTime.UtcNow,
            IsActive = true,
            ClinicId = clinic.Id
        };

        context.Patients.Add(patient);
        context.Users.Add(user);
        await context.SaveChangesAsync();

        var appointment = new Appointment
        {
            PatientId = patient.Id,
            ClinicalId = user.Id,
            ClinicId = clinic.Id,
            StartTimeUtc = new DateTime(2026, 7, 23, 13, 0, 0, DateTimeKind.Utc),
            EndTimeUtc = new DateTime(2026, 7, 23, 13, 45, 0, DateTimeKind.Utc),
            AppointmentType = AppointmentType.InitialEvaluation,
            Status = AppointmentStatus.Scheduled,
            Notes = "Provider smoke appointment",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = user.Id,
            SyncState = SyncState.Pending
        };
        context.Appointments.Add(appointment);
        await context.SaveChangesAsync();

        appointment.AppointmentType = AppointmentType.FollowUp;
        appointment.StartTimeUtc = appointment.StartTimeUtc.AddMinutes(15);
        appointment.EndTimeUtc = appointment.EndTimeUtc.AddMinutes(15);
        appointment.Status = AppointmentStatus.CheckedIn;
        appointment.Notes = "Provider smoke appointment updated";
        await context.SaveChangesAsync();

        var intake = new IntakeForm
        {
            PatientId = patient.Id,
            TemplateVersion = "1.0",
            AccessToken = Guid.NewGuid().ToString("N"),
            ResponseJson = "{\"status\":\"created\"}",
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = user.Id,
            SyncState = SyncState.Pending
        };
        context.IntakeForms.Add(intake);

        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            ClinicId = clinic.Id,
            NoteType = NoteType.Daily,
            DateOfService = new DateTime(2026, 4, 4, 0, 0, 0, DateTimeKind.Utc),
            ContentJson = "{\"subjective\":\"provider smoke\"}",
            CptCodesJson = "[]",
            CreatedUtc = DateTime.UtcNow,
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = user.Id,
            SyncState = SyncState.Pending
        };
        context.ClinicalNotes.Add(note);
        await context.SaveChangesAsync();

        context.ObjectiveMetrics.Add(new ObjectiveMetric
        {
            NoteId = note.Id,
            BodyPart = BodyPart.Knee,
            MetricType = MetricType.ROM,
            Value = "90",
            IsWNL = false
        });

        context.RuleOverrides.Add(new RuleOverride
        {
            NoteId = note.Id,
            UserId = user.Id,
            RuleName = "EightMinuteRule",
            Justification = "Provider smoke override",
            AttestationText = ComplianceSettings.DefaultOverrideAttestationText,
            TimestampUtc = DateTime.UtcNow
        });
        await context.SaveChangesAsync();

        context.ChangeTracker.Clear();

        var savedPatient = await context.Patients.AsNoTracking().SingleAsync(p => p.Id == patient.Id);
        var savedAppointment = await context.Appointments.AsNoTracking().SingleAsync(a => a.Id == appointment.Id);
        var savedIntake = await context.IntakeForms.AsNoTracking().SingleAsync(f => f.Id == intake.Id);
        var savedNote = await context.ClinicalNotes
            .AsNoTracking()
            .Include(row => row.ObjectiveMetrics)
            .SingleAsync(n => n.Id == note.Id);
        var savedOverride = await context.RuleOverrides.AsNoTracking().SingleAsync(row => row.NoteId == note.Id);

        Assert.Equal("Provider", savedPatient.FirstName);
        Assert.Equal(AppointmentType.FollowUp, savedAppointment.AppointmentType);
        Assert.Equal(AppointmentStatus.CheckedIn, savedAppointment.Status);
        Assert.Equal("Provider smoke appointment updated", savedAppointment.Notes);
        Assert.Equal("{\"status\":\"created\"}", savedIntake.ResponseJson);
        Assert.Single(savedNote.ObjectiveMetrics);
        Assert.Equal(note.Id, savedOverride.NoteId);

        await AssertHandoffTransactionAsync(context, savedNote, user);
        await AssertVisitTypeRequiresClinicAsync(context, patient.Id, user.Id);
        await AssertAppointmentOverlapGuardAsync(context, clinic.Id, patient.Id, user.Id, appointment);
        var otherClinicId = await AssertReminderDispatchClinicBoundaryAsync(context, clinic.Id, appointment);
        await AssertScheduleBlockClinicianBoundaryAsync(context, clinic.Id, otherClinicId, user.Id);
    }

    private static async Task AssertHandoffTransactionAsync(ApplicationDbContext db, ClinicalNote note, User sender)
    {
        var recipient = new User { Username = $"handoff-{Guid.NewGuid():N}", Role = Roles.PTA, ClinicId = note.ClinicId };
        db.Users.Add(recipient);
        await db.SaveChangesAsync();
        var identity = new Mock<IIdentityContextAccessor>();
        identity.Setup(item => item.TryGetCurrentUserId()).Returns(sender.Id);
        var tenant = new Mock<ITenantContextAccessor>();
        tenant.Setup(item => item.GetCurrentClinicId()).Returns(note.ClinicId);
        NoteHandoffService Service(ApplicationDbContext context) => new(context, identity.Object, tenant.Object,
            new PermissionEvaluator(context, NullLogger<PermissionEvaluator>.Instance));
        var service = Service(db);
        var version = (await service.GetAsync(note.Id)).Value!.NoteVersionUtc;
        var command = new SendNoteHandoffRequest(Guid.NewGuid(), recipient.Id, NoteHandoffKind.Reassignment, version, 0);
        if (!db.Database.IsSqlite())
        {
            // Independent connections use the same retry strategy as the API.
            await using var first = CreateSiblingProviderContext(db, enableRetry: true);
            await using var second = CreateSiblingProviderContext(db, enableRetry: true);
            var receipts = await Task.WhenAll(Service(first).SendAsync(note.Id, command), Service(second).SendAsync(note.Id, command));
            Assert.All(receipts, receipt => Assert.Equal(NoteHandoffStatus.Succeeded, receipt.Status));
            Assert.Equal(receipts[0], receipts[1]);
        }
        else
        {
            Assert.Equal(NoteHandoffStatus.Succeeded, (await service.SendAsync(note.Id, command)).Status);
        }
        Assert.Equal(NoteHandoffStatus.Succeeded, (await service.SendAsync(note.Id, command)).Status);
        Assert.Equal(1, await db.NoteHandoffs.CountAsync(item => item.ClinicalNoteId == note.Id));
        Assert.Equal(1, await db.UserNotifications.CountAsync(item => item.UserId == recipient.Id && item.Id == command.RequestId));
    }

    private static async Task AssertVisitTypeRequiresClinicAsync(
        ApplicationDbContext context,
        Guid patientId,
        Guid clinicianId)
    {
        var visitTypeId = await context.VisitTypes.AsNoTracking()
            .Select(row => row.Id)
            .FirstAsync();
        var unscopedAppointment = new Appointment
        {
            PatientId = patientId,
            ClinicalId = clinicianId,
            ClinicId = null,
            VisitTypeId = visitTypeId,
            StartTimeUtc = new DateTime(2030, 1, 2, 16, 0, 0, DateTimeKind.Utc),
            EndTimeUtc = new DateTime(2030, 1, 2, 17, 0, 0, DateTimeKind.Utc),
            AppointmentType = AppointmentType.FollowUp,
            Status = AppointmentStatus.Scheduled,
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = clinicianId,
            SyncState = SyncState.Pending
        };
        context.Appointments.Add(unscopedAppointment);

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Contains(
            "CK_Appointments_VisitTypeRequiresClinic",
            exception.GetBaseException().Message,
            StringComparison.OrdinalIgnoreCase);
        context.Entry(unscopedAppointment).State = EntityState.Detached;
    }

    private static async Task AssertAppointmentOverlapGuardAsync(
        ApplicationDbContext context,
        Guid clinicId,
        Guid patientId,
        Guid clinicianId,
        Appointment existingAppointment)
    {
        var connection = context.Database.GetDbConnection();
        var shouldCloseConnection = connection.State != ConnectionState.Open;
        if (shouldCloseConnection)
        {
            await connection.OpenAsync();
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = context.Database.IsSqlServer()
                ? "SELECT CASE WHEN OBJECT_ID(N'[dbo].[TR_Appointments_PreventOverlap]', N'TR') IS NULL THEN 0 ELSE 1 END"
                : context.Database.IsNpgsql()
                    ? "SELECT COUNT(*) FROM pg_trigger WHERE tgname = 'TR_Appointments_PreventOverlap' AND NOT tgisinternal"
                    : "SELECT COUNT(*) FROM sqlite_master WHERE type = 'trigger' AND name IN ('TR_Appointments_PreventOverlap_Insert', 'TR_Appointments_PreventOverlap_Update')";
            var triggerExists = Convert.ToInt32(await command.ExecuteScalarAsync());
            Assert.Equal(context.Database.IsSqlite() ? 2 : 1, triggerExists);
        }
        finally
        {
            if (shouldCloseConnection)
            {
                await connection.CloseAsync();
            }
        }

        var authorizedOverlap = new Appointment
        {
            PatientId = patientId,
            ClinicalId = clinicianId,
            ClinicId = clinicId,
            StartTimeUtc = existingAppointment.StartTimeUtc.AddMinutes(10),
            EndTimeUtc = existingAppointment.EndTimeUtc.AddMinutes(10),
            AppointmentType = AppointmentType.FollowUp,
            AuthorizedOverlap = true,
            Status = AppointmentStatus.Scheduled,
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = clinicianId,
            SyncState = SyncState.Pending
        };
        context.Appointments.Add(authorizedOverlap);
        await context.SaveChangesAsync();

        Assert.True(await context.Appointments.AnyAsync(row => row.Id == authorizedOverlap.Id));

        var originalAppointment = await context.Appointments.SingleAsync(row => row.Id == existingAppointment.Id);
        originalAppointment.Notes = "Provider smoke non-scheduling update after approved overlap";
        await context.SaveChangesAsync();

        Assert.Equal(
            "Provider smoke non-scheduling update after approved overlap",
            originalAppointment.Notes);

        var unauthorizedOverlap = new Appointment
        {
            PatientId = patientId,
            ClinicalId = clinicianId,
            ClinicId = clinicId,
            StartTimeUtc = existingAppointment.StartTimeUtc.AddMinutes(20),
            EndTimeUtc = existingAppointment.EndTimeUtc.AddMinutes(20),
            AppointmentType = AppointmentType.FollowUp,
            Status = AppointmentStatus.Scheduled,
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = clinicianId,
            SyncState = SyncState.Pending
        };
        context.Appointments.Add(unauthorizedOverlap);

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        Assert.Contains(
            "APPOINTMENT_OVERBOOKING",
            exception.GetBaseException().Message,
            StringComparison.Ordinal);
        context.Entry(unauthorizedOverlap).State = EntityState.Detached;

        if (!context.Database.IsSqlite())
        {
            await AssertConcurrentAppointmentOverlapRejectedAsync(
                context,
                clinicId,
                patientId,
                clinicianId,
                existingAppointment.EndTimeUtc.AddHours(4));
        }
    }

    private static async Task AssertConcurrentAppointmentOverlapRejectedAsync(
        ApplicationDbContext context,
        Guid clinicId,
        Guid patientId,
        Guid clinicianId,
        DateTime startTimeUtc)
    {
        await using var firstContext = CreateSiblingProviderContext(context);
        await using var secondContext = CreateSiblingProviderContext(context);
        await using var firstTransaction = await firstContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await using var secondTransaction = await secondContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);

        var firstAppointment = CreateConcurrentAppointment(
            clinicId,
            patientId,
            clinicianId,
            startTimeUtc,
            startTimeUtc.AddMinutes(45));
        var secondAppointment = CreateConcurrentAppointment(
            clinicId,
            patientId,
            clinicianId,
            startTimeUtc.AddMinutes(15),
            startTimeUtc.AddHours(1));

        firstContext.Appointments.Add(firstAppointment);
        await firstContext.SaveChangesAsync();

        secondContext.Appointments.Add(secondAppointment);
        var secondSave = secondContext.SaveChangesAsync();

        // The second write must remain blocked until the first transaction releases
        // its clinician-scoped lock. Without serialization, it can validate against
        // an MVCC/snapshot view that does not contain the first appointment.
        var prematureCompletion = await Task.WhenAny(secondSave, Task.Delay(TimeSpan.FromSeconds(1)));
        Assert.NotSame(secondSave, prematureCompletion);
        await firstTransaction.CommitAsync();

        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => secondSave);
        Assert.Contains(
            "APPOINTMENT_OVERBOOKING",
            exception.GetBaseException().Message,
            StringComparison.Ordinal);
    }

    private static ApplicationDbContext CreateSiblingProviderContext(ApplicationDbContext context, bool enableRetry = false)
    {
        var connectionString = context.Database.GetConnectionString()
            ?? throw new InvalidOperationException("The configured database provider has no connection string.");
        var optionsBuilder = new DbContextOptionsBuilder<ApplicationDbContext>();

        if (context.Database.IsSqlServer())
        {
            optionsBuilder.UseSqlServer(
                connectionString,
                builder =>
                {
                    builder.MigrationsAssembly("PTDoc.Infrastructure.Migrations.SqlServer");
                    if (enableRetry) builder.EnableRetryOnFailure();
                });
        }
        else if (context.Database.IsNpgsql())
        {
            optionsBuilder.UseNpgsql(
                connectionString,
                builder =>
                {
                    builder.MigrationsAssembly("PTDoc.Infrastructure.Migrations.Postgres");
                    if (enableRetry) builder.EnableRetryOnFailure();
                });
        }
        else
        {
            throw new InvalidOperationException("Concurrent overlap verification requires SQL Server or PostgreSQL.");
        }

        return new ApplicationDbContext(optionsBuilder.Options);
    }

    private static Appointment CreateConcurrentAppointment(
        Guid clinicId,
        Guid patientId,
        Guid clinicianId,
        DateTime startTimeUtc,
        DateTime endTimeUtc)
    {
        return new Appointment
        {
            PatientId = patientId,
            ClinicalId = clinicianId,
            ClinicId = clinicId,
            StartTimeUtc = startTimeUtc,
            EndTimeUtc = endTimeUtc,
            AppointmentType = AppointmentType.FollowUp,
            Status = AppointmentStatus.Scheduled,
            LastModifiedUtc = DateTime.UtcNow,
            ModifiedByUserId = clinicianId,
            SyncState = SyncState.Pending
        };
    }

    private static async Task<Guid> AssertReminderDispatchClinicBoundaryAsync(
        ApplicationDbContext context,
        Guid appointmentClinicId,
        Appointment appointment)
    {
        var validDispatch = CreateReminderDispatch(appointmentClinicId, appointment.Id, "valid");
        context.AppointmentReminderDispatches.Add(validDispatch);
        await context.SaveChangesAsync();

        var otherClinic = new Clinic
        {
            Name = "Other Provider Smoke",
            Slug = $"other-provider-{Guid.NewGuid():N}"
        };
        context.Clinics.Add(otherClinic);
        await context.SaveChangesAsync();

        var crossClinicDispatch = CreateReminderDispatch(otherClinic.Id, appointment.Id, "cross-clinic");
        context.AppointmentReminderDispatches.Add(crossClinicDispatch);

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        context.Entry(crossClinicDispatch).State = EntityState.Detached;

        return otherClinic.Id;
    }

    private static AppointmentReminderDispatch CreateReminderDispatch(
        Guid clinicId,
        Guid appointmentId,
        string idempotencySuffix)
    {
        var now = DateTime.UtcNow;
        return new AppointmentReminderDispatch
        {
            ClinicId = clinicId,
            AppointmentId = appointmentId,
            AppointmentVersionUtc = now,
            ReminderLeadHours = 24,
            Purpose = ReminderDispatchPurpose.AppointmentReminder,
            Channel = ReminderChannel.Email,
            IdempotencyKey = $"provider-smoke-{idempotencySuffix}-{Guid.NewGuid():N}",
            Status = ReminderDispatchStatus.Pending,
            EligibleAtUtc = now,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
    }

    private static async Task AssertScheduleBlockClinicianBoundaryAsync(
        ApplicationDbContext context,
        Guid clinicianClinicId,
        Guid otherClinicId,
        Guid clinicianId)
    {
        var validBlock = CreateScheduleBlock(clinicianClinicId, clinicianId, "valid");
        context.ScheduleBlockRules.Add(validBlock);
        await context.SaveChangesAsync();

        var orphanedBlock = CreateScheduleBlock(clinicianClinicId, Guid.NewGuid(), "orphaned");
        context.ScheduleBlockRules.Add(orphanedBlock);

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        context.Entry(orphanedBlock).State = EntityState.Detached;

        var crossClinicBlock = CreateScheduleBlock(otherClinicId, clinicianId, "cross-clinic");
        context.ScheduleBlockRules.Add(crossClinicBlock);

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        context.Entry(crossClinicBlock).State = EntityState.Detached;
    }

    private static ScheduleBlockRule CreateScheduleBlock(
        Guid clinicId,
        Guid clinicianId,
        string nameSuffix)
    {
        var now = DateTime.UtcNow;
        return new ScheduleBlockRule
        {
            ClinicId = clinicId,
            ClinicianId = clinicianId,
            Name = $"Provider smoke {nameSuffix} block",
            ReasonCode = "provider-smoke",
            Weekdays = WeekdayFlags.Monday,
            StartLocalTime = new TimeOnly(12, 0),
            EndLocalTime = new TimeOnly(13, 0),
            EffectiveStartDate = new DateOnly(2026, 8, 24),
            IsRecurring = true,
            IsActive = true,
            Version = 1,
            UpdatedByUserId = clinicianId,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
    }

    private static async Task AssertSchemaQueryableAsync(ApplicationDbContext context)
    {
        _ = await context.Organizations.CountAsync();
        _ = await context.OrganizationMemberships.CountAsync();
        _ = await context.ClinicMemberships.CountAsync();
        _ = await context.OrganizationInvitations.CountAsync();
        _ = await context.Clinics.CountAsync();
        _ = await context.Patients.CountAsync();
        _ = await context.Users.CountAsync();
        _ = await context.Appointments.CountAsync();
        _ = await context.IntakeForms.CountAsync();
        _ = await context.ClinicalNotes.CountAsync();
        _ = await context.ObjectiveMetrics.CountAsync();
        _ = await context.RuleOverrides.CountAsync();
        _ = await context.AuditLogs.CountAsync();
        _ = await context.Signatures.CountAsync();
        _ = await context.SyncQueueItems.CountAsync();
        _ = await context.SyncConflictArchives.CountAsync();
        _ = await context.ExternalSystemMappings.CountAsync();
    }

    public void Dispose()
    {
        _sqliteConnection?.Dispose();
    }
}
