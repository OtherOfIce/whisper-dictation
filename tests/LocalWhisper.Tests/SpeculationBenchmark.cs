using System.Diagnostics;
using System.Text.Json;
using LocalWhisper.Streaming;
using NAudio.Wave;

namespace LocalWhisper;

// Replays saved recordings in real time through MAI streaming and the engine's speculative DeepSeek cleanup.
// Prints counts and timings only; --events also prints the raw provider events, including transcript text, for debugging.
internal static class SpeculationBenchmark
{
    public static async Task RunAsync(string[] args)
    {
        var countIndex = Array.IndexOf(args, "--samples");
        var count = countIndex >= 0 && countIndex + 1 < args.Length && int.TryParse(args[countIndex + 1], out var requested) ? requested : 8;
        var gatewayKey = Settings.LoadGatewayKey(); var openRouterKey = Settings.LoadKey();
        if (string.IsNullOrWhiteSpace(gatewayKey)) throw new InvalidOperationException("No saved gateway key.");
        var dictionary = Settings.LoadDictionaryTerms();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        var samples = Directory.GetFiles(Path.GetFullPath("artifacts/wispr-corpus-before-reviewed-suite/normal"), "*.wav")
            .Select(path => (Path: path, Seconds: new WaveFileReader(path).Using(reader => reader.TotalTime.TotalSeconds)))
            .Where(sample => sample.Seconds is >= 2 and <= 20).OrderBy(sample => sample.Path, StringComparer.Ordinal)
            .Where((_, index) => index % 3 == (args.Contains("--second-set") ? 1 : 0)).Take(count).ToArray();
        var results = new List<object>();
        foreach (var (path, seconds) in samples)
        {
            using var reader = new WaveFileReader(path);
            var pcm = new byte[reader.Length]; reader.ReadExactly(pcm);
            var trace = new SessionMetrics();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var protocol = new GatewayStreamingProtocol(gatewayKey);
            var session = new StreamingSession(args.Contains("--events") ? new Logged(protocol) : protocol, trace, cancellation.Token);
            var clock = Stopwatch.StartNew();
            for (var offset = 0; offset < pcm.Length; offset += 1280)
            {
                session.EnqueuePcm(pcm.AsSpan(offset, Math.Min(1280, pcm.Length - offset)).ToArray());
                var due = (offset + 1280) / 32.0 - clock.Elapsed.TotalMilliseconds;
                if (due > 0) await Task.Delay(TimeSpan.FromMilliseconds(due));
            }
            trace.Stopped();
            var stop = trace.ElapsedMs;
            var service = new CleanupService(http, dictionary);
            var speculation = new SpeculativeCleanup((input, log, token) =>
                service.DeepSeekAsync(input, InsertionContext.Empty, gatewayKey, openRouterKey, log, token), trace, cancellation.Token);
            session.InterimChanged += speculation.Offer;
            var interimAtStop = session.Interim;
            speculation.Offer(interimAtStop);
            string final; string? error = null; double finalMs, doneMs = 0;
            try
            {
                try { final = await session.FinishAsync(); }
                finally { session.InterimChanged -= speculation.Offer; }
                finalMs = trace.ElapsedMs - stop;
                await speculation.CleanAsync(final);
                doneMs = trace.ElapsedMs - stop;
            }
            catch (Exception ex) { error = ex.GetType().Name; final = ""; finalMs = trace.ElapsedMs - stop; speculation.Cancel(); }
            var words = SpeculativeCleanup.Words(final).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var stopWords = SpeculativeCleanup.Words(interimAtStop).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var snapshot = trace.Snapshot();
            var result = new
            {
                sample = Path.GetFileNameWithoutExtension(path), audioSeconds = seconds, hit = snapshot.Speculation?.Hit,
                requests = snapshot.Speculation?.Requests, matchedAfterStopMs = snapshot.Speculation?.MatchedAfterStopMs,
                savedMs = snapshot.Speculation?.SavedMs, finalAfterStopMs = finalMs, cleanedAfterStopMs = doneMs,
                finalWords = words.Length, interimAtStopWords = stopWords.Length,
                interimAtStopIsPrefix = stopWords.Length <= words.Length && stopWords.SequenceEqual(words.Take(stopWords.Length)),
                cleanupHedges = snapshot.Hedges.Length, fallbacks = snapshot.Fallbacks.Length, error
            };
            results.Add(result);
            Console.WriteLine(JsonSerializer.Serialize(result));
        }
        var output = Path.GetFullPath("artifacts/speculation-benchmark.json");
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Report: {output}");
    }
    private sealed class Logged(GatewayStreamingProtocol inner) : IStreamingProtocol
    {
        public string Model => inner.Model; public int FrameBytes => inner.FrameBytes; public decimal PricePerHour => inner.PricePerHour;
        public Task ConnectAsync(IStreamingTransport transport, CancellationToken token) => inner.ConnectAsync(transport, token);
        public Task CompleteInputAsync(IStreamingTransport transport, CancellationToken token) => inner.CompleteInputAsync(transport, token);
        public StreamingEvent Read(JsonDocument message)
        {
            var root = message.RootElement;
            string Field(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
            Console.WriteLine($"  {Field("type")}: [{Field("delta")}{Field("text")}]");
            var update = inner.Read(message);
            Console.WriteLine($"    interim=[{inner.Interim}]");
            return update;
        }
        public string? Interim => inner.Interim;
        public event Action<string>? InterimChanged { add => inner.InterimChanged += value; remove => inner.InterimChanged -= value; }
    }
    private static T Using<TSource, T>(this TSource source, Func<TSource, T> read) where TSource : IDisposable { using (source) return read(source); }
}
