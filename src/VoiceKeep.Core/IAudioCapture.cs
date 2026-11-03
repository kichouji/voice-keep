namespace VoiceKeep.Core;

/// <summary>A synchronous capture producer emitting bounded blocks of 16 kHz mono PCM.</summary>
public interface IAudioCapture
{
    void Run(Action<CaptureBlock> emit, Action<string> ready, CancellationToken cancellation);
}

public sealed record CaptureBlock(float[] Samples, string? DeviceName = null, bool StartsNewSegment = false);
