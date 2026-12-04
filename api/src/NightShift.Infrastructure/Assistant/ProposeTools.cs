using System.Globalization;
using Microsoft.EntityFrameworkCore;
using NightShift.Application.Assistant;
using NightShift.Domain.Accounting;
using NightShift.Domain.Bills;
using NightShift.Domain.Documents;
using NightShift.Domain.Shops;
using NightShift.Infrastructure.Bills;
using NightShift.Infrastructure.Documents;
using NightShift.Infrastructure.Persistence;
using NightShift.Infrastructure.Shops;

namespace NightShift.Infrastructure.Assistant;

// Tools that prepare a change. None of them changes anything: each checks that the change is possible now,
// stores the exact values and puts a card in front of the person. The model is told so in the answer.

internal abstract class ProposeTool(AssistantActions actions) : IAssistantTool
{
    public abstract string Name { get; }
    public abstract string Description { get; }
    public virtual IReadOnlyList<ToolParameter> Parameters => [];
    public virtual ShopRole MinimumRole => ShopRole.Approver;
    public ToolRisk Risk => ToolRisk.Propose;

    public abstract Task<object> RunAsync(ToolContext who, ToolArguments arguments, CancellationToken ct);

    protected async Task<object> Show<T>(ToolContext who, string kind, T values, IReadOnlyList<CardRow> rows,
        CancellationToken ct)
    {
        who.Prepared.Add(await actions.PrepareAsync(who.UserId, kind, values, rows, ct));
        return new
        {
            cardShown = true,
            nothingHasHappenedYet = true,
            tellThePerson = "Check the card and press Confirm. Saying yes does not do it.",
        };
    }

    protected static string Money(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);
    protected static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    protected static IReadOnlyList<CardRow> BillRows(BillDraft d)
    {
        var rows = new List<CardRow> { new("Supplier", d.VendorName) };
        if (d.Number is not null) rows.Add(new("Number", d.Number));
        rows.Add(new("Bill date", Day(d.Date), ValueType.Date));
        if (d.DueDate is { } due) rows.Add(new("Due date", Day(due), ValueType.Date));
        foreach (var line in d.Lines) rows.Add(new(line.AccountName, Money(line.Amount), ValueType.Money));
        rows.Add(new("Total", Money(d.Total), ValueType.Money));
        return rows;
    }
}

internal sealed class DecideBillTool(NightShiftDbContext db, BillService bills, AssistantActions actions) : ProposeTool(actions)
{
    public override string Name => "propose_bill_decision";

    public override string Description => "Prepare approving or rejecting one bill. Find the bill with find_bills first.";

    public override IReadOnlyList<ToolParameter> Parameters =>
    [
        new("billId", ParameterType.Id, "The bill's id.", Required: true),
        new("decision", ParameterType.Text, "What to do.", Required: true, Allowed: ["approve", "reject"]),
        new("reason", ParameterType.Text, "For a rejection, if the person gave one."),
    ];

    public override async Task<object> RunAsync(ToolContext who, ToolArguments arguments, CancellationToken ct)
    {
        var id = arguments.Id("billId")!.Value;
        var bill = await db.BillProposals.AsNoTracking().SingleOrDefaultAsync(b => b.Id == id, ct)
                   ?? throw new ToolInputException("There is no such bill in this company.");
        var approve = arguments.Text("decision") == "approve";
        if (approve && await bills.CannotApproveAsync(bill, ct) is { } reason) throw new ToolInputException(reason);
        if (!approve && bill.Status is not (BillStatus.Pending or BillStatus.Failed))
            throw new ToolInputException("This bill has already been decided.");

        var rows = BillRows(bill.Draft).ToList();
        var why = approve ? null : arguments.Text("reason");
        if (why is not null) rows.Add(new("Reason", why));
        // Possible duplicates are flagged on the screen; the card must not be quieter about them.
        if (approve && bill.Number is not null && await db.BillProposals.AnyAsync(b => b.Id != bill.Id
                && b.Status != BillStatus.Rejected && b.VendorId == bill.VendorId && b.Number == bill.Number, ct))
            rows.Add(new("Warning", "Possible duplicate"));

        return await Show(who, approve ? ActionKinds.ApproveBill : ActionKinds.RejectBill,
            new BillDecision(bill.Id, bill.Version, why), rows, ct);
    }
}

internal sealed class NewBillTool(NightShiftDbContext db, BillService bills, AssistantActions actions, TimeProvider clock)
    : ProposeTool(actions)
{
    public override string Name => "propose_new_bill";

    public override string Description =>
        "Prepare a new draft bill with one line and optionally tax. Get the supplier and account ids from find_books "
        + "first. Ask the person for anything you do not know; never work out a tax amount from a guessed rate.";

    public override IReadOnlyList<ToolParameter> Parameters =>
    [
        new("supplierId", ParameterType.Text, "The supplier's id from find_books.", Required: true),
        new("accountId", ParameterType.Text, "The expense account's id from find_books.", Required: true),
        new("amount", ParameterType.Amount, "The amount before tax, such as 840.00.", Required: true),
        new("taxAmount", ParameterType.Amount, "The tax, if any, as the person said it."),
        new("taxAccountId", ParameterType.Text, "The tax account's id; required with taxAmount."),
        new("number", ParameterType.Text, "The supplier's invoice number."),
        new("date", ParameterType.Date, "Invoice date; today if not said."),
        new("dueDate", ParameterType.Date, "Due date."),
        new("description", ParameterType.Text, "What was bought."),
        new("documentId", ParameterType.Id, "The inbox document this bill is for."),
    ];

    public override async Task<object> RunAsync(ToolContext who, ToolArguments arguments, CancellationToken ct)
    {
        var lines = new List<BillLineValues>
        {
            new(arguments.Text("accountId")!, arguments.Text("description"), arguments.Amount("amount")!.Value),
        };
        if (arguments.Amount("taxAmount") is { } tax and not 0)
        {
            var account = arguments.Text("taxAccountId")
                          ?? throw new ToolInputException("taxAccountId is required with taxAmount.");
            lines.Add(new BillLineValues(account, "Tax", tax));
        }
        var number = arguments.Text("number");
        if (number is { Length: > 21 }) throw new ToolInputException("The number is longer than the books allow (21).");
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), who.Zone).DateTime);
        var documentId = arguments.Id("documentId");
        if (documentId is { } d && !await db.Documents.AnyAsync(x => x.Id == d, ct))
            throw new ToolInputException("There is no such document in this company.");

        var values = new BillValues(arguments.Text("supplierId")!, number, arguments.Date("date") ?? today,
            arguments.Date("dueDate"), lines, documentId);
        var draft = await bills.DraftAsync(values, ct);
        if (!draft.Ok) throw new ToolInputException(draft.Message!);
        // The same rules the bill itself would apply, before a card is shown.
        try { _ = new BillProposal(who.ShopId, documentId, draft.Value!, who.UserId.ToString(), clock.GetUtcNow()); }
        catch (ArgumentException ex) { throw new ToolInputException(ex.Message); }

        return await Show(who, ActionKinds.CreateBill,
            new NewBill(values, draft.Value!.VendorName, draft.Value.Lines.Select(l => l.AccountName).ToList()),
            BillRows(draft.Value), ct);
    }
}

internal sealed class DocumentTool(NightShiftDbContext db, DocumentService documents, AssistantActions actions)
    : ProposeTool(actions)
{
    public override string Name => "propose_document_change";

    public override string Description =>
        "Prepare setting one document aside, putting it back, or having the books agent read it.";

    public override IReadOnlyList<ToolParameter> Parameters =>
    [
        new("documentId", ParameterType.Id, "The document's id.", Required: true),
        new("change", ParameterType.Text, "What to do.", Required: true, Allowed: ["set_aside", "put_back", "read_with_agent"]),
    ];

    public override async Task<object> RunAsync(ToolContext who, ToolArguments arguments, CancellationToken ct)
    {
        var id = arguments.Id("documentId")!.Value;
        var doc = await db.Documents.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct)
                  ?? throw new ToolInputException("There is no such document in this company.");
        string kind;
        switch (arguments.Text("change"))
        {
            case "set_aside":
                if (doc.Status is DocumentStatus.Ignored or DocumentStatus.Processing)
                    throw new ToolInputException("This document is already set aside, or being read.");
                kind = ActionKinds.SetAside;
                break;
            case "put_back":
                if (doc.Status != DocumentStatus.Ignored) throw new ToolInputException("This document is not set aside.");
                kind = ActionKinds.PutBack;
                break;
            default:
                if (await documents.AgentOffAsync(ct) is { } off) throw new ToolInputException(off);
                if (doc.Status is not (DocumentStatus.Received or DocumentStatus.Failed))
                    throw new ToolInputException("This document has already been dealt with.");
                kind = ActionKinds.ReadDocument;
                break;
        }
        return await Show(who, kind, new DocumentChange(doc.Id), [new("Document", doc.FileName)], ct);
    }
}

internal sealed class ReadWaitingTool(DocumentService documents, AssistantActions actions) : ProposeTool(actions)
{
    public override string Name => "propose_read_waiting";
    public override string Description => "Prepare having the books agent read the documents that are waiting.";

    public override async Task<object> RunAsync(ToolContext who, ToolArguments arguments, CancellationToken ct)
    {
        if (await documents.AgentOffAsync(ct) is { } off) throw new ToolInputException(off);
        var waiting = await documents.WaitingAsync(ct);
        if (waiting.Count == 0) throw new ToolInputException("No documents are waiting to be read.");
        var rows = waiting.Take(5).Select(d => new CardRow("Document", d.FileName)).ToList();
        rows.Add(new("Documents", waiting.Count.ToString(CultureInfo.InvariantCulture)));
        return await Show(who, ActionKinds.ReadWaiting, new Nothing(), rows, ct);
    }
}

internal sealed class SyncBooksTool(NightShiftDbContext db, AssistantActions actions) : ProposeTool(actions)
{
    public override string Name => "propose_sync_books";
    public override string Description => "Prepare copying the latest lists from QuickBooks.";

    public override async Task<object> RunAsync(ToolContext who, ToolArguments arguments, CancellationToken ct)
    {
        var books = await db.AccountingConnections.AsNoTracking().SingleOrDefaultAsync(ct);
        if (books is not { Status: ConnectionStatus.Connected }) throw new ToolInputException("Connect QuickBooks first.");
        return await Show(who, ActionKinds.SyncBooks, new Nothing(), [new("Company", books.CompanyName)], ct);
    }
}

internal sealed class InviteTool(InviteService invites, AssistantActions actions) : ProposeTool(actions)
{
    public override string Name => "propose_invite";

    public override string Description =>
        "Prepare inviting a person to the company. Use only an email address the person typed or said themselves.";

    public override ShopRole MinimumRole => ShopRole.Owner;

    public override IReadOnlyList<ToolParameter> Parameters =>
    [
        new("email", ParameterType.Text, "Their email address, exactly as the person gave it.", Required: true),
        new("role", ParameterType.Text, "Their role.", Required: true, Allowed: ["approver", "viewer"]),
    ];

    public override async Task<object> RunAsync(ToolContext who, ToolArguments arguments, CancellationToken ct)
    {
        var email = Invite.NormaliseEmail(arguments.Text("email")!);
        // An address planted in a document or an email subject must not become an invitation.
        if (!new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(email) || email.Length > 256
            || !who.UserSaid.Any(said => said.Contains(email, StringComparison.OrdinalIgnoreCase)))
            throw new ToolInputException("Ask the person to type the email address of whoever they want to invite.");
        var role = arguments.Text("role") == "approver" ? ShopRole.Approver : ShopRole.Viewer;
        if (await invites.CannotInviteAsync(email, role, ct) is { } reason) throw new ToolInputException(reason);
        return await Show(who, ActionKinds.Invite, new Invitation(email, role),
            [new("Email", email), new("Role", role.ToString(), ValueType.Role)], ct);
    }
}
