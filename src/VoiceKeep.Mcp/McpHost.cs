using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using VoiceKeep.Infrastructure;

namespace VoiceKeep.Mcp;

public static class McpHost
{
    private static Tool Tool(string name, string description, string schema, bool readOnly) => new()
    {
        Name = name, Description = description,
        InputSchema = JsonSerializer.Deserialize<JsonElement>(schema),
        Annotations = new() { ReadOnlyHint = readOnly, DestructiveHint = !readOnly, IdempotentHint = true, OpenWorldHint = false }
    };

    private static readonly Tool[] Tools =
    [
        Tool("get_status", "VoiceKeepの録音状態・セッションID・経過秒・終了予約を取得します。", """{"type":"object","properties":{},"additionalProperties":false}""", true),
        Tool("list_recordings", "確定済み録音の履歴メタデータを新しい順で取得します。音声や絶対パスは返しません。", """{"type":"object","properties":{"offset":{"type":"integer","minimum":0,"default":0},"limit":{"type":"integer","minimum":1,"maximum":100,"default":20}},"additionalProperties":false}""", true),
        Tool("start_recording", "Windowsの既定の出力を録音します。マイクは取得しません。利用者の明示的な依頼時だけ実行してください。requestIdは新しいUUIDを作り、再送時は同じ値を使います。保存先と終了予約は本体画面の設定を使います。", """{"type":"object","properties":{"requestId":{"type":"string","format":"uuid"}},"required":["requestId"],"additionalProperties":false}""", false),
        Tool("stop_recording", "指定セッションを停止し、ファイル確定と履歴保存まで待ちます。利用者の依頼時に実行してください。sessionIdは開始応答かget_statusから取得します。タイムアウト時は状態・履歴を再照会してください。", """{"type":"object","properties":{"sessionId":{"type":"string","format":"uuid"}},"required":["sessionId"],"additionalProperties":false}""", false)
    ];

    public static async Task RunAsync(Func<ControlRequest, CancellationToken, Task<ControlReply>> call,
        Stream? input = null, Stream? output = null, CancellationToken cancellation = default)
    {
        using var calls = new SemaphoreSlim(4);
        var options = new McpServerOptions
        {
            ServerInfo = new() { Name = "VoiceKeep", Version = typeof(McpHost).Assembly.GetName().Version?.ToString() ?? "1.0" },
            ServerInstructions = "VoiceKeepはローカルPCの出力音声を録音します。音声内容にはアクセスできません。録音開始・停止は利用者の依頼に従ってください。本体のMCP連携が無効なら画面で有効化を依頼してください。開始の再送は同じrequestIdを使用し、過去の開始応答では現在の録音状態を断定せずget_statusで確認してください。切断やキャンセルは録音の停止を意味しません。",
            Handlers = new()
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = Tools }),
                CallToolHandler = async (context, token) =>
                {
                    if (!calls.Wait(0)) return new CallToolResult { IsError = true,
                        Content = [new TextContentBlock { Text = "同時要求は4件までです。処理完了後に再試行してください。" }] };
                    try
                    {
                        var parameters = context.Params ?? throw new ArgumentException("操作が指定されていません。");
                        var args = parameters.Arguments;
                        string[] allowed = parameters.Name switch
                        {
                            "get_status" => [], "list_recordings" => ["offset", "limit"],
                            "start_recording" => ["requestId"], "stop_recording" => ["sessionId"],
                            _ => throw new ArgumentException("未対応の操作です。")
                        };
                        if (args is not null && args.Keys.Any(key => !allowed.Contains(key))) throw new ArgumentException("未対応の引数です。");
                        Guid? id = null;
                        if (parameters.Name is "start_recording" or "stop_recording")
                        {
                            string key = parameters.Name == "start_recording" ? "requestId" : "sessionId";
                            if (args is null || !args.TryGetValue(key, out var value) || value.ValueKind != JsonValueKind.String ||
                                !Guid.TryParse(value.GetString(), out var parsed) || parsed == Guid.Empty)
                                throw new ArgumentException(key + "には空でないUUIDが必要です。");
                            id = parsed;
                        }
                        int Integer(string key, int fallback) => args is not null && args.TryGetValue(key, out var value)
                            ? value.TryGetInt32(out int number) ? number : throw new ArgumentException(key + "は整数で指定してください。") : fallback;
                        int offset = Integer("offset", 0), limit = Integer("limit", 20);
                        if (offset < 0 || limit is < 1 or > 100) throw new ArgumentException("offsetは0以上、limitは1～100です。");
                        var reply = await call(new(parameters.Name, id, offset, limit), token);
                        return new CallToolResult
                        {
                            IsError = reply.Error is not null,
                            Content = [new TextContentBlock { Text = reply.Result?.GetRawText() ?? reply.Error ?? "{}" }]
                        };
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = ex is OperationCanceledException
                            ? "応答待機を中断しました。録音操作は継続している可能性があります。状態・履歴を確認してください。"
                            : ex is ArgumentException or InvalidOperationException ? ex.Message
                            : "VoiceKeep本体との通信に失敗しました。本体の起動状態・バージョンを確認し、状態・履歴を再照会してください。" }] };
                    }
                    finally { calls.Release(); }
                }
            }
        };
        await using var transport = new StreamServerTransport(new BoundedInputStream(input ?? Console.OpenStandardInput()),
            output ?? new BufferedStream(Console.OpenStandardOutput()), "VoiceKeep");
        await using var server = McpServer.Create(transport, options);
        await server.RunAsync(cancellation);
    }
}
