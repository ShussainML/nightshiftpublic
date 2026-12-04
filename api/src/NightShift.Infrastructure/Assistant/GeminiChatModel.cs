using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using NightShift.Application.Agents;
using NightShift.Application.Assistant;
using NightShift.Application.Jobs;
using NightShift.Infrastructure.Agents;

namespace NightShift.Infrastructure.Assistant;

/// <summary>
/// Gemini with function calling. The model's own turn is sent back exactly as received: it carries the
/// signatures Gemini needs to go on after a tool call.
/// </summary>
internal sealed class GeminiChatModel(HttpClient http, IOptions<GeminiOptions> options) : IChatModel
{
    // Bounds what one call can cost, thinking included.
    private const int MaxOutputTokens = 4096;

    public bool IsConfigured => options.Value.ApiKey.Length > 0;

    public async Task<ChatReply> NextAsync(ChatRequest request, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"models/{request.Model}:generateContent")
        {
            Content = JsonContent.Create(Body(request)),
        };
        message.Headers.Add("x-goog-api-key", options.Value.ApiKey);

        JsonElement root;
        try
        {
            using var response = await http.SendAsync(message, ct);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new PermanentJobException("The AI service refused this server's key.");
            if (!response.IsSuccessStatusCode)
                throw new ModelUnavailableException($"The model answered {(int)response.StatusCode}.");
            root = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
                                   || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new ModelUnavailableException("The model could not be reached.", ex);
        }
        return Parse(root);
    }

    private static JsonObject Body(ChatRequest request)
    {
        var contents = new JsonArray();
        foreach (var m in request.Messages)
            contents.Add(Content(m.FromUser ? "user" : "model", new JsonObject { ["text"] = m.Text }));
        foreach (var round in request.Rounds)
        {
            contents.Add(JsonNode.Parse(((JsonElement)round.ModelTurn).GetRawText()));
            var results = round.Answers.Select(a =>
            {
                var response = new JsonObject
                {
                    ["name"] = a.Name,
                    ["response"] = new JsonObject { ["result"] = JsonNode.Parse(a.Result.GetRawText()) },
                };
                if (a.Id is not null) response["id"] = a.Id;
                return new JsonObject { ["functionResponse"] = response };
            }).ToArray();
            contents.Add(Content("user", results));
        }

        var body = new JsonObject
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = request.Instructions }) },
            ["contents"] = contents,
            // Looking things up needs little thought; more makes a person wait and costs more.
            ["generationConfig"] = new JsonObject
            {
                ["maxOutputTokens"] = MaxOutputTokens,
                ["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = "low" },
            },
        };
        if (request.Tools.Count > 0)
        {
            body["tools"] = new JsonArray(new JsonObject
            {
                ["functionDeclarations"] = new JsonArray(request.Tools.Select(Declaration).ToArray<JsonNode>()),
            });
            if (!request.MayCallTools)
                body["toolConfig"] = new JsonObject { ["functionCallingConfig"] = new JsonObject { ["mode"] = "NONE" } };
        }
        return body;
    }

    private static JsonObject Content(string role, params JsonObject[] parts) =>
        new() { ["role"] = role, ["parts"] = new JsonArray(parts.ToArray<JsonNode>()) };

    private static JsonObject Declaration(IAssistantTool tool)
    {
        var declaration = new JsonObject { ["name"] = tool.Name, ["description"] = tool.Description };
        if (tool.Parameters.Count == 0) return declaration;
        var properties = new JsonObject();
        foreach (var p in tool.Parameters)
        {
            var schema = new JsonObject
            {
                ["type"] = p.Type == ParameterType.WholeNumber ? "INTEGER" : "STRING",
                ["description"] = p.Description,
            };
            if (p.Allowed is not null) schema["enum"] = new JsonArray(p.Allowed.Select(v => (JsonNode)v!).ToArray());
            properties[p.Name] = schema;
        }
        var parameters = new JsonObject { ["type"] = "OBJECT", ["properties"] = properties };
        var required = tool.Parameters.Where(p => p.Required).Select(p => (JsonNode)p.Name!).ToArray();
        if (required.Length > 0) parameters["required"] = new JsonArray(required);
        declaration["parameters"] = parameters;
        return declaration;
    }

    /// <summary>An answer that cannot be used has neither text nor calls; its tokens still count.</summary>
    internal static ChatReply Parse(JsonElement root)
    {
        var input = Count(root, "promptTokenCount");
        var output = Count(root, "candidatesTokenCount") + Count(root, "thoughtsTokenCount");
        try
        {
            var candidate = root.GetProperty("candidates")[0];
            var content = candidate.GetProperty("content");
            var calls = new List<ToolCall>();
            var text = "";
            foreach (var part in content.GetProperty("parts").EnumerateArray())
            {
                if (part.TryGetProperty("functionCall", out var call))
                {
                    calls.Add(new ToolCall(
                        call.TryGetProperty("id", out var id) ? id.GetString() : null,
                        call.GetProperty("name").GetString() ?? "",
                        call.TryGetProperty("args", out var args) ? args.Clone() : default));
                }
                else if (part.TryGetProperty("text", out var t)
                         && !(part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True))
                {
                    text += t.GetString();
                }
            }
            // A cut-off or blocked answer is not shown as if it were whole.
            var finished = candidate.TryGetProperty("finishReason", out var reason) && reason.GetString() == "STOP";
            return new ChatReply(finished && text.Length > 0 ? text : null, finished ? calls : [], content.Clone(), input, output);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
        {
            return new ChatReply(null, [], default(JsonElement), input, output);
        }
    }

    private static int Count(JsonElement root, string name) =>
        root.TryGetProperty("usageMetadata", out var usage) && usage.TryGetProperty(name, out var n) ? n.GetInt32() : 0;
}
