using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using VoiceKeep.Core;
using VoiceKeep.Infrastructure;
using Xunit;

namespace VoiceKeep.Integration.Tests;

public sealed class LocalControlPipeTests
{
    [Fact]
    public async Task MalformedFramesAndDisconnectedClientsDoNotKillServer()
    {
        string name = "VoiceKeep.Test." + Guid.NewGuid().ToString("N");
        await using var server = new LocalControlPipeServer(name, _ => Task.FromResult(new ControlReply(JsonSerializer.SerializeToElement(new { state = "idle" }))));
        foreach (int length in new[] { -1, 0, LocalControlProtocol.MaximumRequestBytes + 1 })
        {
            await using var raw = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await raw.ConnectAsync(3000);
            byte[] header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, length);
            await raw.WriteAsync(header);
        }
        var client = new LocalControlPipeClient(name);
        var reply = await client.CallAsync(new("get_status"));
        Assert.Null(reply.Error);
        Assert.Equal("idle", reply.Result!.Value.GetProperty("state").GetString());
    }

    [Fact]
    public async Task ClientLaunchesHostOnlyWhenMissingAndDoesNotStartRecording()
    {
        string name = "VoiceKeep.Test." + Guid.NewGuid().ToString("N");
        LocalControlPipeServer? server = null;
        int launches = 0;
        var client = new LocalControlPipeClient(name, () =>
        {
            launches++;
            server = new(name, request => Task.FromResult(new ControlReply(JsonSerializer.SerializeToElement(request.Method))));
        });
        try
        {
            var reply = await client.CallAsync(new("get_status"));
            Assert.Equal("get_status", reply.Result!.Value.GetString());
            await client.CallAsync(new("list_recordings"));
            Assert.Equal(1, launches);
        }
        finally { if (server is not null) await server.DisposeAsync(); }
    }

    [Fact]
    public async Task DisconnectDoesNotCancelAcceptedOperation()
    {
        string name = "VoiceKeep.Test." + Guid.NewGuid().ToString("N");
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<ControlReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LocalControlPipeServer(name, _ => { accepted.SetResult(); return finish.Task; });
        await using (var raw = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await raw.ConnectAsync(3000);
            await LocalControlProtocol.WriteAsync(raw, new ControlRequest("stop_recording", Guid.NewGuid()), LocalControlProtocol.MaximumRequestBytes, default);
            await accepted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finish.SetResult(new(JsonSerializer.SerializeToElement(new { saved = true })));
        Assert.True((await finish.Task).Result!.Value.GetProperty("saved").GetBoolean());
    }

    [Fact]
    public async Task DisposeDoesNotWaitForLongRunningAcceptedOperation()
    {
        string name = "VoiceKeep.Test." + Guid.NewGuid().ToString("N");
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<ControlReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new LocalControlPipeServer(name, _ => { accepted.SetResult(); return finish.Task; });
        await using var raw = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await raw.ConnectAsync(3000);
        await LocalControlProtocol.WriteAsync(raw, new ControlRequest("get_status"), LocalControlProtocol.MaximumRequestBytes, default);
        await accepted.Task;
        await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(finish.Task.IsCompleted);
        finish.SetResult(new());
    }

    [Fact]
    public async Task OversizedResponseReturnsErrorAndServerRemainsAvailable()
    {
        string name = "VoiceKeep.Test." + Guid.NewGuid().ToString("N");
        await using var server = new LocalControlPipeServer(name, _ => Task.FromResult(new ControlReply(JsonSerializer.SerializeToElement(new string('x', 300000)))));
        var reply = await new LocalControlPipeClient(name).CallAsync(new("list_recordings"));
        Assert.Contains("limit", reply.Error);
    }

    [Fact]
    public void PipeIdentitySeparatesDataDirectories()
    {
        string fixture = Path.Combine(Path.GetTempPath(), "voicekeep-fixture-a");
        Assert.Equal(LocalControlProtocol.PipeName(fixture), LocalControlProtocol.PipeName(fixture + Path.DirectorySeparatorChar));
        Assert.NotEqual(LocalControlProtocol.PipeName(Path.Combine(Path.GetTempPath(), "voicekeep-fixture-a")),
            LocalControlProtocol.PipeName(Path.Combine(Path.GetTempPath(), "voicekeep-fixture-b")));
    }
}
