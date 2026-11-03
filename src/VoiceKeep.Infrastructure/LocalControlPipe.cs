using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using VoiceKeep.Core;

namespace VoiceKeep.Infrastructure;

public sealed record ControlRequest(string Method, Guid? Id = null, int Offset = 0, int Limit = 20);
public sealed record ControlReply(JsonElement? Result = null, string? Error = null);

public sealed class RecordingControlEndpoint(IRecordingControl controller, Func<bool> enabled, Func<bool> busy)
{
    public Task<ControlReply> HandleAsync(ControlRequest request)
    {
        if (!enabled()) return Task.FromResult(new ControlReply(Error:
            "MCP連携が無効です。本体画面で「この起動中のMCP連携を許可」を有効にしてください。"));
        if (busy() && request.Method is "start_recording" or "stop_recording")
            return Task.FromResult(new ControlReply(Error: "画面操作の処理中です。状態を確認して再試行してください。"));
        return LocalControlProtocol.ExecuteAsync(controller, request);
    }
}

public static class LocalControlProtocol
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public const int MaximumRequestBytes = 8192;
    public const int MaximumReplyBytes = 262144;

    public static string PipeName(string? dataDirectory = null)
    {
        using var user = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        string scope = user.User!.Value + ":" + process.SessionId + ":" +
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoiceKeep"))).ToUpperInvariant();
        return "VoiceKeep.Control." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)))[..24];
    }

    public static async Task WriteAsync<T>(Stream stream, T value, int maximum, CancellationToken cancellation)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (body.Length > maximum) throw new InvalidDataException("メッセージが上限を超えています。");
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await stream.WriteAsync(header, cancellation);
        await stream.WriteAsync(body, cancellation);
        await stream.FlushAsync(cancellation);
    }

    public static async Task<T> ReadAsync<T>(Stream stream, int maximum, CancellationToken cancellation)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, cancellation);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > maximum) throw new InvalidDataException("メッセージ長が不正です。");
        byte[] body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellation);
        return JsonSerializer.Deserialize<T>(body, Json) ?? throw new InvalidDataException("要求が空です。");
    }

    public static async Task<ControlReply> ExecuteAsync(IRecordingControl controller, ControlRequest request)
    {
        try
        {
            if (request.Method == "stop_recording")
            {
                var completed = await controller.StopAsync(request.Id ?? throw new ArgumentException("sessionIdが必要です。"));
                return new(JsonSerializer.SerializeToElement(Completion(completed), Json),
                    completed.Error is not null || completed.HistoryError is not null || completed.Recording is null
                        ? "録音・保存に失敗しました。詳細は本体画面で確認してください。" : null);
            }
            object result = request.Method switch
            {
                "get_status" => PublicStatus(controller.GetStatus()),
                "start_recording" => PublicStatus(await controller.StartAsync(request.Id ?? throw new ArgumentException("requestIdが必要です。"))),
                "list_recordings" => (await Task.Run(() => controller.ListRecordings(request.Offset, request.Limit))).Select(Metadata).ToArray(),
                _ => throw new ArgumentException("未対応の操作です。")
            };
            return new(JsonSerializer.SerializeToElement(result, Json));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new(Error: ex is RecordingControlException ? ex.Message :
                "操作に失敗しました。詳細は本体画面の状態・履歴を確認してください。");
        }
    }

    private static RecordingStatus PublicStatus(RecordingStatus status) => status with
    { Error = status.Error is null ? null : "録音・保存エラーです。詳細は本体画面で確認してください。" };

    private static object Metadata(RecordingHistoryEntry entry) => new
    {
        sessionId = entry.Id, entry.StartedAt, entry.EndedAt,
        elapsedSeconds = entry.Elapsed.TotalSeconds, savedSeconds = entry.Saved.TotalSeconds,
        cutSeconds = entry.Cut.TotalSeconds, fileName = Path.GetFileName(entry.FilePath), entry.FileSize,
        outcome = entry.Outcome.ToString(), hasError = entry.Error is not null
    };

    private static object Completion(RecordingCompletion completion) => new
    {
        recording = completion.Recording is null ? null : Metadata(completion.Recording),
        error = completion.Error is null ? null : "録音・保存に失敗しました。詳細は本体画面で確認してください。",
        historyError = completion.HistoryError is null ? null : "履歴を保存できませんでした。詳細は本体画面で確認してください。",
        succeeded = completion.Recording is not null && completion.Error is null && completion.HistoryError is null
    };
}

/// <summary>Four bounded workers, with access restricted to the current Windows user.</summary>
public sealed class LocalControlPipeServer : IAsyncDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly Task[] workers;

    public LocalControlPipeServer(string name, Func<ControlRequest, Task<ControlReply>> handle)
        => workers = Enumerable.Range(0, 4).Select(_ => RunAsync(name, handle)).ToArray();

    private async Task RunAsync(string name, Func<ControlRequest, Task<ControlReply>> handle)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 4,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop.Token);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(120));
                // One request per connection. A disconnected peer does not cancel accepted recording operations.
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                readTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                var request = await LocalControlProtocol.ReadAsync<ControlRequest>(pipe, LocalControlProtocol.MaximumRequestBytes, readTimeout.Token);
                var reply = await handle(request).WaitAsync(timeout.Token);
                if (JsonSerializer.SerializeToUtf8Bytes(reply, LocalControlProtocol.Json).Length > LocalControlProtocol.MaximumReplyBytes)
                    reply = new(Error: "応答が大きすぎます。履歴のlimitを小さくしてください。");
                await LocalControlProtocol.WriteAsync(pipe, reply, LocalControlProtocol.MaximumReplyBytes, timeout.Token);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or JsonException or ArgumentException)
            { /* A bad or disconnected client must not terminate the listener or the recording. */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        await Task.WhenAll(workers);
        stop.Dispose();
    }
}

public sealed class LocalControlPipeClient(string name, Action? launch = null)
{
    public async Task<ControlReply> CallAsync(ControlRequest request, CancellationToken cancellation = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.ConnectAsync(300, timeout.Token); }
        catch (TimeoutException) when (launch is not null)
        {
            launch();
            try { await pipe.ConnectAsync(15000, timeout.Token); }
            catch (TimeoutException) { throw new IOException("VoiceKeep本体に接続できません。起動状態とバージョンを確認してください。"); }
        }
        await LocalControlProtocol.WriteAsync(pipe, request, LocalControlProtocol.MaximumRequestBytes, timeout.Token);
        return await LocalControlProtocol.ReadAsync<ControlReply>(pipe, LocalControlProtocol.MaximumReplyBytes, timeout.Token);
    }
}
