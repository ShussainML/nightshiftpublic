using System.Text.Json;

namespace NightShift.Application.Assistant;

/// <summary>What was said earlier in this conversation.</summary>
public sealed record ChatMessage(bool FromUser, string Text);

public sealed record ToolCall(string? Id, string Name, JsonElement Arguments);

public sealed record ToolAnswer(string? Id, string Name, JsonElement Result);

/// <summary>
/// One round of tool use. <paramref name="ModelTurn"/> is the provider's own record of what it asked for and
/// is handed back to it unchanged; nothing else reads it.
/// </summary>
public sealed record ToolRound(object ModelTurn, IReadOnlyList<ToolAnswer> Answers);

public sealed record ChatRequest(
    string Model,
    string Instructions,
    IReadOnlyList<ChatMessage> Messages,
    IReadOnlyList<ToolRound> Rounds,
    IReadOnlyList<IAssistantTool> Tools,
    bool MayCallTools);

/// <summary>Either text, or tools to run before it can answer. Tokens are billed either way.</summary>
public sealed record ChatReply(
    string? Text, IReadOnlyList<ToolCall> Calls, object ModelTurn, int InputTokens, int OutputTokens);

public interface IChatModel
{
    bool IsConfigured { get; }

    /// <summary>Throws <c>ModelUnavailableException</c> when another model, or a later try, could help.</summary>
    Task<ChatReply> NextAsync(ChatRequest request, CancellationToken ct);
}
