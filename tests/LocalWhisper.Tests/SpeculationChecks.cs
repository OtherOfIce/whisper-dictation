using System.Net;
using System.Text.Json;
using LocalWhisper;
using LocalWhisper.Streaming;

internal static class SpeculationChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var gateway = new GatewayStreamingProtocol("test-only");
        var changes = new List<string>();
        gateway.InterimChanged += changes.Add;
        StreamingEvent Feed(IStreamingProtocol protocol, string type, string text) =>
            protocol.Read(JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, string> { ["type"] = type, [type == "transcript-delta" ? "delta" : "text"] = text })));
        Feed(gateway, "transcript-partial", "hello");
        Feed(gateway, "transcript-partial", "hello wor");
        check(gateway.Interim == "hello wor", "A newer partial replaces the previous partial");
        Feed(gateway, "transcript-delta", "Hello world");
        Feed(gateway, "transcript-delta", ".");
        check(gateway.Interim == "Hello world.", "Deltas are appended verbatim and clear the partial they finalize");
        Feed(gateway, "transcript-partial", " how are");
        check(gateway.Interim == "Hello world. how are", "A partial follows the latest delta");
        Feed(gateway, "transcript-delta", " How are you?");
        Feed(gateway, "transcript-final", "Hello world. How are you?");
        check(gateway.Interim == "Hello world. How are you?", "Finals are not appended when deltas describe the same words");
        var finished = Feed(gateway, "finish", "Hello world. How are you?");
        check(finished.Completed && changes.SequenceEqual(["hello", "hello wor", "Hello world", "Hello world.", "Hello world. how are", "Hello world. How are you?"]),
            "Interim changes are announced once each and finish does not change the interim");
        var finalsOnly = new GatewayStreamingProtocol("test-only");
        Feed(finalsOnly, "transcript-partial", "one");
        Feed(finalsOnly, "transcript-final", "One.");
        Feed(finalsOnly, "transcript-partial", "two");
        check(finalsOnly.Interim == "One. two", "Without deltas, finals carry the finalized words and the partial follows them");
        Feed(finalsOnly, "transcript-final", "Two.");
        check(finalsOnly.Interim == "One. Two.", "A final replaces the partial it completes");
        var grok = (IStreamingProtocol)new GrokStreamingProtocol("test-only", []);
        Feed(grok, "transcript.partial", "hello");
        check(grok.Interim is null, "Providers without interim tracking expose none");

        check(SpeculativeCleanup.Words("Hello,  World!\nIt’s 5 o'clock.") == "hello world it's 5 o'clock"
            && SpeculativeCleanup.Words(" - ") == "" && SpeculativeCleanup.Words(null) == "",
            "Speculation compares lowercase words, digits and apostrophes only");

        check(SpeculativeCleanup.WordEdits(["a", "b", "c"], ["a", "x", "c", "d"]) == 2 && SpeculativeCleanup.WordEdits([], ["a", "b"]) == 2
            && SpeculativeCleanup.WordEdits(["a", "b"], ["a", "b"]) == 0, "Word edits count substitutions, insertions and deletions");

        static CleanupResult Result(string text) => new(text, 0, 0, 0, 0.001m, "default", CleanupService.DeepSeekModel);

        {
            var trace = new SessionMetrics(); trace.Stopped();
            var inputs = new List<string>();
            var speculation = new SpeculativeCleanup(async (input, log, token) =>
            {
                lock (inputs) inputs.Add(input);
                await Task.Delay(20, token);
                return Result("Clean: " + input);
            }, trace, default);
            speculation.Start("hello world how");
            speculation.Offer("hello world how are you");
            speculation.Offer("Hello world, how are you");
            var result = await speculation.CleanAsync("Hello world. How are you?");
            check(result.Text == "Clean: hello world how are you" && inputs.Order().SequenceEqual(["hello world how", "hello world how are you"]),
                "A speculation hit uses the speculative result without a second request");
            check(trace.Snapshot().Speculation is { Hit: true, Requests: 2, MatchedAfterStopMs: >= 0, SavedMs: >= 0 },
                "A hit records its request count, match time and saved time");
            check(trace.Snapshot().Speculation is { FinalWords: 5, StopWordEdits: 2, LastWordEdits: 0 },
                "Speculation records how many words the Stop and last interims differ from the final, without the text");
        }

        {
            var trace = new SessionMetrics(); trace.Stopped();
            var speculative = new List<CancellationToken>();
            var finalInputs = new List<string>();
            var speculation = new SpeculativeCleanup(async (input, log, token) =>
            {
                if (ReferenceEquals(log, trace)) { finalInputs.Add(input); return Result("Clean: " + input); }
                lock (speculative) speculative.Add(token);
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("Unreachable");
            }, trace, default);
            speculation.Offer("hello");
            speculation.Offer("Hello.");
            speculation.Offer("hello wor");
            await Until(() => { lock (speculative) return speculative.Count == 2; });
            var result = await speculation.CleanAsync("Hello world.");
            check(result.Text == "Clean: Hello world." && finalInputs.SequenceEqual(["Hello world."]),
                "A speculation miss runs the normal cleanup on the final transcript");
            check(speculative.All(token => token.IsCancellationRequested), "A miss cancels every speculative request");
            check(trace.Snapshot().Speculation is { Hit: false, Requests: 2, MatchedAfterStopMs: null, SavedMs: null },
                "A miss records how many speculative requests were started");
            speculation.Offer("late interim");
            check(speculation.Started == 2, "No speculation starts after the final transcript");
        }

        {
            var trace = new SessionMetrics();
            var speculation = new SpeculativeCleanup((input, _, _) => Task.FromResult(Result(input)), trace, default);
            foreach (var interim in new[] { "a", "a b", "a b c", "a b c d", "a b c d e" }) speculation.Offer(interim);
            check(speculation.Started == SpeculativeCleanup.Limit, "At most three speculative requests start per dictation");
            speculation.Cancel();
        }

        {
            using var cancellation = new CancellationTokenSource();
            var trace = new SessionMetrics();
            var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            var speculation = new SpeculativeCleanup(async (_, _, token) =>
            {
                Interlocked.Increment(ref calls);
                started.TrySetResult(token);
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("Unreachable");
            }, trace, cancellation.Token);
            speculation.Offer("hello world");
            var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var pending = speculation.CleanAsync("Hello world.");
            cancellation.Cancel();
            try { await pending.WaitAsync(TimeSpan.FromSeconds(3)); throw new Exception("Expected speculation cancellation"); }
            catch (OperationCanceledException) { check(token.IsCancellationRequested && calls == 1, "Escape cancels the speculative request that was being awaited"); }
            speculation.Offer("another interim");
            check(calls == 1, "No speculation starts after cancellation");
        }

        {
            // The speculative path runs the same chain: context rejection, then Luna Fast.
            var trace = new SessionMetrics(); trace.Stopped();
            var context = new InsertionContext("The animal was a ", "cat", ", just as an example.");
            using var http = new HttpClient(new Handler((request, _) => Task.FromResult(Reply(
                request.RequestUri!.Host == "ai-gateway.vercel.sh" ? "The animal was a bat" : "bat"))));
            var service = new CleanupService(http);
            var speculation = new SpeculativeCleanup((input, log, token) => service.DeepSeekAsync(input, context, "gateway-only", "test-only", log, token), trace, default);
            speculation.Offer("bat");
            var result = await speculation.CleanAsync("Bat.");
            check(result.Text == "bat" && trace.Snapshot().Fallbacks.Single().Model == CleanupService.DeepSeekModel,
                "A speculative request rejects repeated context, falls back to Luna Fast and reports the fallback it used");
        }

        await HedgeChecks(check);
    }

    private static async Task HedgeChecks(Action<bool, string> check)
    {
        foreach (var winner in new[] { 1, 2 })
        {
            var attempts = 0; var loserCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var models = new string?[3];
            using var http = new HttpClient(new Handler(async (request, token) =>
            {
                var number = Interlocked.Increment(ref attempts);
                using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token)))
                    models[number] = body.RootElement.GetProperty("model").GetString();
                try
                {
                    if (number != winner) await Task.Delay(Timeout.Infinite, token);
                    if (number == 1) await Task.Delay(80, token);
                    return Reply($"Attempt {number}.");
                }
                catch (OperationCanceledException) { loserCancelled.TrySetResult(); throw; }
            }));
            var metrics = new SessionMetrics();
            var service = new CleanupService(http) { HedgeDelay = _ => TimeSpan.FromMilliseconds(20) };
            var result = await service.DeepSeekAsync("um hello", null, "gateway-only", "test-only", metrics, default);
            await loserCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var snapshot = metrics.Snapshot();
            check(result.Text == $"Attempt {winner}." && attempts == 2, winner == 2
                ? "A hedged cleanup request wins when the first request stalls"
                : "The first cleanup request still wins when it finishes before the hedge");
            check(snapshot.Hedges is [{ Stage: "Cleanup", CutoffMs: 20 }] && snapshot.Hedges[0].WinnerAttempt == winner
                && snapshot.ParallelRequests.Single(r => r.Selected).Attempt == winner
                && snapshot.ParallelRequests.Single(r => !r.Selected).Outcome == "Cancelled",
                "The cleanup hedge records both requests and cancels the loser");
            check(models[1] == CleanupService.DeepSeekModel && models[2] == CleanupService.DeepSeekHedgeModel
                && snapshot.ParallelRequests.Single(r => r.Attempt == 2).Model == CleanupService.DeepSeekHedgeModel,
                "The cleanup hedge goes to a different provider's route and is recorded under that model");
        }

        {
            var attempts = 0;
            using var http = new HttpClient(new Handler((_, _) => { Interlocked.Increment(ref attempts); return Task.FromResult(Reply("Fast.")); }));
            var metrics = new SessionMetrics();
            var result = await new CleanupService(http) { HedgeDelay = _ => TimeSpan.FromSeconds(2) }
                .DeepSeekAsync("um fast", null, "gateway-only", "test-only", metrics, default);
            check(result.Text == "Fast." && attempts == 1 && metrics.Snapshot().Hedges.Length == 0, "A fast cleanup request sends no hedge");
        }

        {
            var gatewayAttempts = 0; var lunaAttempts = 0;
            using var http = new HttpClient(new Handler(async (request, token) =>
            {
                if (request.RequestUri!.Host != "ai-gateway.vercel.sh") { Interlocked.Increment(ref lunaAttempts); return Reply("Luna."); }
                if (Interlocked.Increment(ref gatewayAttempts) == 1) await Task.Delay(80, token);
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }));
            var metrics = new SessionMetrics();
            var result = await new CleanupService(http) { HedgeDelay = _ => TimeSpan.FromMilliseconds(20) }
                .DeepSeekAsync("um hello", null, "gateway-only", "test-only", metrics, default);
            var snapshot = metrics.Snapshot();
            check(result.Text == "Luna." && gatewayAttempts == 2 && lunaAttempts == 1, "Luna Fast runs only after both hedged DeepSeek requests fail");
            check(snapshot.Fallbacks.Single().Model == CleanupService.DeepSeekModel && snapshot.ParallelRequests.Length == 2
                && snapshot.ParallelRequests.All(r => r.Outcome == "Failed" && !r.Selected), "Both failed hedged requests are recorded");
        }

        {
            using var cancellation = new CancellationTokenSource();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = 0;
            using var http = new HttpClient(new Handler(async (_, token) =>
            {
                if (Interlocked.Increment(ref attempts) == 2) started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return Reply("Unreachable");
            }));
            var pending = new CleanupService(http) { HedgeDelay = _ => TimeSpan.FromMilliseconds(10) }
                .DeepSeekAsync("um hello", null, "gateway-only", "test-only", new SessionMetrics(), cancellation.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            cancellation.Cancel();
            try { await pending.WaitAsync(TimeSpan.FromSeconds(3)); throw new Exception("Expected hedge cancellation"); }
            catch (OperationCanceledException) { check(attempts == 2, "Cancellation stops both hedged requests without falling back to Luna Fast"); }
        }
    }

    private static HttpResponseMessage Reply(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = text } } } }))
    };

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!condition()) { if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition was not reached."); await Task.Delay(5); }
    }
}
