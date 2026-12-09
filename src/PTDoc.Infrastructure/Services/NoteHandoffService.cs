using System.Data;
using Microsoft.EntityFrameworkCore;
using PTDoc.Application.Identity;
using PTDoc.Application.Services;
using PTDoc.Application.Settings;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Data;
using PTDoc.Infrastructure.Identity;

namespace PTDoc.Infrastructure.Services;

public sealed class NoteHandoffService(ApplicationDbContext db, IIdentityContextAccessor identity,
    ITenantContextAccessor tenant, IPermissionEvaluator permissions) : INoteHandoffService
{
    public async Task<NoteHandoffResult<NoteHandoffContext>> GetAsync(Guid noteId, CancellationToken cancellationToken = default)
    {
        if (tenant.GetCurrentClinicId() is not Guid clinicId || identity.TryGetCurrentUserId() is not Guid userId)
            return new(NoteHandoffStatus.Forbidden);
        var actor = await GetActorAsync(clinicId, userId, cancellationToken);
        if (actor is null) return new(NoteHandoffStatus.Forbidden);
        var note = await GetNoteAsync(noteId, clinicId, cancellationToken);
        if (note is null) return new(NoteHandoffStatus.NotFound);

        // Responsibility belongs to the same reviewed history as the optimistic sequence.
        var sequence = await SequenceAsync(noteId, clinicId, cancellationToken);
        var responsibility = await Events(noteId, clinicId)
            .Where(e => e.Sequence <= sequence && e.Kind == NoteHandoffKind.Reassignment)
            .OrderByDescending(e => e.Sequence).Select(e => (Guid?)e.RecipientUserId).FirstOrDefaultAsync(cancellationToken);
        var members = await Members(clinicId).ToListAsync(cancellationToken);
        var responsible = responsibility.HasValue
            ? members.Find(member => member.Id == responsibility)
                ?? new(responsibility.Value, "Previously assigned clinician (no longer in this clinic)", "")
            : null;
        var oppositeRole = OppositeRole(actor.Role);
        var recipients = await CanReadAsync(clinicId, oppositeRole, cancellationToken)
            ? members.Where(member => member.Role == oppositeRole).ToList() : [];
        return new(NoteHandoffStatus.Succeeded, new(noteId, Utc(note.LastModifiedUtc), sequence, responsible, recipients));
    }

    public async Task<NoteHandoffResult<NoteHandoffReceipt>> SendAsync(Guid noteId, SendNoteHandoffRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.RequestId == Guid.Empty || request.RecipientUserId == Guid.Empty || !Enum.IsDefined(request.Kind)
            || request.ExpectedSequence < 0 || request.ExpectedSequence == long.MaxValue
            || request.ExpectedNoteVersionUtc.Kind != DateTimeKind.Utc || request.ExpectedNoteVersionUtc == default)
            return new(NoteHandoffStatus.Invalid);

        // Provider retry strategies can repeat a transaction after an uncertain commit. The command ID
        // and payload check make the entire retry safe, including the in-app notification.
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (tenant.GetCurrentClinicId() is not Guid clinicId || identity.TryGetCurrentUserId() is not Guid userId)
                return new NoteHandoffResult<NoteHandoffReceipt>(NoteHandoffStatus.Forbidden);
            try { return await SendOnceAsync(noteId, clinicId, userId, request, cancellationToken); }
            catch (DbUpdateException)
            {
                var replay = await FindReplayAsync(noteId, clinicId, userId, request, cancellationToken);
                if (replay is not null) return replay;
                if (await SequenceAsync(noteId, clinicId, cancellationToken) != request.ExpectedSequence)
                    return new(NoteHandoffStatus.Conflict);
                throw; // Do not disguise unavailable storage or unrelated integrity failures as a stale form.
            }
        });
    }

    private async Task<NoteHandoffResult<NoteHandoffReceipt>> SendOnceAsync(Guid noteId, Guid clinicId, Guid userId,
        SendNoteHandoffRequest request, CancellationToken ct)
    {
        // Serializes the note-version read against clinical edits without updating the clinical row.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var actor = await GetActorAsync(clinicId, userId, ct);
        if (actor is null) return new(NoteHandoffStatus.Forbidden);
        var note = await GetNoteAsync(noteId, clinicId, ct);
        if (note is null) return new(NoteHandoffStatus.NotFound);
        var replay = await FindReplayAsync(noteId, clinicId, actor.Id, request, ct);
        if (replay is not null) return replay;
        var recipient = await Members(clinicId, request.RecipientUserId).SingleOrDefaultAsync(ct);
        if (recipient is null || recipient.Role != OppositeRole(actor.Role)
            || !await CanReadAsync(clinicId, recipient.Role, ct)) return new(NoteHandoffStatus.Forbidden);
        if (Utc(note.LastModifiedUtc) != request.ExpectedNoteVersionUtc
            || await SequenceAsync(noteId, clinicId, ct) != request.ExpectedSequence)
            return new(NoteHandoffStatus.Conflict);

        var handoff = new NoteHandoff
        {
            Id = request.RequestId,
            ClinicId = clinicId,
            ClinicalNoteId = noteId,
            Sequence = request.ExpectedSequence + 1,
            SenderUserId = actor.Id,
            RecipientUserId = recipient.Id,
            Kind = request.Kind,
            NoteVersionUtc = request.ExpectedNoteVersionUtc,
            CreatedUtc = DateTime.UtcNow
        };
        var notification = new UserNotification
        {
            Id = request.RequestId,
            ClinicId = clinicId,
            UserId = recipient.Id,
            Type = "note",
            Title = request.Kind == NoteHandoffKind.Collaboration ? "Note collaboration" : "Note reassigned",
            Message = request.Kind == NoteHandoffKind.Collaboration
                ? "A clinician sent you a note for collaboration. Existing edit and signing permissions apply."
                : "A clinician assigned you responsibility for a note. Existing edit and signing permissions apply.",
            TargetUrl = $"/patient/{note.PatientId}/notes/{note.Id}",
            Timestamp = new DateTimeOffset(handoff.CreatedUtc)
        };
        try
        {
            db.NoteHandoffs.Add(handoff);
            db.UserNotifications.Add(notification);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return Success(handoff);
        }
        finally
        {
            // A provider retry must start with fresh tracked entities even after an uncertain commit.
            db.Entry(handoff).State = EntityState.Detached;
            db.Entry(notification).State = EntityState.Detached;
        }
    }

    private IQueryable<NoteHandoffClinician> Members(Guid clinicId, Guid? userId = null) =>
        from member in ClinicMembershipAccess.ActiveMemberships(db, clinicId).AsNoTracking()
        join user in db.Users on member.UserId equals user.Id
        where user.IsActive && (userId == null || user.Id == userId)
        orderby user.LastName, user.FirstName, user.Id
        select new NoteHandoffClinician(user.Id, (user.FirstName + " " + user.LastName).Trim(),
            RolePermissionCatalog.NormalizeRole(member.Role));

    private async Task<NoteHandoffClinician?> GetActorAsync(Guid clinicId, Guid userId, CancellationToken ct)
    {
        var actor = await Members(clinicId, userId).SingleOrDefaultAsync(ct);
        if (actor?.Role is not (Roles.PT or Roles.PTA)) return null;
        var write = await permissions.EvaluateAsync(clinicId, actor.Role,
            CapabilityKey.ClinicalNotesCreate, PermissionLevel.Edit, true, ct);
        return write.EffectiveAllowed && await CanReadAsync(clinicId, actor.Role, ct) ? actor : null;
    }

    private async Task<bool> CanReadAsync(Guid clinicId, string role, CancellationToken ct) =>
        (await permissions.EvaluateAsync(clinicId, role, CapabilityKey.ClinicalNotesView, PermissionLevel.View, true, ct)).EffectiveAllowed;
    private Task<ClinicalNote?> GetNoteAsync(Guid noteId, Guid clinicId, CancellationToken ct) =>
        db.ClinicalNotes.AsNoTracking().SingleOrDefaultAsync(n => n.Id == noteId && n.ClinicId == clinicId
            && n.Patient != null && n.Patient.ClinicId == clinicId, ct);
    private IQueryable<NoteHandoff> Events(Guid noteId, Guid clinicId) => db.NoteHandoffs.AsNoTracking()
        .Where(e => e.ClinicalNoteId == noteId && e.ClinicId == clinicId);
    private async Task<long> SequenceAsync(Guid noteId, Guid clinicId, CancellationToken ct) =>
        await Events(noteId, clinicId).MaxAsync(e => (long?)e.Sequence, ct) ?? 0;
    private async Task<NoteHandoffResult<NoteHandoffReceipt>?> FindReplayAsync(Guid noteId, Guid clinicId, Guid actorId,
        SendNoteHandoffRequest request, CancellationToken ct)
    {
        var existing = await db.NoteHandoffs.AsNoTracking().SingleOrDefaultAsync(e => e.Id == request.RequestId && e.ClinicId == clinicId, ct);
        if (existing is null) return null;
        return existing.ClinicalNoteId == noteId && existing.SenderUserId == actorId
            && existing.RecipientUserId == request.RecipientUserId && existing.Kind == request.Kind
            && Utc(existing.NoteVersionUtc) == request.ExpectedNoteVersionUtc && existing.Sequence == request.ExpectedSequence + 1
            ? Success(existing) : new(NoteHandoffStatus.Conflict);
    }
    private static NoteHandoffResult<NoteHandoffReceipt> Success(NoteHandoff e) =>
        new(NoteHandoffStatus.Succeeded, new(e.Id, e.Sequence, e.RecipientUserId, e.Kind));
    private static string OppositeRole(string role) => RolePermissionCatalog.NormalizeRole(role) == Roles.PT ? Roles.PTA : Roles.PT;
    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
