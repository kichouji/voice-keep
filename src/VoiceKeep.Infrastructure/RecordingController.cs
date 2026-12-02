using VoiceKeep.Core;

namespace VoiceKeep.Infrastructure;

/// <summary>One owner for GUI and MCP operations, including finalization and history persistence.</summary>
public sealed class RecordingController : IRecordingControl
{
    private readonly object gate = new();
    private readonly LocalDataStore store;
    private readonly Func<AppSettings, int?, Task<RecordingSession>> start;
    // Keep accepted IDs for this process lifetime; reject new requests at the bound rather than replay an old start.
    private readonly Dictionary<Guid, Task<RecordingStatus>> starts = new();
    private readonly Dictionary<Guid, Task<RecordingCompletion>> completions = new();
    private string state = "idle";
    private string? error;
    private bool exiting;
    private Task<RecordingStatus>? starting;
    private Task<RecordingCompletion>? completing;
    private RecordingSession? active;
    private RecordingResult? lastResult;
    private RecordingCompletion? lastCompletion;
    private AppSettings settings;
    private int? scheduledMinutes;

    public RecordingController(LocalDataStore store, AppSettings settings) : this(store, settings,
        (options, minutes) => RecordingSession.StartAsync(options.SaveFolder, scheduledMinutes: minutes,
            silenceThresholdSeconds: options.SilenceThresholdSeconds)) { }

    internal RecordingController(LocalDataStore store, AppSettings settings, Func<AppSettings, int?, Task<RecordingSession>> start)
    { this.store = store; this.settings = settings; this.start = start; }

    public RecordingSession? ActiveSession { get { lock (gate) return active; } }
    public RecordingResult? LastResult { get { lock (gate) return lastResult; } }
    public RecordingCompletion? LastCompletion { get { lock (gate) return lastCompletion; } }
    public bool IsExiting { get { lock (gate) return exiting; } }

    public RecordingStatus GetStatus()
    {
        lock (gate) return new(state, active?.SessionId, active?.Elapsed.TotalSeconds ?? 0, scheduledMinutes, error);
    }

    public void SetSettings(AppSettings value)
    {
        lock (gate)
        {
            if (exiting || active is not null || state is "starting" or "finalizing")
                throw new InvalidOperationException("録音中・処理中・終了中は録音設定を変更できません。");
            settings = value;
        }
    }

    public bool SetSchedule(int? minutes, bool confirmElapsed = false)
    {
        if (minutes is < 1 or > 120) throw new ArgumentOutOfRangeException(nameof(minutes));
        lock (gate)
        {
            if (exiting || state is "starting" or "finalizing" || active?.TrySetScheduledStop(minutes, confirmElapsed) == false) return false;
            scheduledMinutes = minutes;
            return true;
        }
    }

    public Task<RecordingStatus> StartAsync(Guid requestId)
    {
        if (requestId == Guid.Empty) throw new ArgumentException("requestIdには空でないUUIDを指定してください。");
        lock (gate)
        {
            if (starts.TryGetValue(requestId, out var previous)) return previous;
            if (exiting || active is not null || state is "starting" or "finalizing")
                throw new RecordingControlException("録音中・処理中・終了中のため開始できません。");
            if (starts.Count >= 256) throw new RecordingControlException("開始要求が上限256件に達しました。アプリを再起動してください。");
            state = "starting";
            error = null;
            // Cache promises containing only the result, not async state machines retaining audio pipelines.
            var promise = new TaskCompletionSource<RecordingStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            starting = promise.Task;
            starts.Add(requestId, starting);
            _ = StartCoreAsync(settings, scheduledMinutes, promise);
            return starting;
        }
    }

    private async Task StartCoreAsync(AppSettings options, int? minutes, TaskCompletionSource<RecordingStatus> promise)
    {
        await Task.Yield();
        try
        {
            var session = await start(options, minutes);
            lock (gate)
            {
                active = session;
                state = "recording";
                var completion = new TaskCompletionSource<RecordingCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
                completing = completion.Task;
                completions.Add(session.SessionId, completing);
                _ = CompleteAsync(session, completion);
                promise.TrySetResult(GetStatus());
            }
        }
        catch (Exception ex)
        {
            lock (gate) { error = ex.Message; state = "error"; }
            promise.TrySetException(ex);
        }
    }

    public Task<RecordingCompletion> StopAsync(Guid sessionId)
    {
        lock (gate)
        {
            if (sessionId == Guid.Empty || !completions.TryGetValue(sessionId, out var task))
                throw new RecordingControlException("対象の録音セッションが見つかりません。状態を再取得してください。");
            if (active?.SessionId == sessionId)
            {
                state = "finalizing";
                active.RequestStop();
            }
            return task;
        }
    }

    private async Task CompleteAsync(RecordingSession session, TaskCompletionSource<RecordingCompletion> promise)
    {
        await Task.Yield();
        RecordingResult result;
        try { result = await session.Completion; }
        catch (Exception ex)
        {
            // Do not register a successful recording when the pipeline could not produce a final result.
            result = new(null, session.Elapsed, TimeSpan.Zero, session.Cut, "録音の終了処理に失敗しました: " + ex.Message)
            { SessionId = session.SessionId, Outcome = RecordingOutcome.Error };
        }
        lock (gate) state = "finalizing";
        string? historyError = null;
        if (result.FilePath is not null)
        {
            try { await Task.Run(() => store.AppendHistory(result.ToHistoryEntry())); }
            catch (Exception ex) { historyError = "録音は保存しましたが、履歴を保存できませんでした: " + ex.Message; }
        }
        var completion = new RecordingCompletion(result.FilePath is null ? null : result.ToHistoryEntry(), result.Error, historyError);
        lock (gate)
        {
            lastResult = result;
            lastCompletion = completion;
            active = null;
            scheduledMinutes = null;
            error = result.Error ?? historyError;
            state = error is null ? "idle" : "error";
        }
        promise.TrySetResult(completion);
    }

    public IReadOnlyList<RecordingHistoryEntry> ListRecordings(int offset, int limit)
    {
        if (offset < 0 || limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit), "offsetは0以上、limitは1～100です。");
        return store.LoadHistory().Skip(offset).Take(limit).ToArray();
    }

    public async Task ExitAsync()
    {
        Task<RecordingStatus>? pending;
        lock (gate) { exiting = true; pending = starting; }
        if (pending is not null) { try { await pending; } catch { /* Start failure already cleaned up. */ } }
        Task<RecordingCompletion>? completion;
        lock (gate)
        {
            if (active is not null) { state = "finalizing"; active.RequestStop(); }
            completion = completing;
        }
        if (completion is not null) await completion;
        lock (gate) state = "exiting";
    }
}
