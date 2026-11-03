using System.Text.Json;
using Concentus;
using Concentus.Oggfile;
using VoiceKeep.Infrastructure;

if (args.Length == 3 && args[0] == "--soak")
{
    await SoakRunner.RunAsync(args[1], args[2]);
    return;
}

if (args.Length == 2 && args[0] == "--check-guards")
{
    long available = WindowsRecordingGuards.AvailableBytes(Path.GetFullPath(args[1]));
    using (var request = new WindowsRecordingGuards.SleepRequest())
        Console.WriteLine(JsonSerializer.Serialize(new { Success = true, AvailableBytes = available, SleepRequestAcquired = true }));
    Console.WriteLine("Sleep request released.");
    using var provider = new NativeLoopbackDeviceProvider();
    using var device = provider.OpenDefault(_ => throw new InvalidOperationException("Audio before explicit start"));
    Console.WriteLine(JsonSerializer.Serialize(new { LoopbackInitialized = true, Device = device.Name, CaptureStarted = false }));
    return;
}

if (args.Length == 2 && args[0] == "--generate-regression")
{
    string directory = Path.GetFullPath(args[1]);
    Directory.CreateDirectory(directory);
    foreach (int sampleCount in new[] { 0, 1, 15900, 16000, 32000, 18 * 16000, 26 * 16000, 65 * 16000 })
    {
        string file = Path.Combine(directory, $"samples-{sampleCount}.opus");
        using var writer = new OggOpusWriter(file);
        for (int offset = 0; offset < sampleCount; offset += 512)
        {
            int count = Math.Min(512, sampleCount - offset);
            var pcm = Enumerable.Range(offset, count).Select(i => .15f * (float)Math.Sin(i * Math.PI * 880 / 16000)).ToArray();
            writer.Write(pcm);
        }
        Console.WriteLine(file);
    }
    return;
}

// No audio device access: suitable for offline and published single-file verification.
bool verifyBundle = args.Length == 2 && args[0] == "--verify-bundle";
string output = verifyBundle ? Path.GetFullPath(args[1]) : args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(Path.GetTempPath(), $"voicekeep-smoke-{Guid.NewGuid():N}.opus");
using var vad = new SileroVad();
float probability = vad.Predict(new float[512]);
using (var writer = new OggOpusWriter(output))
{
    var tone = Enumerable.Range(0, 32000).Select(i => .15f * (float)Math.Sin(i * Math.PI * 880 / 16000)).ToArray();
    writer.Write(tone);
}
using var stream = File.OpenRead(output);
var reader = new OpusOggReadStream(OpusCodecFactory.CreateDecoder(16000, 1), stream);
long decoded = 0;
while (reader.HasNextPacket)
{
    var pcm = reader.DecodeNextPacket();
    if (pcm is null) break;
    decoded += pcm.Length;
}
if (decoded < 32000 || decoded > 33600 || probability >= .5 || !string.IsNullOrEmpty(reader.LastError))
    throw new InvalidDataException("Smoke test failed.");
var requiredNative = new[] { "onnxruntime.dll", "msvcp140.dll", "msvcp140_1.dll", "vcruntime140.dll", "vcruntime140_1.dll" };
using var process = System.Diagnostics.Process.GetCurrentProcess();
var native = process.Modules.Cast<System.Diagnostics.ProcessModule>().Where(m => requiredNative.Contains(m.ModuleName, StringComparer.OrdinalIgnoreCase))
    .Select(m => new { Name = m.ModuleName, Path = m.FileName }).ToArray();
#pragma warning disable IL3000 // Empty Location is the intentional verification signal, not a path lookup.
bool frameworkCoreLibraryBundled = string.IsNullOrEmpty(typeof(object).Assembly.Location);
#pragma warning restore IL3000
if (verifyBundle)
{
    string extractBase = Path.GetFullPath(Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR")
        ?? throw new InvalidOperationException("Set DOTNET_BUNDLE_EXTRACT_BASE_DIR for isolated verification."));
    if (native.Length != requiredNative.Length || native.Any(m => !m.Path.StartsWith(extractBase + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
        throw new InvalidOperationException("Some runtime dependencies were not loaded from the isolated bundle directory: " + JsonSerializer.Serialize(native));
    if (!frameworkCoreLibraryBundled)
        throw new InvalidOperationException("The framework core library was loaded from an external installation.");
}
Console.WriteLine(JsonSerializer.Serialize(new { Success = true, SilenceProbability = probability, DecodedSamples = decoded, Output = output,
    FrameworkCoreLibraryBundled = frameworkCoreLibraryBundled, NativeModules = native }));
reader.Close();
