using System.Runtime.CompilerServices;
using Microsoft.Extensions.Options;
using NightShift.Application.Assistant;
using NightShift.Domain.Agents;

namespace NightShift.Infrastructure.Assistant;

/// <summary>
/// Speech in and out, under the same switch, limit and ledger as typed questions. A recording is written
/// down and dropped; what it said is then asked like any typed question.
/// </summary>
public sealed class VoiceService(ISpeechModel model, AssistantService assistant, IOptions<AssistantOptions> options)
{
    private const int MostWords = 1000;

    /// <summary>Audio output is billed by the token, 25 to a second: used when a stream ends without a count.</summary>
    private const int BytesPerToken = 48_000 / 25;

    public async Task<(string Words, AskProblem? Problem)> ListenAsync(Guid shopId, Guid userId, ReadOnlyMemory<byte> wav,
        CancellationToken ct)
    {
        if (!model.IsConfigured) return ("", AskProblem.Off);
        if (await assistant.RefusalAsync(shopId, ct) is { } refused) return ("", refused);
        if (VoiceClip.IsSilent(wav.Span)) return ("", null);

        var price = options.Value.Listen;
        var heard = await model.TranscribeAsync(price.Name, wav, ct);
        var words = heard.Words.Trim();
        await assistant.RecordAsync(shopId, userId, "assistant-listen", price, heard.InputTokens, heard.OutputTokens,
            AgentOutcome.Answered, []);
        return (words.Length <= MostWords ? words : words[..MostWords], null);
    }

    public Task<AskProblem?> RefusalAsync(Guid shopId, CancellationToken ct) =>
        model.IsConfigured ? assistant.RefusalAsync(shopId, ct) : Task.FromResult<AskProblem?>(AskProblem.Off);

    /// <summary>Call only after <see cref="RefusalAsync"/> gave none.</summary>
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> SpeakAsync(Guid shopId, Guid userId, string text,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var price = options.Value.Speak;
        var (input, output, bytes) = (0, 0, 0);
        try
        {
            await foreach (var chunk in model.SpeakAsync(price.Name, text, ct))
            {
                input = Math.Max(input, chunk.InputTokens);
                output = Math.Max(output, chunk.OutputTokens);
                bytes += chunk.Audio.Length;
                if (chunk.Audio.Length > 0) yield return chunk.Audio;
            }
        }
        finally
        {
            // Also when the listener stops half way: what was generated is paid for.
            output = Math.Max(output, bytes / BytesPerToken);
            if (input + output > 0)
                await assistant.RecordAsync(shopId, userId, "assistant-speak", price, input, output, AgentOutcome.Answered, []);
        }
    }
}
