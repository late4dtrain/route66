using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.AzureServiceBus;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Operations;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.Diagnostics.HealthChecks;

// All three processes share a Docker network namespace containing only loopback.
const string Grafana = "http://127.0.0.1:3000/api/";
const string Prometheus = "http://127.0.0.1:9090/api/v1/";
const string Alarm = "Route66PersistentReceiveFailure";
var extended = args is ["extended"];
var stage = "startup";
var timings = new ConcurrentDictionary<string, long>();
var faultClock = new Stopwatch();
var recoveryClock = new Stopwatch();
void Mark(string name, Stopwatch clock)
{
    if (clock.IsRunning) timings.TryAdd(name, (long)Math.Ceiling(clock.Elapsed.TotalMilliseconds));
}

try
{
    var builder = WebApplication.CreateSlimBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:8080");
    var processor = new Processor();
    var handler = new Handler();
    builder.Services.AddSingleton<IEventHandler<Notice>>(handler);
    builder.Services.AddRoute66(_ => { });
    builder.Services.AddSingleton<IReceiverProbe>(processor.CreateReceiver);
    builder.Services.AddRoute66Operations("local", options =>
    {
        options.UnnamedReceiver("orders", processor.EntityPath);
        if (extended) return;
        options.PollInterval = TimeSpan.FromMilliseconds(250);
        options.ProbeTimeout = TimeSpan.FromMilliseconds(200);
        options.JitterFraction = 0;
        options.ReceiveFailureDuration = options.RecoveryGrace = TimeSpan.FromMilliseconds(500);
    });

    await using var app = builder.Build();
    var services = app.Services;
    var monitor = services.GetRequiredService<IOperationsMonitor>();
    var checks = services.GetRequiredService<HealthCheckService>();
    var loop = (ServiceBusReceiveLoop)services.GetRequiredService<IReceiverProbe>();
    using var gauges = new ReceiverGauges(services.GetRequiredService<Route66Metrics>().Meter, value =>
    {
        if (value == 1) Mark("faultScrapedMs", faultClock);
        if (value == 0) Mark("clearScrapedMs", recoveryClock);
    });
    app.MapGet("/metrics", gauges.Scrape);

    // Accept Prometheus notifications locally, without forwarding or retaining the alert body.
    var firing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var resolved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    app.MapPost("/api/v2/alerts", (JsonElement[] alerts) =>
    {
        foreach (var alert in alerts)
        {
            var labels = alert.GetProperty("labels");
            if (labels.GetProperty("alertname").GetString() != Alarm ||
                labels.GetProperty("route66_owner").GetString() != "local" ||
                labels.GetProperty("route66_component").GetString() != "orders" ||
                labels.GetProperty("team").GetString() != "messaging") continue;
            if (alert.GetProperty("endsAt").GetDateTimeOffset() > DateTimeOffset.UtcNow && faultClock.IsRunning)
            {
                Mark("notificationMs", faultClock);
                firing.TrySetResult();
            }
            else if (firing.Task.IsCompleted && recoveryClock.IsRunning)
            {
                Mark("resolutionMs", recoveryClock);
                resolved.TrySetResult();
            }
        }
        return Results.Ok();
    });

    await loop.StartAsync();
    await app.StartAsync();
    using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(4)
    };
    async Task<JsonElement> GetAsync(string url) =>
        await client.GetFromJsonAsync<JsonElement>(url);

    async Task WaitAsync(int seconds, Func<Task<bool>> test)
    {
        var elapsed = Stopwatch.StartNew();
        do
        {
            try
            {
                if (await test()) return;
            }
            // The disposable services start independently and may initially return 503 or refuse a connection.
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }
            await Task.Delay(250);
        }
        while (elapsed.Elapsed < TimeSpan.FromSeconds(seconds));
        throw new TimeoutException();
    }

    string active = "", fault = "";
    stage = "dashboard";
    await WaitAsync(100, async () =>
    {
        var response = await GetAsync(Grafana + "dashboards/uid/route66-operations");
        var panel = response.GetProperty("dashboard").GetProperty("panels").EnumerateArray()
            .Single(p => p.GetProperty("id").GetInt32() == 2);
        if (panel.GetProperty("datasource").GetProperty("uid").GetString() != "local") return false;
        var queries = panel.GetProperty("targets");
        active = queries[0].GetProperty("expr").GetString()!;
        fault = queries[1].GetProperty("expr").GetString()!;
        return active != fault;
    });

    async Task<bool> SampleAsync(string expression, string expected)
    {
        var query = await GetAsync(Grafana + "datasources/proxy/uid/local/api/v1/query?query=" +
            Uri.EscapeDataString(expression));
        var results = query.GetProperty("data").GetProperty("result");
        if (results.GetArrayLength() != 1) return false;
        var metric = results[0].GetProperty("metric");
        return metric.GetProperty("route66_owner").GetString() == "local" &&
               metric.GetProperty("route66_component").GetString() == "orders" &&
               results[0].GetProperty("value")[1].GetString() == expected;
    }

    async Task<JsonElement?> RuleAsync()
    {
        var rules = await GetAsync(Prometheus + "rules?type=alert");
        var rule = rules.GetProperty("data").GetProperty("groups").EnumerateArray()
            .SelectMany(g => g.GetProperty("rules").EnumerateArray())
            .Single(r => r.GetProperty("name").GetString() == Alarm);
        return rule.GetProperty("health").GetString() == "ok" ? rule : null;
    }

    async Task<bool> HealthAsync(HealthStatus expected)
    {
        var report = await checks.CheckHealthAsync();
        return report.Entries["route66.live"].Status == HealthStatus.Healthy &&
               report.Entries["route66.ready"].Status == expected;
    }

    stage = "baseline";
    await WaitAsync(70, async () => await HealthAsync(HealthStatus.Healthy)
        && await SampleAsync(active, "1") && await SampleAsync(fault, "0")
        && (await RuleAsync())?.GetProperty("state").GetString() == "inactive");

    // Observe each layer independently. Waiting for the final notification before
    // polling would hide the scrape time and whether Prometheus missed an evaluation.
    async Task ObserveAsync(string name, Stopwatch clock, int timeout, Func<Task<bool>> check)
    {
        await WaitAsync(timeout, check);
        Mark(name, clock);
    }

    async Task<bool> DashboardAsync(string expected) =>
        await SampleAsync(fault, expected) && await SampleAsync(active, "1");

    stage = "inject";
    var injectedAt = DateTimeOffset.UtcNow;
    faultClock.Start();
    for (var i = 0; i < 3; i++) await processor.FailAsync();
    stage = "firing";
    var wait = extended ? 180 : 45; // Collect late observations. Python enforces the original 74 s and 149 s budgets.
    await Task.WhenAll(
        ObserveAsync("detectionMs", faultClock, wait, async () => await HealthAsync(HealthStatus.Unhealthy)
            && monitor.Get("orders")?.ReceivePath?.ConsecutiveErrors == 3),
        ObserveAsync("dashboardFaultMs", faultClock, wait, () => DashboardAsync("1")),
        ObserveAsync("ruleFiringMs", faultClock, wait, async () =>
        {
            if (await RuleAsync() is not { } rule) return false;
            var state = rule.GetProperty("state").GetString();
            if (state is not ("pending" or "firing")) return false;
            var alarm = rule.GetProperty("alerts").EnumerateArray().Single();
            // activeAt is Prometheus's logical evaluation time, which can lag wall time.
            var activeAt = alarm.GetProperty("activeAt").GetDateTimeOffset();
            timings.TryAdd("ruleActiveAtMs", (long)(activeAt - injectedAt).TotalMilliseconds);
            if (state == "pending") Mark("rulePendingMs", faultClock);
            if (state == "firing")
            {
                var evaluation = rule.GetProperty("lastEvaluation").GetDateTimeOffset();
                timings.TryAdd("firingEvaluationMs", (long)(evaluation - injectedAt).TotalMilliseconds);
            }
            return state == "firing";
        }),
        firing.Task.WaitAsync(TimeSpan.FromSeconds(wait)));
    if (!await HealthAsync(HealthStatus.Unhealthy) || !await DashboardAsync("1"))
        throw new InvalidOperationException();
    Mark("firingMs", faultClock);

    stage = "deliver";
    recoveryClock.Start();
    await processor.RecoverAsync();
    if (handler.Calls != 1) throw new InvalidOperationException();
    stage = "clearing";
    var clearWait = extended ? 215 : 45;
    DateTimeOffset? recovered = null;
    await Task.WhenAll(
        ObserveAsync("recoveryMs", recoveryClock, extended ? 20 : 10, async () =>
        {
            var snapshot = monitor.Get("orders");
            if (snapshot?.ReceivePath?.ConsecutiveErrors != 0 || !await HealthAsync(HealthStatus.Healthy))
                return false;
            recovered = snapshot.ObservedAt;
            return true;
        }),
        ObserveAsync("dashboardClearMs", recoveryClock, clearWait, () => DashboardAsync("0")),
        ObserveAsync("ruleInactiveMs", recoveryClock, clearWait,
            async () => (await RuleAsync())?.GetProperty("state").GetString() == "inactive"),
        resolved.Task.WaitAsync(TimeSpan.FromSeconds(clearWait)));
    if (!(monitor.Get("orders")?.ObservedAt > recovered) || !await HealthAsync(HealthStatus.Healthy) ||
        !await DashboardAsync("0") || handler.Calls != 1) throw new InvalidOperationException();
    Mark("clearedMs", recoveryClock);
    stage = "shutdown";
    await app.StopAsync();
    await loop.StopAsync();
    Console.WriteLine(JsonSerializer.Serialize(new { status = "passed", timings }));
    return 0;
}
catch (Exception)
{
    Console.WriteLine(JsonSerializer.Serialize(new { status = "failed", stage, timings }));
    return 1;
}

// Expose only this process's receiver gauges and their fixed, configured labels.
internal sealed class ReceiverGauges : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly StringBuilder _text = new();

    public ReceiverGauges(Meter meter, Action<double> observeFault)
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter == meter && instrument is ObservableGauge<double> &&
                instrument.Name.StartsWith("route66.receiver.", StringComparison.Ordinal))
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            if (instrument.Name == "route66.receiver.receive_fault") observeFault(value);
            _text.Append(instrument.Name.Replace('.', '_')).Append('{');
            foreach (var tag in tags)
                _text.Append(tag.Key.Replace('.', '_')).Append("=\"").Append(tag.Value).Append("\",");
            _text.Append("} ").AppendLine(value.ToString(CultureInfo.InvariantCulture));
        });
        _listener.Start();
    }

    public IResult Scrape()
    {
        lock (_text)
        {
            _text.Clear();
            _listener.RecordObservableInstruments();
            return Results.Text(_text.ToString(), "text/plain; version=0.0.4");
        }
    }

    public void Dispose() => _listener.Dispose();
}
