namespace NightShift.Application.Assistant;

/// <summary>What was said; empty when nobody spoke.</summary>
public sealed record Transcript(string Words, int InputTokens, int OutputTokens);

/// <summary>A piece of spoken audio (see <see cref="ISpeechModel.SpeakAsync"/>), with the tokens billed so far.</summary>
public sealed record SpeechChunk(ReadOnlyMemory<byte> Audio, int InputTokens, int OutputTokens);

public interface ISpeechModel
{
    bool IsConfigured { get; }

    /// <summary>Throws <c>ModelUnavailableException</c> when trying again could help.</summary>
    Task<Transcript> TranscribeAsync(string model, ReadOnlyMemory<byte> wav, CancellationToken ct);

    /// <summary>The text spoken, as 16-bit mono PCM at 24 kHz, arriving in pieces.</summary>
    IAsyncEnumerable<SpeechChunk> SpeakAsync(string model, string text, CancellationToken ct);
}
