using System.Text;
using System.Text.Json;

namespace LocalWhisper.Streaming;

internal sealed record StreamingEvent(string? Text = null, bool Completed = false, bool Transcript = false);

internal interface IStreamingProtocol
{
    string Model { get; }
    int FrameBytes { get; }
    decimal PricePerHour { get; }
    Task ConnectAsync(IStreamingTransport transport, CancellationToken token);
    Task CompleteInputAsync(IStreamingTransport transport, CancellationToken token);
    StreamingEvent Read(JsonDocument message);
    // Provisional transcript so far. Only providers whose events can be assembled reliably expose it.
    string? Interim => null;
    event Action<string>? InterimChanged { add { } remove { } }
}

internal sealed class GrokStreamingProtocol(string key, IReadOnlyList<string> dictionary) : IStreamingProtocol
{
    private readonly List<string> finals = [];
    public string Model => XaiTranscription.Model;
    public int FrameBytes => 3200;
    public decimal PricePerHour => 0.20m;
    public async Task ConnectAsync(IStreamingTransport transport, CancellationToken token)
    {
        await transport.ConnectAsync(XaiTranscription.StreamingUri(dictionary),
            new Dictionary<string, string> { ["Authorization"] = "Bearer " + key }, [], token).ConfigureAwait(false);
        using var created = await transport.ReceiveAsync(token).ConfigureAwait(false);
        if (StreamingJson.Type(created) == "error") throw new HttpRequestException("Grok rejected the streaming session: " + StreamingJson.ErrorDetail(created, key));
        if (StreamingJson.Type(created) != "transcript.created") throw new InvalidDataException("Grok did not start the streaming transcription session.");
    }
    public Task CompleteInputAsync(IStreamingTransport transport, CancellationToken token) =>
        transport.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "audio.done" }), true, token);
    public StreamingEvent Read(JsonDocument message)
    {
        var type = StreamingJson.Type(message);
        if (type == "error") throw new HttpRequestException("Grok streaming transcription failed: " + StreamingJson.ErrorDetail(message, key));
        var text = StreamingJson.Text(message, "text");
        if (type == "transcript.partial" && message.RootElement.TryGetProperty("is_final", out var final) && final.ValueKind == JsonValueKind.True)
        {
            if (!string.IsNullOrWhiteSpace(text)) finals.Add(text.Trim());
            return new(Transcript: !string.IsNullOrWhiteSpace(text));
        }
        if (type != "transcript.done") return new(Transcript: type == "transcript.partial" && !string.IsNullOrWhiteSpace(text));
        if (!string.IsNullOrWhiteSpace(text)) finals.Add(text.Trim());
        return new(string.Join(" ", finals), Completed: true, Transcript: true);
    }
}

internal sealed class GatewayStreamingProtocol(string key) : IStreamingProtocol
{
    public const string ModelId = "microsoft/mai-transcribe-2-streaming";
    public string Model => ModelId;
    public int FrameBytes => 1280;
    public decimal PricePerHour => 0.54m;
    public async Task ConnectAsync(IStreamingTransport transport, CancellationToken token)
    {
        await transport.ConnectAsync(new Uri("wss://ai-gateway.vercel.sh/v4/ai/transcription-model?ai-model-id=" + Uri.EscapeDataString(Model)),
            new Dictionary<string, string>(), ["ai-gateway-transcription.v1", "ai-gateway-auth." + key], token).ConfigureAwait(false);
        await transport.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "transcription-stream.start", inputAudioFormat = new { type = "audio/pcm", rate = 16000 }
        }), true, token).ConfigureAwait(false);
    }
    public Task CompleteInputAsync(IStreamingTransport transport, CancellationToken token) =>
        transport.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "transcription-stream.audio-done" }), true, token);
    public StreamingEvent Read(JsonDocument message)
    {
        var type = StreamingJson.Type(message);
        if (type == "error") throw new HttpRequestException("Vercel AI Gateway streaming failed: " + StreamingJson.ErrorDetail(message, key));
        if (type == "finish")
        {
            var text = StreamingJson.Text(message, "text") ?? throw new InvalidDataException("Vercel AI Gateway returned no completed transcript.");
            return new(text, Completed: true, Transcript: true);
        }
        var transcript = type is "transcript-partial" or "transcript-final" or "transcript-delta";
        var piece = transcript ? StreamingJson.Text(message, type == "transcript-delta" ? "delta" : "text") : null;
        if (piece is not null) Track(type!, piece);
        return new(Transcript: !string.IsNullOrWhiteSpace(piece));
    }
    private readonly object gate = new();
    private readonly List<string> deltas = [], finals = [];
    private string partial = "", interim = "";
    public event Action<string>? InterimChanged;
    public string? Interim { get { lock (gate) return interim.Length == 0 ? null : interim; } }
    // Deltas are finalized and append-only; a partial replaces the previous one and follows the latest delta.
    // Finals describe the same words as deltas, so they are only used when no delta arrived.
    private void Track(string type, string text)
    {
        string next;
        lock (gate)
        {
            if (type == "transcript-delta") { deltas.Add(text); partial = ""; }
            else if (type == "transcript-final") { finals.Add(text); partial = ""; }
            else partial = text;
            // Deltas and partials carry their own spacing (" really", ","); finals are whole segments.
            next = (deltas.Count > 0 ? string.Concat(deltas) + partial : Join([.. finals, partial])).Trim();
            if (next == interim) return;
            interim = next;
        }
        // A listener must never break the transcript it is listening to.
        try { InterimChanged?.Invoke(next); }
        catch (Exception ex) { EngineLog.Error("Interim transcript listener", ex); }
    }
    private static string Join(IEnumerable<string> parts)
    {
        var text = new StringBuilder();
        foreach (var part in parts)
        {
            if (part.Length == 0) continue;
            if (text.Length > 0 && !char.IsWhiteSpace(text[^1]) && !char.IsWhiteSpace(part[0])) text.Append(' ');
            text.Append(part);
        }
        return text.ToString();
    }
}

internal static class StreamingJson
{
    internal static string? Type(JsonDocument message) => Text(message, "type");
    internal static string? Text(JsonDocument message, string name) =>
        message.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    // Provider error payload for the History fallback reason: credential redacted, one line, bounded.
    internal static string ErrorDetail(JsonDocument message, string secret)
    {
        var root = message.RootElement;
        var raw = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error) ? error : root;
        var text = raw.ValueKind == JsonValueKind.String ? raw.GetString() ?? "" : raw.GetRawText();
        text = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (!string.IsNullOrEmpty(secret)) text = text.Replace(secret, "[redacted]").Replace(Uri.EscapeDataString(secret), "[redacted]");
        return text.Length == 0 ? "no error detail" : text.Length > 300 ? text[..300] + "…" : text;
    }
}
