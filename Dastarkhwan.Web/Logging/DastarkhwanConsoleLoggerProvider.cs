using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Dastarkhwan.Web.Logging;

/// <summary>
/// Development-only console logger. It keeps the existing provider pipeline and
/// log levels, but renders important events as atomic multi-line blocks and
/// normal operations as one wrapped line. Production continues to use the JSON
/// console formatter configured in appsettings.json.
/// </summary>
internal sealed class DastarkhwanConsoleLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private readonly ConsoleOptions _options;
    private IExternalScopeProvider _scopeProvider = new LoggerExternalScopeProvider();
    private readonly object _writeLock = new();

    public DastarkhwanConsoleLoggerProvider(IConfiguration configuration)
    {
        var section = configuration.GetSection("Logging:DastarkhwanConsole");
        var width = Math.Max(40, section.GetValue("Width", 80));
        _options = new ConsoleOptions(
            width,
            section.GetValue("UseColors", false),
            section.GetValue("ShowSql", false),
            section.GetValue("ShowDebug", false),
            section.GetValue("ShowScopes", true));
    }

    public ILogger CreateLogger(string categoryName) => new DastarkhwanConsoleLogger(_options, this, categoryName);

    public void Dispose()
    {
    }

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopeProvider = scopeProvider;

    internal IExternalScopeProvider ScopeProvider => _scopeProvider;

    internal ConsoleOptions Options => _options;

    internal void Write(string category, LogLevel level, string message, Exception? exception)
    {
        if (level <= LogLevel.Debug && !_options.ShowDebug)
            return;

        if (level <= LogLevel.Information && IsSqlNoise(category, message) && !_options.ShowSql)
            return;

        var scopes = CollectScopes();
        var traceId = GetScope(scopes, "TraceId") ?? Activity.Current?.TraceId.ToString();
        var correlationId = GetScope(scopes, "CorrelationId");
        var tenantId = GetScope(scopes, "TenantId");
        var requestId = GetScope(scopes, "RequestId");

        var displayMessage = ApplyCorrelationSuffix(
            message, traceId, correlationId, tenantId, requestId, _options.ShowScopes);
        var body = StripLeadingCategory(displayMessage);

        var timestamp = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        var text = ShouldRenderBlock(level, message, category)
            ? FormatBlock(timestamp, level, category, displayMessage, exception, scopes)
            : FormatCompact(timestamp, level, category, displayMessage, body);

        lock (_writeLock)
        {
            // The lock covers the whole event, not application work. Concurrent
            // requests/background jobs queue their writes; blocks cannot interleave.
            Console.Out.Write(text);
            Console.Out.Flush();
        }
    }

    private static bool IsSqlNoise(string category, string message)
        => category.Contains("EntityFrameworkCore.Database.Command", StringComparison.Ordinal)
            && message.StartsWith("Executed DbCommand", StringComparison.Ordinal);

    private static bool ShouldRenderBlock(LogLevel level, string message, string category)
    {
        // EF model/query warnings are configuration diagnostics, not
        // operational failures; keep them compact so startup does not
        // emit dozens of blocks. Real EF failures are Error or contain
        // exception/failure language and still become blocks.
        if (level == LogLevel.Warning && IsEfModelWarning(category, message))
            return false;

        if (level >= LogLevel.Warning)
            return true;

        if (level != LogLevel.Information)
            return false;

        if (message.StartsWith("[STARTUP]", StringComparison.Ordinal))
            return true;

        if (message.Contains("Application started", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Application stopped", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Now listening on", StringComparison.OrdinalIgnoreCase))
            return true;

        if (message.Contains("Development startup: applying pending migrations", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Media storage ready", StringComparison.OrdinalIgnoreCase)
            || message.Contains("ForwardedHeaders trusted", StringComparison.OrdinalIgnoreCase))
            return true;

        // The startup integration summary is one long paragraph; give it a block.
        return category.StartsWith("Dastarkhwan.Startup", StringComparison.Ordinal)
            && !message.StartsWith("[STARTUP]", StringComparison.Ordinal);
    }

    private static bool IsEfModelWarning(string category, string message)
    {
        if (!category.Contains("EntityFrameworkCore", StringComparison.Ordinal))
            return false;

        return !message.Contains("Exception", StringComparison.OrdinalIgnoreCase)
            && !message.Contains("Failed", StringComparison.OrdinalIgnoreCase)
            && !message.Contains("error", StringComparison.OrdinalIgnoreCase)
            && !message.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            && !message.Contains("deadlock", StringComparison.OrdinalIgnoreCase)
            && !message.Contains("connection", StringComparison.OrdinalIgnoreCase);
    }

    private string FormatBlock(
        string timestamp,
        LogLevel level,
        string category,
        string message,
        Exception? exception,
        IReadOnlyDictionary<string, object?> scopes)
    {
        var displayCategory = DisplayCategory(category, message);
        var body = StripLeadingCategory(message);
        var (title, fields, continuations) = ParseDetails(body);

        foreach (var extra in CorrelationExtras(body, scopes))
        {
            if (!fields.Any(f => f.Key.Equals(extra.Key, StringComparison.OrdinalIgnoreCase)))
                fields.Add(extra);
        }

        var action = ExtractAction(body);
        if (action is not null
            && !fields.Any(f => f.Key.Equals("Action", StringComparison.OrdinalIgnoreCase)))
        {
            fields.Add(("Action", action));
        }

        var labelWidth = new[] { "Event", "Detail", "Exception" }
            .Concat(fields.Select(f => Label(f.Key)))
            .Select(l => l.Length)
            .DefaultIfEmpty("Event".Length)
            .Max();
        labelWidth = Math.Min(labelWidth, 28);

        var sb = new StringBuilder();
        var top = new string('═', _options.Width);
        var middle = new string('─', _options.Width);
        sb.AppendLine(top);
        sb.AppendLine(Colorize($" {timestamp}  {LevelText(level),-11} [{displayCategory}]", level));
        sb.AppendLine(top);

        AppendWrapped(sb, $" {Label("Event").PadRight(labelWidth)} : ", title, _options.Width);
        foreach (var (key, value) in fields)
            AppendWrapped(sb, $" {Label(key).PadRight(labelWidth)} : ", value, _options.Width);
        foreach (var continuation in continuations)
            AppendWrapped(sb, $" {Label("Detail").PadRight(labelWidth)} : ", continuation, _options.Width);

        if (exception is not null)
        {
            sb.AppendLine();
            AppendWrapped(
                sb,
                $" {Label("Exception").PadRight(labelWidth)} : ",
                $"{exception.GetType().Name}: {exception.Message}",
                _options.Width);

            if (!string.IsNullOrWhiteSpace(exception.StackTrace))
            {
                var indent = new string(' ', 2 + labelWidth + 3);
                foreach (var line in exception.StackTrace.Split('\n'))
                    sb.AppendLine(indent + line.TrimEnd());
            }
        }

        sb.AppendLine(middle);
        return sb.ToString();
    }

    private string FormatCompact(string timestamp, LogLevel level, string category, string displayMessage, string message)
    {
        var displayCategory = DisplayCategory(category, displayMessage);
        var levelText = ShortLevel(level);
        var prefix = $"[{timestamp}] {levelText,-4} [{displayCategory}] ";
        var lines = WrapText(message, Math.Max(20, _options.Width - prefix.Length));

        var sb = new StringBuilder();
        sb.Append(prefix).AppendLine(lines[0]);
        for (var i = 1; i < lines.Count; i++)
            sb.Append(' ', prefix.Length).AppendLine(lines[i]);

        return sb.ToString();
    }

    private static void AppendWrapped(StringBuilder sb, string prefix, string value, int width)
    {
        if (string.IsNullOrEmpty(value))
        {
            sb.AppendLine(prefix);
            return;
        }

        var lines = WrapText(value, Math.Max(20, width - prefix.Length));
        sb.Append(prefix).AppendLine(lines[0]);
        for (var i = 1; i < lines.Count; i++)
            sb.Append(' ', prefix.Length).AppendLine(lines[i]);
    }

    private static List<string> WrapText(string value, int width)
    {
        var lines = new List<string>();
        foreach (var sourceLine in value.Replace("\r\n", "\n").Split('\n'))
        {
            if (sourceLine.Length == 0)
            {
                lines.Add(string.Empty);
                continue;
            }

            if (sourceLine.Length <= width)
            {
                lines.Add(sourceLine);
                continue;
            }

            var current = new StringBuilder();
            foreach (var word in sourceLine.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (current.Length == 0)
                {
                    AppendBroken(current, word, width, lines);
                }
                else if (current.Length + 1 + word.Length <= width)
                {
                    current.Append(' ').Append(word);
                }
                else
                {
                    lines.Add(current.ToString());
                    current.Clear();
                    AppendBroken(current, word, width, lines);
                }
            }

            if (current.Length > 0)
                lines.Add(current.ToString());
        }

        return lines;
    }

    private static void AppendBroken(StringBuilder current, string word, int width, List<string> lines)
    {
        if (word.Length <= width)
        {
            current.Append(word);
            return;
        }

        while (word.Length > width)
        {
            lines.Add(word[..width]);
            word = word[width..];
        }

        current.Append(word);
    }

    private static (string Title, List<(string Key, string Value)> Fields, List<string> Continuations) ParseDetails(string message)
    {
        var text = message.Trim();
        if (text.Contains('\n') && !text.Contains(" | "))
            return (text, new List<(string, string)>(), new List<string>());

        var parts = text.Split('|');
        var title = parts[0].Trim();
        if (title.Length == 0)
            title = text;

        var fields = new List<(string Key, string Value)>();
        var continuations = new List<string>();
        for (var i = 1; i < parts.Length; i++)
        {
            var part = parts[i].Trim();
            if (part.Length == 0)
                continue;

            var equals = part.IndexOf('=');
            if (equals > 0)
                fields.Add((part[..equals].Trim(), part[(equals + 1)..].Trim()));
            else
                continuations.Add(part);
        }

        return (title, fields, continuations);
    }

    private static string StripLeadingCategory(string message)
    {
        var trimmed = message.TrimStart();
        if (!trimmed.StartsWith('['))
            return message;

        var end = trimmed.IndexOf(']');
        if (end <= 0)
            return message;

        var candidate = trimmed[1..end];
        if (candidate.Length is > 0 and <= 40 && !candidate.Contains(' '))
            return trimmed[(end + 1)..].TrimStart();

        return message;
    }

    private static string DisplayCategory(string category, string message)
    {
        var trimmed = message.TrimStart();
        if (trimmed.StartsWith('['))
        {
            var end = trimmed.IndexOf(']');
            if (end > 0)
            {
                var candidate = trimmed[1..end];
                if (candidate.Length is > 0 and <= 40 && !candidate.Contains(' '))
                    return candidate;
            }
        }

        if (category.Contains("EntityFrameworkCore", StringComparison.Ordinal))
            return "EF CORE";
        if (category.Contains("RequestLoggingMiddleware", StringComparison.Ordinal)
            || category.Contains("PlatformExceptionMiddleware", StringComparison.Ordinal)
            || category.Contains("Microsoft.AspNetCore.Http", StringComparison.Ordinal))
            return "HTTP";
        if (category.Contains("Hosting.Lifetime", StringComparison.Ordinal))
            return "HOST";
        if (category.StartsWith("Dastarkhwan.Startup", StringComparison.Ordinal))
            return "STARTUP";

        var parts = category.Split('.');
        var name = parts[^1];
        return name.Length <= 40 ? name : string.Join('.', parts.TakeLast(2));
    }

    private static List<(string Key, string Value)> CorrelationExtras(
        string message,
        IReadOnlyDictionary<string, object?> scopes)
    {
        var result = new List<(string Key, string Value)>();
        AddIfMissing(result, message, "TraceId", GetScope(scopes, "TraceId"));
        AddIfMissing(result, message, "CorrelationId", GetScope(scopes, "CorrelationId"));
        AddIfMissing(result, message, "TenantId", GetScope(scopes, "TenantId"));
        AddIfMissing(result, message, "RequestId", GetScope(scopes, "RequestId"));
        return result;
    }

    private static void AddIfMissing(
        List<(string Key, string Value)> result,
        string message,
        string key,
        string? value)
    {
        if (string.IsNullOrEmpty(value))
            return;

        if (message.Contains(key + "=", StringComparison.OrdinalIgnoreCase))
            return;

        result.Add((key, value));
    }

    private string ApplyCorrelationSuffix(
        string message,
        string? traceId,
        string? correlationId,
        string? tenantId,
        string? requestId,
        bool includeScopes)
    {
        if (!includeScopes)
            return message;

        var scopes = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["TraceId"] = traceId,
            ["CorrelationId"] = correlationId,
            ["TenantId"] = tenantId,
            ["RequestId"] = requestId,
        };

        var extras = CorrelationExtras(message, scopes);
        return extras.Count == 0
            ? message
            : message + " | " + string.Join(" | ", extras.Select(e => e.Key + "=" + e.Value));
    }

    private static string? ExtractAction(string message)
    {
        if (message.Contains("Retry scheduled", StringComparison.OrdinalIgnoreCase))
            return "Retry scheduled";
        if (message.Contains("Dead-letter", StringComparison.OrdinalIgnoreCase))
            return "Dead-lettered";
        if (message.Contains("Lease lost", StringComparison.OrdinalIgnoreCase))
            return "Redelivery expected";
        if (message.Contains("rolled back", StringComparison.OrdinalIgnoreCase))
            return "Rolled back";
        if (message.Contains("Save conflicted", StringComparison.OrdinalIgnoreCase))
            return "Retry";
        if (message.Contains("Save rejected", StringComparison.OrdinalIgnoreCase))
            return "Review";
        return null;
    }

    private Dictionary<string, object?> CollectScopes()
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        // The provider receives the factory's scope provider through
        // ISupportExternalScope, so BeginScope values from middleware are
        // available without changing any logging call sites.
        ScopeProvider.ForEachScope((scope, state) =>
        {
            switch (scope)
            {
                case IEnumerable<KeyValuePair<string, object>> pairs:
                    foreach (var pair in pairs)
                        state[pair.Key] = pair.Value;
                    break;

                case string text:
                    state["Scope"] = text;
                    break;

                case IEnumerable<object> items:
                    foreach (var item in items)
                    {
                        switch (item)
                        {
                            case KeyValuePair<string, object> pair:
                                state[pair.Key] = pair.Value;
                                break;
                            case IReadOnlyDictionary<string, object> nestedPairs:
                                foreach (var pair in nestedPairs)
                                    state[pair.Key] = pair.Value;
                                break;
                            case IDictionary<string, object> nestedDictionary:
                                foreach (var pair in nestedDictionary)
                                    state[pair.Key] = pair.Value;
                                break;
                            case string nestedText:
                                state["Scope"] = nestedText;
                                break;
                        }
                    }
                    break;
            }
        }, values);

        return values;
    }

    private static string? GetScope(IReadOnlyDictionary<string, object?> scopes, string key)
        => scopes.TryGetValue(key, out var value) && value is not null
            ? Convert.ToString(value, CultureInfo.InvariantCulture)
            : null;

    private static string LevelText(LogLevel level)
        => level.ToString().ToUpperInvariant();

    private static string ShortLevel(LogLevel level)
        => level switch
        {
            LogLevel.Information => "INFO",
            LogLevel.Warning => "WARN",
            LogLevel.Error => "ERR",
            LogLevel.Debug => "DBG",
            LogLevel.Trace => "TRC",
            _ => "???",
        };

    private string Colorize(string text, LogLevel level)
    {
        if (!_options.UseColors || Console.IsOutputRedirected)
            return text;

        var code = level switch
        {
            LogLevel.Warning => "33",
            LogLevel.Error => "31",
            LogLevel.Debug or LogLevel.Trace => "90",
            _ => "32",
        };
        return $"\u001b[{code}m{text}\u001b[0m";
    }

    private static readonly Dictionary<string, string> LabelMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MessageId"] = "Message ID",
        ["Type"] = "Message Type",
        ["Attempt"] = "Attempt",
        ["AttemptCount"] = "Attempt",
        ["MaxAttempts"] = "Max Attempts",
        ["DurationMs"] = "Duration",
        ["Duration"] = "Duration",
        ["CorrelationId"] = "Correlation ID",
        ["TraceId"] = "Trace ID",
        ["TenantId"] = "Tenant ID",
        ["RequestId"] = "Request ID",
        ["Sequence"] = "Sequence",
        ["NextAttempt"] = "Next Attempt",
        ["NextAttemptAt"] = "Next Attempt",
        ["ErrorType"] = "Reason",
        ["Error"] = "Reason",
        ["LastError"] = "Reason",
        ["Claimed"] = "Claimed",
        ["Delivered"] = "Delivered",
        ["Count"] = "Count",
        ["Processed"] = "Processed",
        ["Fanned"] = "Fanned",
        ["Attempted"] = "Attempted",
        ["Deleted"] = "Deleted",
        ["DeletedDelivered"] = "Deleted Delivered",
        ["DeletedDeadLettered"] = "Deleted Dead-Lettered",
        ["RemovedRefresh"] = "Removed Refresh",
        ["RemovedVerification"] = "Removed Verification",
        ["RemovedStale"] = "Removed Stale",
        ["Purged"] = "Purged",
        ["Sent"] = "Sent",
        ["Lock"] = "Lock",
        ["LockKey"] = "Lock",
        ["Purpose"] = "Purpose",
        ["Status"] = "Status",
        ["Method"] = "Method",
        ["Path"] = "Path",
        ["Environment"] = "Environment",
        ["ConsoleFormatter"] = "Console Formatter",
        ["IncludeScopes"] = "Include Scopes",
        ["DefaultLevel"] = "Default Level",
        ["EFCommandLevel"] = "EF Command Level",
        ["CorrelationHeader"] = "Correlation Header",
    };

    private static string Label(string key) => LabelMap.TryGetValue(key, out var label) ? label : key;
}

internal readonly record struct ConsoleOptions(
    int Width,
    bool UseColors,
    bool ShowSql,
    bool ShowDebug,
    bool ShowScopes);

internal sealed class DastarkhwanConsoleLogger : ILogger
{
    private readonly ConsoleOptions _options;
    private readonly DastarkhwanConsoleLoggerProvider _provider;
    private readonly string _category;

    public DastarkhwanConsoleLogger(
        ConsoleOptions options,
        DastarkhwanConsoleLoggerProvider provider,
        string category)
    {
        _options = options;
        _provider = provider;
        _category = category;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        => _provider.ScopeProvider.Push(state);

    public bool IsEnabled(LogLevel logLevel)
        => logLevel >= LogLevel.Information || (logLevel <= LogLevel.Debug && _options.ShowDebug);

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
            return;

        var message = formatter(state, exception);
        _provider.Write(_category, logLevel, message, exception);
    }
}