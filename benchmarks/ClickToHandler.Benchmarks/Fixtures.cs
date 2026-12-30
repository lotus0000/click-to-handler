using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using ClickToHandler.Collector;
using ClickToHandler.Collector.Store;
using Google.Protobuf;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Resource.V1;
using OpenTelemetry.Proto.Trace.V1;
using ProtoSpan = OpenTelemetry.Proto.Trace.V1.Span;
using SpanKind = OpenTelemetry.Proto.Trace.V1.Span.Types.SpanKind;

namespace ClickToHandler.Benchmarks;

internal static class Fixtures
{
    public const ulong Epoch = 1_735_689_600_000_000_000UL;

    public static string TraceIdHex(int n) => n.ToString("x32");
    public static string SpanIdHex(int n) => n.ToString("x16");

    public static ByteString TraceIdBytes(int n) => ByteString.CopyFrom(Convert.FromHexString(TraceIdHex(n)));
    public static ByteString SpanIdBytes(int n) => ByteString.CopyFrom(Convert.FromHexString(SpanIdHex(n)));

    public static KeyValue Kv(string k, object v) => new()
    {
        Key = k,
        Value = v switch
        {
            string s => new AnyValue { StringValue = s },
            long l => new AnyValue { IntValue = l },
            int i => new AnyValue { IntValue = i },
            bool b => new AnyValue { BoolValue = b },
            double d => new AnyValue { DoubleValue = d },
            _ => new AnyValue { StringValue = v.ToString() ?? "" },
        },
    };

    public static ProtoSpan MakeProtoSpan(
        int traceId, int spanId, int? parentId, string name, SpanKind kind,
        long startMs, long endMs, params (string Key, object Value)[] attrs)
    {
        var span = new ProtoSpan
        {
            TraceId = TraceIdBytes(traceId),
            SpanId = SpanIdBytes(spanId),
            ParentSpanId = parentId is { } p ? SpanIdBytes(p) : ByteString.Empty,
            Name = name,
            Kind = kind,
            StartTimeUnixNano = Epoch + (ulong)startMs * 1_000_000UL,
            EndTimeUnixNano = Epoch + (ulong)endMs * 1_000_000UL,
            Status = new Status { Code = Status.Types.StatusCode.Ok },
        };
        foreach (var (k, v) in attrs) span.Attributes.Add(Kv(k, v));
        return span;
    }

    public static ExportTraceServiceRequest WrapRequest(string service, string scope, IEnumerable<ProtoSpan> spans, params (string Key, object Value)[] resourceAttrs)
    {
        var resource = new Resource { Attributes = { Kv("service.name", service), Kv("click_to_handler.sampling", "click-to-handler") } };
        foreach (var (k, v) in resourceAttrs) resource.Attributes.Add(Kv(k, v));
        var scopeSpans = new ScopeSpans { Scope = new InstrumentationScope { Name = scope } };
        scopeSpans.Spans.AddRange(spans);
        return new ExportTraceServiceRequest
        {
            ResourceSpans = { new ResourceSpans { Resource = resource, ScopeSpans = { scopeSpans } } },
        };
    }

    /// <summary>The Create Order demo trace: interaction -> fetch -> server -> endpoint -> handler -> 3 DB ops (8 spans).</summary>
    public static ExportTraceServiceRequest DemoTraceRequest(int traceId = 1)
    {
        var browserSpans = new ScopeSpans
        {
            Scope = new InstrumentationScope { Name = "click-to-handler-web" },
            Spans =
            {
                MakeProtoSpan(traceId, 1, null, "interaction: Create Order", SpanKind.Internal, 0, 50,
                    ("click_to_handler.interaction.name", "Create Order"), ("click_to_handler.correlation", "explicit")),
                MakeProtoSpan(traceId, 2, 1, "POST /api/orders", SpanKind.Client, 1, 49,
                    ("http.request.method", "POST"), ("url.path", "/api/orders"), ("http.response.status_code", 201), ("click_to_handler.correlation", "explicit")),
            },
        };
        var apiSpans = new ScopeSpans
        {
            Scope = new InstrumentationScope { Name = "Microsoft.AspNetCore" },
            Spans =
            {
                MakeProtoSpan(traceId, 3, 2, "POST /api/orders", SpanKind.Server, 2, 47,
                    ("http.request.method", "POST"), ("http.route", "/api/orders"), ("http.response.status_code", 201)),
            },
        };
        var componentSpans = new ScopeSpans
        {
            Scope = new InstrumentationScope { Name = "ClickToHandler.Components" },
            Spans =
            {
                MakeProtoSpan(traceId, 4, 3, "endpoint HTTP: POST /api/orders", SpanKind.Internal, 3, 46,
                    ("click_to_handler.component", "endpoint"), ("click_to_handler.code.function", "MinimalApiSample.Orders.OrderEndpoints.CreateOrder"),
                    ("click_to_handler.code.mvid", "11111111-1111-1111-1111-111111111111"), ("click_to_handler.code.token", 100663300),
                    ("click_to_handler.code.assembly_path", "/app/MinimalApiSample.dll"), ("click_to_handler.code.evidence", "routing")),
                MakeProtoSpan(traceId, 5, 4, "handler OrderEndpoints.CreateOrder", SpanKind.Internal, 4, 45,
                    ("click_to_handler.component", "handler"), ("click_to_handler.code.function", "MinimalApiSample.Orders.OrderEndpoints.CreateOrder"),
                    ("click_to_handler.code.mvid", "11111111-1111-1111-1111-111111111111"), ("click_to_handler.code.token", 100663300),
                    ("click_to_handler.code.assembly_path", "/app/MinimalApiSample.dll"), ("click_to_handler.code.evidence", "executed")),
            },
        };
        var dbSpans = new ScopeSpans
        {
            Scope = new InstrumentationScope { Name = "Npgsql" },
            Spans =
            {
                MakeProtoSpan(traceId, 6, 5, "SELECT products", SpanKind.Client, 6, 14,
                    ("db.system.name", "postgresql"), ("db.query.summary", "SELECT products")),
                MakeProtoSpan(traceId, 7, 5, "UPDATE products", SpanKind.Client, 16, 26,
                    ("db.system.name", "postgresql"), ("db.query.summary", "UPDATE products")),
                MakeProtoSpan(traceId, 8, 5, "INSERT orders", SpanKind.Client, 28, 42,
                    ("db.system.name", "postgresql"), ("db.query.summary", "INSERT orders")),
            },
        };

        return new ExportTraceServiceRequest
        {
            ResourceSpans =
            {
                new ResourceSpans
                {
                    Resource = new Resource { Attributes = { Kv("service.name", "shop-web") } },
                    ScopeSpans = { browserSpans },
                },
                new ResourceSpans
                {
                    Resource = new Resource { Attributes = { Kv("service.name", "MinimalApiSample"), Kv("click_to_handler.sampling", "click-to-handler") } },
                    ScopeSpans = { apiSpans, componentSpans, dbSpans },
                },
            },
        };
    }

    public static ExportTraceServiceRequest DeepTraceRequest(int traceId, int count)
    {
        var spans = new List<ProtoSpan>(count);
        for (var i = 1; i <= count; i++)
        {
            var startMs = i;
            var endMs = count * 2L - i + 10;
            if (i == 1)
                spans.Add(MakeProtoSpan(traceId, i, null, "POST /api/deep", SpanKind.Server, startMs, endMs,
                    ("http.request.method", "POST"), ("http.route", "/api/deep"), ("http.response.status_code", 200)));
            else if (i == 2)
                spans.Add(MakeProtoSpan(traceId, i, 1, "endpoint POST /api/deep", SpanKind.Internal, startMs, endMs,
                    ("click_to_handler.component", "endpoint"), ("click_to_handler.code.function", "App.Deep.Run"),
                    ("click_to_handler.code.mvid", "11111111-1111-1111-1111-111111111111"), ("click_to_handler.code.token", 100663301),
                    ("click_to_handler.code.assembly_path", "/app/App.dll"), ("click_to_handler.code.evidence", "routing")));
            else if (i == 3)
                spans.Add(MakeProtoSpan(traceId, i, 2, "handler Deep.Run", SpanKind.Internal, startMs, endMs,
                    ("click_to_handler.component", "handler"), ("click_to_handler.code.function", "App.Deep.Run"),
                    ("click_to_handler.code.mvid", "11111111-1111-1111-1111-111111111111"), ("click_to_handler.code.token", 100663301),
                    ("click_to_handler.code.assembly_path", "/app/App.dll"), ("click_to_handler.code.evidence", "executed")));
            else if (i % 50 == 0)
                spans.Add(MakeProtoSpan(traceId, i, i - 1, "SELECT items", SpanKind.Client, startMs, endMs,
                    ("db.system.name", "postgresql"), ("db.query.summary", "SELECT items")));
            else
                spans.Add(MakeProtoSpan(traceId, i, i - 1, $"step-{i}", SpanKind.Internal, startMs, endMs,
                    ("step.index", i)));
        }
        return WrapRequest("bench-api", "ClickToHandler.Components", spans);
    }

    public static ExportTraceServiceRequest WideTraceRequest(int traceId, int count)
    {
        var spans = new List<ProtoSpan>(count);
        spans.Add(MakeProtoSpan(traceId, 1, null, "POST /api/batch", SpanKind.Server, 0, count * 2L + 100,
            ("http.request.method", "POST"), ("http.route", "/api/batch"), ("http.response.status_code", 200)));
        spans.Add(MakeProtoSpan(traceId, 2, 1, "endpoint POST /api/batch", SpanKind.Internal, 1, count * 2L + 99,
            ("click_to_handler.component", "endpoint"), ("click_to_handler.code.function", "App.Batch.Run"),
            ("click_to_handler.code.mvid", "11111111-1111-1111-1111-111111111111"), ("click_to_handler.code.token", 100663302),
            ("click_to_handler.code.assembly_path", "/app/App.dll"), ("click_to_handler.code.evidence", "routing")));
        spans.Add(MakeProtoSpan(traceId, 3, 2, "handler Batch.Run", SpanKind.Internal, 2, count * 2L + 98,
            ("click_to_handler.component", "handler"), ("click_to_handler.code.function", "App.Batch.Run"),
            ("click_to_handler.code.mvid", "11111111-1111-1111-1111-111111111111"), ("click_to_handler.code.token", 100663302),
            ("click_to_handler.code.assembly_path", "/app/App.dll"), ("click_to_handler.code.evidence", "executed")));
        for (var i = 4; i <= count; i++)
        {
            var startMs = (i - 4) * 2L + 3;
            if (i % 5 == 0)
                spans.Add(MakeProtoSpan(traceId, i, 3, "SELECT orders", SpanKind.Client, startMs, startMs + 1,
                    ("db.system.name", "postgresql"), ("db.query.summary", "SELECT orders")));
            else if (i % 7 == 0)
                spans.Add(MakeProtoSpan(traceId, i, 3, "GET /downstream", SpanKind.Client, startMs, startMs + 1,
                    ("http.request.method", "GET"), ("url.full", "http://downstream/items"), ("http.response.status_code", 200)));
            else
                spans.Add(MakeProtoSpan(traceId, i, 3, $"work-{i}", SpanKind.Internal, startMs, startMs + 1,
                    ("item.index", i)));
        }
        return WrapRequest("bench-api", "ClickToHandler.Components", spans);
    }

    public static IReadOnlyList<SpanRecord> ToRecords(ExportTraceServiceRequest request, int maxSpans = 10_000)
    {
        var store = new TraceStore(new StoreLimits(MaxTraces: 10, MaxSpansPerTrace: maxSpans));
        var ids = store.Add(request);
        return store.Get(ids[0])!;
    }

    public static string ToOtlpJson(ExportTraceServiceRequest request)
    {
        var sb = new StringBuilder();
        sb.Append("{\"resourceSpans\":[");
        for (var r = 0; r < request.ResourceSpans.Count; r++)
        {
            if (r > 0) sb.Append(',');
            var rs = request.ResourceSpans[r];
            sb.Append("{\"resource\":{\"attributes\":[");
            AppendAttrs(sb, rs.Resource?.Attributes);
            sb.Append("]},\"scopeSpans\":[");
            for (var sc = 0; sc < rs.ScopeSpans.Count; sc++)
            {
                if (sc > 0) sb.Append(',');
                var ss = rs.ScopeSpans[sc];
                sb.Append("{\"scope\":{\"name\":\"").Append(ss.Scope?.Name ?? "").Append("\"},\"spans\":[");
                for (var i = 0; i < ss.Spans.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    var sp = ss.Spans[i];
                    sb.Append("{\"traceId\":\"").Append(Convert.ToHexStringLower(sp.TraceId.Span))
                      .Append("\",\"spanId\":\"").Append(Convert.ToHexStringLower(sp.SpanId.Span))
                      .Append("\",\"parentSpanId\":\"").Append(sp.ParentSpanId.IsEmpty ? "" : Convert.ToHexStringLower(sp.ParentSpanId.Span))
                      .Append("\",\"name\":\"").Append(sp.Name)
                      .Append("\",\"kind\":").Append((int)sp.Kind)
                      .Append(",\"startTimeUnixNano\":\"").Append(sp.StartTimeUnixNano)
                      .Append("\",\"endTimeUnixNano\":\"").Append(sp.EndTimeUnixNano)
                      .Append("\",\"attributes\":[");
                    AppendAttrs(sb, sp.Attributes);
                    sb.Append("],\"status\":{\"code\":").Append((int)(sp.Status?.Code ?? 0)).Append("}}");
                }
                sb.Append("]}");
            }
            sb.Append("]}");
        }
        sb.Append("]}");
        return sb.ToString();
    }

    private static void AppendAttrs(StringBuilder sb, IEnumerable<KeyValue>? attrs)
    {
        if (attrs is null) return;
        var first = true;
        foreach (var kv in attrs)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append("{\"key\":\"").Append(kv.Key).Append("\",\"value\":");
            switch (kv.Value.ValueCase)
            {
                case AnyValue.ValueOneofCase.StringValue:
                    sb.Append("{\"stringValue\":\"").Append(kv.Value.StringValue.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append("\"}");
                    break;
                case AnyValue.ValueOneofCase.IntValue:
                    sb.Append("{\"intValue\":\"").Append(kv.Value.IntValue).Append("\"}");
                    break;
                case AnyValue.ValueOneofCase.BoolValue:
                    sb.Append("{\"boolValue\":").Append(kv.Value.BoolValue ? "true" : "false").Append('}');
                    break;
                default:
                    sb.Append("{\"stringValue\":\"\"}");
                    break;
            }
            sb.Append('}');
        }
    }

    public static byte[] Gzip(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }

    public sealed record LargeSourceFixture(string RootDir, string DllPath, string SourcePath, Guid Mvid, int[] MethodTokens) : IDisposable
    {
        public void Dispose()
        {
            try { Directory.Delete(RootDir, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>Generates and compiles a 5,000-line C# source file with a Portable PDB.</summary>
    public static LargeSourceFixture BuildLargeSource(int targetLines = 5000)
    {
        var root = Path.Combine(Path.GetTempPath(), "click-to-handler-bench-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var sourcePath = Path.Combine(root, "LargeService.cs");

        var sb = new StringBuilder(targetLines * 48);
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine();
        sb.AppendLine("namespace BenchSource;");
        sb.AppendLine();
        sb.AppendLine("public sealed class LargeService");
        sb.AppendLine("{");
        var methodIndex = 0;
        var currentLines = 8;
        while (currentLines + 12 < targetLines)
        {
            if (methodIndex % 5 == 0)
            {
                sb.AppendLine($"    public async Task<int> ProcessAsync{methodIndex}(int input)");
                sb.AppendLine("    {");
                sb.AppendLine("        await Task.Yield();");
                sb.AppendLine($"        var a = input + {methodIndex};");
                sb.AppendLine("        var b = a * 2;");
                sb.AppendLine("        if (b > 100) b -= 17;");
                sb.AppendLine("        var c = b + (a & 7);");
                sb.AppendLine("        return c;");
                sb.AppendLine("    }");
                sb.AppendLine();
                currentLines += 10;
            }
            else
            {
                sb.AppendLine($"    public int Compute{methodIndex}(int x, int y)");
                sb.AppendLine("    {");
                sb.AppendLine($"        var acc = x + y + {methodIndex};");
                sb.AppendLine("        for (var i = 0; i < 3; i++) acc += i * x;");
                sb.AppendLine("        if (acc % 2 == 0) acc /= 2;");
                sb.AppendLine("        else acc = acc * 3 + 1;");
                sb.AppendLine("        var label = acc.ToString();");
                sb.AppendLine("        return acc + label.Length;");
                sb.AppendLine("    }");
                sb.AppendLine();
                currentLines += 10;
            }
            methodIndex++;
        }
        sb.AppendLine("}");

        var bytes = new UTF8Encoding(false).GetBytes(sb.ToString());
        File.WriteAllBytes(sourcePath, bytes);

        var source = SourceText.From(bytes, bytes.Length, Encoding.UTF8, SourceHashAlgorithm.Sha256, throwIfBinaryDetected: false, canBeEmbedded: true);
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest), path: sourcePath);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("LargeService", [tree], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Debug));

        var dllPath = Path.Combine(root, "LargeService.dll");
        var pdbPath = Path.Combine(root, "LargeService.pdb");
        using (var dll = File.Create(dllPath))
        using (var pdb = File.Create(pdbPath))
        {
            var emit = compilation.Emit(dll, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb, pdbFilePath: pdbPath));
            if (!emit.Success) throw new InvalidOperationException(string.Join('\n', emit.Diagnostics));
        }

        using var pe = new PEReader(File.OpenRead(dllPath));
        var md = pe.GetMetadataReader();
        var mvid = md.GetGuid(md.GetModuleDefinition().Mvid);
        var tokens = new List<int>();
        foreach (var th in md.TypeDefinitions)
        {
            var td = md.GetTypeDefinition(th);
            if (md.GetString(td.Name) != "LargeService") continue;
            foreach (var mh in td.GetMethods())
            {
                var name = md.GetString(md.GetMethodDefinition(mh).Name);
                if (name.StartsWith("Compute", StringComparison.Ordinal) || name.StartsWith("ProcessAsync", StringComparison.Ordinal))
                    tokens.Add(MetadataTokens.GetToken(mh));
            }
        }
        return new LargeSourceFixture(root, dllPath, sourcePath, mvid, [tokens[0], tokens[tokens.Count / 2], tokens[^1]]);
    }

    public static Activity CreateSampleActivity(ActivitySource source, string sql)
    {
        var activity = source.StartActivity("SELECT products", ActivityKind.Client)!;
        activity.SetTag("db.system.name", "postgresql");
        activity.SetTag("db.statement", sql);
        activity.SetTag("db.npgsql.data_source", "Host=127.0.0.1;Database=shop");
        activity.SetTag("url.full", "http://127.0.0.1:5000/api/orders?token=secret#frag");
        activity.SetTag("http.request.header.authorization", "Bearer secret");
        activity.SetTag("enduser.id", "user-123");
        activity.SetTag("http.request.method", "POST");
        activity.SetTag("http.route", "/api/orders");
        activity.SetTag("http.response.status_code", 201);
        activity.SetTag("click_to_handler.component", "handler");
        activity.SetStatus(ActivityStatusCode.Ok);
        activity.Stop();
        return activity;
    }
}
