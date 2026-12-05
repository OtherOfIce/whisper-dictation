using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace LocalWhisper;

// Live latency of DeepSeek cleanup routes with the production prompt and dictionary. Prints timings and agreement only.
internal static class CleanupRouteBenchmark
{
    private sealed record Route(string Name, string Model, string? Provider);
    private static readonly Route[] Routes =
    [
        new("fast-a", CleanupService.DeepSeekModel, null),
        new("fast-b", CleanupService.DeepSeekModel, null),
        // Fireworks, DeepInfra, DeepSeek and non-fast Baseten had medians of 0.5-1.3 s in the first run.
        new("flash-togetherai", "deepseek/deepseek-v4.1-flash", "togetherai"),
        new("flash-1017-ultrafast", "deepseek/deepseek-v4.1-flash-1017-ultrafast", null),
    ];

    public static async Task RunAsync(string[] args)
    {
        var rounds = Number(args, "--rounds", 20);
        var key = Settings.LoadGatewayKey();
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("No saved gateway key.");
        var vocabulary = Settings.LoadDictionaryTerms();
        var texts = Directory.GetFiles(Path.GetFullPath("artifacts/wispr-corpus-before-reviewed-suite/normal"), "*.txt")
            .OrderBy(path => path, StringComparer.Ordinal).Select(File.ReadAllText).Where(text => text.Length is > 20 and < 600).ToArray();
        var report = new Dictionary<string, object>();

        // A second request sent while the first is running, from a client with one warmed connection, as in the engine.
        if (!args.Contains("--skip-versions"))
        {
            var second = new Dictionary<string, List<double>> { ["1.1"] = [], ["2.0"] = [] };
            for (var round = 0; round < rounds; round++)
                foreach (var version in round % 2 == 0 ? new[] { "1.1", "2.0" } : ["2.0", "1.1"])
                {
                    using var http = new HttpClient(new Pinned(version) { InnerHandler = new SocketsHttpHandler() });
                    await Send(http, version, HttpMethod.Head, null);
                    var text = texts[round % texts.Length];
                    var first = Cleanup(http, version, key, vocabulary, text, Routes[0]);
                    await Task.Delay(50);
                    second[version].Add((await Cleanup(http, version, key, vocabulary, text, Routes[0])).Ms);
                    await first;
                }
            foreach (var (version, values) in second) Console.WriteLine($"second concurrent request over HTTP/{version}: {Stats(values)}");
            report["secondConcurrentRequest"] = second.ToDictionary(pair => pair.Key, pair => Summary(pair.Value));
        }

        var samples = Routes.ToDictionary(route => route.Name, _ => new List<(double Ms, string? Words)>());
        for (var round = 0; round < rounds; round++)
        {
            using var http = new HttpClient(new Pinned("2.0") { InnerHandler = new SocketsHttpHandler() });
            await Send(http, "2.0", HttpMethod.Head, null);
            var text = texts[(round * 7) % texts.Length];
            var results = await Task.WhenAll(Routes.Select(route => Cleanup(http, "2.0", key, vocabulary, text, route)));
            for (var index = 0; index < Routes.Length; index++) samples[Routes[index].Name].Add(results[index]);
            Console.WriteLine($"round {round + 1}: " + string.Join(", ", Routes.Select((route, index) => $"{route.Name} {(results[index].Words is null ? "ERR" : $"{results[index].Ms:F0}")}")));
        }
        foreach (var route in Routes)
        {
            var values = samples[route.Name];
            var agree = values.Zip(samples["fast-a"]).Count(pair => pair.First.Words is not null && pair.First.Words == pair.Second.Words);
            Console.WriteLine($"{route.Name,-22} {Stats(values.Where(v => v.Words is not null).Select(v => v.Ms).ToList())} errors {values.Count(v => v.Words is null)} same words as fast-a {agree}/{values.Count}");
        }
        // Hedge policies replayed on the concurrent samples: the hedge result counts from its send time.
        var fast = samples["fast-a"].Select(v => v.Words is null ? 15000 : v.Ms).ToArray();
        var policies = new Dictionary<string, object>();
        foreach (var hedge in Routes.Skip(1).Select(route => route.Name))
            foreach (var delay in new[] { 300, 400, 450, 500, 550, 600, 700 })
            {
                var other = samples[hedge].Select(v => v.Words is null ? 15000 : v.Ms).ToArray();
                var outcome = fast.Select((ms, index) => ms <= delay ? ms : Math.Min(ms, delay + other[index])).ToList();
                var fired = fast.Count(ms => ms > delay);
                policies[$"{hedge}@{delay}"] = new { summary = Summary(outcome), fired };
                Console.WriteLine($"hedge {hedge,-22} after {delay} ms: {Stats(outcome)} fired {fired}/{fast.Length}");
            }
        report["routes"] = Routes.ToDictionary(route => route.Name, route => Summary(samples[route.Name].Where(v => v.Words is not null).Select(v => v.Ms).ToList()));
        report["policies"] = policies;
        var output = Path.GetFullPath("artifacts/cleanup-route-benchmark.json");
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Report: {output}");
    }

    private static async Task<(double Ms, string? Words)> Cleanup(HttpClient http, string version, string key, IReadOnlyList<string> vocabulary, string text, Route route)
    {
        var profile = new CleanupRequestProfile(route.Model, "none", route.Provider, SendServiceTier: false, Prompt: CleanupService.DeepSeekPrompt,
            Gateway: CleanupGateway.Vercel, Timeout: TimeSpan.FromSeconds(15));
        var watch = Stopwatch.StartNew();
        try
        {
            var result = await new CleanupService(http, vocabulary).CleanupAsync(text, null, key, CleanupServiceTier.Standard, profile, default);
            return (watch.Elapsed.TotalMilliseconds, SpeculativeCleanup.Words(result.Text));
        }
        catch (Exception) { return (watch.Elapsed.TotalMilliseconds, null); }
    }
    // Forces every request through the client onto one HTTP version, so 1.1 reproduces the engine before this change.
    private sealed class Pinned(string version) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            request.Version = Version.Parse(version); request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            return base.SendAsync(request, token);
        }
    }
    private static async Task Send(HttpClient http, string version, HttpMethod method, string? body)
    {
        using var request = new HttpRequestMessage(method, CleanupService.Endpoint(CleanupGateway.Vercel))
        { Version = Version.Parse(version), VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        using var response = await http.SendAsync(request);
    }
    private static int Number(string[] args, string name, int fallback)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out var value) ? value : fallback;
    }
    private static double Quantile(List<double> values, double q)
    {
        if (values.Count == 0) return double.NaN;
        var sorted = values.Order().ToArray();
        return sorted[Math.Min(sorted.Length - 1, (int)Math.Floor(q * sorted.Length))];
    }
    private static object Summary(List<double> values) => new
    { count = values.Count, p50 = Quantile(values, .5), p75 = Quantile(values, .75), p90 = Quantile(values, .9), p95 = Quantile(values, .95), max = values.DefaultIfEmpty(double.NaN).Max() };
    private static string Stats(List<double> values) =>
        $"n {values.Count} p50 {Quantile(values, .5):F0} p75 {Quantile(values, .75):F0} p90 {Quantile(values, .9):F0} p95 {Quantile(values, .95):F0} max {values.DefaultIfEmpty(double.NaN).Max():F0}";
}
