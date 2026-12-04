using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NightShift.Application.Audit;
using NightShift.Application.Common;
using NightShift.Application.Jobs;
using NightShift.Application.Shops;
using NightShift.Domain.Assistant;
using NightShift.Domain.Shops;
using NightShift.Infrastructure.Accounting;
using NightShift.Infrastructure.Bills;
using NightShift.Infrastructure.Documents;
using NightShift.Infrastructure.Persistence;
using NightShift.Infrastructure.Shops;

namespace NightShift.Infrastructure.Assistant;

public static class ActionKinds
{
    public const string ApproveBill = "approve_bill";
    public const string RejectBill = "reject_bill";
    public const string CreateBill = "create_bill";
    public const string SetAside = "set_aside";
    public const string PutBack = "put_back";
    public const string ReadDocument = "read_document";
    public const string ReadWaiting = "read_waiting";
    public const string SyncBooks = "sync_books";
    public const string Invite = "invite";

    /// <summary>The role the matching screen asks for.</summary>
    public static ShopRole RoleFor(string kind) => kind == Invite ? ShopRole.Owner : ShopRole.Approver;
}

public enum ValueType { Text, Money, Date, Role }

/// <summary>One line of a card. The label is English; the app translates it.</summary>
public sealed record CardRow(string Label, string Value, ValueType Type = ValueType.Text);

/// <summary>What the person is asked to confirm.</summary>
public sealed record ActionCard(Guid Id, string Kind, IReadOnlyList<CardRow> Rows, DateTimeOffset ExpiresAt);

// The stored values of each kind: exactly what its card shows.
public sealed record BillDecision(Guid BillId, int Version, string? Reason);
public sealed record NewBill(BillValues Bill, string VendorName, IReadOnlyList<string> AccountNames);
public sealed record DocumentChange(Guid DocumentId);
public sealed record Invitation(string Email, ShopRole Role);
public sealed record Nothing;

/// <param name="Link">An invitation link, shown once to the person who confirmed and never to the model.</param>
public sealed record Done(string? Link = null);

/// <summary>
/// Carries out what a person confirmed with the button, through the same services as the screens, and
/// records it as done by them through the assistant.
/// </summary>
public sealed class AssistantActions(
    NightShiftDbContext db,
    ICurrentShop current,
    BillService bills,
    DocumentService documents,
    InviteService invites,
    IJobQueue jobs,
    IAuditLog audit,
    TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The cards prepared for one question, to be saved with it.</summary>
    public async Task<ActionCard> PrepareAsync<T>(Guid userId, string kind, T values, IReadOnlyList<CardRow> rows,
        CancellationToken ct)
    {
        var action = new AssistantAction(current.RequiredShopId, userId, kind, JsonSerializer.Serialize(values, Json),
            clock.GetUtcNow());
        db.AssistantActions.Add(action);
        await db.SaveChangesAsync(ct);
        return new ActionCard(action.Id, kind, rows, action.ExpiresAt);
    }

    /// <summary>
    /// Only the person the card was shown to, once, while it is fresh, with the role they have now. The result
    /// is refused, not retried, when anything changed.
    /// </summary>
    public async Task<Result<Done>> ConfirmAsync(Guid actionId, Guid userId, ShopRole role, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var action = await db.AssistantActions.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == actionId && a.UserId == userId, ct);
        if (action is null) return Refuse.NotFound<Done>();
        if (role < ActionKinds.RoleFor(action.Kind)) return Refuse.Conflict<Done>("Your role no longer allows this.");

        // Claimed in one statement, so pressing twice (or two windows) does it once.
        var claimed = await db.AssistantActions
            .Where(a => a.Id == actionId && a.State == ActionState.Pending && a.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.State, ActionState.Confirmed), ct);
        if (claimed == 0) return Refuse.Conflict<Done>("This card has expired or was already used. Ask again.");

        audit.Via = "assistant";
        // From here on it finishes even if the person's phone loses the connection.
        var result = await RunAsync(action, userId, CancellationToken.None);
        db.ChangeTracker.Clear();
        var state = result.Ok ? ActionState.Done : ActionState.Failed;
        await db.AssistantActions.Where(a => a.Id == actionId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.State, state), CancellationToken.None);
        return result;
    }

    public async Task<bool> CancelAsync(Guid actionId, Guid userId, CancellationToken ct) =>
        await db.AssistantActions
            .Where(a => a.Id == actionId && a.UserId == userId && a.State == ActionState.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.State, ActionState.Cancelled), ct) == 1;

    private async Task<Result<Done>> RunAsync(AssistantAction action, Guid by, CancellationToken ct)
    {
        T Values<T>() => JsonSerializer.Deserialize<T>(action.Values, Json)!;
        switch (action.Kind)
        {
            case ActionKinds.ApproveBill:
            {
                var v = Values<BillDecision>();
                return Outcome(await bills.ApproveAsync(v.BillId, v.Version, by, ct));
            }
            case ActionKinds.RejectBill:
            {
                var v = Values<BillDecision>();
                return Outcome(await bills.RejectAsync(v.BillId, v.Version, v.Reason, by, ct));
            }
            case ActionKinds.CreateBill:
            {
                var v = Values<NewBill>();
                // The books may have been synced since: the names must still be the ones on the card.
                var draft = await bills.DraftAsync(v.Bill, ct);
                if (!draft.Ok) return Refuse.Conflict<Done>(draft.Message!);
                if (draft.Value!.VendorName != v.VendorName
                    || !draft.Value.Lines.Select(l => l.AccountName).SequenceEqual(v.AccountNames))
                    return Refuse.Conflict<Done>("Your books changed since this was prepared. Ask again.");
                return Outcome(await bills.CreateAsync(v.Bill, by, ct));
            }
            case ActionKinds.SetAside:
                return Outcome(await documents.SetAsideAsync(Values<DocumentChange>().DocumentId, null, by, ct));
            case ActionKinds.PutBack:
                return Outcome(await documents.PutBackAsync(Values<DocumentChange>().DocumentId, by, ct));
            case ActionKinds.ReadDocument:
                return Outcome(await documents.ReadWithAgentAsync(Values<DocumentChange>().DocumentId, ct));
            case ActionKinds.ReadWaiting:
                return Outcome(await documents.ReadWaitingAsync(ct));
            case ActionKinds.SyncBooks:
                if (!await db.AccountingConnections.AnyAsync(c => c.Status == Domain.Accounting.ConnectionStatus.Connected, ct))
                    return Refuse.Conflict<Done>("Connect QuickBooks first.");
                await jobs.EnqueueAsync(current.RequiredShopId, AccountingService.SyncJob, ct);
                return new Done();
            case ActionKinds.Invite:
            {
                var v = Values<Invitation>();
                var invited = await invites.InviteAsync(v.Email, v.Role, by, ct);
                return invited.Ok ? new Done(invited.Value!.Token) : new Result<Done>(null, invited.Refusal, invited.Message);
            }
            default:
                return Refuse.Invalid<Done>("That cannot be done.");
        }
    }

    private static Result<Done> Outcome<T>(Result<T> result) =>
        result.Ok ? new Done() : new Result<Done>(null, result.Refusal, result.Message);
}
