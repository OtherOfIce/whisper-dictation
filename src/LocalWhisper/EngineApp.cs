using System.Text.Json;
using System.Threading.Channels;

namespace LocalWhisper;

// Electron owns every visible window. This hidden Windows message pump serves the keyboard hook.
internal sealed class EngineApp : ApplicationContext
{
    private static readonly string ProbeFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalWhisper");
    private static readonly object ProbeLock = new();
    private static void Probe(string stage)
    {
        if (!File.Exists(Path.Combine(ProbeFolder, "learning-probe.enabled"))) return;
        try { lock (ProbeLock) File.AppendAllText(Path.Combine(ProbeFolder, "learning-probe.log"), $"{DateTime.UtcNow:O} {stage}{Environment.NewLine}"); }
        catch { }
    }
    private readonly Control dispatcher = new();
    private readonly Paste paste;
    private readonly GlobalShortcut? shortcut;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 35 };
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(45) };
    private readonly Gesture gesture;
    private readonly Channel<object> output = Channel.CreateUnbounded<object>();
    private readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web);
    private DictationAudio? dictationAudio;
    private bool pauseMedia = true;
    private Recorder? recorder;
    private ITranscriptionSession? session;
    private Task<InsertionContext>? insertionContext;
    private SessionMetrics? metrics;
    private IDisposable? recordingStage;
    private CancellationTokenSource? operation;
    private readonly Dictionary<string, (byte[] Audio, string TranscriptionModel, string[] Dictionary)> failedAudio = new();
    private readonly LinkedList<string> failedOrder = new();
    private string apiKey = "", xaiApiKey = "", gatewayApiKey = "", cleanupMode = CleanupService.Off, transcriptionModel = TranscriptionModels.MaiClean, entryId = "";
    private string? processingPhase;
    private string microphoneDeviceId = "";
    private ShortcutBinding shortcutBinding = ShortcutBinding.Default;
    private Recorder? microphoneTest;
    private bool microphoneTestStopping, microphoneTestPlayback;
    private long microphoneTestStarted;
    private string[] dictionaryTerms = [];
    private readonly Dictionary<string, string> learnedEntries = new();
    private CancellationTokenSource? correctionObservation;
    private readonly IDisposable? microphoneWatch;
    private nint target;
    private bool liveChunks, doubleTranscription, lockMode = true, autoLearn = true, cancelled, exiting;
    private long lastTick = Environment.TickCount64, lastPublish;

    public EngineApp(bool noHook = false)
    {
        _ = dispatcher.Handle;
        paste = new Paste(dispatcher);
        _ = Task.Run(async () =>
        {
            await foreach (var message in output.Reader.ReadAllAsync())
            {
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(message, json));
                await Console.Out.FlushAsync();
            }
        });
        _ = DictationAudio.RecoverMutedAsync();
        try { microphoneWatch = MicrophoneDevices.Watch(); }
        catch (Exception ex) { EngineLog.Error("Watching microphone changes", ex); }
        try { Settings.RemoveLegacyBalanceKey(); }
        catch { Notify("The old saved management key could not be removed. Delete balance-key.bin from LocalWhisper's local app data folder."); }
        try { apiKey = Settings.LoadKey(); xaiApiKey = Settings.LoadXaiKey(); gatewayApiKey = Settings.LoadGatewayKey(); liveChunks = Settings.LiveChunks; doubleTranscription = Settings.DoubleTranscription; lockMode = Settings.LockMode; autoLearn = Settings.AutoLearn; pauseMedia = Settings.PauseMedia; cleanupMode = Settings.CleanupMode; transcriptionModel = Settings.TranscriptionModel; dictionaryTerms = Settings.LoadDictionaryTerms(); }
        catch { Notify("Saved settings could not be read. Please open Settings."); }
        try { microphoneDeviceId = Settings.MicrophoneDeviceId; }
        catch { Notify("The saved microphone could not be read. Using the system default."); }
        gesture = new Gesture(lockMode);
        try { shortcutBinding = Settings.Shortcut; }
        catch { Notify("The saved shortcut could not be read. Using Ctrl + Win."); }
        if (!noHook)
        {
            shortcut = new GlobalShortcut();
            shortcut.Configure(shortcutBinding);
            shortcut.Captured += binding => Emit(new { type = "shortcutCaptured", shortcut = binding });
            shortcut.Changed += pressed =>
            {
                var now = Environment.TickCount64;
                if (!exiting) dispatcher.BeginInvoke(() => Apply(pressed ? gesture.Press(now) : gesture.Release(now)));
            };
            shortcut.EscapePressed += () => { if (!exiting) dispatcher.BeginInvoke(Cancel); };
            // Key-ups are lost while the session is locked or the PC sleeps; forget held keys afterwards.
            Microsoft.Win32.SystemEvents.SessionSwitch += (_, _) => ResetShortcut();
            Microsoft.Win32.SystemEvents.PowerModeChanged += (_, _) => ResetShortcut();
        }
        timer.Tick += (_, _) =>
        {
            var now = Environment.TickCount64;
            metrics?.UiGap(now - lastTick); lastTick = now;
            Apply(gesture.Tick(now));
            if (microphoneTest is { } test && !microphoneTestStopping)
            {
                Emit(new { type = "microphoneTestLevel", level = test.Level, seconds = test.Seconds });
                if (now - microphoneTestStarted >= 5000 || test.HasStopped) _ = StopMicrophoneTestAsync(true);
            }
            if (recorder is { } r)
            {
                metrics?.Audio(r.Seconds, (long)(r.Seconds * 32000));
                if (r.Seconds >= 300 || r.HasStopped) Apply(gesture.Finish());
            }
            if (gesture.Mode != CaptureMode.Idle && now - lastPublish >= 100) { PublishState(); lastPublish = now; }
        };
        timer.Start();
        Emit(new { type = "ready", settings = SettingsState() });
        _ = Task.Run(async () =>
        {
            while (await Console.In.ReadLineAsync() is { } line)
            {
                if (line.Length > 131072) continue;
                try
                {
                    var command = JsonSerializer.Deserialize<JsonElement>(line);
                    if (!exiting) dispatcher.BeginInvoke(() => Handle(command));
                }
                catch (JsonException) { }
            }
            if (!exiting) dispatcher.BeginInvoke(ExitThread);
        });
    }
    private object SettingsState() => new { hasKey = !string.IsNullOrWhiteSpace(apiKey), hasXaiKey = !string.IsNullOrWhiteSpace(xaiApiKey), hasGatewayKey = !string.IsNullOrWhiteSpace(gatewayApiKey), models = TranscriptionModels.All, liveChunks, doubleTranscription, lockMode, autoLearn, pauseMedia, cleanupMode, transcriptionModel, dictionaryTerms, shortcut = shortcutBinding, microphoneDeviceId, microphones = MicrophoneDevices.Cached };
    // Settings shared between devices, and the saved API keys. Only the main process of the desktop app asks for this;
    // keys are never sent to the renderer. Keys come from saved files, not environment variables.
    private object SyncState() => new
    {
        settings = new { transcriptionModel, cleanupMode, raceMai = doubleTranscription },
        secrets = SyncedKeys().ToDictionary(entry => entry.Name, entry => entry.Stored())
    };
    // Every API key that syncs between devices: its item name, the saved key, and how to save (or, with null, clear) it.
    // Adding a provider here is all it takes for its key to sync; other devices keep keys they do not use yet.
    private (string Name, Func<string?> Stored, Action<string?> Store)[] SyncedKeys() =>
    [
        ("openrouter", Settings.StoredKey, key => { if (key is null) Settings.ClearKey(); else Settings.SaveKey(key); apiKey = Settings.LoadKey(); }),
        ("xai", Settings.StoredXaiKey, key => { if (key is null) Settings.ClearXaiKey(); else Settings.SaveXaiKey(key); xaiApiKey = Settings.LoadXaiKey(); }),
        ("gateway", Settings.StoredGatewayKey, key => { if (key is null) Settings.ClearGatewayKey(); else Settings.SaveGatewayKey(key); gatewayApiKey = Settings.LoadGatewayKey(); }),
    ];
    // Applies what another device changed. A value this device cannot use (an unknown model, or a dictionary the
    // model cannot accept) is reported back as rejected instead of being half applied.
    private object ApplySyncState(JsonElement values)
    {
        var rejected = new List<string>();
        if (values.TryGetProperty("settings", out var shared))
        {
            foreach (var change in shared.EnumerateObject())
            {
                var name = "settings." + change.Name;
                try
                {
                    switch (change.Name)
                    {
                        case "transcriptionModel":
                            var model = change.Value.GetString() ?? "";
                            if (!TranscriptionModels.IsValid(model)) throw new InvalidOperationException();
                            TranscriptionModels.ValidateDictionary(model, dictionaryTerms);
                            Settings.SaveTranscriptionModel(model); transcriptionModel = Settings.TranscriptionModel; break;
                        case "cleanupMode":
                            Settings.SaveCleanupMode(change.Value.GetString() ?? ""); cleanupMode = Settings.CleanupMode; break;
                        case "raceMai":
                            doubleTranscription = change.Value.GetBoolean(); Settings.SaveDoubleTranscription(doubleTranscription); break;
                        default: rejected.Add(name); break;
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or FormatException) { rejected.Add(name); }
            }
        }
        if (values.TryGetProperty("secrets", out var secrets))
        {
            foreach (var change in secrets.EnumerateObject())
            {
                var name = "secrets." + change.Name;
                var key = change.Value.ValueKind == JsonValueKind.String ? change.Value.GetString()!.Trim() : null;
                if (change.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null) || key is { Length: 0 or > 1024 }) { rejected.Add(name); continue; }
                var entry = SyncedKeys().FirstOrDefault(candidate => candidate.Name == change.Name);
                if (entry.Store is null) rejected.Add(name); else entry.Store(key);
            }
        }
        return new { rejected, settings = SettingsState() };
    }
    private void Emit(object value) => output.Writer.TryWrite(value);
    private void Notify(string message) => Emit(new { type = "notice", message });
    private void PublishState() => Emit(new { type = "state", mode = cancelled || metrics?.Snapshot().PasteMs is not null ? "Idle" : gesture.Mode.ToString(), phase = processingPhase, level = recorder?.Level ?? 0, id = entryId, metrics = metrics?.Snapshot() });
    private async void Handle(JsonElement command)
    {
        var id = RequestId(command);
        try
        {
            var method = command.GetProperty("method").GetString();
            object? result = null;
            switch (method)
            {
                case "settings": result = SettingsState(); break;
                case "microphones": result = MicrophoneDevices.Refresh(); break;
                case "captureShortcut":
                    var capturing = command.GetProperty("params").GetProperty("enabled").GetBoolean();
                    if (capturing && gesture.Mode != CaptureMode.Idle) throw new InvalidOperationException("Finish recording before changing the shortcut.");
                    shortcut?.Capture(capturing); break;
                case "startMicrophoneTest":
                    if (gesture.Mode != CaptureMode.Idle || microphoneTest is not null) throw new InvalidOperationException("Finish the current recording or microphone test first.");
                    var testDevice = command.GetProperty("params").GetProperty("microphoneDeviceId").GetString() ?? "";
                    microphoneTest = new Recorder(RecorderMode.AtStop, MicrophoneDevices.Resolve(testDevice));
                    try { microphoneTest.Start(); microphoneTestStarted = Environment.TickCount64; }
                    catch (Exception ex) { microphoneTest.Dispose(); microphoneTest = null; throw new InvalidOperationException($"Could not open the microphone: {ex.Message}"); }
                    break;
                case "stopMicrophoneTest":
                    await StopMicrophoneTestAsync(command.GetProperty("params").GetProperty("playback").GetBoolean()); break;
                case "state": PublishState(); break;
                case "gatewayCredits": result = await new Credits(http).GetGatewayAsync(gatewayApiKey); break;
                case "credits": result = await new Credits(http).GetAsync(apiKey); break;
                case "importActivity":
                    var managementKey = command.GetProperty("params").GetProperty("managementKey").GetString() ?? "";
                    result = await new Credits(http).ImportActivityAsync(apiKey, managementKey); break;
                case "setLockMode":
                    if (gesture.Mode != CaptureMode.Idle) throw new InvalidOperationException("Finish recording before changing settings.");
                    var requestedLockMode = command.GetProperty("params").GetProperty("lockMode").GetBoolean();
                    lockMode = requestedLockMode; Settings.SaveLockMode(lockMode); gesture.LockByDefault = lockMode;
                    result = SettingsState(); break;
                case "saveSettings":
                    if (gesture.Mode != CaptureMode.Idle) throw new InvalidOperationException("Finish recording before changing settings.");
                    var values = command.GetProperty("params");
                    if (microphoneTest is not null) throw new InvalidOperationException("Stop the microphone test before saving settings.");
                    var nextShortcut = values.TryGetProperty("shortcut", out var shortcutValue)
                        ? shortcutValue.Deserialize<ShortcutBinding>(json) ?? throw new InvalidOperationException("Invalid shortcut.") : shortcutBinding;
                    if (nextShortcut != shortcutBinding) nextShortcut.CheckAvailable();
                    var nextMicrophone = microphoneDeviceId;
                    if (values.TryGetProperty("microphoneDeviceId", out var microphone))
                    {
                        if (microphone.ValueKind != JsonValueKind.String || microphone.GetString()!.Length > 2048)
                            throw new InvalidOperationException("Invalid microphone selection.");
                        nextMicrophone = microphone.GetString()!;
                        if (nextMicrophone != microphoneDeviceId) MicrophoneDevices.Resolve(nextMicrophone);
                    }
                    var nextDictionary = dictionaryTerms;
                    if (values.TryGetProperty("dictionaryTerms", out var terms))
                    {
                        if (terms.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("Invalid dictionary.");
                        nextDictionary = Vocabulary.Normalize(terms.EnumerateArray().Select(term => term.GetString()));
                    }
                    var nextModel = values.TryGetProperty("transcriptionModel", out var selectedModel)
                        ? selectedModel.GetString() ?? "" : transcriptionModel;
                    TranscriptionModels.ValidateDictionary(nextModel, nextDictionary);
                    // Read and validate every value before writing any, so a bad value cannot leave settings half saved.
                    var nextCleanup = values.TryGetProperty("cleanupMode", out var cleanup) ? cleanup.GetString() ?? "" : null;
                    if (nextCleanup is not null && !CleanupService.IsMode(nextCleanup)) throw new InvalidOperationException("Invalid cleanup mode.");
                    string? NewKey(string name) => values.TryGetProperty(name, out var value) && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
                    bool? Flag(string name) => values.TryGetProperty(name, out var value) ? value.GetBoolean() : null;
                    var (newKey, newXaiKey, newGatewayKey) = (NewKey("apiKey"), NewKey("xaiApiKey"), NewKey("gatewayApiKey"));
                    var (nextLive, nextDouble, nextLock, nextPause, nextLearn) = (Flag("liveChunks"), Flag("doubleTranscription"), Flag("lockMode"), Flag("pauseMedia"), Flag("autoLearn"));
                    if (newKey is not null) { Settings.SaveKey(newKey); apiKey = Settings.LoadKey(); }
                    if (newXaiKey is not null) { Settings.SaveXaiKey(newXaiKey); xaiApiKey = Settings.LoadXaiKey(); }
                    if (newGatewayKey is not null) { Settings.SaveGatewayKey(newGatewayKey); gatewayApiKey = Settings.LoadGatewayKey(); }
                    if (nextLive is { } live) { liveChunks = live; Settings.SaveLiveChunks(liveChunks); }
                    if (nextDouble is { } doubled) { doubleTranscription = doubled; Settings.SaveDoubleTranscription(doubleTranscription); }
                    if (nextLock is { } lockSetting) { lockMode = lockSetting; Settings.SaveLockMode(lockMode); gesture.LockByDefault = lockMode; }
                    if (nextPause is { } pause) { pauseMedia = pause; Settings.SavePauseMedia(pauseMedia); }
                    if (nextLearn is { } learning) { autoLearn = learning; Settings.SaveAutoLearn(autoLearn); if (!autoLearn) correctionObservation?.Cancel(); }
                    if (nextCleanup is not null) { Settings.SaveCleanupMode(nextCleanup); cleanupMode = Settings.CleanupMode; }
                    if (values.TryGetProperty("transcriptionModel", out _)) { Settings.SaveTranscriptionModel(nextModel); transcriptionModel = Settings.TranscriptionModel; }
                    if (values.TryGetProperty("microphoneDeviceId", out _)) { Settings.SaveMicrophoneDeviceId(nextMicrophone); microphoneDeviceId = nextMicrophone; }
                    Settings.SaveDictionaryTerms(nextDictionary); dictionaryTerms = nextDictionary; learnedEntries.Clear();
                    if (nextShortcut != shortcutBinding)
                    {
                        Settings.SaveShortcut(nextShortcut); shortcutBinding = nextShortcut;
                        shortcut?.Configure(shortcutBinding); gesture.Reset();
                    }
                    result = SettingsState(); break;
                case "saveDictionary":
                    if (gesture.Mode != CaptureMode.Idle) throw new InvalidOperationException("Finish recording before changing settings.");
                    var dictionaryParams = command.GetProperty("params");
                    if (dictionaryParams.TryGetProperty("expectedDictionaryTerms", out var expectedTerms) &&
                        !dictionaryTerms.SequenceEqual(expectedTerms.EnumerateArray().Select(term => term.GetString())))
                        throw new InvalidOperationException("Dictionary changed during sync. Sync will retry.");
                    var importedTerms = dictionaryParams.GetProperty("dictionaryTerms");
                    if (importedTerms.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("Invalid dictionary.");
                    var importedDictionary = Vocabulary.Normalize(importedTerms.EnumerateArray().Select(term => term.GetString()));
                    TranscriptionModels.ValidateDictionary(transcriptionModel, importedDictionary);
                    Settings.SaveDictionaryTerms(importedDictionary); dictionaryTerms = importedDictionary;
                    if (!dictionaryParams.TryGetProperty("preserveLearning", out var preserveLearning) || !preserveLearning.GetBoolean()) learnedEntries.Clear();
                    result = SettingsState(); break;
                case "syncState": result = SyncState(); break;
                case "applySyncState":
                    if (gesture.Mode != CaptureMode.Idle) throw new InvalidOperationException("Finish recording before changing settings.");
                    if (microphoneTest is not null) throw new InvalidOperationException("Stop the microphone test before changing settings.");
                    result = ApplySyncState(command.GetProperty("params")); break;
                case "undoLearning":
                    var learnedId = command.GetProperty("params").GetProperty("id").GetString() ?? "";
                    result = RemoveLearned(learnedId);
                    if ((bool)result) correctionObservation?.Cancel();
                    break;
                case "retranscribe":
                    result = await RetranscribeAsync(command.GetProperty("params").GetProperty("id").GetString() ?? "");
                    break;
                case "transcribeFile":
                    var fileParams = command.GetProperty("params");
                    result = await TranscribeFileAsync(fileParams.GetProperty("path").GetString() ?? "",
                        fileParams.GetProperty("format").GetString() ?? "wav",
                        fileParams.GetProperty("model").GetString() ?? "",
                        fileParams.TryGetProperty("fallback", out var fallbackValue) && fallbackValue.GetBoolean());
                    break;
                case "cancel": Cancel(); break;
                case "finish":
                    var finishParams = command.TryGetProperty("params", out var suppliedFinishParams) ? suppliedFinishParams : default;
                    Apply(gesture.Finish(), finishParams.ValueKind is not JsonValueKind.Undefined && finishParams.TryGetProperty("fromOverlay", out var fromOverlay) && fromOverlay.GetBoolean()); break;
                case "shutdown": ExitThread(); return;
                default: throw new InvalidOperationException("Unknown command.");
            }
            Emit(new { type = "reply", id, result });
        }
        catch (Exception ex)
        {
            var expected = ex is InvalidOperationException or HttpRequestException or AggregateException;
            // Without an id the host cannot match a reply, so the failure is only logged.
            if (id == 0 || !expected) EngineLog.Error(id == 0 ? "Malformed command" : "Command failed", ex);
            if (id != 0) Emit(new { type = "reply", id, error = expected ? ex.Message : "The request failed. Check your key or connection and try again." });
        }
    }
    // Host request ids start at 1; 0 means the command carried no usable id. Never throws.
    internal static int RequestId(JsonElement command) =>
        command.ValueKind == JsonValueKind.Object && command.TryGetProperty("id", out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var id) ? id : 0;
    private void Apply(GestureAction action, bool restoreTarget = false)
    {
        if (exiting) return;
        if (action == GestureAction.Start)
        {
            if (microphoneTest is not null) { gesture.Reset(); Notify("Stop the microphone test before dictating."); return; }
            correctionObservation?.Cancel(); correctionObservation?.Dispose(); correctionObservation = null;
            var effectiveCleanup = cleanupMode;
            if (!Pipeline().Available(transcriptionModel, dictionaryTerms)
                || (effectiveCleanup != CleanupService.Off && string.IsNullOrWhiteSpace(
                    CleanupService.UsesGateway(effectiveCleanup) ? gatewayApiKey : apiKey)))
            { gesture.Reset(); Emit(new { type = "needsSettings" }); return; }
            target = Native.GetForegroundWindow(); cancelled = false; processingPhase = null;
            metrics = new SessionMetrics(); entryId = Guid.NewGuid().ToString("N");
            metrics.TranscriptionModel = transcriptionModel; metrics.RequestedTranscriptionModel = transcriptionModel; metrics.CleanupMode = effectiveCleanup;
            operation = new CancellationTokenSource();
            insertionContext = effectiveCleanup == CleanupService.Off ? null : TargetContext.CaptureAsync(target, operation.Token);
            _ = CleanupService.WarmUpAsync(http, effectiveCleanup);
            recordingStage = metrics.Measure("Recording"); lastTick = Environment.TickCount64;
            try
            {
                var created = Pipeline().CreateSession(transcriptionModel, liveChunks, doubleTranscription, dictionaryTerms, metrics, operation.Token);
                session = created.Session;
                var recorderMode = created.Mode;
                recorder = new Recorder(recorderMode, MicrophoneDevices.Resolve(microphoneDeviceId));
                if (session is not null) recorder.ChunkReady += session.EnqueuePcm;
                if (pauseMedia) dictationAudio = new DictationAudio();
                using (metrics.Measure("Open microphone")) recorder.Start();
            }
            catch (Exception ex)
            {
                recorder?.Dispose(); recorder = null; gesture.Reset();
                if (dictationAudio is { } failedAudioControl) { dictationAudio = null; _ = failedAudioControl.RestoreAsync(); }
                operation.Cancel(); operation.Dispose(); operation = null; session = null;
                insertionContext = null;
                recordingStage.Dispose(); recordingStage = null;
                metrics.Complete("Microphone error"); metrics = null;
                Notify($"Could not open the microphone: {ex.Message}");
            }
            PublishState();
        }
        else if (action == GestureAction.Finish) _ = FinishAsync(restoreTarget);
    }
    private async Task FinishAsync(bool restoreTarget)
    {
        var capture = recorder; recorder = null;
        var audioControl = dictationAudio;
        var active = session; var trace = metrics; var cancellation = operation; var id = entryId;
        var capturedContext = insertionContext; insertionContext = null;
        if (capture is null || active is null || trace is null || cancellation is null) { if (audioControl is not null) await audioControl.RestoreAsync(); gesture.Reset(); PublishState(); return; }
        recordingStage?.Dispose(); recordingStage = null; trace.Stopped(); processingPhase = "transcribing"; PublishState();
        var outcome = "Failed"; var rawText = ""; var text = ""; byte[]? audio = null;
        // MAI's interim text is cleaned while its final transcript is still arriving.
        SpeculativeCleanup? speculation = null;
        if (cleanupMode == CleanupService.DeepSeek && transcriptionModel == TranscriptionModels.MaiStreaming)
        {
            speculation = new SpeculativeCleanup(async (input, log, token) => await DeepSeekCleanupAsync(input,
                capturedContext is null ? InsertionContext.Empty : await capturedContext, log, token), trace, cancellation.Token);
            active.InterimChanged += speculation.Offer;
            speculation.Offer(active.Interim);
        }
        try
        {
            byte[] pcm; Exception? microphoneFault = null; double seconds = 0;
            using (trace.Measure("Stop microphone")) pcm = await Task.Run(async () =>
            {
                using (capture)
                {
                    // A disconnected or faulted microphone still returns what it captured before failing.
                    var tail = await capture.StopPcmAsync().ConfigureAwait(false);
                    microphoneFault = capture.Fault; seconds = capture.Seconds;
                    audio = capture.RecordedWav();
                    trace.Audio(seconds, (long)(seconds * 32000)); return tail;
                }
            });
            if (microphoneFault is not null) EngineLog.Error("Microphone stopped unexpectedly", microphoneFault);
            cancellation.Token.ThrowIfCancellationRequested();
            if (audio is null || audio.Length < 6444)
            {
                cancellation.Cancel();
                if (microphoneFault is null) { outcome = "Too short"; return; }
                outcome = "Microphone error"; audio = null;
                Notify("The microphone disconnected before any speech was recorded. Check the microphone and try again."); return;
            }
            if (microphoneFault is not null) Notify("The microphone disconnected. Transcribing the audio recorded before that.");
            // One budget covers the live finish and every recovery provider/retry.
            cancellation.CancelAfter(TranscriptionDeadline(seconds));
            {
                active.EnqueuePcm(pcm);
                Exception? primaryFailure = null;
                try { rawText = await active.FinishAsync(); }
                catch (Exception ex) when (ModelTranscription.CanFallback(ex, cancellation.Token)) { primaryFailure = ex; }
                finally { if (speculation is not null) active.InterimChanged -= speculation.Offer; }
                if (string.IsNullOrWhiteSpace(rawText) && primaryFailure is null)
                    primaryFailure = new InvalidDataException("The selected model returned no transcript.");
                if (active.Failed > 0 || primaryFailure is not null)
                {
                    speculation?.Cancel(); speculation = null;
                    var partialText = rawText;
                    trace.Fallback(transcriptionModel, primaryFailure?.Message ?? active.LastError ?? "Part of the recording could not be transcribed.");
                    try
                    {
                        var fallback = await CreateModelTranscription(trace, dictionaryTerms, doubleTranscription).TranscribeWithFallbackAsync(
                            audio, "wav", transcriptionModel, dictionaryTerms, trace, cancellation.Token,
                            // Keep engine state updates on the UI thread.
                            skipRequested: transcriptionModel != TranscriptionModels.GrokStreaming);
                        rawText = fallback.Text;
                        if (fallback.UsedModel != transcriptionModel)
                            Notify($"{ModelLabel(transcriptionModel)} failed. {ModelLabel(fallback.UsedModel)} produced the transcript instead.");
                    }
                    catch when (!string.IsNullOrWhiteSpace(partialText))
                    {
                        rawText = partialText;
                        KeepFailedAudio(id, audio, transcriptionModel, dictionaryTerms);
                        Notify("Every fallback model failed. The partial transcript and full recording were kept in History.");
                    }
                }
            }
            text = rawText;
            cancellation.Token.ThrowIfCancellationRequested();
            cancellation.CancelAfter(Timeout.InfiniteTimeSpan);
            if (text.Length == 0) { outcome = "No speech"; return; }
            if (cleanupMode != CleanupService.Off)
            {
                processingPhase = "luna"; PublishState();
                try
                {
                    var context = capturedContext is null ? InsertionContext.Empty : await capturedContext;
                    using (trace.Measure(cleanupMode switch
                    {
                        CleanupService.LunaFast => "AI cleanup (Luna Fast)",
                        CleanupService.DeepSeek => "AI cleanup (DeepSeek)",
                        _ => "AI cleanup (Luna)"
                    }))
                    {
                        var result = speculation is not null ? await speculation.CleanAsync(rawText)
                            : await CleanupAsync(rawText, context, trace, cancellation.Token);
                        text = result.Text; trace.Cost("cleanup", result.Model, result.Cost);
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
                catch (TimeoutException) { text = rawText; Notify("AI cleanup timed out. The original transcript was used."); }
                catch (Exception) { text = rawText; Notify("AI cleanup failed. The original transcript was used."); }
                cancellation.Token.ThrowIfCancellationRequested();
            }
            using (trace.Measure("Paste / wait for released keys"))
            {
                if (restoreTarget) Native.SetForegroundWindow(target);
                CorrectionLearning.Snapshot? snapshot = null;
                if (autoLearn)
                    try { snapshot = await CorrectionLearning.CaptureAsync(target, cancellation.Token, Probe); }
                    catch (TimeoutException) { Probe("capture-timeout"); }
                else Probe("learning-disabled");
                if (await paste.IntoAsync(text, target, cancellation.Token, () => { trace.Pasted(); PublishState(); }, trace, TargetContext.AcceptsTextAsync))
                {
                    outcome = "Pasted";
                    Probe(snapshot is null ? "pasted-without-capture" : "pasted-with-capture");
                    if (snapshot is not null && autoLearn)
                    {
                        correctionObservation?.Cancel(); correctionObservation?.Dispose();
                        correctionObservation = new CancellationTokenSource();
                        var observation = correctionObservation;
                        var learnedByIndex = new Dictionary<int, string>();
                        CorrectionLearning.Observe(snapshot, text, observation.Token,
                            update => { if (!exiting && !observation.IsCancellationRequested) dispatcher.BeginInvoke(() =>
                            {
                                if (!observation.IsCancellationRequested) ApplyCorrectionUpdate(update, learnedByIndex);
                            }); }, Probe);
                    }
                }
                else { outcome = "Saved to history"; Probe("paste-skipped"); } // Electron copies this transcript to the clipboard and shows the Copy action.
            }
        }
        catch (OperationCanceledException)
        {
            text = ""; outcome = cancelled ? "Cancelled" : "Timed out";
            if (outcome == "Timed out")
            {
                if (audio is not null) KeepFailedAudio(id, audio, transcriptionModel, dictionaryTerms);
                Notify("Transcription timed out. Your recording was kept in History so you can play it back or retry.");
            }
        }
        catch (Exception ex)
        {
            if (audio is not null) KeepFailedAudio(id, audio, transcriptionModel, dictionaryTerms);
            Notify(ex.Message + (audio is not null ? " Your recording was kept in History – you can play it back or retry transcription." : ""));
        }
        finally
        {
            speculation?.Cancel();
            if (audioControl is not null) await audioControl.RestoreAsync();
            if (ReferenceEquals(dictationAudio, audioControl)) dictationAudio = null;
            trace.Complete(outcome); cancellation.Cancel(); cancellation.Dispose(); operation = null; metrics = null; session = null; insertionContext = null; processingPhase = null; gesture.Reset();
            if (!exiting)
            {
                PublishState();
                if (outcome != "Cancelled") Emit(new { type = "transcript", entry = new { id, text, rawText, metrics = trace.Snapshot(), audio = audio is null ? null : Convert.ToBase64String(audio), audioFormat = audio is null ? null : "wav" } });
                _ = UpdateCompletedMetricsAsync(id, trace);
            }
        }
    }
    private void ApplyCorrectionUpdate(CorrectionLearning.CorrectionUpdate update, Dictionary<int, string> learnedByIndex)
    {
        if (exiting || !autoLearn) return;
        if (learnedByIndex.Remove(update.Index, out var priorId)) RemoveLearned(priorId);
        if (update.Term is { } term && Learn(term) is { } id) learnedByIndex[update.Index] = id;
    }
    private bool RemoveLearned(string id)
    {
        if (!learnedEntries.TryGetValue(id, out var term)) return false;
        if (!dictionaryTerms.Contains(term, StringComparer.Ordinal)) { learnedEntries.Remove(id); return false; }
        var next = dictionaryTerms.Where(item => !string.Equals(item, term, StringComparison.Ordinal)).ToArray();
        Settings.SaveDictionaryTerms(next); dictionaryTerms = next; learnedEntries.Remove(id);
        Emit(new { type = "dictionaryLearningUndone", term, settings = SettingsState() });
        return true;
    }
    private string? Learn(string term)
    {
        if (exiting || !autoLearn || dictionaryTerms.Contains(term, StringComparer.OrdinalIgnoreCase)) { Probe("learn-skipped"); return null; }
        try
        {
            var next = Vocabulary.Normalize([.. dictionaryTerms, term]);
            TranscriptionModels.ValidateDictionary(transcriptionModel, next);
            Settings.SaveDictionaryTerms(next);
            dictionaryTerms = next;
            var id = Guid.NewGuid().ToString("N");
            learnedEntries[id] = term;
            Probe("learn-saved");
            Emit(new { type = "dictionaryLearned", id, term, settings = SettingsState() });
            return id;
        }
        catch (Exception) { Probe("learn-error"); Notify("Could not save the learned word. Check your dictionary in Settings."); return null; }
    }
    // Scales with recording length so long dictations are not cut off by a deadline sized for short ones.
    internal static TimeSpan TranscriptionDeadline(double audioSeconds) => TimeSpan.FromSeconds(Math.Min(120, 15 + 0.5 * Math.Max(0, audioSeconds)));
    // Retries and alternate transcripts are user-initiated and run outside dictation, but must not hang forever.
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(3);
    private TranscriptionPipeline Pipeline() => new(http, new(apiKey, xaiApiKey, gatewayApiKey));
    private async Task<CleanupResult> CleanupAsync(string rawText, InsertionContext context, SessionMetrics trace, CancellationToken cancellation)
    {
        if (cleanupMode == CleanupService.DeepSeek) return await DeepSeekCleanupAsync(rawText, context, trace, cancellation);
        return await new CleanupService(http, dictionaryTerms).CleanupAsync(rawText, context, apiKey,
            cleanupMode == CleanupService.LunaFast ? CleanupServiceTier.Fast : CleanupServiceTier.Standard, cancellation);
    }
    private Task<CleanupResult> DeepSeekCleanupAsync(string rawText, InsertionContext context, SessionMetrics trace, CancellationToken cancellation) =>
        new CleanupService(http, dictionaryTerms).DeepSeekAsync(rawText, context, gatewayApiKey, apiKey, trace, cancellation);
    private ModelTranscription CreateModelTranscription(SessionMetrics trace, IReadOnlyList<string> dictionary, bool doubleTranscription = false) => Pipeline().Recorded(trace, dictionary, doubleTranscription);
    private static string ModelLabel(string model) => TranscriptionModels.Describe(model).Label;
    private async Task<object> TranscribeFileAsync(string path, string format, string model, bool useFallback)
    {
        if (!TranscriptionModels.IsValid(model)) throw new InvalidOperationException("Choose a valid transcription model.");
        var fullPath = Path.GetFullPath(path);
        var info = new FileInfo(fullPath);
        if (!info.Exists || info.Length is <= 44 or > 50 * 1024 * 1024) throw new InvalidOperationException("The saved recording is unavailable or invalid.");
        var source = await File.ReadAllBytesAsync(fullPath).ConfigureAwait(false);
        var comparisonMetrics = new SessionMetrics { CleanupMode = CleanupService.Off };
        comparisonMetrics.Audio(Transcriber.EstimateAudioSeconds(source, format), source.Length);
        var modelTranscription = CreateModelTranscription(comparisonMetrics, dictionaryTerms);
        using var timeout = new CancellationTokenSource(RequestTimeout);
        ModelTranscriptionResult result;
        try
        {
            result = useFallback
                ? await modelTranscription.TranscribeWithFallbackAsync(source, format, model, dictionaryTerms, comparisonMetrics, timeout.Token).ConfigureAwait(false)
                : await modelTranscription.TranscribeExactAsync(source, format, model, dictionaryTerms, comparisonMetrics, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { throw new InvalidOperationException("Transcription timed out. Try again."); }
        comparisonMetrics.Complete(useFallback ? "Retried" : "Alternate transcript");
        return new { text = result.Text, rawText = result.Text, metrics = comparisonMetrics.Snapshot() };
    }
    private void KeepFailedAudio(string id, byte[] audio, string model, string[] dictionary)
    {
        lock (failedAudio)
        {
            failedAudio[id] = (audio, model, dictionary);
            failedOrder.Remove(id); failedOrder.AddLast(id);
            while (failedOrder.Count > 5 && failedOrder.First is { } oldest)
            {
                failedOrder.RemoveFirst();
                failedAudio.Remove(oldest.Value);
            }
        }
    }
    private async Task<object> RetranscribeAsync(string id)
    {
        (byte[] Audio, string TranscriptionModel, string[] Dictionary) saved;
        lock (failedAudio)
        {
            if (!failedAudio.TryGetValue(id, out saved))
                throw new InvalidOperationException("No saved recording is available for retry. Play back the audio or dictate again.");
        }
        var retryMetrics = new SessionMetrics();
        // Retries skip AI cleanup and paste the raw transcript, so the recorded
        // cleaner is off even when the original attempt used Luna.
        retryMetrics.TranscriptionModel = saved.TranscriptionModel;
        retryMetrics.RequestedTranscriptionModel = saved.TranscriptionModel;
        retryMetrics.CleanupMode = CleanupService.Off;
        using var timeout = new CancellationTokenSource(RequestTimeout);
        ModelTranscriptionResult retried;
        try
        {
            retried = await CreateModelTranscription(retryMetrics, saved.Dictionary).TranscribeExactAsync(
                saved.Audio, "wav", saved.TranscriptionModel, saved.Dictionary, retryMetrics, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { throw new InvalidOperationException("The retry timed out. Try again."); }
        var text = retried.Text;
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("The retry returned no speech. Try again.");
        retryMetrics.Complete("Retried");
        lock (failedAudio) { failedAudio.Remove(id); failedOrder.Remove(id); }
        return new { id, text, rawText = text, metrics = retryMetrics.Snapshot() };
    }
    private async Task UpdateCompletedMetricsAsync(string id, SessionMetrics trace)
    {
        await Task.WhenAll(Task.Delay(850), trace.WaitForBackgroundAsync());
        if (!exiting) Emit(new { type = "metricsUpdated", id, metrics = trace.Snapshot() });
    }
    private async Task StopMicrophoneTestAsync(bool playback)
    {
        if (!playback) microphoneTestPlayback = false;
        if (microphoneTest is not { } capture || microphoneTestStopping) return;
        microphoneTestStopping = true; microphoneTestPlayback = playback;
        try
        {
            var audio = await capture.StopAsync();
            if (!exiting) Emit(new { type = "microphoneTestStopped", audio = microphoneTestPlayback ? Convert.ToBase64String(audio) : null });
        }
        catch (Exception ex)
        {
            if (!exiting) Emit(new { type = "microphoneTestStopped", error = $"Could not finish the microphone test: {ex.Message}" });
        }
        finally { capture.Dispose(); microphoneTest = null; microphoneTestStopping = false; }
    }
    private void Cancel()
    {
        if (microphoneTest is not null) { _ = StopMicrophoneTestAsync(false); return; }
        cancelled = true; operation?.Cancel(); PublishState();
        if (dictationAudio is { } audioControl) { dictationAudio = null; _ = audioControl.RestoreAsync(); }
        if (gesture.Mode == CaptureMode.Busy) return;
        var capture = recorder; recorder = null;
        recordingStage?.Dispose(); recordingStage = null; metrics?.Complete("Cancelled"); metrics = null;
        operation?.Dispose(); operation = null; session = null; insertionContext = null; gesture.Reset();
        if (capture is not null) _ = Task.Run(capture.Dispose);
    }
    private void ResetShortcut()
    {
        // System events arrive on another thread; the hook state belongs to the UI thread.
        if (!exiting) try { dispatcher.BeginInvoke(() => shortcut?.Reset()); } catch (ObjectDisposedException) { }
    }
    protected override void ExitThreadCore()
    {
        if (exiting) return;
        exiting = true; correctionObservation?.Cancel(); timer.Stop(); timer.Dispose(); shortcut?.Dispose(); operation?.Cancel(); recorder?.Dispose(); microphoneTest?.Dispose(); microphoneWatch?.Dispose();
        // A stuck media session must not keep the engine alive; muted devices are also restored at next start.
        try { if (!DictationAudio.RestoreAllAsync().Wait(TimeSpan.FromSeconds(2))) EngineLog.Error("Shutdown", new TimeoutException("Audio restore did not finish in 2 s.")); }
        catch (Exception ex) { EngineLog.Error("Shutdown audio restore", ex); }
        dictationAudio = null;
        dispatcher.Dispose(); http.Dispose(); output.Writer.TryComplete(); base.ExitThreadCore();
    }
}
