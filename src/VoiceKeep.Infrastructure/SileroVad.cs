using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace VoiceKeep.Infrastructure;

/// <summary>Silero v6.2: 16 kHz, 512 new samples + 64 context, recurrent state [2,1,128].</summary>
public sealed class SileroVad : VoiceKeep.Core.IVoiceActivityDetector
{
    static SileroVad() => OrtEnv.Instance().DisableTelemetryEvents();
    public const int SampleRate = 16000;
    public const int FrameSize = 512;
    private readonly InferenceSession session;
    private float[] state = new float[256];
    private readonly float[] input = new float[576];

    public SileroVad()
    {
        using var stream = typeof(SileroVad).Assembly.GetManifestResourceStream("VoiceKeep.silero_vad.onnx")
            ?? throw new InvalidOperationException("VADモデルが見つかりません。");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        using var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
        session = new InferenceSession(memory.ToArray(), options);
    }

    public float Predict(ReadOnlySpan<float> frame)
    {
        if (frame.Length != FrameSize) throw new ArgumentException("VAD requires 512 samples.", nameof(frame));
        frame.CopyTo(input.AsSpan(64));
        var values = new[]
        {
            NamedOnnxValue.CreateFromTensor("input", new DenseTensor<float>(input, new[] { 1, 576 })),
            NamedOnnxValue.CreateFromTensor("state", new DenseTensor<float>(state, new[] { 2, 1, 128 })),
            NamedOnnxValue.CreateFromTensor("sr", new DenseTensor<long>(new long[] { SampleRate }, Array.Empty<int>()))
        };
        using var results = session.Run(values);
        float probability = results.First(r => r.Name == "output").AsTensor<float>().First();
        state = results.First(r => r.Name == "stateN").AsTensor<float>().ToArray();
        input.AsSpan(input.Length - 64, 64).CopyTo(input);
        if (!float.IsFinite(probability)) throw new InvalidDataException("VADの判定値が不正です。");
        return probability;
    }

    public void Reset() { Array.Clear(state); Array.Clear(input); }
    public void Dispose() => session.Dispose();
}
