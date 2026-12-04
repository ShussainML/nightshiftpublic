using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace NightShift.Application.Documents;

public sealed record EInvoiceLine(string? Description, decimal Amount);

/// <summary>What an electronic invoice states. Still a claim from outside, checked like any other.</summary>
public sealed record EInvoice(
    string? SupplierName,
    string? Number,
    DateOnly? Date,
    DateOnly? DueDate,
    string? Currency,
    string? PurchaseOrderNumber,
    IReadOnlyList<EInvoiceLine> Lines,
    decimal TaxAmount,
    decimal? Total,
    bool CreditNote);

/// <summary>
/// Reads the two syntaxes the European standard (EN 16931) allows, as used by XRechnung, ZUGFeRD and
/// Factur-X: UBL and UN/CEFACT Cross Industry Invoice. No schema validation; only what a bill needs.
/// </summary>
public static class EInvoiceXml
{
    public const int MaxBytes = 5 * 1024 * 1024;

    private static readonly XNamespace Cii = "urn:un:unece:uncefact:data:standard:CrossIndustryInvoice:100";
    private static readonly XNamespace Ram = "urn:un:unece:uncefact:data:standard:ReusableAggregateBusinessInformationEntity:100";
    private static readonly XNamespace Udt = "urn:un:unece:uncefact:data:standard:UnqualifiedDataType:100";
    private static readonly XNamespace Ubl = "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2";
    private static readonly XNamespace UblCredit = "urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2";
    private static readonly XNamespace Cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
    private static readonly XNamespace Cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";

    /// <summary>The invoice in these bytes, or null when they are not one.</summary>
    public static EInvoice? Read(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is 0 or > MaxBytes) return null;
        XElement root;
        try
        {
            // No DTDs and no outside references: the file is from a stranger.
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxBytes,
            };
            using var stream = new MemoryStream(bytes.ToArray(), writable: false);
            using var reader = XmlReader.Create(stream, settings);
            root = XDocument.Load(reader).Root!;
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException)
        {
            return null;
        }

        if (root.Name == Cii + "CrossIndustryInvoice") return ReadCii(root);
        if (root.Name == Ubl + "Invoice") return ReadUbl(root, creditNote: false);
        if (root.Name == UblCredit + "CreditNote") return ReadUbl(root, creditNote: true);
        return null;
    }

    private static EInvoice ReadUbl(XElement root, bool creditNote)
    {
        var supplier = root.Element(Cac + "AccountingSupplierParty")?.Element(Cac + "Party");
        var totals = root.Element(Cac + "LegalMonetaryTotal");
        var lines = root.Elements(Cac + (creditNote ? "CreditNoteLine" : "InvoiceLine"))
            .Select(l => new EInvoiceLine(
                Text(l.Element(Cac + "Item")?.Element(Cbc + "Name")),
                Money(l.Element(Cbc + "LineExtensionAmount")) ?? 0))
            .ToList();
        // Only the tax total in the invoice's own currency: a second one may restate it in another.
        var currency = Text(root.Element(Cbc + "DocumentCurrencyCode"));
        var tax = root.Elements(Cac + "TaxTotal").Select(t => t.Element(Cbc + "TaxAmount"))
            .FirstOrDefault(a => a is not null && InCurrency(a, currency));

        return Build(
            Text(supplier?.Element(Cac + "PartyLegalEntity")?.Element(Cbc + "RegistrationName"))
                ?? Text(supplier?.Element(Cac + "PartyName")?.Element(Cbc + "Name")),
            Text(root.Element(Cbc + "ID")),
            IsoDate(Text(root.Element(Cbc + "IssueDate"))),
            IsoDate(Text(root.Element(Cbc + "DueDate"))
                ?? Text(root.Element(Cac + "PaymentMeans")?.Element(Cbc + "PaymentDueDate"))),
            currency,
            Text(root.Element(Cac + "OrderReference")?.Element(Cbc + "ID")),
            lines,
            Money(totals?.Element(Cbc + "TaxExclusiveAmount")),
            Money(tax) ?? 0,
            Money(totals?.Element(Cbc + "TaxInclusiveAmount")),
            creditNote || Text(root.Element(Cbc + "InvoiceTypeCode")) == "381");
    }

    private static EInvoice ReadCii(XElement root)
    {
        var document = root.Element(Cii + "ExchangedDocument");
        var trade = root.Element(Cii + "SupplyChainTradeTransaction");
        var agreement = trade?.Element(Ram + "ApplicableHeaderTradeAgreement");
        var settlement = trade?.Element(Ram + "ApplicableHeaderTradeSettlement");
        var totals = settlement?.Element(Ram + "SpecifiedTradeSettlementHeaderMonetarySummation");
        var currency = Text(settlement?.Element(Ram + "InvoiceCurrencyCode"));
        var lines = (trade?.Elements(Ram + "IncludedSupplyChainTradeLineItem") ?? [])
            .Select(l => new EInvoiceLine(
                Text(l.Element(Ram + "SpecifiedTradeProduct")?.Element(Ram + "Name")),
                Money(l.Element(Ram + "SpecifiedLineTradeSettlement")
                    ?.Element(Ram + "SpecifiedTradeSettlementLineMonetarySummation")
                    ?.Element(Ram + "LineTotalAmount")) ?? 0))
            .ToList();
        var tax = totals?.Elements(Ram + "TaxTotalAmount")
            .FirstOrDefault(a => InCurrency(a, currency));

        return Build(
            Text(agreement?.Element(Ram + "SellerTradeParty")?.Element(Ram + "Name")),
            Text(document?.Element(Ram + "ID")),
            CiiDate(document?.Element(Ram + "IssueDateTime")),
            CiiDate(settlement?.Element(Ram + "SpecifiedTradePaymentTerms")?.Element(Ram + "DueDateDateTime")),
            currency,
            Text(agreement?.Element(Ram + "BuyerOrderReferencedDocument")?.Element(Ram + "IssuerAssignedID")),
            lines,
            Money(totals?.Element(Ram + "TaxBasisTotalAmount")),
            Money(tax) ?? 0,
            Money(totals?.Element(Ram + "GrandTotalAmount")),
            Text(document?.Element(Ram + "TypeCode")) == "381");
    }

    /// <summary>
    /// The invoice's own lines when they make up the amount before tax. Otherwise (discounts or charges on the
    /// whole invoice, or a profile that carries no lines) that amount as one line, so the bill still adds up.
    /// </summary>
    private static EInvoice Build(
        string? supplier, string? number, DateOnly? date, DateOnly? due, string? currency, string? order,
        List<EInvoiceLine> lines, decimal? beforeTax, decimal tax, decimal? total, bool creditNote)
    {
        if (beforeTax is { } basis && (lines.Count == 0 || lines.Count > 90 || lines.Sum(l => l.Amount) != basis
                                       || lines.Any(l => l.Amount <= 0)))
            lines = [new EInvoiceLine(lines.Count > 0 ? lines[0].Description : null, basis)];
        return new EInvoice(supplier, number, date, due, currency, order, lines, tax, total, creditNote);
    }

    private static bool InCurrency(XElement amount, string? currency) =>
        currency is null || (string?)amount.Attribute("currencyID") is not { } own || own == currency;

    private static string? Text(XElement? element)
    {
        var value = element?.Value.Trim();
        return string.IsNullOrEmpty(value) ? null : value.Length <= 500 ? value : value[..500];
    }

    private static decimal? Money(XElement? element) =>
        decimal.TryParse(element?.Value.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out var value) && Math.Abs(value) <= 999_999_999m
            ? decimal.Round(value, 2)
            : null;

    private static DateOnly? IsoDate(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    /// <summary>Cross Industry Invoice writes dates as 20261130 (format 102).</summary>
    private static DateOnly? CiiDate(XElement? holder) =>
        DateOnly.TryParseExact(holder?.Element(Udt + "DateTimeString")?.Value.Trim(), "yyyyMMdd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : null;
}
