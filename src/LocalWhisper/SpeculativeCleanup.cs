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

    internal SpeculativeCleanup(Func<string, SessionMetrics, CancellationToken, Task<CleanupResult>> clean, SessionMetrics trace, CancellationToken cancellation)
    { this.clean = clean; this.trace = trace; this.cancellation = cancellation; }

    internal int Started { get { lock (gate) return guesses.Count; } }

    // Called from the streaming receive thread whenever the interim changes.
    public void Offer(string? text)
    {
        var words = Words(text);
        if (words.Length == 0) return;
        lock (gate)
        {
            if (closed || cancellation.IsCancellationRequested || guesses.Count >= Limit || guesses.Any(guess => guess.Words == words)) return;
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
        var guess = Close(Words(final));
        if (guess is null)
        {
            trace.Speculated(false, Started, null, null);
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
            trace.Speculated(true, Started, guess.StartedMs, saved);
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
