using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using NightShift.Application.Assistant;
using NightShift.Domain.Shops;

namespace NightShift.Infrastructure.Assistant;

/// <summary>
/// The only way a tool runs: offered to this person's role, risk allowed, arguments checked, logged.
/// Anything wrong with a call is answered to the model, not thrown at the person.
/// </summary>
public sealed class ToolManager(IEnumerable<IAssistantTool> tools, ILogger<ToolManager> log)
{
    private const int MostTextLength = 200;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Looking up and preparing. A tool that changes something by itself is never offered.</summary>
    public IReadOnlyList<IAssistantTool> For(ShopRole role) =>
        tools.Where(t => t.Risk != ToolRisk.Change && role >= t.MinimumRole).ToList();

    public async Task<JsonElement> RunAsync(ToolContext who, ToolCall call, CancellationToken ct)
    {
        var tool = For(who.Role).FirstOrDefault(t => t.Name == call.Name);
        if (tool is null) return Answer(new { error = "There is no such tool for this person." });
        try
        {
            var arguments = Check(tool, call.Arguments);
            log.LogInformation("Assistant tool {Tool} for shop {ShopId}", tool.Name, who.ShopId);
            return Answer(await tool.RunAsync(who, arguments, ct));
        }
        catch (ToolInputException ex)
        {
            return Answer(new { error = ex.Message });
        }
    }

    private static JsonElement Answer(object value) => JsonSerializer.SerializeToElement(value, Json);

    private static ToolArguments Check(IAssistantTool tool, JsonElement given)
    {
        var values = new Dictionary<string, object>();
        foreach (var parameter in tool.Parameters)
        {
            var found = given.ValueKind == JsonValueKind.Object && given.TryGetProperty(parameter.Name, out var value)
                        && value.ValueKind != JsonValueKind.Null;
            var text = !found ? null : given.GetProperty(parameter.Name) switch
            {
                { ValueKind: JsonValueKind.String } s => s.GetString()?.Trim(),
                { ValueKind: JsonValueKind.Number } n => n.GetRawText(),
                _ => throw new ToolInputException($"{parameter.Name} must be a plain value."),
            };
            if (string.IsNullOrEmpty(text))
            {
                if (parameter.Required) throw new ToolInputException($"{parameter.Name} is required.");
                continue;
            }
            if (text.Length > MostTextLength) throw new ToolInputException($"{parameter.Name} is too long.");
            if (parameter.Allowed is { } allowed && !allowed.Contains(text))
                throw new ToolInputException($"{parameter.Name} must be one of: {string.Join(", ", allowed)}.");

            values[parameter.Name] = parameter.Type switch
            {
                ParameterType.WholeNumber => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                    ? n : throw new ToolInputException($"{parameter.Name} must be a whole number."),
                ParameterType.Date => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                                      && d.Year is >= 2000 and <= 2100
                    ? d : throw new ToolInputException($"{parameter.Name} must be a date as yyyy-MM-dd."),
                ParameterType.Amount => decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out var amount)
                    ? amount : throw new ToolInputException($"{parameter.Name} must be an amount such as 840.00."),
                ParameterType.Id => Guid.TryParse(text, out var id)
                    ? id : throw new ToolInputException($"{parameter.Name} is not an id from an earlier answer."),
                _ => text,
            };
        }
        return new ToolArguments(values);
    }
}
