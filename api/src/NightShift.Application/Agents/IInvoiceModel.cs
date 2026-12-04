namespace NightShift.Application.Agents;

public sealed record Choice(string Id, string Name);

public sealed record InvoiceRequest(
    string Model, byte[] Content, string ContentType,
    IReadOnlyList<Choice> Vendors, IReadOnlyList<Choice> Accounts);

public sealed record ReadLine(string? Description, decimal Amount, string? AccountId);

/// <summary>What a model says the file holds. Every value is a claim to be checked, never an instruction.</summary>
public sealed record InvoiceReading(
    bool IsSupplierInvoice,
    string? SupplierName,
    string? VendorId,
    string? Number,
    string? Date,
    string? DueDate,
    string? Currency,
    string? PurchaseOrderNumber,
    IReadOnlyList<ReadLine> Lines,
    decimal? TaxAmount,
    string? TaxAccountId,
    decimal? Total);

/// <summary>Reading is null when the model answered with nothing usable. Tokens are billed either way.</summary>
public sealed record ModelReply(InvoiceReading? Reading, int InputTokens, int OutputTokens);

public interface IInvoiceModel
{
    bool IsConfigured { get; }

    /// <summary>Throws <see cref="ModelUnavailableException"/> when trying again could help.</summary>
    Task<ModelReply> ReadAsync(InvoiceRequest request, CancellationToken ct);
}

/// <summary>Busy, down or slow: another model, or a later try, may succeed.</summary>
public sealed class ModelUnavailableException(string message, Exception? inner = null) : Exception(message, inner);
