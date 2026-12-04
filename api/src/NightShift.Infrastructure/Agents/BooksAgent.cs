using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NightShift.Application.Agents;
using NightShift.Application.Documents;
using NightShift.Infrastructure.Documents;
using NightShift.Application.Audit;
using NightShift.Application.Jobs;
using NightShift.Domain.Accounting;
using NightShift.Domain.Agents;
using NightShift.Domain.Audit;
using NightShift.Domain.Bills;
using NightShift.Domain.Documents;
using NightShift.Infrastructure.Persistence;

namespace NightShift.Infrastructure.Agents;

public sealed class ModelPrice
{
    public string Name { get; set; } = "";
    public decimal InputPerMillion { get; set; }
    public decimal OutputPerMillion { get; set; }
}

public sealed class AgentOptions
{
    /// <summary>The server-wide pause switch.</summary>
    public bool Enabled { get; set; } = true;

    // Prices in US dollars per million tokens. The primary's is the price from January 2027, so that
    // spending is never underestimated; check both against Google's price list when changing a model.
    public ModelPrice Primary { get; set; } = new() { Name = "gemini-3.8-flash", InputPerMillion = 1.50m, OutputPerMillion = 7.50m };
    public ModelPrice Backup { get; set; } = new() { Name = "gemini-3.5-flash-lite", InputPerMillion = 0.30m, OutputPerMillion = 2.50m };

    /// <summary>Spending limits per calendar month. One company, and all of them together.</summary>
    public decimal ShopMonthlyBudgetUsd { get; set; } = 5m;
    public decimal MonthlyBudgetUsd { get; set; } = 20m;

    public int MaxFileMegabytes { get; set; } = 10;
}

/// <summary>
/// Reads one document and, when everything checks out, leaves a draft bill in the queue. It can do nothing
/// else: approving and posting stay with people. The model only reports what it sees; supplier, accounts
/// and arithmetic are checked here.
/// </summary>
public sealed class BooksAgent(
    NightShiftDbContext db,
    IInvoiceModel model,
    IFileStore files,
    IAuditLog audit,
    IOptions<AgentOptions> options,
    AiSpend spend,
    Platform.PlatformService platform,
    EInvoiceDrafting einvoices,
    TimeProvider clock) : IJobHandler
{
    public const string Name = "books.read";
    public const string Actor = "Books agent";
    private const string PromptVersion = "books-1";
    private const int MostChoices = 500;

    public static string JobFor(Guid documentId) => $"{Name}:{documentId:N}";

    public string Type => Name;

    /// <summary>Whether this server can run the agent at all.</summary>
    public static bool Available(IInvoiceModel model, AgentOptions options) => options.Enabled && model.IsConfigured;

    public async Task RunAsync(Guid shopId, string? argument, CancellationToken ct)
    {
        if (!Guid.TryParseExact(argument, "N", out var documentId)) throw new PermanentJobException("No document named.");
        var doc = await db.Documents.SingleOrDefaultAsync(d => d.Id == documentId, ct);
        if (doc is null || doc.Status is DocumentStatus.Ignored or DocumentStatus.Processed) return;

        var settings = options.Value;
        var shop = await db.Shops.AsNoTracking().SingleAsync(s => s.Id == shopId, ct);
        // Whether a model is at hand matters only further down: an e-invoice needs none.
        if (!shop.AgentsEnabled || !settings.Enabled || (await platform.SwitchesAsync(ct)).AgentsPaused)
        {
            await Release(doc, ct); // paused since it was queued
            return;
        }
        if (await HasBill(documentId, ct))
        {
            doc.WasRead(DocumentKind.SupplierInvoice, null, clock.GetUtcNow());
            await db.SaveChangesAsync(ct);
            return;
        }

        // Everything that can be decided without paying for a model call.
        var spreadsheet = doc.ContentType == FileType.Xlsx.ContentType || doc.ContentType == FileType.Csv.ContentType;
        if (!spreadsheet && doc.ContentType is not ("application/pdf" or "application/xml" or "image/png" or "image/jpeg" or "image/webp"))
        {
            await Stop(doc, "The agent cannot read this kind of file. Enter the bill by hand.", ct);
            return;
        }
        if (doc.SizeBytes > settings.MaxFileMegabytes * 1024L * 1024L)
        {
            await Stop(doc, "This file is too large for the agent. Enter the bill by hand.", ct);
            return;
        }
        var vendors = await Choices(RecordKind.Vendor, ct);
        var accounts = await Choices(RecordKind.Account, ct);
        if (vendors.Count == 0 || accounts.Count == 0)
        {
            await Stop(doc, "Connect QuickBooks first.", ct);
            return;
        }
        byte[] bytes;
        await using (var stream = await files.OpenReadAsync(doc.StorageKey, ct)
            ?? throw new PermanentJobException("The file is missing."))
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            bytes = buffer.ToArray();
        }

        // An electronic invoice states its figures exactly: no model, no cost, nothing sent anywhere.
        if (EInvoiceDrafting.Read(doc.ContentType, bytes) is { } electronic)
        {
            await FromEInvoice(shopId, doc, electronic, ct);
            return;
        }
        if (doc.ContentType == "application/xml")
        {
            await Stop(doc, "The agent cannot read this kind of file. Enter the bill by hand.", ct);
            return;
        }
        if (!model.IsConfigured)
        {
            await Release(doc, ct);
            return;
        }
        if (await spend.UsedUpAsync(shopId, "books", settings.ShopMonthlyBudgetUsd, ct))
        {
            doc.Waiting("The monthly AI budget is used up. The agent continues next month.", clock.GetUtcNow());
            await db.SaveChangesAsync(ct);
            return;
        }

        // A spreadsheet goes to the model as the text of its cells.
        var contentType = doc.ContentType;
        if (spreadsheet)
        {
            if (Spreadsheet.Read(doc.ContentType, bytes) is not { } sheets)
            {
                await Stop(doc, "The agent cannot read this kind of file. Enter the bill by hand.", ct);
                return;
            }
            bytes = System.Text.Encoding.UTF8.GetBytes(Spreadsheet.AsText(sheets));
            contentType = "text/plain";
        }

        doc.StartReading(clock.GetUtcNow());
        await db.SaveChangesAsync(ct);
        try
        {
            await Read(shopId, doc, bytes, contentType, vendors, accounts, settings, ct);
        }
        catch (PermanentJobException)
        {
            await Stop(doc, "The agent is not set up correctly on this server.", CancellationToken.None);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never left "being read": back to waiting, and the job queue tries again.
            doc.Waiting("The agent could not be reached. It will try again.", clock.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task FromEInvoice(Guid shopId, Document doc, EInvoice invoice, CancellationToken ct)
    {
        var run = new AgentRun(shopId, doc.Id, "books", PromptVersion, "e-invoice", 0, 0, 0, clock.GetUtcNow());
        db.AgentRuns.Add(run);
        if (invoice.CreditNote)
        {
            run.Finish(AgentOutcome.NeedsPerson, ["This is a credit note. Enter it by hand."]);
            doc.CouldNotRead("The agent could not draft this bill. See what it found.", clock.GetUtcNow());
            await Save(doc, "document.read", ct);
            return;
        }
        var reading = await einvoices.ResolveAsync(invoice, ct);
        var vendors = await Choices(RecordKind.Vendor, ct);
        var accounts = await Choices(RecordKind.Account, ct);
        // The matched supplier and accounts must be among those offered, however long the lists are.
        var wanted = reading.Lines.Select(l => l.AccountId).Append(reading.TaxAccountId).Append(reading.VendorId).ToList();
        foreach (var extra in await db.AccountingRecords
                     .Where(r => r.Active && wanted.Contains(r.ExternalId)
                                 && (r.Kind == RecordKind.Vendor || r.Kind == RecordKind.Account))
                     .Select(r => new { r.Kind, r.ExternalId, r.Name }).ToListAsync(ct))
        {
            var list = extra.Kind == RecordKind.Vendor ? vendors : accounts;
            if (list.All(c => c.Id != extra.ExternalId)) list.Add(new Choice(extra.ExternalId, extra.Name));
        }
        await Decide(shopId, doc, run, reading, vendors, accounts, ct);
    }

    public async Task AbandonedAsync(Guid shopId, string? argument, CancellationToken ct)
    {
        if (!Guid.TryParseExact(argument, "N", out var documentId)) return;
        var doc = await db.Documents.SingleOrDefaultAsync(d => d.Id == documentId, ct);
        if (doc is { Status: DocumentStatus.Processing })
            await Stop(doc, "The agent could not read this document. Enter the bill by hand.", ct);
    }

    /// <summary>A run that will not go on must not leave the document "being read".</summary>
    private async Task Release(Document doc, CancellationToken ct)
    {
        if (doc.Status != DocumentStatus.Processing) return;
        doc.Waiting(null, clock.GetUtcNow());
        await db.SaveChangesAsync(ct);
    }

    private Task<bool> HasBill(Guid documentId, CancellationToken ct) =>
        db.BillProposals.AnyAsync(b => b.DocumentId == documentId && b.Status != BillStatus.Rejected, ct);

    private async Task Read(Guid shopId, Document doc, byte[] bytes, string contentType, List<Choice> vendors, List<Choice> accounts,
        AgentOptions settings, CancellationToken ct)
    {
        // The backup model takes over when the first is unavailable or gives nothing usable.
        ModelUnavailableException? unavailable = null;
        foreach (var price in new[] { settings.Primary, settings.Backup })
        {
            ModelReply reply;
            try
            {
                reply = await model.ReadAsync(new InvoiceRequest(price.Name, bytes, contentType, vendors, accounts), ct);
            }
            catch (ModelUnavailableException ex)
            {
                unavailable = ex;
                continue;
            }

            var cost = reply.InputTokens * price.InputPerMillion / 1_000_000m
                       + reply.OutputTokens * price.OutputPerMillion / 1_000_000m;
            var run = new AgentRun(shopId, doc.Id, "books", PromptVersion, price.Name,
                reply.InputTokens, reply.OutputTokens, cost, clock.GetUtcNow());
            db.AgentRuns.Add(run);
            if (reply.Reading is null)
            {
                run.Finish(AgentOutcome.Failed, ["The model gave no usable answer."]);
                await db.SaveChangesAsync(CancellationToken.None); // spent money is recorded at once
                continue;
            }
            await Decide(shopId, doc, run, reply.Reading, vendors, accounts, ct);
            return;
        }

        if (unavailable is not null) throw unavailable;
        await Stop(doc, "The agent could not read this document. Enter the bill by hand.", ct);
    }

    private async Task Decide(Guid shopId, Document doc, AgentRun run, InvoiceReading read, List<Choice> vendors,
        List<Choice> accounts, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (!read.IsSupplierInvoice)
        {
            run.Finish(AgentOutcome.NotAnInvoice, ["This is not a supplier invoice."]);
            doc.WasRead(DocumentKind.Other, "Not a supplier invoice.", now);
            await Save(doc, "document.read", ct);
            return;
        }

        var problems = new List<string>();
        var notes = new List<string>();
        if (vendors.Count == MostChoices || accounts.Count == MostChoices)
            notes.Add($"Only the first {MostChoices} suppliers and accounts by name were offered to the agent.");

        var vendor = vendors.FirstOrDefault(v => v.Id == read.VendorId);
        if (vendor is null || !SharesAWord(vendor.Name, read.SupplierName))
            problems.Add($"No supplier in your books clearly matches \"{Short(read.SupplierName)}\".");
        else
            notes.Add($"Supplier \"{Short(read.SupplierName)}\" matched to {vendor.Name}.");

        var lines = new List<BillLine>();
        foreach (var line in read.Lines)
        {
            var account = accounts.FirstOrDefault(a => a.Id == line.AccountId);
            if (account is null) problems.Add($"No account chosen for \"{Short(line.Description)}\".");
            else lines.Add(new BillLine(account.Id, account.Name, Short(line.Description, 500), line.Amount));
        }
        var tax = read.TaxAmount ?? 0;
        if (tax != 0)
        {
            var account = accounts.FirstOrDefault(a => a.Id == read.TaxAccountId);
            if (account is null) problems.Add("No account for the tax.");
            else lines.Add(new BillLine(account.Id, account.Name, "Tax", tax));
        }

        if (read.Lines.Count == 0) problems.Add("No lines were found.");
        if (read.Number is null && run.Model == "e-invoice") problems.Add("The invoice number is missing.");
        if (read.Lines.Any(l => l.Amount <= 0) || tax < 0) problems.Add("Zero or negative amounts, as on a credit note, are entered by hand.");
        // The arithmetic is checked here, never taken from the model.
        var sum = read.Lines.Sum(l => l.Amount) + tax;
        if (read.Total is not { } total || Math.Abs(total - sum) > 0.01m)
            problems.Add($"The lines and tax add up to {Money(sum)}, the total on the document is {(read.Total is { } t ? Money(t) : "missing")}.");
        else notes.Add($"Lines and tax add up to the total of {Money(total)}{(read.Currency is { Length: 3 } c ? " " + c : "")}.");

        // The books record amounts in the supplier's currency; another one would be posted as the wrong money.
        var currency = read.Currency?.Trim().ToUpperInvariant();
        if (vendor is not null && currency is { Length: 3 } && currency.All(char.IsAsciiLetter))
        {
            var booked = await db.AccountingRecords
                .Where(r => r.Kind == RecordKind.Vendor && r.ExternalId == vendor.Id)
                .Select(r => r.Currency).FirstOrDefaultAsync(ct);
            if (booked is null) notes.Add($"The document is in {currency}. Check that your books use it for this supplier.");
            else if (!booked.Equals(currency, StringComparison.OrdinalIgnoreCase))
                problems.Add($"The document is in {currency}, but your books have this supplier in {booked}.");
        }

        // Someone may have entered it by hand while the model was reading.
        if (await HasBill(doc.Id, ct))
        {
            run.Finish(AgentOutcome.NeedsPerson, ["A bill for this document was entered while it was being read."]);
            doc.WasRead(DocumentKind.SupplierInvoice, null, now);
            await Save(doc, "document.read", ct);
            return;
        }

        var date = Date(read.Date);
        if (date is null) problems.Add("The invoice date is missing or unreadable.");
        var due = Date(read.DueDate);

        if (!string.IsNullOrWhiteSpace(read.PurchaseOrderNumber))
        {
            var po = read.PurchaseOrderNumber.Trim();
            var found = await db.AccountingRecords.AnyAsync(r => r.Kind == RecordKind.PurchaseOrder && r.Number == po, ct);
            notes.Add(found ? $"Purchase order {Short(po)} is in your books." : $"Purchase order {Short(po)} is not in your books.");
        }

        if (problems.Count == 0)
        {
            try
            {
                var number = string.IsNullOrWhiteSpace(read.Number) ? null : Short(read.Number, 21);
                var bill = new BillProposal(shopId, doc.Id,
                    new BillDraft(vendor!.Id, vendor.Name, number, date!.Value, due, lines), Actor, now);
                db.BillProposals.Add(bill);
                run.Finish(AgentOutcome.Drafted, notes, bill.Id);
                doc.WasRead(DocumentKind.SupplierInvoice, null, now);
                audit.Record(shopId, ActorType.Agent, Actor, "bill.drafted", "Bill", bill.Id.ToString(), new { draft = bill.Draft });
                await db.SaveChangesAsync(CancellationToken.None);
                return;
            }
            catch (ArgumentException ex)
            {
                problems.Add(ex.Message);
            }
        }

        run.Finish(AgentOutcome.NeedsPerson, problems.Concat(notes));
        doc.CouldNotRead("The agent could not draft this bill. See what it found.", now);
        await Save(doc, "document.read", ct);
    }

    private async Task Stop(Document doc, string note, CancellationToken ct)
    {
        doc.CouldNotRead(note, clock.GetUtcNow());
        await db.SaveChangesAsync(ct);
    }

    private async Task Save(Document doc, string action, CancellationToken ct)
    {
        audit.Record(doc.ShopId, ActorType.Agent, Actor, action, "Document", doc.Id.ToString());
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private Task<List<Choice>> Choices(RecordKind kind, CancellationToken ct) =>
        db.AccountingRecords.Where(r => r.Kind == kind && r.Active).OrderBy(r => r.Name).Take(MostChoices)
            .Select(r => new Choice(r.ExternalId, r.Name)).ToListAsync(ct);

    /// <summary>The model's choice of supplier must at least share a real word with the name on the paper.</summary>
    internal static bool SharesAWord(string inBooks, string? onPaper)
    {
        string[] legal = ["gmbh", "inc", "llc", "ltd", "co", "kg", "ag", "company", "supply", "the", "und", "and"];
        IEnumerable<string> Words(string s) => s.ToLowerInvariant()
            .Split([' ', ',', '.', '-', '&', '/', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length > 2 && !legal.Contains(w));
        return onPaper is not null && Words(inBooks).Intersect(Words(onPaper)).Any();
    }

    private static DateOnly? Date(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
        && d.Year is >= 2000 and <= 2100 ? d : null;

    private static string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>Text from outside, cut to a length and to one line before it is kept or shown.</summary>
    private static string Short(string? text, int length = 80)
    {
        var clean = new string((text ?? "").Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray()).Trim();
        return clean.Length <= length ? clean : clean[..length];
    }
}
