using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Truman.Diagnostics.Metrics;

namespace Truman.Diagnostics.Tests.Metrics;

public sealed class SentryMetricsExporterTests : IAsyncLifetime
{
    private readonly ConcurrentQueue<SentryMetric> _metrics = new();
    private readonly FakeLogger<SentryMetricsExporter> _logger = new();
    private readonly Meter _meter = new("Truman.Tests", "1.0", [new("meter.tag", "meter"), new("meter.null", null)]);
    private IDisposable? _sentry;
    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        _sentry = SentrySdk.Init(options =>
        {
            options.Dsn = "https://key@sentry.invalid/1";
            options.AutoSessionTracking = false;
            options.SetBeforeSendMetric(metric =>
            {
                if (metric.Name.StartsWith("test.", StringComparison.Ordinal))
                {
                    _metrics.Enqueue(metric);
                }

                return null;
            });
        });

        _host = new HostBuilder()
            .ConfigureServices(services => services.AddSingleton<ILogger<SentryMetricsExporter>>(_logger))
            .AddSentryMetricsExporter()
            .Build();
        await _host.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host!.StopAsync();
        _host.Dispose();
        _meter.Dispose();
        _sentry!.Dispose();
    }

    [Fact]
    public void A_counter_is_sent_with_its_tags()
    {
        var counter = _meter.CreateCounter<int>("test.counter", null, null, [new("instrument.tag", "instrument"), new("instrument.null", null)]);

        counter.Add(3, new("call.tag", "call"), new("call.null", null));

        var metric = Assert.Single(_metrics);
        Assert.Equal(SentryMetricType.Counter, metric.Type);
        Assert.True(metric.TryGetValue<int>(out var value));
        Assert.Equal(3, value);
        AssertAttribute(metric, "meter.tag", "meter");
        AssertAttribute(metric, "instrument.tag", "instrument");
        AssertAttribute(metric, "call.tag", "call");
        Assert.False(metric.TryGetAttribute<object>("meter.null", out _));
        Assert.False(metric.TryGetAttribute<object>("instrument.null", out _));
        Assert.False(metric.TryGetAttribute<object>("call.null", out _));
    }

    [Fact]
    public void A_gauge_is_sent_with_its_unit()
    {
        _meter.CreateGauge<long>("test.gauge", "By").Record(42);

        var metric = Assert.Single(_metrics);
        Assert.Equal(SentryMetricType.Gauge, metric.Type);
        Assert.Equal("byte", metric.Unit);
        Assert.True(metric.TryGetValue<long>(out var value));
        Assert.Equal(42, value);
    }

    [Fact]
    public void A_histogram_is_sent_as_a_distribution_with_its_unit()
    {
        _meter.CreateHistogram<double>("test.histogram", "s").Record(1.5);

        var metric = Assert.Single(_metrics);
        Assert.Equal(SentryMetricType.Distribution, metric.Type);
        Assert.Equal("second", metric.Unit);
        Assert.True(metric.TryGetValue<double>(out var value));
        Assert.Equal(1.5, value);
    }

    [Fact]
    public void An_unsupported_instrument_is_logged_and_not_sent()
    {
        new UnsupportedInstrument(_meter).Record(1);

        Assert.Empty(_metrics);
        Assert.Contains(_logger.Collector.GetSnapshot(), record =>
            record.Level == LogLevel.Error && record.Message.Contains(nameof(UnsupportedInstrument)));
    }

    [Fact]
    public async Task Nothing_is_sent_once_the_host_has_stopped()
    {
        var counter = _meter.CreateCounter<int>("test.counter");
        await _host!.StopAsync(TestContext.Current.CancellationToken);

        counter.Add(1);

        Assert.Empty(_metrics);
    }

    private static void AssertAttribute(SentryMetric metric, string key, string expected)
    {
        Assert.True(metric.TryGetAttribute<string>(key, out var actual));
        Assert.Equal(expected, actual);
    }

    private sealed class UnsupportedInstrument : Instrument<int>
    {
        public UnsupportedInstrument(Meter meter) : base(meter, "test.unsupported", null, null) => Publish();

        public void Record(int value) => RecordMeasurement(value);
    }
}
