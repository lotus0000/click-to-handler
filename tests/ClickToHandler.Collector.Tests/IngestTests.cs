using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ClickToHandler.Collector.Store;
using ClickToHandler.Collector.Tests.Support;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using SpanKind = OpenTelemetry.Proto.Trace.V1.Span.Types.SpanKind;

namespace ClickToHandler.Collector.Tests;

public class IngestTests
{
    private static ExportTraceServiceRequest OneSpan(int trace = 1) =>
        TestOtlp.Request("api", "Microsoft.AspNetCore", [TestOtlp.Span(TestOtlp.TraceId(trace), TestOtlp.SpanId(1), null, "GET /ping", SpanKind.Server, 0, 5, ("http.route", "/ping"))]);

    [Fact]
    public async Task Protobuf_is_stored_and_answered_in_protobuf()
    {
        await using var host = await CollectorHost.StartAsync();

        using var response = await TestOtlp.PostAsync(host.Client, OneSpan());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/x-protobuf", response.Content.Headers.ContentType?.MediaType);
        ExportTraceServiceResponse.Parser.ParseFrom(await response.Content.ReadAsByteArrayAsync());
        var spans = await host.Client.GetFromJsonAsync<List<SpanRecord>>($"api/traces/{TestOtlp.TraceId(1)}/spans");
        var span = Assert.Single(spans!);
        Assert.Equal("server", span.Kind);
        Assert.Equal("api", span.Service);
        Assert.Equal("/ping", span.Attributes["http.route"]?.ToString());
        Assert.Equal(TestOtlp.Epoch + 5_000_000, span.EndUnixNano);
    }

    [Fact]
    public async Task Timestamps_are_strings_in_json()
    {
        await using var host = await CollectorHost.StartAsync();
        (await TestOtlp.PostAsync(host.Client, OneSpan())).Dispose();

        var json = await host.Client.GetStringAsync($"api/traces/{TestOtlp.TraceId(1)}/spans");

        Assert.Contains($"\"startUnixNano\":\"{TestOtlp.Epoch}\"", json);
    }

    [Fact]
    public async Task Browser_json_is_stored_and_answered_in_json()
    {
        await using var host = await CollectorHost.StartAsync();
        var fixture = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures/otlp/js-export.json"));

        using var response = await host.Client.PostAsync("v1/traces", new StringContent(fixture, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{}", await response.Content.ReadAsStringAsync());
        var spans = await host.Client.GetFromJsonAsync<List<SpanRecord>>("api/traces/4bf92f3577b34da6a3ce929d0e0e4736/spans");
        Assert.Equal(2, spans!.Count);
        Assert.Equal("00f067aa0ba902b7", spans.Single(s => s.Kind == "client").ParentSpanId);
        Assert.Equal("sample-web", spans[0].Service);
    }

    [Fact]
    public async Task Gzip_bodies_are_accepted()
    {
        await using var host = await CollectorHost.StartAsync();
        using var compressed = new MemoryStream();
        await using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(OneSpan().ToByteArray());
        using var content = new ByteArrayContent(compressed.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        content.Headers.ContentEncoding.Add("gzip");

        using var response = await host.Client.PostAsync("v1/traces", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(await host.Client.GetFromJsonAsync<List<SpanRecord>>($"api/traces/{TestOtlp.TraceId(1)}/spans"));
    }

    [Fact]
    public async Task A_gzip_bomb_is_rejected_with_413()
    {
        await using var host = await CollectorHost.StartAsync();
        using var compressed = new MemoryStream();
        await using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            for (var i = 0; i < 20; i++) gzip.Write(new byte[1024 * 1024]);
        using var content = new ByteArrayContent(compressed.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        content.Headers.ContentEncoding.Add("gzip");

        using var response = await host.Client.PostAsync("v1/traces", content);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Theory]
    [InlineData("application/x-protobuf", "not protobuf at all \u0001\u0002")]
    [InlineData("application/json", "{ not json")]
    [InlineData("application/json", """{"resourceSpans":[{"scopeSpans":[{"spans":[{"traceId":"zz"}]}]}]}""")]
    public async Task Malformed_bodies_get_400(string contentType, string body)
    {
        await using var host = await CollectorHost.StartAsync();

        using var response = await host.Client.PostAsync("v1/traces", new StringContent(body, Encoding.UTF8, contentType));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Other_content_types_get_415()
    {
        await using var host = await CollectorHost.StartAsync();

        using var response = await host.Client.PostAsync("v1/traces", new StringContent("x", Encoding.UTF8, "text/plain"));

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Theory]
    [InlineData("http://localhost:5173", true)]
    [InlineData("http://evil.example", false)]
    public async Task Browsers_may_post_only_from_allowed_origins(string origin, bool allowed)
    {
        await using var host = await CollectorHost.StartAsync();
        using var preflight = new HttpRequestMessage(HttpMethod.Options, "v1/traces");
        preflight.Headers.Add("Origin", origin);
        preflight.Headers.Add("Access-Control-Request-Method", "POST");
        preflight.Headers.Add("Access-Control-Request-Headers", "content-type");

        using var response = await host.Client.SendAsync(preflight);

        Assert.Equal(allowed, response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task A_2000_level_span_chain_can_be_fetched()
    {
        await using var host = await CollectorHost.StartAsync();
        var trace = TestOtlp.TraceId(42);
        var chain = Enumerable.Range(1, 2000).Select(i => TestOtlp.Span(trace, TestOtlp.SpanId(i), i == 1 ? null : TestOtlp.SpanId(i - 1), $"s{i}", SpanKind.Internal, i, 3000));
        (await TestOtlp.PostAsync(host.Client, TestOtlp.Request("api", "s", chain))).Dispose();

        using var response = await host.Client.GetAsync($"api/traces/{trace}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"s2000\"", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Invalid_utf8_bytes_in_json_name_are_replaced_with_fffd()
    {
        await using var host = await CollectorHost.StartAsync();
        var prefix = Encoding.UTF8.GetBytes("""{"resourceSpans":[{"scopeSpans":[{"spans":[{"traceId":"0af7651916cd43dd8448eb211c80319c","spanId":"b7ad6b7169203331","name":"a""");
        var suffix = Encoding.UTF8.GetBytes("""b"}]}]}]}""");
        var payload = new byte[prefix.Length + 1 + suffix.Length];
        Buffer.BlockCopy(prefix, 0, payload, 0, prefix.Length);
        payload[prefix.Length] = 0xFF;
        Buffer.BlockCopy(suffix, 0, payload, prefix.Length + 1, suffix.Length);
        using var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var response = await host.Client.PostAsync("v1/traces", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var spans = await host.Client.GetFromJsonAsync<List<SpanRecord>>("api/traces/0af7651916cd43dd8448eb211c80319c/spans");
        Assert.Equal("a\uFFFDb", Assert.Single(spans!).Name);
    }

    [Theory]
    [InlineData("""{"resourceSpans":[{"scopeSpans":[{"spans":[{"traceId":"0af7651916cd43dd8448eb211c80319c","spanId":"b7ad6b7169203331","attributes":[{"key":"k","value":{"doubleValue":1e400}}]}]}]}""")]
    [InlineData("""{"resourceSpans":[{"scopeSpans":[{"spans":[{"traceId":"0af7651916cd43dd8448eb211c80319c","spanId":"b7ad6b7169203331","name":"a","name":"b"}]}]}]}""")]
    public async Task Out_of_range_double_and_duplicate_keys_in_json_get_400(string json)
    {
        await using var host = await CollectorHost.StartAsync();

        using var response = await host.Client.PostAsync("v1/traces", new StringContent(json, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Scientific_notation_integer_timestamps_in_json_are_accepted()
    {
        await using var host = await CollectorHost.StartAsync();
        const string json = """{"resourceSpans":[{"scopeSpans":[{"spans":[{"traceId":"0af7651916cd43dd8448eb211c80319c","spanId":"b7ad6b7169203331","name":"sci","startTimeUnixNano":1.7e18,"endTimeUnixNano":1.7e18}]}]}]}""";

        using var response = await host.Client.PostAsync("v1/traces", new StringContent(json, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var spans = await host.Client.GetFromJsonAsync<List<SpanRecord>>("api/traces/0af7651916cd43dd8448eb211c80319c/spans");
        Assert.Equal(1_700_000_000_000_000_000UL, Assert.Single(spans!).StartUnixNano);
    }

    [Fact]
    public async Task Non_finite_doubles_in_protobuf_attributes_and_arrays_are_stored_as_text_and_trace_api_succeeds()
    {
        await using var host = await CollectorHost.StartAsync();
        var trace = TestOtlp.TraceId(77);
        var span = TestOtlp.Span(trace, TestOtlp.SpanId(1), null, "calc", SpanKind.Server, 0, 5);
        span.Attributes.Add(new KeyValue { Key = "nan", Value = new AnyValue { DoubleValue = double.NaN } });
        span.Attributes.Add(new KeyValue { Key = "inf", Value = new AnyValue { DoubleValue = double.PositiveInfinity } });
        span.Attributes.Add(new KeyValue { Key = "ninf", Value = new AnyValue { DoubleValue = double.NegativeInfinity } });
        span.Attributes.Add(new KeyValue { Key = "ok", Value = new AnyValue { DoubleValue = 1.5 } });
        span.Attributes.Add(new KeyValue
        {
            Key = "arr",
            Value = new AnyValue
            {
                ArrayValue = new ArrayValue
                {
                    Values =
                    {
                        new AnyValue { DoubleValue = double.NaN },
                        new AnyValue { DoubleValue = double.PositiveInfinity },
                        new AnyValue { DoubleValue = double.NegativeInfinity },
                        new AnyValue { DoubleValue = 2.5 },
                    },
                },
            },
        });
        (await TestOtlp.PostAsync(host.Client, TestOtlp.Request("api", "s", [span]))).Dispose();

        using var response = await host.Client.GetAsync($"api/traces/{trace}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var doc = await response.Content.ReadFromJsonAsync<JsonElement>();
        var attrs = doc.GetProperty("roots")[0].GetProperty("span").GetProperty("attributes");
        Assert.Equal("NaN", attrs.GetProperty("nan").GetString());
        Assert.Equal("Infinity", attrs.GetProperty("inf").GetString());
        Assert.Equal("-Infinity", attrs.GetProperty("ninf").GetString());
        Assert.Equal(1.5, attrs.GetProperty("ok").GetDouble());
        var arr = attrs.GetProperty("arr");
        Assert.Equal("NaN", arr[0].GetString());
        Assert.Equal("Infinity", arr[1].GetString());
        Assert.Equal("-Infinity", arr[2].GetString());
        Assert.Equal(2.5, arr[3].GetDouble());
    }

    [Fact]
    public async Task A_5000_level_chain_returns_an_error_status_and_keeps_the_collector_alive()
    {
        await using var host = await CollectorHost.StartAsync("--ClickToHandler:MaxSpansPerTrace=5000");
        var trace = TestOtlp.TraceId(5000);
        var chain = Enumerable.Range(1, 5000).Select(i =>
            TestOtlp.Span(trace, TestOtlp.SpanId(i), i == 1 ? null : TestOtlp.SpanId(i - 1), $"s{i}", SpanKind.Internal, i, 6000));
        (await TestOtlp.PostAsync(host.Client, TestOtlp.Request("api", "s", chain))).Dispose();

        using var response = await host.Client.GetAsync($"api/traces/{trace}");
        Assert.False(response.IsSuccessStatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("This trace is nested more than 2,000 levels deep and cannot be shown.", problem.GetProperty("detail").GetString());

        using var next = await host.Client.GetAsync("api/info");
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
    }
}
