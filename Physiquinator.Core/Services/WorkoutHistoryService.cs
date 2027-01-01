using Physiquinator.Core.Data;
using Physiquinator.Core.Serialization;
using System.Text.Json;

namespace Physiquinator.Core.Services;

public sealed class WorkoutHistoryService(WorkoutHistoryRepository repository)
{
    public const int SupportedFormatVersion = 1;

    private readonly WorkoutHistoryRepository _repository = repository;
    private static readonly JsonSerializerOptions s_jsonWrite = new(PhysiquinatorJsonContext.Default.Options) { WriteIndented = true };

    public async Task<string> ExportToJsonAsync()
    {
        WorkoutHistoryBackup backup = await _repository.CreateBackupSnapshotAsync();
        return JsonSerializer.Serialize(backup, s_jsonWrite);
    }

    /// <summary>Exports workout history sets as RFC 4180 CSV for spreadsheet and archive portability.</summary>
    public async Task<string> ExportToCsvAsync()
    {
        WorkoutHistoryBackup backup = await _repository.CreateBackupSnapshotAsync();
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("session_id,plan_name,started_at_utc,ended_at_utc,exercise_name,set_index,is_warmup,reps,weight_kg,completed_at_utc");

        foreach (WorkoutHistoryBackupEntry? entry in backup.Sessions ?? [])
        {
            if (entry?.Session == null) continue;
            var s = entry.Session;
            foreach (WorkoutSetLogEntity? set in entry.Sets ?? [])
            {
                if (set == null) continue;
                sb.Append(CsvEscape(s.Id)).Append(',')
                  .Append(CsvEscape(s.PlanName)).Append(',')
                  .Append(s.StartedAtUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
                  .Append(s.EndedAtUtc?.ToString("O", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                  .Append(CsvEscape(set.ExerciseName)).Append(',')
                  .Append(set.SetIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(',')
                  .Append(set.IsWarmup ? "1" : "0").Append(',')
                  .Append(set.Reps?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                  .Append(set.WeightKg?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                  .AppendLine(set.CompletedAtUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return sb.ToString();
    }

    /// <summary>Exports workout history as a self-contained, human-readable HTML archive.</summary>
    public async Task<string> ExportToHtmlAsync()
    {
        WorkoutHistoryBackup backup = await _repository.CreateBackupSnapshotAsync();
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("<!doctype html>");
        sb.AppendLine("<html lang=\"en\"><head><meta charset=\"utf-8\">");
        sb.AppendLine("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
        sb.AppendLine("<title>Physiquinator Workout History</title>");
        sb.AppendLine("<style>body{font-family:ui-monospace,SFMono-Regular,Menlo,monospace;max-width:860px;margin:24px auto;padding:0 16px;color:#1a1b26;background:#f7f5ee}h1{font-size:1.3rem}section{border:1px solid #868065;padding:12px;margin:12px 0;background:#fff}table{width:100%;border-collapse:collapse;font-size:.85rem}th,td{text-align:left;padding:4px 6px;border-bottom:1px solid #ddd}</style>");
        sb.AppendLine("</head><body>");
        sb.AppendLine("<h1>Physiquinator Workout History</h1>");

        foreach (WorkoutHistoryBackupEntry? entry in (backup.Sessions ?? []).OrderByDescending(e => e?.Session?.StartedAtUtc))
        {
            if (entry?.Session == null) continue;
            WorkoutSessionLogEntity s = entry.Session;
            sb.Append("<section><h2>")
              .Append(System.Net.WebUtility.HtmlEncode(s.PlanName))
              .Append(" — ")
              .Append(s.StartedAtUtc.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))
              .AppendLine("</h2>");
            sb.AppendLine("<table><thead><tr><th>Exercise</th><th>Set</th><th>Type</th><th>Reps</th><th>Weight (kg)</th></tr></thead><tbody>");
            foreach (WorkoutSetLogEntity? set in (entry.Sets ?? []).OrderBy(x => x?.CompletedAtUtc))
            {
                if (set == null) continue;
                sb.Append("<tr><td>")
                  .Append(System.Net.WebUtility.HtmlEncode(set.ExerciseName))
                  .Append("</td><td>")
                  .Append(set.SetIndex + 1)
                  .Append("</td><td>")
                  .Append(set.IsWarmup ? "Warm-up" : "Working")
                  .Append("</td><td>")
                  .Append(set.Reps?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "—")
                  .Append("</td><td>")
                  .Append(set.WeightKg?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) ?? "—")
                  .AppendLine("</td></tr>");
            }
            sb.AppendLine("</tbody></table></section>");
        }

        sb.AppendLine("</body></html>");
        return sb.ToString();
    }

    private static string CsvEscape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.Contains('"') || value.Contains(',') || value.Contains('\n') || value.Contains('\r'))
            return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        return value;
    }

    /// <summary>
    /// Builds the history snapshot without serializing it. The full-data backup
    /// needs the object, not a file, and skipping JSON saves a full extra copy of
    /// every session and set.
    /// </summary>
    public Task<WorkoutHistoryBackup> CreateSnapshotAsync() => _repository.CreateBackupSnapshotAsync();

    public Task<int> GetSessionCountAsync() => _repository.GetSessionCountAsync();

    /// <returns>Number of sessions and set rows merged into the database.</returns>
    public async Task<(int Sessions, int Sets)> ImportFromJsonAsync(string json)
    {
        WorkoutHistoryBackup backup = ParseBackup(json);

        var (sessions, sets) = CountBackup(backup);
        await _repository.ImportBackupAsync(backup);
        return (sessions, sets);
    }

    /// <summary>
    /// Counts what a history JSON file contains (sessions, set rows, bodyweight
    /// entries) without importing anything.
    /// </summary>
    public static Task<HistoryImportPreview> PreviewImportAsync(string json)
    {
        WorkoutHistoryBackup backup = ParseBackup(json);
        var (sessions, sets) = CountBackup(backup);
        var bodyweight = backup.BodyweightEntries?.Count(e => e is not null) ?? 0;
        return Task.FromResult(new HistoryImportPreview(sessions, sets, bodyweight));
    }

    private static WorkoutHistoryBackup ParseBackup(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        WorkoutHistoryBackup? backup = JsonSerializer.Deserialize(json, PhysiquinatorJsonContext.Default.WorkoutHistoryBackup) ?? throw new InvalidOperationException("Failed to deserialize workout history from JSON.");
        if (backup.FormatVersion is < 1 or > SupportedFormatVersion)
            throw new InvalidOperationException($"Unsupported history backup format version {backup.FormatVersion} (supported: 1-{SupportedFormatVersion}).");

        backup.Sessions ??= [];
        return backup;
    }

    private static (int Sessions, int Sets) CountBackup(WorkoutHistoryBackup backup)
    {
        var sessionCount = 0;
        var setCount = 0;
        foreach (WorkoutHistoryBackupEntry? entry in backup.Sessions)
        {
            if (entry is null || entry.Session is null || string.IsNullOrWhiteSpace(entry.Session.Id))
                continue;
            sessionCount++;
            List<WorkoutSetLogEntity> sets = entry.Sets ?? [];
            setCount += sets.Count(s => s is not null);
        }

        return (sessionCount, setCount);
    }
}

/// <summary>What a history import file contains, without touching the database.</summary>
public sealed record HistoryImportPreview(int Sessions, int Sets, int BodyweightEntries);
