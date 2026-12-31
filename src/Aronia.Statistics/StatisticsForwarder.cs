using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Aronia.AspNetCore;

namespace Aronia.Statistics;

/// <summary>
/// Counting on a host that serves the site alone (<c>Aronia:Roles=site</c>), which writes nothing: events are sent on to the
/// CMS in batches, as the front ends' collector does (docs/spec/07-frontend.md#statistics). What can't be sent is dropped and
/// never tried again: the numbers may be low, a page is never late.
/// </summary>
internal sealed partial class StatisticsForwarder : BackgroundService, IStatisticsCollector
{
    /// <summary>The most events that wait.</summary>
    public const int MaxWaiting = 1000;

    public static readonly TimeSpan SendEvery = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan PauseWhenRefused = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan WarnEvery = TimeSpan.FromMinutes(10);

    private readonly StatisticsState _state;
    private readonly TimeProvider _clock;
    private readonly ILogger<StatisticsForwarder> _logger;
    private readonly HttpClient _http;
    private readonly Uri _url;
    private readonly Lock _lock = new();
    private readonly Queue<StatisticsEvent> _waiting = new();
    private readonly SemaphoreSlim _full = new(0, 1);
    private readonly SemaphoreSlim _sending = new(1, 1);
    private long? _refused;
    private long? _warned;

    public StatisticsForwarder(StatisticsState state, TimeProvider clock, ILogger<StatisticsForwarder> logger)
    {
        (_state, _clock, _logger) = (state, clock, logger);
        var forward = state.Options.Forward;
        _url = new Uri(new Uri(forward.Url!), StatisticsEndpoints.CollectPath);
        // The address is this host's own configuration; a redirect would take the token somewhere else.
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = Timeout };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", forward.Token);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A count is never worth a page: whatever is wrong with one, it is dropped.")]
    public void Add(StatisticsEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var outcome = StatisticsMetrics.Outcome.Dropped;
        try
        {
            if (!_state.Counts(e.Type))
            {
                outcome = StatisticsMetrics.Outcome.Filtered;
            }
            // The CMS refuses a whole batch for one event it can't read, so one it couldn't isn't put in it.
            else if ((e.Type != StatisticsEventType.Fetch || KnownBots.LooksAutomated(e.UserAgent)) && StatisticsEventJson.Read(StatisticsEventJson.Write(e), browser: false, out _) is not null)
            {
                lock (_lock)
                {
                    if (_waiting.Count < MaxWaiting)
                    {
                        _waiting.Enqueue(e);
                        if (_waiting.Count == StatisticsEventJson.MaxEvents && _full.CurrentCount == 0)
                        {
                            _full.Release();
                        }
                        return;
                    }
                }
                outcome = StatisticsMetrics.Outcome.Overflow;
            }
        }
        catch (Exception)
        {
        }
        StatisticsMetrics.Record(e.Type, outcome);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                await _full.WaitAsync(SendEvery, stoppingToken).ConfigureAwait(false);
                await FlushAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        await FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends what waits, a batch at a time, until it is sent or a batch isn't taken. Never throws.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Whatever kept a batch from the CMS, it is dropped.")]
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _sending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            while (Take() is { Count: > 0 } batch)
            {
                string? failure = null;
                try
                {
                    if (!await _state.IsOnAsync(cancellationToken).ConfigureAwait(false))
                    {
                        Record(batch, StatisticsMetrics.Outcome.Filtered);
                        continue;
                    }
                    if (_refused is { } refused && _clock.GetElapsedTime(refused) < PauseWhenRefused)
                    {
                        Record(batch, StatisticsMetrics.Outcome.Dropped);
                        continue;
                    }
                    using var content = new StringContent($$"""{"events":[{{string.Join(',', batch.Select(b => b.Json))}}]}""", Encoding.UTF8, "application/json");
                    using var response = await _http.PostAsync(_url, content, cancellationToken).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.NoContent)
                    {
                        _refused = null;
                        Record(batch, StatisticsMetrics.Outcome.Forwarded);
                        continue;
                    }
                    failure = $"status {(int)response.StatusCode}";
                    if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    {
                        _refused = _clock.GetTimestamp();
                    }
                }
                catch (Exception ex)
                {
                    failure = StatisticsState.Name(ex);
                }
                Record(batch, StatisticsMetrics.Outcome.Dropped);
                Warn(failure);
                return;
            }
        }
        finally
        {
            _sending.Release();
        }
    }

    /// <summary>The next batch: as many events as one request takes, by number and by size.</summary>
    private List<(StatisticsEventType Type, string Json)> Take()
    {
        var batch = new List<(StatisticsEventType, string)>();
        var size = 64;
        lock (_lock)
        {
            while (batch.Count < StatisticsEventJson.MaxEvents && _waiting.TryPeek(out var next))
            {
                JsonObject json = StatisticsEventJson.Write(next);
                var text = json.ToJsonString();
                size += Encoding.UTF8.GetByteCount(text) + 1;
                if (size > StatisticsEventJson.MaxBytes)
                {
                    break;
                }
                batch.Add((next.Type, text));
                _waiting.Dequeue();
            }
        }
        return batch;
    }

    private static void Record(List<(StatisticsEventType Type, string Json)> batch, string outcome)
    {
        foreach (var type in batch.GroupBy(b => b.Type))
        {
            StatisticsMetrics.Record(type.Key, outcome, type.Count());
        }
    }

    private void Warn(string failure)
    {
        if (_warned is not { } warned || _clock.GetElapsedTime(warned) >= WarnEvery)
        {
            _warned = _clock.GetTimestamp();
            LogNotSent(_logger, failure);
        }
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The CMS didn't take this site's statistics ({Failure}); they are dropped, and pages are served as before. Check Aronia:Statistics:Forward (this is said at most once in ten minutes)")]
    private static partial void LogNotSent(ILogger logger, string failure);
}
