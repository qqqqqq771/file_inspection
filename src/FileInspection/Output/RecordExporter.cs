using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using FileInspection.Models;
using FileInspection.Monitoring;

namespace FileInspection.Output;

public enum ExportFormat
{
    Csv,
    Json,
}

/// <summary>把记录导出为 CSV 或 JSON（export 命令与 UI 面板共用）。</summary>
public static class RecordExporter
{
    /// <summary>根据扩展名判断格式：.json 为 JSON，其他为 CSV。</summary>
    public static ExportFormat FormatFromPath(string path) =>
        Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase) ? ExportFormat.Json : ExportFormat.Csv;

    /// <returns>导出的记录数。</returns>
    public static long Write(Stream stream, IEnumerable<CreationRecord> records, ExportFormat format) =>
        format == ExportFormat.Json ? WriteJson(stream, records) : WriteCsv(stream, records);

    private static long WriteCsv(Stream stream, IEnumerable<CreationRecord> records)
    {
        // 带 BOM 的 UTF-8，Excel 打开中文不乱码
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true);
        writer.WriteLine("id,时间,进程,PID,进程路径,进程启动时间,类型,路径,值名称,状态,验证时间,NT 路径,CreateDisposition");
        long count = 0;
        foreach (var r in records)
        {
            string[] cells =
            [
                r.Id.ToString(),
                Local(r.TimeUtc),
                r.ProcessName,
                r.ProcessId.ToString(),
                r.ProcessPath,
                r.ProcessStartUtc is { } ps ? Local(ps) : "",
                r.Kind.ToLabel(),
                r.Path,
                r.ValueName ?? "",
                r.Status.ToLabel(),
                r.VerifiedUtc is { } v ? Local(v) : "",
                r.DevicePath,
                Disposition(r),
            ];
            writer.WriteLine(string.Join(",", cells.Select(EscapeCsv)));
            count++;
        }

        return count;
    }

    private static long WriteJson(Stream stream, IEnumerable<CreationRecord> records)
    {
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });

        long count = 0;
        writer.WriteStartArray();
        foreach (var r in records)
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", r.Id);
            writer.WriteString("timeUtc", r.TimeUtc);
            writer.WriteString("processName", r.ProcessName);
            writer.WriteNumber("processId", r.ProcessId);
            writer.WriteString("processPath", r.ProcessPath);
            if (r.ProcessStartUtc is { } ps)
            {
                writer.WriteString("processStartUtc", ps);
            }
            else
            {
                writer.WriteNull("processStartUtc");
            }

            writer.WriteString("kind", r.Kind.ToDbValue());
            writer.WriteBoolean("isDirectory", r.IsDirectory);
            writer.WriteString("path", r.Path);
            if (r.ValueName is { } valueName)
            {
                writer.WriteString("valueName", valueName);
            }
            else
            {
                writer.WriteNull("valueName");
            }

            writer.WriteString("devicePath", r.DevicePath);
            writer.WriteString("createDisposition", Disposition(r));
            writer.WriteString("status", r.Status.ToDbValue());
            if (r.VerifiedUtc is { } v)
            {
                writer.WriteString("verifiedUtc", v);
            }
            else
            {
                writer.WriteNull("verifiedUtc");
            }

            writer.WriteEndObject();
            count++;
        }

        writer.WriteEndArray();
        return count;
    }

    /// <summary>文件的 CreateDisposition；注册表记录没有此信息。</summary>
    private static string Disposition(CreationRecord r) => r.IsRegistry ? "" : CreateOptionsInfo.DispositionName(r.CreateOptions);

    private static string Local(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff");

    internal static string EscapeCsv(string value) =>
        value.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
}
