using System.Runtime.InteropServices;
using VoiceKeep.Core;
using VoiceKeep.Infrastructure;
using Xunit;

namespace VoiceKeep.Integration.Tests;

public class DeviceCaptureCoordinatorTests
{
    private sealed class Provider : ILoopbackDeviceProvider
    {
        public string? DefaultId = "A";
        public int Opens;
        public required Func<Action<float[]>, ILoopbackDevice> Open;
        public ILoopbackDevice OpenDefault(Action<float[]> emit) { Opens++; return Open(emit); }
        public string? GetDefaultId() => DefaultId;
        public void Dispose() { }
    }

    private sealed class Device(string id, Action pump) : ILoopbackDevice
    {
        public string Id => id;
        public Func<string>? ReadName;
        public Action? Starting;
        public string Name => ReadName?.Invoke() ?? "Speaker " + id;
        public bool IsActive { get; set; } = true;
        public List<bool> Completions { get; } = new();
        public bool Disposed;
        public void Start() => Starting?.Invoke();
        public void Pump() => pump();
        public void Complete(bool fillToNow) { if (Completions.Count == 0) Completions.Add(fillToNow); }
        public void Dispose() => Disposed = true;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SlowDeviceNameIsReadBeforeCaptureStartsIncludingAfterSwitch(bool switchDevice)
    {
        using var cancellation = new CancellationTokenSource();
        var clock = new ManualClock();
        var provider = new Provider { Open = _ => throw new InvalidOperationException() };
        var nameReads = new List<int>();
        var blocks = new List<CaptureBlock>();
        int ready = 0;
        provider.Open = emit =>
        {
            string id = provider.DefaultId!;
            int index = nameReads.Count;
            nameReads.Add(0);
            long? startedAt = null;
            bool firstPump = true;
            return new Device(id, () =>
            {
                if (firstPump)
                {
                    // A real 100 ms endpoint buffer can overflow while fetching display properties.
                    Assert.NotNull(startedAt);
                    Assert.True(clock.GetElapsedTime(startedAt.Value) < TimeSpan.FromMilliseconds(100));
                    firstPump = false;
                }
                emit(new float[512]);
                if (switchDevice && id == "A") provider.DefaultId = "B";
                else cancellation.Cancel();
            })
            {
                ReadName = () =>
                {
                    nameReads[index]++;
                    clock.Advance(TimeSpan.FromMilliseconds(120));
                    return "Speaker " + id;
                },
                Starting = () => startedAt = clock.GetTimestamp()
            };
        };
        var coordinator = new DeviceCaptureCoordinator(provider, clock,
            _ => clock.Advance(TimeSpan.FromMilliseconds(200)), (_, _) => { });
        coordinator.Run(blocks.Add, _ => ready++, cancellation.Token);
        Assert.Equal(1, ready);
        Assert.Equal(switchDevice ? 2 : 1, provider.Opens);
        Assert.All(nameReads, count => Assert.Equal(1, count));
        Assert.Contains(blocks, block => block.DeviceName == "Speaker A");
        if (switchDevice) Assert.Contains(blocks, block => block.DeviceName == "Speaker B");
    }

    [Fact]
    public void SwitchesDefaultDeviceInTheSameSessionAndMarksTheBoundary()
    {
        using var cancellation = new CancellationTokenSource();
        var clock = new ManualClock();
        var provider = new Provider { Open = _ => throw new InvalidOperationException() };
        var devices = new List<Device>();
        provider.Open = emit =>
        {
            string id = provider.DefaultId!;
            var device = new Device(id, () =>
            {
                emit(new float[512]);
                if (id == "A") provider.DefaultId = "B";
                else cancellation.Cancel();
            });
            devices.Add(device);
            return device;
        };
        var blocks = new List<CaptureBlock>();
        int ready = 0;
        var coordinator = new DeviceCaptureCoordinator(provider, clock, _ => clock.Advance(TimeSpan.FromMilliseconds(200)), (_, _) => { });
        coordinator.Run(blocks.Add, _ => ready++, cancellation.Token);
        Assert.Equal(1, ready);
        Assert.Equal(new[] { "Speaker A", "出力デバイスを切り替えています…", "Speaker B" }, blocks.Where(b => b.StartsNewSegment).Select(b => b.DeviceName));
        Assert.Equal(2, provider.Opens);
        Assert.All(devices, d => Assert.True(d.Disposed));
        Assert.Equal(new[] { false }, devices[0].Completions);
        Assert.Equal(new[] { true }, devices[1].Completions);
    }

    [Fact]
    public void DeviceUnavailableTimesOutWithABoundedRecoveryWindow()
    {
        var clock = new ManualClock();
        var provider = new Provider { Open = _ => throw new COMException("No endpoint") };
        var coordinator = new DeviceCaptureCoordinator(provider, clock, ms => clock.Advance(TimeSpan.FromMilliseconds(ms)), (_, _) => { });
        Assert.Throws<IOException>(() => coordinator.Run(_ => { }, _ => throw new InvalidOperationException("Unexpected ready"), CancellationToken.None));
        Assert.Equal(TimeSpan.FromSeconds(5), TimeSpan.FromTicks(clock.GetTimestamp()));
        Assert.InRange(provider.Opens, 1, 101);
    }

    [Fact]
    public void RepeatedImmediateCaptureFailuresCannotResetTheRecoveryDeadline()
    {
        var clock = new ManualClock();
        var devices = new List<Device>();
        var provider = new Provider
        {
            Open = _ =>
            {
                var device = new Device("A", () => throw new DeviceUnavailableException("Invalidated device"));
                devices.Add(device);
                return device;
            }
        };
        var coordinator = new DeviceCaptureCoordinator(provider, clock, ms => clock.Advance(TimeSpan.FromMilliseconds(ms)), (_, _) => { });
        Assert.Throws<IOException>(() => coordinator.Run(_ => { }, _ => { }, CancellationToken.None));
        Assert.Equal(TimeSpan.FromSeconds(5), TimeSpan.FromTicks(clock.GetTimestamp()));
        Assert.All(devices, d => Assert.True(d.Disposed));
    }

    [Fact]
    public void QueueBackpressureIsFatalInsteadOfBeingRetriedAsADeviceError()
    {
        var provider = new Provider { Open = _ => new Device("A", () => throw new CaptureQueueFullException()) };
        var coordinator = new DeviceCaptureCoordinator(provider, new ManualClock(), _ => { }, (_, _) => { });
        Assert.Throws<CaptureQueueFullException>(() => coordinator.Run(_ => { }, _ => { }, CancellationToken.None));
        Assert.Equal(1, provider.Opens);
    }

    [Fact]
    public void StoppingDuringDeviceRecoveryDoesNotTurnIntoAnError()
    {
        using var cancellation = new CancellationTokenSource();
        var provider = new Provider { Open = _ => throw new COMException("No endpoint") };
        var coordinator = new DeviceCaptureCoordinator(provider, new ManualClock(), _ => cancellation.Cancel(), (_, _) => { });
        coordinator.Run(_ => { }, _ => { }, cancellation.Token);
        Assert.Equal(1, provider.Opens);
    }
}
