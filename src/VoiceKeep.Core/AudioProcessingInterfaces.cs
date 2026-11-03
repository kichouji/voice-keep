namespace VoiceKeep.Core;

public interface IPcmAudioWriter : IDisposable
{
    void Write(ReadOnlySpan<float> samples);
}

public interface IVoiceActivityDetector : IDisposable
{
    float Predict(ReadOnlySpan<float> frame);
    void Reset();
}
