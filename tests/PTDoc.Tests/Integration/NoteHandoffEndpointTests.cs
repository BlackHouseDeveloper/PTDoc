using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PTDoc.Application.Services;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Data;

namespace PTDoc.Tests.Integration;

[Trait("Category", "CoreCi")]
public sealed class NoteHandoffEndpointTests
{
    [Fact]
    public async Task HttpWorkflow_EnforcesRoles_BindsVersions_AndNotifiesEachDirectionOnce()
    {
        using var original = new PtDocApiFactory();
        using var factory = await original.CreateClinicScopedFactoryAsync();
        using var client = factory.CreateClient();
        var clinicId = PtDocApiFactory.AuthorizationClinicId;
        Guid ptId, ptaId;
        var patient = new Patient { FirstName = "Synthetic", LastName = "Handoff", DateOfBirth = new(1990, 1, 1), ClinicId = clinicId };
        var note = new ClinicalNote
        {
            PatientId = patient.Id,
            ClinicId = clinicId,
            NoteStatus = NoteStatus.Signed,
            NoteType = NoteType.Daily,
            LastModifiedUtc = DateTime.UtcNow,
            DateOfService = DateTime.UtcNow,
            SignatureHash = "synthetic-preserved"
        };
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            ptId = await db.Users.Where(user => user.Role == Roles.PT).Select(user => user.Id).SingleAsync();
            ptaId = await db.Users.Where(user => user.Role == Roles.PTA).Select(user => user.Id).SingleAsync();
            db.AddRange(patient, note);
            await db.SaveChangesAsync();
        }
        var url = $"/api/v1/notes/{note.Id}/handoffs";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(url)).StatusCode);
        var command = new SendNoteHandoffRequest(Guid.NewGuid(), ptaId, NoteHandoffKind.Reassignment, note.LastModifiedUtc, 0);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(url, command)).StatusCode);
        foreach (var role in new[] { Roles.Admin, Roles.Owner, Roles.Patient, Roles.Billing, Roles.FrontDesk, Roles.Aide })
        {
            client.DefaultRequestHeaders.Remove("X-Test-Role"); client.DefaultRequestHeaders.Add("X-Test-Role", role);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(url, command)).StatusCode);
        }
        client.DefaultRequestHeaders.Remove("X-Test-Role"); client.DefaultRequestHeaders.Add("X-Test-Role", Roles.PT);
        var context = await client.GetFromJsonAsync<NoteHandoffContext>(url);
        Assert.Equal(ptaId, Assert.Single(context!.Recipients).Id);
        Assert.Equal(DateTimeKind.Utc, context.NoteVersionUtc.Kind);
        command = command with { ExpectedNoteVersionUtc = context.NoteVersionUtc };
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(url, command with { ExpectedNoteVersionUtc = note.LastModifiedUtc.AddSeconds(-1) })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(url, command)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(url, command)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/notes/{Guid.NewGuid()}/handoffs")).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Test-Role"); client.DefaultRequestHeaders.Add("X-Test-Role", Roles.PTA);
        var collaboration = command with { RequestId = Guid.NewGuid(), RecipientUserId = ptId, Kind = NoteHandoffKind.Collaboration, ExpectedSequence = 1 };
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(url, collaboration)).StatusCode);
        context = await client.GetFromJsonAsync<NoteHandoffContext>(url);
        Assert.Equal(ptaId, context!.ResponsibleClinician!.Id);
        await using var finalScope = factory.Services.CreateAsyncScope();
        var finalDb = finalScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(2, await finalDb.NoteHandoffs.CountAsync()); Assert.Equal(2, await finalDb.UserNotifications.CountAsync());
        Assert.Equal("synthetic-preserved", (await finalDb.ClinicalNotes.SingleAsync()).SignatureHash);
    }
}
