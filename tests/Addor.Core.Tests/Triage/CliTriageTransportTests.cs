using System.Net.Http;
using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Core.Infrastructure;
using Addor.Core.Notifications;
using Addor.Core.Settings;
using Addor.Core.Triage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Core.Tests.Triage;

public sealed class CliTriageTransportTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-cli-triage-tests-{Guid.NewGuid():N}");

    [Fact]
    public async Task ClassifyAsync_ClaudeCliStdoutMode_PipesPromptToStdinAndParsesStdout()
    {
        var runner = new FakeProcessRunner(_ => new ProcessRunResult(0, "AI\n", string.Empty));
        using var httpClient = new HttpClient();
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient, processRunner: runner);

        var settings = new TriageEndpointSettings(
            EndpointUrl: string.Empty,
            ModelName: "haiku",
            Timeout: TimeSpan.FromSeconds(10),
            FallbackCategory: NotificationTriageCategory.H00man,
            Provider: TriageProvider.ClaudeCli,
            CliCommand: "claude",
            CliArguments: "-p --model {model}",
            CliOutputMode: TriageCliOutputMode.Stdout);

        var category = await classifier.ClassifyAsync(CreateNotification(), settings);

        Assert.Equal(NotificationTriageCategory.Ai, category);
        var request = Assert.Single(runner.Requests);
        Assert.Contains("-p", request.Arguments);
        Assert.Contains("--model", request.Arguments);
        Assert.Contains("haiku", request.Arguments);
        Assert.NotNull(request.StandardInput);
        Assert.Contains("Fix typo in README", request.StandardInput!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClassifyAndTagAsync_CodexCliMarkdownMode_ReadsResponseWrittenToOutputFile()
    {
        Directory.CreateDirectory(_tempDir);
        string? capturedOutputFile = null;

        var runner = new FakeProcessRunner(req =>
        {
            var outIndex = req.Arguments.ToList().IndexOf("-o");
            Assert.True(outIndex >= 0 && outIndex + 1 < req.Arguments.Count);
            capturedOutputFile = req.Arguments[outIndex + 1];
            Assert.EndsWith(".md", capturedOutputFile, StringComparison.OrdinalIgnoreCase);

            File.WriteAllText(capturedOutputFile, """{"category":"AI","tags":["Alice","Platform Team"]}""");
            return new ProcessRunResult(0, "Codex completed.", string.Empty);
        });

        using var httpClient = new HttpClient();
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient, processRunner: runner);

        var settings = new TriageEndpointSettings(
            EndpointUrl: string.Empty,
            ModelName: "gpt-4o-mini",
            Timeout: TimeSpan.FromSeconds(15),
            FallbackCategory: NotificationTriageCategory.H00man,
            Provider: TriageProvider.CodexCli,
            CliCommand: "codex",
            CliArguments: "exec -m {model} -o {outputFile} -",
            CliOutputMode: TriageCliOutputMode.MarkdownFile,
            CliOutputDirectory: _tempDir);

        var result = await classifier.ClassifyAndTagAsync(CreateNotification(), settings);

        Assert.Equal(NotificationTriageCategory.Ai, result.Category);
        Assert.Contains("Alice", result.Tags);
        Assert.Contains("Platform Team", result.Tags);
        Assert.NotNull(capturedOutputFile);
        Assert.True(File.Exists(capturedOutputFile));
    }

    [Fact]
    public async Task ClassifyAsync_MarkdownModeWithoutOutputFilePlaceholder_SavesStdoutToMarkdownFile()
    {
        Directory.CreateDirectory(_tempDir);
        var runner = new FakeProcessRunner(_ => new ProcessRunResult(0, "AI", string.Empty));
        using var httpClient = new HttpClient();
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient, processRunner: runner);

        var settings = new TriageEndpointSettings(
            EndpointUrl: string.Empty,
            ModelName: "haiku",
            Timeout: TimeSpan.FromSeconds(10),
            FallbackCategory: NotificationTriageCategory.H00man,
            Provider: TriageProvider.ClaudeCli,
            CliCommand: "claude",
            CliArguments: "-p --model {model}",
            CliOutputMode: TriageCliOutputMode.MarkdownFile,
            CliOutputDirectory: _tempDir);

        var category = await classifier.ClassifyAsync(CreateNotification(), settings);

        Assert.Equal(NotificationTriageCategory.Ai, category);
        var mdFiles = Directory.GetFiles(_tempDir, "*.md");
        var savedFile = Assert.Single(mdFiles);
        Assert.Equal("AI", File.ReadAllText(savedFile));
    }

    [Fact]
    public async Task TestConnectionAsync_CliProcessNonZeroExit_ReturnsFailureWithStderr()
    {
        var runner = new FakeProcessRunner(_ => new ProcessRunResult(1, string.Empty, "not authenticated"));
        using var httpClient = new HttpClient();
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient, processRunner: runner);

        var settings = new TriageEndpointSettings(
            EndpointUrl: string.Empty,
            ModelName: "haiku",
            Timeout: TimeSpan.FromSeconds(5),
            FallbackCategory: NotificationTriageCategory.H00man,
            Provider: TriageProvider.ClaudeCli,
            CliCommand: "claude",
            CliArguments: "-p --model {model}",
            CliOutputMode: TriageCliOutputMode.Stdout);

        var result = await classifier.TestConnectionAsync(settings);

        Assert.False(result.Succeeded);
        Assert.Contains("exited with code 1", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not authenticated", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SplitArguments_RespectsQuotedSegments()
    {
        var args = CliTriageProcessTransport.SplitArguments("""exec -m "{model}" -o "{outputFile}" -""");

        Assert.Equal(["exec", "-m", "{model}", "-o", "{outputFile}", "-"], args);
    }

    [Fact]
    public void ResolveInvocation_WrapsCmdShimOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const string fakeClaudeCmd = @"C:\Users\dev\AppData\Roaming\npm\claude.cmd";

        var (fileName, args) = CliTriageProcessTransport.ResolveInvocation(
            "claude",
            ["-p", "--model", "haiku"],
            getEnvironmentVariable: name => name == "APPDATA" ? @"C:\Users\dev\AppData\Roaming" : null,
            fileExists: path => string.Equals(path, fakeClaudeCmd, StringComparison.OrdinalIgnoreCase));

        Assert.Equal("cmd.exe", fileName);
        Assert.Equal(["/d", "/c", fakeClaudeCmd, "-p", "--model", "haiku"], args);
    }

    [Fact]
    public void AppConfigValidator_CliProvidersValidateCommandModelAndOutputDir()
    {
        var missingCommand = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true,
            TriageProvider = TriageProvider.CustomCli,
            TriageCliCommand = "   ",
            TriageCliArguments = "--model {model}",
            TriageModelName = string.Empty,
            TriageCliOutputDirectory = "relative/path"
        };

        var result = AppConfigValidator.Validate(missingCommand);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Field == nameof(AppConfig.TriageCliCommand));
        Assert.Contains(result.Errors, e => e.Field == nameof(AppConfig.TriageModelName));
        Assert.Contains(result.Errors, e => e.Field == nameof(AppConfig.TriageCliOutputDirectory));

        var validCli = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true,
            TriageProvider = TriageProvider.ClaudeCli,
            TriageCliCommand = "claude",
            TriageCliArguments = "-p --model {model}",
            TriageModelName = "haiku",
            TriageCliOutputMode = TriageCliOutputMode.MarkdownFile,
            TriageCliOutputDirectory = _tempDir
        };

        Assert.True(AppConfigValidator.Validate(validCli).IsValid);
    }

    [Fact]
    public void SettingsViewModel_SwitchingToCliProvidersAndOutputMode_UpdatesDefaultsAndPersists()
    {
        var configPath = Path.Combine(_tempDir, "config.json");
        var configService = new JsonConfigService(configPath, NullLogger<JsonConfigService>.Instance);
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true,
            TriageProvider = TriageProvider.Local
        });

        var vm = new SettingsViewModel(configService, new FakeStartupRegistrationService());
        Assert.True(vm.IsHttpTriageProvider);
        Assert.False(vm.IsCliTriageProvider);

        vm.TriageProvider = TriageProvider.ClaudeCli;
        Assert.False(vm.IsHttpTriageProvider);
        Assert.True(vm.IsCliTriageProvider);
        Assert.Equal("claude", vm.TriageCliCommand);
        Assert.Equal("-p --model {model}", vm.TriageCliArguments);
        Assert.Equal("claude-haiku-5-5", vm.TriageModelName);

        vm.TriageProvider = TriageProvider.CodexCli;
        Assert.Equal("codex", vm.TriageCliCommand);
        Assert.Equal("exec -m {model} -", vm.TriageCliArguments);
        Assert.Equal("gpt-6-luna", vm.TriageModelName);

        vm.TriageCliOutputMode = TriageCliOutputMode.MarkdownFile;
        Assert.True(vm.IsCliMarkdownOutputMode);
        Assert.Equal("exec -m {model} -o {outputFile} -", vm.TriageCliArguments);

        Assert.True(vm.TrySave());

        var reloaded = new JsonConfigService(configPath, NullLogger<JsonConfigService>.Instance).Load();
        Assert.Equal(TriageProvider.CodexCli, reloaded.TriageProvider);
        Assert.Equal("codex", reloaded.TriageCliCommand);
        Assert.Equal("exec -m {model} -o {outputFile} -", reloaded.TriageCliArguments);
        Assert.Equal(TriageCliOutputMode.MarkdownFile, reloaded.TriageCliOutputMode);
    }

    [Fact]
    public async Task ClassifyAsync_WithCliWorkingDirectory_PassesWorkingDirectoryAndFailsWhenMissing()
    {
        Directory.CreateDirectory(_tempDir);
        var runner = new FakeProcessRunner(_ => new ProcessRunResult(0, "AI", string.Empty));
        using var httpClient = new HttpClient();
        var classifier = new OpenAiCompatibleTriageClassifier(httpClient, processRunner: runner);

        var validSettings = new TriageEndpointSettings(
            EndpointUrl: string.Empty,
            ModelName: "claude-haiku-5-5",
            Timeout: TimeSpan.FromSeconds(10),
            FallbackCategory: NotificationTriageCategory.H00man,
            Provider: TriageProvider.ClaudeCli,
            CliCommand: "claude",
            CliArguments: "-p --model {model}",
            CliWorkingDirectory: _tempDir);

        var category = await classifier.ClassifyAsync(CreateNotification(), validSettings);

        Assert.Equal(NotificationTriageCategory.Ai, category);
        var request = Assert.Single(runner.Requests);
        Assert.Equal(_tempDir, request.WorkingDirectory);

        var missingDir = Path.Combine(_tempDir, "does-not-exist");
        var missingResult = await classifier.TestConnectionAsync(validSettings with { CliWorkingDirectory = missingDir });

        Assert.False(missingResult.Succeeded);
        Assert.Contains("does not exist", missingResult.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SettingsViewModel_TriageCliWorkingDirectory_ValidatesAndPersists()
    {
        Directory.CreateDirectory(_tempDir);
        var configPath = Path.Combine(_tempDir, "config.json");
        var configService = new JsonConfigService(configPath, NullLogger<JsonConfigService>.Instance);
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            TriageEnabled = true,
            TriageProvider = TriageProvider.ClaudeCli,
            TriageCliCommand = "claude",
            TriageCliArguments = "-p --model {model}",
            TriageModelName = "claude-haiku-5-5"
        });

        var vm = new SettingsViewModel(configService, new FakeStartupRegistrationService());
        vm.TriageCliWorkingDirectory = "relative/path";

        Assert.False(vm.TrySave());
        Assert.False(string.IsNullOrWhiteSpace(vm.TriageCliWorkingDirectoryError));

        vm.TriageCliWorkingDirectory = _tempDir;
        Assert.True(vm.TrySave());
        Assert.Null(vm.TriageCliWorkingDirectoryError);

        var reloaded = new JsonConfigService(configPath, NullLogger<JsonConfigService>.Instance).Load();
        Assert.Equal(_tempDir, reloaded.TriageCliWorkingDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static MentionNotification CreateNotification() => new()
    {
        Id = "test:pr:101",
        SourceKind = NotificationSourceKind.PullRequest,
        ItemId = 101,
        SourceLabel = "Pull Request",
        Title = "Fix typo in README",
        Project = "Core",
        AuthorDisplayName = "Alice",
        Snippet = "Please fix typo",
        FullMessage = "Please fix typo 'teh' -> 'the'.",
        DeepLinkUrl = "https://dev.azure.com/contoso/Core/_git/Repo/pullrequest/101",
        MentionedAtUtc = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero)
    };

    private sealed class FakeProcessRunner(Func<ProcessRunRequest, ProcessRunResult> handler) : IProcessRunner
    {
        public List<ProcessRunRequest> Requests { get; } = [];

        public Task<ProcessRunResult> RunAsync(ProcessRunRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(handler(request));
        }
    }

    private sealed class FakeStartupRegistrationService : IStartupRegistrationService
    {
        public string? LastError => null;
        public bool IsEnabled() => false;
        public bool SetEnabled(bool enabled) => true;
        public bool Reconcile(bool startWithWindows) => true;
    }
}
