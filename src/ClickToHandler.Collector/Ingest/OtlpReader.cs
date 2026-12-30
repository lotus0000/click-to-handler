using System.Buffers;
using System.IO.Compression;
using ClickToHandler.Otlp;
using Google.Protobuf;
using Microsoft.AspNetCore.Http;
using OpenTelemetry.Proto.Collector.Trace.V1;

namespace ClickToHandler.Collector.Ingest;

/// <summary>Reads an OTLP/HTTP trace export (official schema), refusing oversized, malformed or unknown bodies.</summary>
internal static class OtlpReader
{
    public const long MaxBody = 16 * 1024 * 1024;

    public static async Task<ExportTraceServiceRequest> ReadAsync(HttpRequest request)
    {
        var contentType = request.ContentType ?? "";
        var isProtobuf = contentType.StartsWith("application/x-protobuf", StringComparison.OrdinalIgnoreCase);
        var isJson = contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase);
        if (!isProtobuf && !isJson) throw new BadHttpRequestException($"Unsupported content type '{contentType}'.", StatusCodes.Status415UnsupportedMediaType);

        Stream body = request.Body;
        GZipStream? gzip = null;
        if (string.Equals(request.Headers.ContentEncoding, "gzip", StringComparison.OrdinalIgnoreCase))
            body = gzip = new GZipStream(body, CompressionMode.Decompress, leaveOpen: true);

        try
        {
            var initialCapacity = gzip is null && request.ContentLength is > 0 and <= MaxBody ? (int)request.ContentLength : 0;
            using var buffer = initialCapacity > 0 ? new MemoryStream(initialCapacity) : new MemoryStream();
            await ReadLimitedAsync(body, buffer);
            var payload = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);

            try
            {
                return isProtobuf
                    ? ExportTraceServiceRequest.Parser.ParseFrom(payload)
                    : OtlpJson.ParseTraces(System.Text.Encoding.UTF8.GetString(payload));
            }
            catch (Exception e) when (e is InvalidProtocolBufferException or InvalidJsonException or System.Text.Json.JsonException or FormatException or ArgumentException)
            {
                throw new BadHttpRequestException($"Malformed OTLP body: {e.Message}", StatusCodes.Status400BadRequest);
            }
        }
        finally
        {
            if (gzip is not null) await gzip.DisposeAsync();
        }
    }

    private static async Task ReadLimitedAsync(Stream body, MemoryStream buffer)
    {
        var chunk = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int read;
            while ((read = await body.ReadAsync(chunk)) > 0)
            {
                if (buffer.Length + read > MaxBody)
                    throw new BadHttpRequestException("OTLP body exceeds 16 MiB.", StatusCodes.Status413PayloadTooLarge);
                buffer.Write(chunk, 0, read);
            }
        }
        catch (InvalidDataException e)
        {
            throw new BadHttpRequestException($"Invalid gzip body: {e.Message}", StatusCodes.Status400BadRequest);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }
}
