using Microsoft.EntityFrameworkCore;
using NightShift.Application.Assistant;
using NightShift.Domain.Accounting;
using NightShift.Domain.Bills;
using NightShift.Domain.Documents;
using NightShift.Domain.Shops;
using NightShift.Infrastructure.Persistence;

namespace NightShift.Infrastructure.Assistant;

// The read tools. Every query goes through the DbContext's company filter, set from the session, so none of
// them can reach another company whatever id it is given. Names in answers, never email addresses.

internal abstract class ReadTool : IAssistantTool
{
    protected const int Most = 20;

    public abstract string Name { get; }
    public abstract string Description { get; }
    public virtual IReadOnlyList<ToolParameter> Parameters => [];
    public virtual ShopRole MinimumRole => ShopRole.Viewer;
    public ToolRisk Risk => ToolRisk.Read;

    public abstract Task<object> RunAsync(ToolContext who, ToolArguments arguments, CancellationToken ct);

    /// <summary>A "contains" pattern in which the text's own % and _ mean themselves.</summary>
    protected static string Contains(string text) =>
        "%" + text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    protected static string Local(DateTimeOffset at, ToolContext who) =>
        TimeZoneInfo.ConvertTime(at, who.Zone).ToString("yyyy-MM-dd HH:mm");

    /// <summary>The start of a day on the company's clock, as the database keeps time.</summary>
    protected static DateTimeOffset StartOf(DateOnly day, ToolContext who)
    {
        var local = day.ToDateTime(TimeOnly.MinValue);
        if (who.Zone.IsInvalidTime(local)) local = local.AddHours(1); // midnight skipped by a clock change
        return new DateTimeOffset(local, who.Zone.GetUtcOffset(local)).ToUniversalTime();
    }

    protected static async Task<Dictionary<string, string>> PeopleNames(NightShiftDbContext db, IEnumerable<string?> ids,
        CancellationToken ct)
    {
        var people = ids.Where(i => Guid.TryParse(i, out _)).Select(i => Guid.Parse(i!)).Distinct().ToList();
        return await db.Users.Where(u => people.Contains(u.Id)).ToDictionaryAsync(u => u.Id.ToString(), u => u.DisplayName, ct);
    }

    protected static async Task<IReadOnlyList<object>> Describe(NightShiftDbContext db, ToolContext who,
        IReadOnlyList<BillProposal> bills, CancellationToken ct)
    {
        var names = await PeopleNames(db, bills.SelectMany(b => new[] { b.PreparedBy, b.DecidedBy?.ToString() }), ct);
        return bills.Select(b => (object)new
        {
            id = b.Id,
            supplier = b.VendorName,
            number = b.Number,
            billDate = b.BillDate,
            dueDate = b.Draft.DueDate,
            total = b.Total,
            status = StatusWord(b.Status),
            note = b.Note,
            preparedBy = names.GetValueOrDefault(b.PreparedBy) ?? (Guid.TryParse(b.PreparedBy, out _) ? null : b.PreparedBy),
            decidedBy = b.DecidedBy is { } by ? names.GetValueOrDefault(by.ToString()) : null,
            decidedAt = b.DecidedAt is { } at ? Local(at, who) : null,
            documentId = b.DocumentId,
        }).ToList();
    }

    protected static string StatusWord(BillStatus status) => status switch
    {
        BillStatus.Pending => "waiting for a decision",
        BillStatus.Approved => "approved, being sent to the books",
        BillStatus.Posted => "in the books",
        BillStatus.Rejected => "rejected",
        _ => "refused by the books",
    };
}

internal sealed class OverviewTool(NightShiftDbContext db) : ReadTool
{
    public override string Name => "overview";

    public override string Description =>
        "What is waiting now: bills to decide, documents needing a person, the books connection and which agents are on. "
        + "Use for 'what is waiting for me' or 'what should I do next'.";

    public override async Task<object> RunAsync(ToolContext who, ToolArguments arguments, CancellationToken ct)
    {
        var shop = await db.Shops.AsNoTracking().SingleAsync(s => s.Id == who.ShopId, ct);
        var bills = await db.BillProposals.GroupBy(b => b.Status)
            .Select(g => new { g.Key, Count = g.Count(), Total = g.Sum(b => b.Total) }).ToListAsync(ct);
        var waiting = await db.BillProposals.AsNoTracking()
            .Where(b => b.Status == BillStatus.Pending || b.Status == BillStatus.Failed
                        || (b.Status == BillStatus.Approved && b.Note != null))
            .OrderBy(b => b.CreatedAt).Take(5).ToListAsync(ct);
        var documents = await db.Documents.GroupBy(d => d.Status)
            .Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var attention = await db.Documents.Where(d => d.Status == DocumentStatus.Failed)
            .OrderByDescending(d => d.ReceivedAt).Take(5)
            .Select(d => new { id = d.Id, file = d.FileName, note = d.StatusNote }).ToListAsync(ct);
        var books = await db.AccountingConnections.AsNoTracking().SingleOrDefaultAsync(ct);

        return new
        {
            company = shop.Name,
            bills = bills.Select(b => new { status = StatusWord(b.Key), count = b.Count, total = b.Total }),
            billsNeedingAPerson = await Describe(db, who, waiting, ct),
            documents = documents.Select(d => new { status = d.Key, count = d.Count }),
            documentsNeedingAttention = attention,
            quickBooks = books is null
                ? (object)new { connected = false }
                : new
                {
                    connected = books.Status == ConnectionStatus.Connected,
                    company = books.CompanyName,
                    needsReconnect = books.Status == ConnectionStatus.NeedsReconnect,
                    lastSync = books.LastSyncedAt is { } at ? Local(at, who) : null,
                    problem = books.LastError,
                },
            booksAgentOn = shop.AgentsEnabled,
            morningEmailOn = shop.MorningEmail,
        };
    }
}

internal sealed class FindBillsTool(NightShiftDbContext db) : ReadTool
{
    public override string Name => "find_bills";

    public override string Description =>
        "Bills in Night Shift (prepared here), with the number found and their sum. Amounts are in the currency of "
        + "the books. For bills that exist only in QuickBooks use find_books.";

    public override IReadOnlyList<ToolParameter> Parameters =>
    [
        new("status", ParameterType.Text, "Which bills.", Allowed: ["waiting", "approved", "posted", "rejected", "any"]),
        new("supplier", ParameterType.Text, "Part of the supplier's name."),
        new("number", ParameterType.Text, "Part of the invoice number."),
        new("from", ParameterType.Date, "Earliest bill date, yyyy-MM-dd."),
        new("to", ParameterType.Date, "Latest bill date, yyyy-MM-dd."),
    ];

    public override async Task<object> RunAsync(ToolContext who, ToolArguments arguments, CancellationToken ct)
    {
        var query = db.BillProposals.AsNoTracking();
        query = arguments.Text("status") switch
        {
            "waiting" => query.Where(b => b.Status == BillStatus.Pending || b.Status == BillStatus.Failed),
            "approved" => query.Where(b => b.Status == BillStatus.Approved),
            "posted" => query.Where(b => b.Status == BillStatus.Posted),
            "rejected" => query.Where(b => b.Status == BillStatus.Rejected),
            _ => query,
        };
        if (arguments.Text("supplier") is { } supplier)
            query = query.Where(b => EF.Functions.ILike(b.VendorName, Contains(supplier), "\\"));
        if (arguments.Text("number") is { } number)
            query = query.Where(b => b.Number != null && EF.Functions.ILike(b.Number, Contains(number), "\\"));
        if (arguments.Date("from") is { } from) query = query.Where(b => b.BillDate >= from);
        if (arguments.Date("to") is { } to) query = query.Where(b => b.BillDate <= to);

        var count = await query.CountAsync(ct);
        var sum = await query.SumAsync(b => b.Total, ct);
        var bills = await query.OrderByDescending(b => b.BillDate).ThenByDescending(b => b.CreatedAt).Take(Most).ToListAsync(ct);
        return new { found = count, sumOfAllFound = sum, shown = bills.Count, bills = await Describe(db, who, bills, ct) };
    }
}

internal sealed class FindDocumentsTool(NightShiftDbContext db) : ReadTool
{
    public override string Name => "find_documents";

    public override string Description => "Documents received by upload or email, newest first.";

    public override IReadOnlyList<ToolParameter> Parameters =>
    [
        new("status", ParameterType.Text, "queued, reading, read, needs_attention or set_aside.",
            Allowed: ["queued", "reading", "read", "needs_attention", "set_aside"]),
        new("text", ParameterType.Text, "Part of the file name, or of the sender or subject of its email."),
        new("from", ParameterType.Date, "Received on or after, yyyy-MM-dd."),
        new("to", ParameterType.Date, "Received on or before, yyyy-MM-dd."),
    ];

    public override async Task<object> RunAsync(ToolContext who, ToolArguments arguments, CancellationToken ct)
    {
        var query =
            from d in db.Documents
            join e in db.InboundEmails on d.InboundEmailId equals e.Id into emails
            from e in emails.DefaultIfEmpty()
            select new { d, e };

        DocumentStatus? status = arguments.Text("status") switch
        {
            "queued" => DocumentStatus.Received,
            "reading" => DocumentStatus.Processing,
            "read" => DocumentStatus.Processed,
            "needs_attention" => DocumentStatus.Failed,
            "set_aside" => DocumentStatus.Ignored,
            _ => null,
        };
        if (status is { } s) query = query.Where(x => x.d.Status == s);
        if (arguments.Text("text") is { } text)
        {
            var like = Contains(text);
            query = query.Where(x => EF.Functions.ILike(x.d.FileName, like, "\\")
                || (x.e != null && (EF.Functions.ILike(x.e.FromAddress, like, "\\")
                                    || EF.Functions.ILike(x.e.FromName ?? "", like, "\\")
                                    || EF.Functions.ILike(x.e.Subject, like, "\\"))));
        }
        if (arguments.Date("from") is { } from)
        {
            var start = StartOf(from, who);
            query = query.Where(x => x.d.ReceivedAt >= start);
        }
        if (arguments.Date("to") is { } to)
        {
            var end = StartOf(to.AddDays(1), who);
            query = query.Where(x => x.d.ReceivedAt < end);
        }

        var count = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.d.ReceivedAt).Take(Most)
            .Select(x => new
            {
                x.d.Id, x.d.FileName, x.d.Status, x.d.ReceivedAt, x.d.StatusNote,
                Sender = x.e != null ? (x.e.FromName ?? x.e.FromAddress) : null,
                Subject = x.e != null ? x.e.Subject : null,
            })
            .ToListAsync(ct);
        return new
        {
            found = count,
            shown = rows.Count,
            documents = rows.Select(r => new
            {
                id = r.Id, file = r.FileName, status = r.Status, received = Local(r.ReceivedAt, who),
                emailFrom = r.Sender, emailSubject = r.Subject, note = r.StatusNote,
            }),
        };
    }
}

internal sealed class DocumentDetailsTool(NightShiftDbContext db) : ReadTool
{
    public override string Name => "document_details";

    public override string Description =>
        "One document: its state, what the books agent found when reading it, and its bills. Use to explain why "
        + "no draft was made.";

    public override IReadOnlyList<ToolParameter> Parameters =>
        [new("documentId", ParameterType.Id, "The document's id.", Required: true)];

    public override async Task<object> RunAsync(ToolContext who, ToolArguments arguments, CancellationToken ct)
    {
        var id = arguments.Id("documentId")!.Value;
        var doc = await db.Documents.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct)
                  ?? throw new ToolInputException("There is no such document in this company.");
        var email = doc.InboundEmailId is { } emailId
            ? await db.InboundEmails.AsNoTracking().SingleOrDefaultAsync(e => e.Id == emailId, ct)
            : null;
        var run = await db.AgentRuns.AsNoTracking().Where(r => r.DocumentId == id)
            .OrderByDescending(r => r.At).FirstOrDefaultAsync(ct);
        var bills = await db.BillProposals.AsNoTracking().Where(b => b.DocumentId == id)
            .OrderByDescending(b => b.CreatedAt).Take(Most).ToListAsync(ct);
        return new
        {
            id = doc.Id,
            file = doc.FileName,
            type = doc.ContentType,
            status = doc.Status,
            received = Local(doc.ReceivedAt, who),
            note = doc.StatusNote,
            emailFrom = email is null ? null : email.FromName ?? email.FromAddress,
            emailSubject = email?.Subject,
            booksAgentLastReading = run is null
                ? null
                : new { outcome = run.Outcome, findings = run.Notes.Split('\n', StringSplitOptions.RemoveEmptyEntries), at = Local(run.At, who) },
            bills = await Describe(db, who, bills, ct),
        };
    }
}

internal sealed class FindBooksTool(NightShiftDbContext db) : ReadTool
{
    public override string Name => "find_books";

    public override string Description =>
        "The copy of the company's QuickBooks lists: suppliers, accounts, items, purchase orders and bills, as of the "
        + "last sync.";

    public override IReadOnlyList<ToolParameter> Parameters =>
    [
        new("kind", ParameterType.Text, "Which list.", Required: true,
            Allowed: ["supplier", "account", "item", "purchase_order", "bill"]),
        new("text", ParameterType.Text, "Part of the name, number, or supplier name."),
        new("from", ParameterType.Date, "Purchase orders and bills dated on or after, yyyy-MM-dd."),
        new("to", ParameterType.Date, "Purchase orders and bills dated on or before, yyyy-MM-dd."),
    ];

    public override async Task<object> RunAsync(ToolContext who, ToolArguments arguments, CancellationToken ct)
    {
        var kind = arguments.Text("kind") switch
        {
            "supplier" => RecordKind.Vendor,
            "account" => RecordKind.Account,
            "item" => RecordKind.Item,
            "purchase_order" => RecordKind.PurchaseOrder,
            _ => RecordKind.Bill,
        };
        var query = db.AccountingRecords.AsNoTracking().Where(r => r.Kind == kind);
        if (arguments.Text("text") is { } text)
        {
            var like = Contains(text);
            query = query.Where(r => EF.Functions.ILike(r.Name, like, "\\")
                || EF.Functions.ILike(r.Number ?? "", like, "\\")
                || EF.Functions.ILike(r.PartyName ?? "", like, "\\"));
        }
        if (arguments.Date("from") is { } from) query = query.Where(r => r.Date >= from);
        if (arguments.Date("to") is { } to) query = query.Where(r => r.Date <= to);

        var count = await query.CountAsync(ct);
        var dated = kind is RecordKind.Bill or RecordKind.PurchaseOrder;
        // Sums only where adding means something, and never across currencies.
        var sums = dated
            ? await query.GroupBy(r => r.Currency).Select(g => new { currency = g.Key, sum = g.Sum(r => r.Amount) }).ToListAsync(ct)
            : null;
        var ordered = dated ? query.OrderByDescending(r => r.Date).ThenBy(r => r.Id) : query.OrderBy(r => r.Name).ThenBy(r => r.Id);
        // Suppliers and accounts carry their id, which preparing a bill needs.
        var withId = kind is RecordKind.Vendor or RecordKind.Account;
        var rows = await ordered.Take(Most)
            .Select(r => new
            {
                id = withId ? r.ExternalId : null,
                name = r.Name, number = r.Number, supplier = r.PartyName, date = r.Date, amount = r.Amount,
                currency = r.Currency, status = r.Status, active = r.Active,
            })
            .ToListAsync(ct);
        return new { found = count, shown = rows.Count, sumsOfAllFound = sums, rows };
    }
}

internal sealed class TeamTool(NightShiftDbContext db, TimeProvider clock) : ReadTool
{
    public override string Name => "team";

    public override string Description => "Who belongs to this company and their roles.";

    public override async Task<object> RunAsync(ToolContext who, ToolArguments arguments, CancellationToken ct)
    {
        var members = await (from m in db.ShopMembers
                             join u in db.Users on m.UserId equals u.Id
                             orderby m.Role descending, u.DisplayName
                             select new { name = u.DisplayName, role = m.Role, isTheAsker = m.UserId == who.UserId })
            .Take(100).ToListAsync(ct);
        var now = clock.GetUtcNow();
        // Only the owner sees invitations on the Team screen.
        int? openInvitations = who.Role == ShopRole.Owner
            ? await db.Invites.CountAsync(i => i.AcceptedAt == null && i.RevokedAt == null && i.ExpiresAt > now, ct)
            : null;
        return new { members, openInvitations };
    }
}
