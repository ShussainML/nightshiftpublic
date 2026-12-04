using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NightShift.Application.Agents;
using NightShift.Application.Assistant;
using NightShift.Application.Jobs;
using NightShift.Infrastructure.Agents;

namespace NightShift.Infrastructure.Assistant;

internal sealed class GeminiSpeechModel(HttpClient http, IOptions<GeminiOptions> options) : ISpeechModel
{
    // Asked this way, silence and noise come back empty; a plain "write this down" invents words for them.
    // No names are given as spelling hints: in testing the model once answered with a hint instead.
    private const string Listen =
        "Listen to the recording. speechHeard is true only if a person clearly says words. words is what they "
        + "said, in the language spoken, and empty otherwise. Never guess.";

    private const string Voice = "Kore";

    public bool IsConfigured => options.Value.ApiKey.Length > 0;

    public async Task<Transcript> TranscribeAsync(string model, ReadOnlyMemory<byte> wav, CancellationToken ct)
    {
        var body = new
        {
            contents = new[]
            {
                new
                {
                    role = "user",
                    parts = new object[]
                    {
                        new { text = Listen },
                        new { inlineData = new { mimeType = "audio/wav", data = Convert.ToBase64String(wav.Span) } },
                    },
                },
            },
            generationConfig = new
            {
                maxOutputTokens = 1000,
                thinkingConfig = new { thinkingLevel = "minimal" },
                responseMimeType = "application/json",
                responseSchema = new
                {
                    type = "OBJECT",
                    properties = new { speechHeard = new { type = "BOOLEAN" }, words = new { type = "STRING" } },
                    required = new[] { "speechHeard", "words" },
                },
            },
        };
        using var response = await SendAsync($"models/{model}:generateContent", body, HttpCompletionOption.ResponseContentRead, ct);
        var root = await ReadAsync(response, ct);
        var (input, output) = Tokens(root);
        try
        {
            var text = string.Concat(Parts(root).Select(p => p.TryGetProperty("text", out var t) ? t.GetString() : ""));
            using var said = JsonDocument.Parse(text);
            var words = said.RootElement.GetProperty("speechHeard").GetBoolean()
                ? said.RootElement.GetProperty("words").GetString() ?? ""
                : "";
            return new Transcript(words, input, output);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return new Transcript("", input, output);
        }
    }

    public async IAsyncEnumerable<SpeechChunk> SpeakAsync(string model, string text, [EnumeratorCancellation] CancellationToken ct)
    {
        var body = new
        {
            contents = new[] { new { role = "user", parts = new[] { new { text } } } },
            generationConfig = new
            {
                responseModalities = new[] { "AUDIO" },
                speechConfig = new { voiceConfig = new { prebuiltVoiceConfig = new { voiceName = Voice } } },
            },
        };
        using var response = await SendAsync($"models/{model}:streamGenerateContent?alt=sse", body,
            HttpCompletionOption.ResponseHeadersRead, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            using var piece = JsonDocument.Parse(line.AsMemory(5));
            var (input, output) = Tokens(piece.RootElement);
            var audio = Parts(piece.RootElement)
                .Where(p => p.TryGetProperty("inlineData", out _))
                .SelectMany(p => p.GetProperty("inlineData").GetProperty("data").GetBytesFromBase64())
                .ToArray();
            yield return new SpeechChunk(audio, input, output);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string path, object body, HttpCompletionOption completion,
        CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        message.Headers.Add("x-goog-api-key", options.Value.ApiKey);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, completion, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new ModelUnavailableException("The model could not be reached.", ex);
        }
        if (response.IsSuccessStatusCode) return response;
        var status = response.StatusCode;
        response.Dispose();
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new PermanentJobException("The AI service refused this server's key.");
        throw new ModelUnavailableException($"The model answered {(int)status}.");
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try { return await response.Content.ReadFromJsonAsync<JsonElement>(ct); }
        catch (JsonException ex) { throw new ModelUnavailableException("The model could not be reached.", ex); }
    }

    private static IEnumerable<JsonElement> Parts(JsonElement root) =>
        root.TryGetProperty("candidates", out var candidates) && candidates.GetArrayLength() > 0
        && candidates[0].TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts)
            ? parts.EnumerateArray()
            : [];

    private static (int Input, int Output) Tokens(JsonElement root)
    {
        if (!root.TryGetProperty("usageMetadata", out var usage)) return (0, 0);
        int Count(string name) => usage.TryGetProperty(name, out var n) ? n.GetInt32() : 0;
        return (Count("promptTokenCount"), Count("candidatesTokenCount") + Count("thoughtsTokenCount"));
    }
}
