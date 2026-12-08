using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Addor.Core.Logging;

/// <summary>
/// Writes structured JSON-lines log entries to daily rolling files in the configured directory.
/// </summary>
public sealed partial class StructuredFileLoggerProvider : ILoggerProvider
{
    public const long DefaultMaxFileSizeBytes = 5L * 1024 * 1024;
    public const int DefaultMaxRetainedFiles = 5;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _logDirectory;
    private readonly LogLevel _minLevel;
    private readonly Func<DateTimeOffset> _clock;
    private readonly long _maxFileSizeBytes;
    private readonly int _maxRetainedFiles;
    private readonly Lock _writeLock = new();
    private string? _lastActiveFilePath;
    private bool _disposed;

    public StructuredFileLoggerProvider(
        string logDirectory,
        LogLevel minLevel = LogLevel.Information,
        Func<DateTimeOffset>? clock = null,
        long maxFileSizeBytes = DefaultMaxFileSizeBytes,
        int maxRetainedFiles = DefaultMaxRetainedFiles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxFileSizeBytes, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxRetainedFiles, 0);

        _logDirectory = logDirectory;
        _minLevel = minLevel;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _maxFileSizeBytes = maxFileSizeBytes;
        _maxRetainedFiles = maxRetainedFiles;
    }

    public ILogger CreateLogger(string categoryName) =>
        new StructuredFileLogger(this, categoryName);

    internal bool IsEnabled(LogLevel logLevel) =>
        !_disposed && logLevel != LogLevel.None && logLevel >= _minLevel;

    internal void WriteEntry(
        string category,
        LogLevel logLevel,
        EventId eventId,
        string message,
        Exception? exception)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        var now = _clock().ToUniversalTime();
        var sanitizedMessage = LogSecretRedactor.Redact(message) ?? string.Empty;
        var sanitizedException = LogSecretRedactor.Redact(exception?.ToString());

        var entry = new StructuredLogEntry(
            Timestamp: now.ToString("O"),
            Level: logLevel.ToString(),
            Category: category,
            EventId: eventId.Id,
            Message: sanitizedMessage,
            Exception: sanitizedException);

        var line = JsonSerializer.Serialize(entry, JsonOptions);

        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            Directory.CreateDirectory(_logDirectory);
            var dateStamp = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var activeFilePath = Path.Combine(_logDirectory, $"addor-{dateStamp}.log");
            var isNewFile = !File.Exists(activeFilePath);
            var rotated = false;

            if (!isNewFile)
            {
                var existingLength = new FileInfo(activeFilePath).Length;
                var entryByteCount = Utf8NoBom.GetByteCount(line) + Utf8NoBom.GetByteCount(Environment.NewLine);
                if (existingLength > 0 &&
                    (existingLength >= _maxFileSizeBytes || existingLength + entryByteCount > _maxFileSizeBytes))
                {
                    RotateActiveFile(dateStamp, activeFilePath);
                    rotated = true;
                    isNewFile = true;
                }
            }

            using (var stream = new FileStream(
                       activeFilePath,
                       FileMode.Append,
                       FileAccess.Write,
                       FileShare.ReadWrite))
            using (var writer = new StreamWriter(stream, Utf8NoBom))
            {
                writer.WriteLine(line);
                writer.Flush();
            }

            if (rotated ||
                isNewFile ||
                !string.Equals(_lastActiveFilePath, activeFilePath, StringComparison.OrdinalIgnoreCase))
            {
                EnforceRetention(activeFilePath);
                _lastActiveFilePath = activeFilePath;
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
    }

    private void RotateActiveFile(string dateStamp, string activeFilePath)
    {
        var existingArchives = new List<(int Index, string Path)>();
        var archiveRegex = RotatedArchiveRegex();

        foreach (var path in Directory.EnumerateFiles(_logDirectory, $"addor-{dateStamp}.*.log"))
        {
            var fileName = Path.GetFileName(path);
            var match = archiveRegex.Match(fileName);
            if (match.Success &&
                string.Equals(match.Groups["date"].Value, dateStamp, StringComparison.Ordinal) &&
                int.TryParse(match.Groups["index"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
            {
                existingArchives.Add((index, path));
            }
        }

        foreach (var archive in existingArchives.OrderByDescending(static x => x.Index))
        {
            var nextPath = Path.Combine(_logDirectory, $"addor-{dateStamp}.{archive.Index + 1}.log");
            File.Move(archive.Path, nextPath, overwrite: true);
        }

        var firstArchivePath = Path.Combine(_logDirectory, $"addor-{dateStamp}.1.log");
        File.Move(activeFilePath, firstArchivePath, overwrite: true);
    }

    private void EnforceRetention(string activeFilePath)
    {
        var logFiles = Directory.EnumerateFiles(_logDirectory, "addor-*.log")
            .Select(CreateRetentionEntry)
            .ToList();

        if (logFiles.Count <= _maxRetainedFiles)
        {
            return;
        }

        var orderedNewestFirst = logFiles
            .OrderByDescending(x => string.Equals(x.FullPath, activeFilePath, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(x => x.DateStamp, StringComparer.Ordinal)
            .ThenBy(x => x.RotationIndex)
            .ThenByDescending(x => x.LastWriteTimeUtc)
            .ThenBy(x => x.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        for (var i = _maxRetainedFiles; i < orderedNewestFirst.Count; i++)
        {
            try
            {
                File.Delete(orderedNewestFirst[i].FullPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static LogFileRetentionEntry CreateRetentionEntry(string fullPath)
    {
        var fileName = Path.GetFileName(fullPath);
        var match = LogFilePatternRegex().Match(fileName);
        var dateStamp = match.Success ? match.Groups["date"].Value : string.Empty;
        var rotationIndex = match.Success
            ? (match.Groups["index"].Success &&
               int.TryParse(match.Groups["index"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 0)
            : int.MaxValue;

        var lastWriteTimeUtc = File.Exists(fullPath) ? File.GetLastWriteTimeUtc(fullPath) : DateTime.MinValue;
        return new LogFileRetentionEntry(fullPath, fileName, dateStamp, rotationIndex, lastWriteTimeUtc);
    }

    [GeneratedRegex(
        @"^addor-(?<date>\d{8})\.(?<index>\d+)\.log$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex RotatedArchiveRegex();

    [GeneratedRegex(
        @"^addor-(?<date>\d{8})(?:\.(?<index>\d+))?\.log$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex LogFilePatternRegex();

    private sealed record LogFileRetentionEntry(
        string FullPath,
        string FileName,
        string DateStamp,
        int RotationIndex,
        DateTime LastWriteTimeUtc);

    private sealed record StructuredLogEntry(
        [property: JsonPropertyName("timestamp")] string Timestamp,
        [property: JsonPropertyName("level")] string Level,
        [property: JsonPropertyName("category")] string Category,
        [property: JsonPropertyName("eventId")] int EventId,
        [property: JsonPropertyName("message")] string Message,
        [property: JsonPropertyName("exception")] string? Exception);

    private sealed class StructuredFileLogger(StructuredFileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => provider.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            ArgumentNullException.ThrowIfNull(formatter);
            var message = formatter(state, exception);
            provider.WriteEntry(category, logLevel, eventId, message, exception);
        }
    }
}

public static class LoggingBuilderExtensions
{
    /// <summary>
    /// Registers <see cref="StructuredFileLoggerProvider"/> to write JSON-lines logs under <paramref name="logDirectory"/>.
    /// </summary>
    public static ILoggingBuilder AddStructuredFileLogger(
        this ILoggingBuilder builder,
        string logDirectory,
        LogLevel minLevel = LogLevel.Information,
        long maxFileSizeBytes = StructuredFileLoggerProvider.DefaultMaxFileSizeBytes,
        int maxRetainedFiles = StructuredFileLoggerProvider.DefaultMaxRetainedFiles)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);

        builder.AddProvider(new StructuredFileLoggerProvider(
            logDirectory,
            minLevel,
            clock: null,
            maxFileSizeBytes: maxFileSizeBytes,
            maxRetainedFiles: maxRetainedFiles));
        return builder;
    }
}
