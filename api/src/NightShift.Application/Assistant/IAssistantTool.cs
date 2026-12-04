using System.Text.Json;
using NightShift.Domain.Shops;

namespace NightShift.Application.Assistant;

public enum ToolRisk
{
    /// <summary>Looks something up. Changes nothing.</summary>
    Read = 0,

    /// <summary>Prepares a change and shows it; nothing happens until the person confirms it.</summary>
    Propose = 1,

    /// <summary>Changes something by itself. Never offered.</summary>
    Change = 2,
}

public enum ParameterType { Text, WholeNumber, Date, Id, Amount }

/// <param name="Allowed">When set, the only values accepted.</param>
public sealed record ToolParameter(
    string Name, ParameterType Type, string Description, bool Required = false, IReadOnlyList<string>? Allowed = null);

/// <summary>
/// Who is asking. Always taken from the signed-in session, never from the model: a tool has no parameter
/// for the company or the person.
/// </summary>
public sealed record ToolContext(Guid ShopId, Guid UserId, ShopRole Role, TimeZoneInfo Zone)
{
    /// <summary>What the person themselves typed or said in this conversation.</summary>
    public IReadOnlyList<string> UserSaid { get; init; } = [];

    /// <summary>Filled by the tool manager's caller: cards a tool put in front of the person.</summary>
    public IList<object> Prepared { get; init; } = new List<object>();
}

/// <summary>The model sent something a tool cannot use; the message goes back to it so it can correct itself.</summary>
public sealed class ToolInputException(string message) : Exception(message);

/// <summary>The checked arguments of one call.</summary>
public sealed class ToolArguments(IReadOnlyDictionary<string, object> values)
{
    public string? Text(string name) => values.GetValueOrDefault(name) as string;
    public int? Number(string name) => values.GetValueOrDefault(name) as int?;
    public decimal? Amount(string name) => values.GetValueOrDefault(name) as decimal?;
    public DateOnly? Date(string name) => values.GetValueOrDefault(name) as DateOnly?;
    public Guid? Id(string name) => values.GetValueOrDefault(name) as Guid?;
}

public interface IAssistantTool
{
    string Name { get; }
    string Description { get; }
    IReadOnlyList<ToolParameter> Parameters { get; }
    ShopRole MinimumRole { get; }
    ToolRisk Risk { get; }

    /// <summary>Returns something that serialises to the answer the model reads.</summary>
    Task<object> RunAsync(ToolContext who, ToolArguments arguments, CancellationToken ct);
}
