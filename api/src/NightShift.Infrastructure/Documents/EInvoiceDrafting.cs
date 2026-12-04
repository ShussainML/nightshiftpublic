using System.Globalization;
using Microsoft.EntityFrameworkCore;
using NightShift.Application.Agents;
using NightShift.Application.Documents;
using NightShift.Domain.Accounting;
using NightShift.Domain.Bills;
using NightShift.Domain.Documents;
using NightShift.Infrastructure.Agents;
using NightShift.Infrastructure.Persistence;

namespace NightShift.Infrastructure.Documents;

/// <summary>
/// Turns an electronic invoice into the same shape a model's reading has, filling in from the current
/// company what the file cannot know: which supplier in the books it is, and which accounts it goes to.
/// Nothing leaves the server.
/// </summary>
public sealed class EInvoiceDrafting(NightShiftDbContext db)
{
    private static readonly string[] TaxWords = ["tax", "mwst", "ust", "steuer", "vat"];

    public static EInvoice? Read(string contentType, ReadOnlyMemory<byte> bytes) =>
        contentType == FileType.Xml.ContentType ? EInvoiceXml.Read(bytes)
        : contentType == FileType.Pdf.ContentType ? PdfEInvoice.Find(bytes)
        : null;

    public async Task<InvoiceReading> ResolveAsync(EInvoice invoice, CancellationToken ct)
    {
        var vendor = await MatchVendorAsync(invoice.SupplierName, ct);
        var (expense, tax) = vendor is null ? (null, null) : await AccountsUsedBeforeAsync(vendor, ct);
        return new InvoiceReading(
            IsSupplierInvoice: true,
            SupplierName: invoice.SupplierName,
            VendorId: vendor,
            Number: invoice.Number,
            Date: invoice.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DueDate: invoice.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Currency: invoice.Currency,
            PurchaseOrderNumber: invoice.PurchaseOrderNumber,
            Lines: invoice.Lines.Select(l => new ReadLine(l.Description, l.Amount, expense)).ToList(),
            TaxAmount: invoice.TaxAmount,
            TaxAccountId: tax,
            Total: invoice.Total);
    }

    /// <summary>The supplier with this name, or the only one sharing a real word with it; otherwise none.</summary>
    private async Task<string?> MatchVendorAsync(string? name, CancellationToken ct)
    {
        if (name is null) return null;
        var vendors = await db.AccountingRecords.Where(r => r.Kind == RecordKind.Vendor && r.Active)
            .Select(r => new { r.ExternalId, r.Name }).Take(5000).ToListAsync(ct);
        var exact = vendors.Where(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        var close = exact.Count > 0 ? exact : vendors.Where(v => BooksAgent.SharesAWord(v.Name, name)).ToList();
        return close.Count == 1 ? close[0].ExternalId : null;
    }

    /// <summary>
    /// The accounts this supplier's latest bill used, if a person approved one: the largest line that is not
    /// tax, and the tax line. Only accounts still in the books.
    /// </summary>
    private async Task<(string? Expense, string? Tax)> AccountsUsedBeforeAsync(string vendorId, CancellationToken ct)
    {
        var last = await db.BillProposals.AsNoTracking()
            .Where(b => b.VendorId == vendorId && (b.Status == BillStatus.Posted || b.Status == BillStatus.Approved))
            .OrderByDescending(b => b.CreatedAt).FirstOrDefaultAsync(ct);
        if (last is null) return (null, null);

        var active = (await db.AccountingRecords.Where(r => r.Kind == RecordKind.Account && r.Active)
            .Select(r => r.ExternalId).ToListAsync(ct)).ToHashSet();
        static bool IsTax(BillLine line) => line.Description is { } d && TaxWords.Any(w => d.StartsWith(w, StringComparison.OrdinalIgnoreCase));
        string? Known(string? id) => id is not null && active.Contains(id) ? id : null;

        return (
            Known(last.Draft.Lines.Where(l => !IsTax(l)).OrderByDescending(l => l.Amount).FirstOrDefault()?.AccountId),
            Known(last.Draft.Lines.FirstOrDefault(IsTax)?.AccountId));
    }
}
