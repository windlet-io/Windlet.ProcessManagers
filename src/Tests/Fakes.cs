using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Windlet.ProcessManagers.MarketPm;

namespace Tests;

internal sealed record Seen(string Method, string Url, Dictionary<string, string> Headers, string? Body);

/// <summary>Windlet.Api as market-pm sees it: the board it answers and every request it took.</summary>
internal sealed class FakeWire : HttpMessageHandler
{
    public ConcurrentQueue<Seen> Requests { get; } = [];
    public string Board { get; set; } = "{}";
    /// <summary>The boards the next reads answer, in turn, before <see cref="Board"/>.</summary>
    public ConcurrentQueue<string> NextBoards { get; } = [];
    public HttpStatusCode BoardStatus { get; set; } = HttpStatusCode.OK;
    public HttpStatusCode CommandStatus { get; set; } = HttpStatusCode.Created;
    /// <summary>A command of this schema is never answered: the API waiting on the market for an event that never comes.</summary>
    public string? Hangs { get; set; }

    public int Reads => Requests.Count(r => r.Method == "GET");

    /// <summary>The commands it took, as sent: each envelope's data schema and time.</summary>
    public IReadOnlyList<(string Schema, DateTime Time)> Commands => Requests.Where(r => r.Method == "POST").Select(r => JsonNode.Parse(r.Body!)!)
        .Select(e => (e["dataschema"]!.GetValue<string>().Split('/')[0], DateTime.Parse(e["time"]!.GetValue<string>()).ToUniversalTime())).ToList();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));
        var response = request.Method == HttpMethod.Get
            ? new HttpResponseMessage(BoardStatus) { Content = new StringContent(NextBoards.TryDequeue(out var next) ? next : Board, Encoding.UTF8, "application/json") }
            : new HttpResponseMessage(CommandStatus) { Content = new StringContent("""{"id":"o-1"}""", Encoding.UTF8, "application/json") };
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        Requests.Enqueue(new Seen(request.Method.Method, request.RequestUri!.ToString(), headers, body));
        if (Hangs is { } schema && body is not null && JsonNode.Parse(body)?["dataschema"]?.GetValue<string>() == $"{schema}/1.0")
            await Task.Delay(Timeout.Infinite, ct);
        return response;
    }
}

internal sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

/// <summary>A live subscription as the test drives it: what it raises is delivered; it drops when told, or on its first subscription.</summary>
internal class FakeFeed<T>
{
    private Channel<T> _signals = Channel.CreateUnbounded<T>();
    private int _subscriptions;
    public bool DropFirst { get; init; }
    public int Subscriptions => Volatile.Read(ref _subscriptions);

    public void Raise(T signal) => _signals.Writer.TryWrite(signal);

    /// <summary>The current subscription drops; the next one starts empty.</summary>
    public void Drop()
    {
        var dropped = _signals;
        _signals = Channel.CreateUnbounded<T>();
        dropped.Writer.TryComplete(new IOException("the connection went away"));
    }

    public async IAsyncEnumerable<T> SubscribeAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (Interlocked.Increment(ref _subscriptions) == 1 && DropFirst) throw new IOException("the connection went away");
        await foreach (var signal in _signals.Reader.ReadAllAsync(ct)) yield return signal;
    }
}

internal sealed class FakeEvents : FakeFeed<MarketSignal>, IMarketEvents;

internal sealed class FakeReadings : FakeFeed<ReadingSignal>, IReadings;

/// <summary>What was logged, formatted.</summary>
internal sealed class Logs<T> : ILogger<T>
{
    public ConcurrentQueue<string> Lines { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Lines.Enqueue(formatter(state, exception));
}
