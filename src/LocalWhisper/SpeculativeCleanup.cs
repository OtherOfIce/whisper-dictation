using System.Text;

namespace LocalWhisper;

// Cleans MAI's interim transcript while the final one is still on its way. A speculative result is used only when its
// input has the same words as the final transcript, so the pasted text is always a cleanup of the final words.
internal sealed class SpeculativeCleanup
{
    internal const int Limit = 3;
    private readonly Func<string, SessionMetrics, CancellationToken, Task<CleanupResult>> clean;
    private readonly SessionMetrics trace;
    private readonly CancellationToken cancellation;
    private readonly object gate = new();
    private readonly List<Guess> guesses = [];
    private bool closed;
    private string? atStop, latest;

    internal SpeculativeCleanup(Func<string, SessionMetrics, CancellationToken, Task<CleanupResult>> clean, SessionMetrics trace, CancellationToken cancellation)
    { this.clean = clean; this.trace = trace; this.cancellation = cancellation; }

    internal int Started { get { lock (gate) return guesses.Count; } }

    // Called once when the key is released, with the interim at that moment.
    internal void Start(string? interim)
    {
        lock (gate) atStop = interim ?? "";
        Offer(interim);
    }

    // Called from the streaming receive thread whenever the interim changes.
    public void Offer(string? text)
    {
        var words = Words(text);
        if (words.Length == 0) return;
        lock (gate)
        {
            if (closed) return;
            latest = text;
            if (cancellation.IsCancellationRequested || guesses.Count >= Limit || guesses.Any(guess => guess.Words == words)) return;
            var guess = new Guess(words, trace.ElapsedMs, CancellationTokenSource.CreateLinkedTokenSource(cancellation));
            // Each request logs separately; only the one used is merged into the session's metrics.
            guess.Task = Task.Run(async () =>
            {
                var result = await clean(text!, guess.Metrics, guess.Source.Token).ConfigureAwait(false);
                guess.EndedMs = trace.ElapsedMs;
                return result;
            });
            _ = guess.Task.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            guesses.Add(guess);
        }
    }

    internal async Task<CleanupResult> CleanAsync(string final)
    {
        var words = Words(final);
        var guess = Close(words);
        // How far the interim was from the final shows whether waiting for the final is worth it. Counts only.
        string? stop, last;
        lock (gate) { stop = atStop; last = latest; }
        var finalWords = Split(words);
        var distance = new SpeculationDistance(finalWords.Length, stop is null ? null : WordEdits(Split(Words(stop)), finalWords),
            WordEdits(Split(Words(last ?? stop)), finalWords));
        if (guess is null)
        {
            trace.Speculated(false, Started, null, null, distance);
            return await clean(final, trace, cancellation).ConfigureAwait(false);
        }
        var arrived = trace.ElapsedMs;
        try { return await guess.Task.ConfigureAwait(false); }
        finally
        {
            guess.Source.Dispose();
            trace.Absorb(guess.Metrics);
            // Without speculation, cleanup would have started when the final arrived and taken as long as this request did.
            double? saved = guess.EndedMs is { } ended ? Math.Max(0, Math.Min(ended - guess.StartedMs, arrived - guess.StartedMs)) : null;
            trace.Speculated(true, Started, guess.StartedMs, saved, distance);
        }
    }

    // Stops further requests and cancels every request still running. Does nothing once the final has been matched.
    internal void Cancel() => Close(null);

    private Guess? Close(string? words)
    {
        Guess[] started;
        lock (gate) { if (closed) return null; closed = true; started = guesses.ToArray(); }
        var match = words is null ? null : started.FirstOrDefault(guess => guess.Words == words);
        foreach (var guess in started.Where(guess => guess != match))
        {
            guess.Source.Cancel();
            // A request that finished before it was discarded was still billed.
            if (guess.Task.IsCompletedSuccessfully) trace.Cost("cleanup", guess.Task.Result.Model, guess.Task.Result.Cost);
        }
        var observer = Task.WhenAll(started.Select(guess => guess.Task.ContinueWith(_ => { }, TaskScheduler.Default)))
            .ContinueWith(_ => { foreach (var guess in started.Where(guess => guess != match)) guess.Source.Dispose(); }, TaskScheduler.Default);
        trace.TrackBackground(observer);
        return match;
    }

    // Cleanup rewrites casing and punctuation anyway, so only the words have to agree.
    internal static string Words(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var words = new StringBuilder(text.Length);
        foreach (var raw in text.ToLowerInvariant())
        {
            var c = raw is '‘' or '’' ? '\'' : raw;
            if (char.IsLetterOrDigit(c) || c == '\'') words.Append(c);
            else if (char.IsWhiteSpace(c) && words.Length > 0 && words[^1] != ' ') words.Append(' ');
        }
        return words.ToString().TrimEnd();
    }

    private static string[] Split(string words) => words.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    // Word-level edit distance: insertions, deletions and substitutions needed to turn the interim into the final.
    internal static int WordEdits(string[] from, string[] to)
    {
        var previous = Enumerable.Range(0, to.Length + 1).ToArray();
        var current = new int[to.Length + 1];
        for (var i = 1; i <= from.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= to.Length; j++)
                current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + (from[i - 1] == to[j - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }
        return previous[to.Length];
    }

    private sealed class Guess(string words, double startedMs, CancellationTokenSource source)
    {
        public string Words { get; } = words;
        public double StartedMs { get; } = startedMs;
        public CancellationTokenSource Source { get; } = source;
        public SessionMetrics Metrics { get; } = new();
        public Task<CleanupResult> Task { get; set; } = null!;
        public double? EndedMs { get; set; }
    }
}
