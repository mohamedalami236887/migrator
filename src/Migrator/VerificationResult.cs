using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Migrator;

internal enum VerificationStatus { Incomplete, Passed, Failed }
internal enum DifferenceKind { Missing, Unexpected, Value }
internal sealed record Difference(int Key, DifferenceKind Kind, string? Column = null,
    string? Expected = null, string? Actual = null);

internal sealed class VerificationResult(string source, string destination, int limit)
{
    private readonly List<Difference> details = [];
    private readonly Stopwatch timer = Stopwatch.StartNew();

    public string Source { get; } = source;
    public string Destination { get; } = destination;
    public string? MigrationId { get; internal set; }
    public DateTimeOffset StartedUtc { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset FinishedUtc { get; private set; }
    public TimeSpan Elapsed => timer.Elapsed;
    public long SourceRows { get; internal set; }
    public long DestinationRows { get; internal set; }
    public long MatchedKeys { get; internal set; }
    public long MissingRows { get; private set; }
    public long UnexpectedRows { get; private set; }
    public long MismatchedRows { get; internal set; }
    public long MismatchedFields { get; private set; }
    public IReadOnlyList<Difference> Details => details;
    public string? Error { get; private set; }
    public bool Cancelled { get; private set; }
    public VerificationStatus Status { get; private set; } = VerificationStatus.Incomplete;
    public bool Completed => Status != VerificationStatus.Incomplete;
    public bool DataMatched => Status == VerificationStatus.Passed;
    public int ExitCode => Cancelled ? 130 : Status switch
    {
        VerificationStatus.Passed => 0,
        VerificationStatus.Failed => 1,
        _ => 2
    };

    internal void Unpaired(int key, DifferenceKind kind)
    {
        if (kind == DifferenceKind.Missing) MissingRows++;
        else UnexpectedRows++;
        if (details.Count < limit) details.Add(new(key, kind));
    }

    internal void Mismatch(int key, string column, object expected, object actual)
    {
        MismatchedFields++;
        if (details.Count >= limit) return;
        details.Add(new(key, DifferenceKind.Value, column, Display(column, expected), Display(column, actual)));
    }

    internal void Finish(string? error = null, bool cancelled = false)
    {
        timer.Stop();
        FinishedUtc = DateTimeOffset.UtcNow;
        Error = error;
        Cancelled = cancelled;
        if (error is not null || cancelled) return;
        Status = SourceRows == DestinationRows && MatchedKeys == SourceRows &&
            MissingRows == 0 && UnexpectedRows == 0 && MismatchedFields == 0
            ? VerificationStatus.Passed : VerificationStatus.Failed;
    }

    private static string Display(string column, object value)
    {
        if (value is DBNull) return "NULL";
        if (column.Contains("password", StringComparison.OrdinalIgnoreCase) ||
            column.Contains("pwd", StringComparison.OrdinalIgnoreCase) ||
            column.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
            column.Contains("token", StringComparison.OrdinalIgnoreCase) ||
            column.Contains("connection", StringComparison.OrdinalIgnoreCase)) return "[redacted]";
        if (value is string text)
        {
            if (text.Contains("://", StringComparison.Ordinal) ||
                text.Contains("password=", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("pwd=", StringComparison.OrdinalIgnoreCase) ||
                (text.Contains(';') && text.Contains('='))) return "[redacted]";
            int length = Math.Min(96, text.Length);
            if (length < text.Length && char.IsHighSurrogate(text[length - 1])) length--;
            var preview = JsonSerializer.Serialize(text[..length]);
            return length == text.Length ? preview : $"{preview}… ({text.Length} UTF-16 units)";
        }
        return value switch
        {
            DateTime time => time.ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset instant => instant.ToString("O", CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL"
        };
    }
}
