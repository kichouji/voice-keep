using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using VoiceKeep.Infrastructure;
using VoiceKeep.Mcp;
using Xunit;

namespace VoiceKeep.Integration.Tests;

public sealed class McpHostTests
{
    [Fact]
    public async Task InputBoundAppliesAcrossReadsAndResetsOnlyAtNewline()
    {
        using var stream = new BoundedInputStream(new MemoryStream(Encoding.UTF8.GetBytes("1234\n12345")), 4);
        byte[] buffer = new byte[3];
        Assert.Equal(3, await stream.ReadAsync(buffer));
        Assert.Equal(3, await stream.ReadAsync(buffer));
        Assert.Equal(3, await stream.ReadAsync(buffer));
        await Assert.ThrowsAsync<InvalidDataException>(async () => Assert.Equal(1, await stream.ReadAsync(buffer)));
    }

    [Fact]
    public async Task NegotiatesProtocolListsFourToolsAndValidatesArgumentsBeforeCallingHost()
    {
        string name = "VoiceKeep.Mcp.Test." + Guid.NewGuid().ToString("N");
        await using var serverPipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var connecting = client.ConnectAsync(3000);
        await serverPipe.WaitForConnectionAsync();
        await connecting;
        var requests = new List<ControlRequest>();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var host = McpHost.RunAsync((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(request.Method == "get_status" ? new ControlReply(Error: "MCP連携が無効です。") :
                new ControlReply(JsonSerializer.SerializeToElement(new { accepted = true })));
        }, serverPipe, serverPipe, cancellation.Token);
        using var reader = new StreamReader(client, new UTF8Encoding(false), leaveOpen: true);
        var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        async Task<JsonElement> Exchange(string json)
        {
            await writer.WriteLineAsync(json);
            string line = await reader.ReadLineAsync(cancellation.Token) ?? throw new EndOfStreamException();
            return JsonSerializer.Deserialize<JsonElement>(line);
        }
        var init = await Exchange("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""");
        Assert.Equal("2025-11-25", init.GetProperty("result").GetProperty("protocolVersion").GetString());
        await writer.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        var list = await Exchange("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
        var tools = list.GetProperty("result").GetProperty("tools");
        Assert.Equal(4, tools.GetArrayLength());
        Assert.True(tools.EnumerateArray().Single(t => t.GetProperty("name").GetString() == "get_status").GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        foreach (string arguments in new[] { "{}", "{\"requestId\":\"bad\"}", "{\"requestId\":\"00000000-0000-0000-0000-000000000000\"}" })
        {
            var invalid = await Exchange("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"start_recording\",\"arguments\":" + arguments + "}}");
            Assert.True(invalid.GetProperty("result").GetProperty("isError").GetBoolean());
        }
        Assert.Empty(requests);
        var denied = await Exchange("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"get_status","arguments":{}}}""");
        Assert.True(denied.GetProperty("result").GetProperty("isError").GetBoolean());
        Guid id = Guid.NewGuid();
        var started = await Exchange(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 5, method = "tools/call",
            @params = new { name = "start_recording", arguments = new { requestId = id } } }));
        Assert.False(started.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(id, requests.Last().Id);
        var stopped = await Exchange(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 6, method = "tools/call",
            @params = new { name = "stop_recording", arguments = new { sessionId = id } } }));
        Assert.False(stopped.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal("stop_recording", requests.Last().Method);
        Assert.Equal(id, requests.Last().Id);
        var history = await Exchange("""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"list_recordings","arguments":{"offset":3,"limit":5}}}""");
        Assert.False(history.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(3, requests.Last().Offset);
        Assert.Equal(5, requests.Last().Limit);
        int calls = requests.Count;
        foreach (string arguments in new[] { "{\"limit\":101}", "{\"offset\":-1}", "{\"limit\":\"5\"}", "{\"filePath\":\"audio.opus\"}" })
        {
            var invalid = await Exchange("{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":\"tools/call\",\"params\":{\"name\":\"list_recordings\",\"arguments\":" + arguments + "}}");
            Assert.True(invalid.GetProperty("result").GetProperty("isError").GetBoolean());
        }
        Assert.Equal(calls, requests.Count);
        await writer.DisposeAsync();
        await client.DisposeAsync();
        await host.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
