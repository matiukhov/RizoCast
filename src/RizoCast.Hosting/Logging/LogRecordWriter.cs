using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using RizoCast.Contracts.Media;

namespace RizoCast.Hosting.Logging;

/// <summary>
/// Hand-rolled writer for <see cref="LogRecord"/>. <c>Props</c> holds arbitrary runtime values from
/// Microsoft's diagnostic loggers, so records can't go through STJ source generation (which only
/// knows declared types). Instead each prop value is dispatched on its runtime type, falling back to
/// <see cref="object.ToString"/> for unknown shapes.
/// </summary>
internal static class LogRecordWriter
{
    private static readonly JsonWriterOptions Options = new()
    {
        Indented = false,
        SkipValidation = true,
    };

    public static string Serialize(LogRecord record)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, Options))
        {
            writer.WriteStartObject();
            writer.WriteString("ts", record.Ts.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteString("level", record.Level);
            writer.WriteString("category", record.Category);
            writer.WriteNumber("eventId", record.EventId);
            writer.WriteString("message", record.Message);

            writer.WritePropertyName("props");
            WriteProps(writer, record.Props);

            WriteNullableString(writer, "traceId", record.TraceId);
            WriteNullableString(writer, "errorCode", record.ErrorCode);

            if (record.Exception is null)
            {
                writer.WriteNull("exception");
            }
            else
            {
                writer.WritePropertyName("exception");
                writer.WriteStartObject();
                writer.WriteString("type", record.Exception.Type);
                writer.WriteString("message", record.Exception.Message);
                writer.WriteString("stack", record.Exception.Stack);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static void WriteProps(Utf8JsonWriter writer, IReadOnlyDictionary<string, object?> props)
    {
        writer.WriteStartObject();
        foreach (var (key, value) in props)
        {
            writer.WritePropertyName(key);
            WriteValue(writer, value);
        }

        writer.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                return;
            case string s:
                writer.WriteStringValue(s);
                return;
            case bool b:
                writer.WriteBooleanValue(b);
                return;
            case int i:
                writer.WriteNumberValue(i);
                return;
            case long l:
                writer.WriteNumberValue(l);
                return;
            case uint ui:
                writer.WriteNumberValue(ui);
                return;
            case ulong ul:
                writer.WriteNumberValue(ul);
                return;
            case short sh:
                writer.WriteNumberValue(sh);
                return;
            case ushort ush:
                writer.WriteNumberValue(ush);
                return;
            case byte by:
                writer.WriteNumberValue(by);
                return;
            case sbyte sb:
                writer.WriteNumberValue(sb);
                return;
            case double d:
                writer.WriteNumberValue(d);
                return;
            case float f:
                writer.WriteNumberValue(f);
                return;
            case decimal m:
                writer.WriteNumberValue(m);
                return;
            case Guid g:
                writer.WriteStringValue(g);
                return;
            case DateTime dt:
                writer.WriteStringValue(dt);
                return;
            case DateTimeOffset dto:
                writer.WriteStringValue(dto);
                return;
            case TimeSpan ts:
                writer.WriteStringValue(ts.ToString("c", CultureInfo.InvariantCulture));
                return;
            case Uri uri:
                writer.WriteStringValue(uri.ToString());
                return;
            case Enum e:
                writer.WriteStringValue(e.ToString());
                return;
            case IReadOnlyDictionary<string, object?> nested:
                WriteProps(writer, nested);
                return;
            case IDictionary dict:
                writer.WriteStartObject();
                foreach (DictionaryEntry entry in dict)
                {
                    writer.WritePropertyName(entry.Key?.ToString() ?? string.Empty);
                    WriteValue(writer, entry.Value);
                }

                writer.WriteEndObject();
                return;
            case IEnumerable enumerable:
                writer.WriteStartArray();
                foreach (var item in enumerable)
                {
                    WriteValue(writer, item);
                }

                writer.WriteEndArray();
                return;
            default:
                writer.WriteStringValue(value.ToString());
                return;
        }
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }
}
