using System.Buffers.Binary;

namespace NightShift.Application.Assistant;

/// <summary>
/// A spoken question as the app sends it: WAV, 16-bit mono at 16 kHz, whatever the phone recorded in. One
/// format means the length, and so the cost, can be checked here.
/// </summary>
public static class VoiceClip
{
    private const int Rate = 16_000, BytesPerSecond = Rate * 2, HeaderBytes = 44;

    public const int MaxSeconds = 30;

    /// <summary>Some room for a recorder that stops a moment late.</summary>
    public const int MaxBytes = HeaderBytes + (MaxSeconds + 1) * BytesPerSecond;

    // Below this loudness in every tenth of a second there is nothing to write down. A model asked to
    // transcribe silence may invent words.
    private const double Quiet = 200;

    public static bool IsValid(ReadOnlySpan<byte> wav) =>
        wav.Length > HeaderBytes && wav.Length <= MaxBytes && (wav.Length - HeaderBytes) % 2 == 0
        && wav[..4].SequenceEqual("RIFF"u8) && wav.Slice(8, 8).SequenceEqual("WAVEfmt "u8)
        && U32(wav, 16) == 16 && U16(wav, 20) == 1 && U16(wav, 22) == 1
        && U32(wav, 24) == Rate && U16(wav, 34) == 16
        && wav.Slice(36, 4).SequenceEqual("data"u8) && U32(wav, 40) == wav.Length - HeaderBytes;

    public static bool IsSilent(ReadOnlySpan<byte> wav)
    {
        var samples = wav[HeaderBytes..];
        const int window = BytesPerSecond / 10;
        for (var start = 0; start < samples.Length; start += window)
        {
            var piece = samples.Slice(start, Math.Min(window, samples.Length - start));
            double sum = 0;
            for (var i = 0; i + 1 < piece.Length; i += 2)
            {
                double sample = BinaryPrimitives.ReadInt16LittleEndian(piece[i..]);
                sum += sample * sample;
            }
            if (Math.Sqrt(sum / Math.Max(1, piece.Length / 2)) >= Quiet) return false;
        }
        return true;
    }

    private static uint U32(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);
    private static ushort U16(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt16LittleEndian(b[at..]);
}
