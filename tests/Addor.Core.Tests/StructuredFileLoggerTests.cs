using System.Diagnostics;
using System.Text.Json;
using Addor.Core.Logging;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Addor.Core.Tests;

public sealed class StructuredFileLoggerTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-log-tests-{Guid.NewGuid():N}");

    [Fact]
    public void Log_CreatesMissingDirectoryAndWritesStructuredJsonLine()
    {
        var fixedTime = new DateTimeOffset(2026, 12, 7, 15, 30, 0, TimeSpan.Zero);
        using var provider = new StructuredFileLoggerProvider(_tempDir, LogLevel.Information, () => fixedTime);
        var logger = provider.CreateLogger("Addor.Tests.Sample");

        var exception = new InvalidOperationException("Boom");
        logger.LogError(new EventId(42, "TestEvent"), exception, "Failure in {Component}", "Poller");

        var expectedFile = Path.Combine(_tempDir, "addor-20261207.log");
        Assert.True(File.Exists(expectedFile));

        var lines = File.ReadAllLines(expectedFile);
        var line = Assert.Single(lines);

        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        Assert.Equal("2026-12-07T15:30:00.0000000+00:00", root.GetProperty("timestamp").GetString());
        Assert.Equal("Error", root.GetProperty("level").GetString());
        Assert.Equal("Addor.Tests.Sample", root.GetProperty("category").GetString());
        Assert.Equal(42, root.GetProperty("eventId").GetInt32());
        Assert.Equal("Failure in Poller", root.GetProperty("message").GetString());
        Assert.Contains("InvalidOperationException: Boom", root.GetProperty("exception").GetString());
    }

    [Fact]
    public void Log_FiltersEntriesBelowMinimumLevel()
    {
        var fixedTime = new DateTimeOffset(2026, 12, 7, 15, 30, 0, TimeSpan.Zero);
        using var provider = new StructuredFileLoggerProvider(_tempDir, LogLevel.Warning, () => fixedTime);
        var logger = provider.CreateLogger("Addor.Tests.Filter");

        logger.LogInformation("Ignored info");
        logger.LogWarning("Recorded warning");

        var expectedFile = Path.Combine(_tempDir, "addor-20261207.log");
        var lines = File.ReadAllLines(expectedFile);
        var line = Assert.Single(lines);

        using var doc = JsonDocument.Parse(line);
        Assert.Equal("Warning", doc.RootElement.GetProperty("level").GetString());
        Assert.Equal("Recorded warning", doc.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public void Log_RotatesActiveFileWhenSizeExceedsMaxFileSizeBytes()
    {
        var fixedTime = new DateTimeOffset(2026, 12, 7, 15, 30, 0, TimeSpan.Zero);
        const long maxFileSizeBytes = 512;
        using var provider = new StructuredFileLoggerProvider(
            _tempDir,
            LogLevel.Information,
            () => fixedTime,
            maxFileSizeBytes: maxFileSizeBytes,
            maxRetainedFiles: 10);
        var logger = provider.CreateLogger("Addor.Tests.Rotation");

        for (var i = 1; i <= 8; i++)
        {
            logger.LogInformation("Entry {Index} payload {Payload}", i, new string('A', 120));
        }

        var files = Directory.GetFiles(_tempDir, "addor-*.log");
        Assert.True(files.Length >= 3, $"Expected multiple rotated files, got {files.Length}");

        var activeFile = Path.Combine(_tempDir, "addor-20261207.log");
        var firstArchive = Path.Combine(_tempDir, "addor-20261207.1.log");
        Assert.True(File.Exists(activeFile));
        Assert.True(File.Exists(firstArchive));

        foreach (var file in files)
        {
            Assert.True(new FileInfo(file).Length <= maxFileSizeBytes);
        }

        var allLines = files.SelectMany(File.ReadAllLines).ToList();
        Assert.Equal(8, allLines.Count);
        Assert.Contains("Entry 8 payload", File.ReadAllText(activeFile));
    }

    [Fact]
    public void Log_EnforcesMaxRetainedFilesAcrossRotations()
    {
        var fixedTime = new DateTimeOffset(2026, 12, 7, 15, 30, 0, TimeSpan.Zero);
        using var provider = new StructuredFileLoggerProvider(
            _tempDir,
            LogLevel.Information,
            () => fixedTime,
            maxFileSizeBytes: 256,
            maxRetainedFiles: 3);
        var logger = provider.CreateLogger("Addor.Tests.Retention.Rotations");

        for (var i = 1; i <= 10; i++)
        {
            logger.LogInformation("Rotated entry {Index} {Pad}", i, new string('B', 110));
        }

        var fileNames = Directory.GetFiles(_tempDir, "addor-*.log")
            .Select(static x => Path.GetFileName(x)!)
            .OrderBy(static x => x, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(3, fileNames.Length);
        Assert.Equal(["addor-20261207.1.log", "addor-20261207.2.log", "addor-20261207.log"], fileNames);
        Assert.Contains("Rotated entry 10", File.ReadAllText(Path.Combine(_tempDir, "addor-20261207.log")));
    }

    [Fact]
    public void Log_EnforcesMaxRetainedFilesAcrossMultipleDays()
    {
        var currentTime = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        using var provider = new StructuredFileLoggerProvider(
            _tempDir,
            LogLevel.Information,
            () => currentTime,
            maxFileSizeBytes: 1024 * 1024,
            maxRetainedFiles: 3);
        var logger = provider.CreateLogger("Addor.Tests.Retention.Days");

        for (var day = 0; day < 5; day++)
        {
            logger.LogInformation("Day {Day} message", day + 1);
            currentTime = currentTime.AddDays(1);
        }

        var fileNames = Directory.GetFiles(_tempDir, "addor-*.log")
            .Select(static x => Path.GetFileName(x)!)
            .OrderBy(static x => x, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(["addor-20261203.log", "addor-20261204.log", "addor-20261205.log"], fileNames);
    }

    [Fact]
    public void Log_RedactsSecretsInMessageAndException()
    {
        var fixedTime = new DateTimeOffset(2026, 12, 7, 15, 30, 0, TimeSpan.Zero);
        using var provider = new StructuredFileLoggerProvider(_tempDir, LogLevel.Information, () => fixedTime);
        var logger = provider.CreateLogger("Addor.Tests.Redaction");

        const string jwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c";
        const string bearerSecret = "my-super-secret-bearer";
        const string basicSecret = "dXNlcjpwYXNz";
        const string customAuthSecret = "custom-scheme-secret";
        const string jsonAccessToken = "cli-access-token-value";
        const string jsonSnakeAccessToken = "oauth-access-token-value";
        const string jsonRefreshToken = "oauth-refresh-token-value";
        const string jsonClientSecret = "oauth-client-secret-value";
        const string queryAccessToken = "query-access-secret";
        const string patSecret = "my-ado-pat-secret";

        var exception = new InvalidOperationException(
            $"Auth failed: Authorization: Bearer {bearerSecret}; " +
            $"Authorization: Basic {basicSecret}; " +
            $"Authorization: CustomScheme {customAuthSecret}; " +
            $"JWT={jwt}; " +
            $"{{\"accessToken\": \"{jsonAccessToken}\", \"access_token\": \"{jsonSnakeAccessToken}\", " +
            $"\"refresh_token\": \"{jsonRefreshToken}\", \"client_secret\": \"{jsonClientSecret}\"}}; " +
            $"url=https://dev.azure.com/org/_apis?access_token={queryAccessToken}&api-version=7.1 pat={patSecret}");

        logger.LogError(
            exception,
            "Request failed with Bearer {Bearer}, JWT {Jwt}, and url https://dev.azure.com/org?access_token={QueryToken}&pat={Pat}",
            bearerSecret,
            jwt,
            queryAccessToken,
            patSecret);

        var filePath = Path.Combine(_tempDir, "addor-20261207.log");
        var rawLine = Assert.Single(File.ReadAllLines(filePath));

        string[] secrets =
        [
            jwt,
            bearerSecret,
            basicSecret,
            customAuthSecret,
            jsonAccessToken,
            jsonSnakeAccessToken,
            jsonRefreshToken,
            jsonClientSecret,
            queryAccessToken,
            patSecret
        ];

        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(secret, rawLine, StringComparison.Ordinal);
        }

        using var doc = JsonDocument.Parse(rawLine);
        var loggedMessage = doc.RootElement.GetProperty("message").GetString();
        var loggedException = doc.RootElement.GetProperty("exception").GetString();

        Assert.NotNull(loggedMessage);
        Assert.NotNull(loggedException);
        Assert.Contains("Bearer [REDACTED]", loggedMessage);
        Assert.Contains("access_token=[REDACTED]", loggedMessage);
        Assert.Contains("pat=[REDACTED]", loggedMessage);
        Assert.Contains("Authorization: [REDACTED]", loggedException);
        Assert.Contains("\"accessToken\": \"[REDACTED]\"", loggedException);
        Assert.Contains("\"access_token\": \"[REDACTED]\"", loggedException);
        Assert.Contains("\"refresh_token\": \"[REDACTED]\"", loggedException);
        Assert.Contains("\"client_secret\": \"[REDACTED]\"", loggedException);
        Assert.Contains("access_token=[REDACTED]", loggedException);
        Assert.Contains("pat=[REDACTED]", loggedException);
    }

    [Fact]
    public void AddStructuredFileLogger_AppliesConfiguredRotationAndRetention()
    {
        using var loggerFactory = LoggerFactory.Create(builder =>
            builder.AddStructuredFileLogger(
                _tempDir,
                LogLevel.Information,
                maxFileSizeBytes: 256,
                maxRetainedFiles: 2));

        var logger = loggerFactory.CreateLogger("Addor.Tests.Extension");
        for (var i = 0; i < 6; i++)
        {
            logger.LogInformation("Extension entry {Index} {Pad}", i, new string('C', 110));
        }

        var files = Directory.GetFiles(_tempDir, "addor-*.log");
        Assert.Equal(2, files.Length);
    }

    [Fact]
    public void ShellLogDirectoryOpener_CreatesMissingDirectoryAndStartsShellProcess()
    {
        var logsDir = Path.Combine(_tempDir, "nested", "logs");
        ProcessStartInfo? capturedStartInfo = null;
        var opener = new ShellLogDirectoryOpener(logsDir, startInfo => capturedStartInfo = startInfo);

        var opened = opener.OpenLogsDirectory();

        Assert.True(opened);
        Assert.True(Directory.Exists(logsDir));
        Assert.NotNull(capturedStartInfo);
        Assert.True(capturedStartInfo.UseShellExecute);
        Assert.Equal(logsDir, capturedStartInfo.FileName);
    }

    [Fact]
    public void ShellLogDirectoryOpener_ReturnsFalseWhenProcessStarterThrows()
    {
        var logsDir = Path.Combine(_tempDir, "logs");
        var opener = new ShellLogDirectoryOpener(
            logsDir,
            _ => throw new InvalidOperationException("Cannot launch explorer"));

        var opened = opener.OpenLogsDirectory();

        Assert.False(opened);
        Assert.True(Directory.Exists(logsDir));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
