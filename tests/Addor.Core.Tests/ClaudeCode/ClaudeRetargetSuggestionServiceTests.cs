using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Addor.Core.Auth;
using Addor.Core.ClaudeCode;
using Addor.Core.Configuration;
using Addor.Core.Notifications;
using Addor.Core.Triage;
using Xunit;

namespace Addor.Core.Tests.ClaudeCode;

public sealed class ClaudeRetargetSuggestionServiceTests
{
    private static readonly MentionNotification SampleNotification = new()
    {
        Id = "wi-123",
        SourceKind = NotificationSourceKind.WorkItem,
        ItemId = 123,
        SourceLabel = "Bug",
        Title = "Settings window flickers",
        Project = "Addor",
        AuthorDisplayName = "Alex",
        Snippet = "Flicker on theme change",
        FullMessage = "The settings window flickers when switching themes.",
        DeepLinkUrl = "https://dev.azure.com/contoso/Addor/_workitems/edit/123",
        MentionedAtUtc = new DateTimeOffset(2026, 12, 9, 11, 0, 0, TimeSpan.Zero)
    };

    private static readonly IReadOnlyList<RepositoryMapping> SampleMappings =
    [
        new RepositoryMapping
        {
            Name = "Addor",
            LocalPath = @"C:\secret\repos\addor",
            Description = "WPF desktop tray app"
        }
    ];

    [Fact]
    public async Task SuggestAsync_WhenTriageDisabled_ReturnsDeterministicFallbackWithoutHttpCall()
    {
        var called = false;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            called = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        var configService = new StubConfigService(new AppConfig
        {
            TriageEnabled = false,
            RepositoryMappings = SampleMappings
        });
        var service = new OpenAiCompatibleClaudeRetargetSuggestionService(new HttpClient(handler), configService);

        var result = await service.SuggestAsync(SampleNotification);

        Assert.False(called);
        Assert.False(result.UsedAi);
        Assert.Contains("disabled", result.FallbackReason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Addor", result.SuggestedRepositoryName);
        Assert.Equal(@"C:\secret\repos\addor", result.SuggestedLocalPath);
        Assert.Contains("Bug #123", result.SuggestedPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SuggestAsync_WhenEndpointReturnsValidJson_ReturnsAiSuggestionAndOmitsLocalPathFromPayload()
    {
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (request, _) =>
        {
            capturedBody = await request.Content!.ReadAsStringAsync();
            var envelope = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        message = new
                        {
                            content = """{"repository":"Addor","prompt":"Fix theme flicker in Bug #123.","reasoning":"Matches WPF tray app."}"""
                        }
                    }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(envelope, Encoding.UTF8, "application/json")
            };
        });

        var configService = new StubConfigService(new AppConfig
        {
            TriageEnabled = true,
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen2.5:7b",
            TriageTimeoutSeconds = 5,
            RepositoryMappings = SampleMappings
        });
        var service = new OpenAiCompatibleClaudeRetargetSuggestionService(new HttpClient(handler), configService);

        var result = await service.SuggestAsync(SampleNotification);

        Assert.NotNull(capturedBody);
        Assert.DoesNotContain(@"C:\secret\repos\addor", capturedBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WPF desktop tray app", capturedBody, StringComparison.Ordinal);

        Assert.True(result.UsedAi);
        Assert.Null(result.FallbackReason);
        Assert.Equal("Addor", result.SuggestedRepositoryName);
        Assert.Equal(@"C:\secret\repos\addor", result.SuggestedLocalPath);
        Assert.Equal("Fix theme flicker in Bug #123.", result.SuggestedPrompt);
        Assert.Equal("Matches WPF tray app.", result.Reasoning);
    }

    [Fact]
    public async Task SuggestAsync_OnHttpErrorNetworkErrorOrTimeout_ReturnsDeterministicFallback()
    {
        var httpErrorHandler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        var networkErrorHandler = new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException("Connection refused"));
        var timeoutHandler = new StubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var config = new AppConfig
        {
            TriageEnabled = true,
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen2.5:7b",
            TriageTimeoutSeconds = 1,
            RepositoryMappings = SampleMappings
        };
        var configService = new StubConfigService(config);

        var httpResult = await new OpenAiCompatibleClaudeRetargetSuggestionService(
            new HttpClient(httpErrorHandler), configService).SuggestAsync(SampleNotification);
        Assert.False(httpResult.UsedAi);
        Assert.Contains("HTTP 500", httpResult.FallbackReason, StringComparison.Ordinal);

        var netResult = await new OpenAiCompatibleClaudeRetargetSuggestionService(
            new HttpClient(networkErrorHandler), configService).SuggestAsync(SampleNotification);
        Assert.False(netResult.UsedAi);
        Assert.Contains("Network error", netResult.FallbackReason, StringComparison.OrdinalIgnoreCase);

        var timeoutResult = await new OpenAiCompatibleClaudeRetargetSuggestionService(
            new HttpClient(timeoutHandler), configService).SuggestAsync(SampleNotification);
        Assert.False(timeoutResult.UsedAi);
        Assert.Contains("timed out", timeoutResult.FallbackReason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(TriageProvider.ClaudeCli, "claude", "-p --model {model}", "sonnet")]
    [InlineData(TriageProvider.CodexCli, "codex", "exec -m {model} -", "gpt-4o-mini")]
    public async Task SuggestAsync_WhenCliProviderConfigured_InvokesCliAndParsesJsonSuggestion(
        TriageProvider provider,
        string cliCommand,
        string cliArguments,
        string modelName)
    {
        var runner = new StubProcessRunner(_ => new ProcessRunResult(
            0,
            """{"repository":"Addor","prompt":"Investigate theme flicker in Bug #123.","reasoning":"Matches WPF tray app."}""",
            string.Empty));
        var configService = new StubConfigService(new AppConfig
        {
            TriageEnabled = true,
            TriageProvider = provider,
            TriageCliCommand = cliCommand,
            TriageCliArguments = cliArguments,
            TriageModelName = modelName,
            TriageTimeoutSeconds = 10,
            RepositoryMappings = SampleMappings
        });
        var service = new OpenAiCompatibleClaudeRetargetSuggestionService(
            new HttpClient(new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("HTTP should not be called."))),
            configService,
            processRunner: runner);

        var result = await service.SuggestAsync(SampleNotification);

        var request = Assert.Single(runner.Requests);
        Assert.Contains(modelName, request.Arguments);
        Assert.NotNull(request.StandardInput);
        Assert.Contains("Settings window flickers", request.StandardInput!, StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\secret\repos\addor", request.StandardInput!, StringComparison.OrdinalIgnoreCase);

        Assert.True(result.UsedAi);
        Assert.Null(result.FallbackReason);
        Assert.Equal("Addor", result.SuggestedRepositoryName);
        Assert.Equal(@"C:\secret\repos\addor", result.SuggestedLocalPath);
        Assert.Equal("Investigate theme flicker in Bug #123.", result.SuggestedPrompt);
        Assert.Equal("Matches WPF tray app.", result.Reasoning);
    }

    [Fact]
    public void BuildUserPrompt_WhenRegenerationContextEmptyOrWhitespace_MatchesInitialPrompt()
    {
        var baseline = OpenAiCompatibleClaudeRetargetSuggestionService.BuildUserPrompt(
            SampleNotification,
            SampleMappings);

        var whitespaceExtra = OpenAiCompatibleClaudeRetargetSuggestionService.BuildUserPrompt(
            SampleNotification,
            SampleMappings,
            new ClaudeRetargetRegenerationContext(
                ExtraContext: "   \t\r\n ",
                CurrentRepositoryName: "Addor",
                CurrentModelLevel: RetargetModelLevel.High,
                CurrentPrompt: "Existing prompt"));

        var nullExtra = OpenAiCompatibleClaudeRetargetSuggestionService.BuildUserPrompt(
            SampleNotification,
            SampleMappings,
            new ClaudeRetargetRegenerationContext(
                ExtraContext: null,
                CurrentRepositoryName: "Addor",
                CurrentModelLevel: RetargetModelLevel.Mid,
                CurrentPrompt: "Existing prompt"));

        Assert.Equal(baseline, whitespaceExtra);
        Assert.Equal(baseline, nullExtra);
        Assert.DoesNotContain("Current Draft:", whitespaceExtra, StringComparison.Ordinal);
        Assert.DoesNotContain("User Extra Instructions:", whitespaceExtra, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildUserPrompt_WhenExtraContextProvided_IncludesCurrentDraftAndTruncatesLongInputs()
    {
        var longPrompt = new string('P', OpenAiCompatibleTriageClassifier.MaxMessageBodyChars + 250) + "TAIL_PROMPT";
        var longExtra = new string('E', OpenAiCompatibleTriageClassifier.MaxMessageBodyChars + 250) + "TAIL_EXTRA";

        var prompt = OpenAiCompatibleClaudeRetargetSuggestionService.BuildUserPrompt(
            SampleNotification,
            SampleMappings,
            new ClaudeRetargetRegenerationContext(
                ExtraContext: longExtra,
                CurrentRepositoryName: "Addor",
                CurrentModelLevel: RetargetModelLevel.High,
                CurrentPrompt: longPrompt));

        Assert.Contains("Current Draft:", prompt, StringComparison.Ordinal);
        Assert.Contains("Repository: Addor", prompt, StringComparison.Ordinal);
        Assert.Contains("ModelLevel: high", prompt, StringComparison.Ordinal);
        Assert.Contains("User Extra Instructions:", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("TAIL_PROMPT", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("TAIL_EXTRA", prompt, StringComparison.Ordinal);
        Assert.Contains(new string('P', OpenAiCompatibleTriageClassifier.MaxMessageBodyChars), prompt, StringComparison.Ordinal);
        Assert.Contains(new string('E', OpenAiCompatibleTriageClassifier.MaxMessageBodyChars), prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SuggestAsync_WithRegenerationContext_SendsCurrentDraftAndExtraInstructionsToEndpoint()
    {
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (request, _) =>
        {
            capturedBody = await request.Content!.ReadAsStringAsync();
            var envelope = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        message = new
                        {
                            content = """{"repository":"Addor","prompt":"Updated prompt with tests.","modelLevel":"high","reasoning":"Adjusted per user instructions."}"""
                        }
                    }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(envelope, Encoding.UTF8, "application/json")
            };
        });

        var configService = new StubConfigService(new AppConfig
        {
            TriageEnabled = true,
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen2.5:7b",
            TriageTimeoutSeconds = 5,
            RepositoryMappings = SampleMappings
        });
        var service = new OpenAiCompatibleClaudeRetargetSuggestionService(new HttpClient(handler), configService);

        var result = await service.SuggestAsync(
            SampleNotification,
            new ClaudeRetargetRegenerationContext(
                ExtraContext: "Use high model and focus on unit tests",
                CurrentRepositoryName: "Addor",
                CurrentModelLevel: RetargetModelLevel.Low,
                CurrentPrompt: "Old starter prompt"));

        Assert.NotNull(capturedBody);
        Assert.DoesNotContain(@"C:\secret\repos\addor", capturedBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Current Draft:", capturedBody, StringComparison.Ordinal);
        Assert.Contains("Repository: Addor", capturedBody, StringComparison.Ordinal);
        Assert.Contains("ModelLevel: low", capturedBody, StringComparison.Ordinal);
        Assert.Contains("Old starter prompt", capturedBody, StringComparison.Ordinal);
        Assert.Contains("User Extra Instructions:", capturedBody, StringComparison.Ordinal);
        Assert.Contains("Use high model and focus on unit tests", capturedBody, StringComparison.Ordinal);

        Assert.True(result.UsedAi);
        Assert.Equal("Updated prompt with tests.", result.SuggestedPrompt);
        Assert.Equal(RetargetModelLevel.High, result.SuggestedModelLevel);
    }

    [Fact]
    public async Task SuggestAsync_BatchWhenTriageDisabled_ReturnsBatchDeterministicFallback()
    {
        var called = false;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            called = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        var configService = new StubConfigService(new AppConfig
        {
            TriageEnabled = false,
            RepositoryMappings = SampleMappings
        });
        var service = new OpenAiCompatibleClaudeRetargetSuggestionService(new HttpClient(handler), configService);

        IReadOnlyList<MentionNotification> batch =
        [
            SampleNotification,
            SampleNotification with
            {
                Id = "wi-124",
                AuthorDisplayName = "Maya",
                Priority = NotificationPriority.P2,
                FullMessage = "Verify light theme contrast as well."
            }
        ];

        var result = await service.SuggestAsync(batch);

        Assert.False(called);
        Assert.False(result.UsedAi);
        Assert.Equal("Addor", result.SuggestedRepositoryName);
        Assert.Contains("2 items", result.SuggestedPrompt, StringComparison.Ordinal);
        Assert.Contains("1. Alex:", result.SuggestedPrompt, StringComparison.Ordinal);
        Assert.Contains("2. [P2] Maya:", result.SuggestedPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SuggestAsync_BatchWhenEndpointSucceeds_SendsMaxTokens1024AndParsesUnifiedModelLevel()
    {
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (request, _) =>
        {
            capturedBody = await request.Content!.ReadAsStringAsync();
            var envelope = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        message = new
                        {
                            content = """{"repository":"Addor","prompt":"1. Fix theme flicker.\n2. Verify light theme contrast.","modelLevel":"high","reasoning":"Consolidated both theme issues."}"""
                        }
                    }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(envelope, Encoding.UTF8, "application/json")
            };
        });

        var configService = new StubConfigService(new AppConfig
        {
            TriageEnabled = true,
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen2.5:7b",
            TriageTimeoutSeconds = 5,
            RepositoryMappings = SampleMappings
        });
        var service = new OpenAiCompatibleClaudeRetargetSuggestionService(new HttpClient(handler), configService);

        IReadOnlyList<MentionNotification> batch =
        [
            SampleNotification with { Priority = NotificationPriority.P1 },
            SampleNotification with
            {
                Id = "wi-124",
                AuthorDisplayName = "Maya",
                Priority = NotificationPriority.P2,
                FullMessage = "Verify light theme contrast.",
                DeepLinkUrl = "https://dev.azure.com/contoso/Addor/_workitems/edit/124"
            }
        ];

        var result = await service.SuggestAsync(batch);

        Assert.NotNull(capturedBody);
        using var payload = JsonDocument.Parse(capturedBody!);
        Assert.Equal(1024, payload.RootElement.GetProperty("max_tokens").GetInt32());

        var userContent = payload.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Contains("Notification Batch (2 items):", userContent, StringComparison.Ordinal);
        Assert.Contains("1. Author: Alex", userContent, StringComparison.Ordinal);
        Assert.Contains("Priority: P1", userContent, StringComparison.Ordinal);
        Assert.Contains("2. Author: Maya", userContent, StringComparison.Ordinal);
        Assert.Contains("Priority: P2", userContent, StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\secret\repos\addor", capturedBody!, StringComparison.OrdinalIgnoreCase);

        Assert.True(result.UsedAi);
        Assert.Equal("Addor", result.SuggestedRepositoryName);
        Assert.Equal(RetargetModelLevel.High, result.SuggestedModelLevel);
        Assert.Equal("1. Fix theme flicker.\n2. Verify light theme contrast.", result.SuggestedPrompt);
    }

    [Fact]
    public async Task SuggestAsync_BatchOnHttpError_ReturnsBatchDeterministicFallback()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var configService = new StubConfigService(new AppConfig
        {
            TriageEnabled = true,
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen2.5:7b",
            TriageTimeoutSeconds = 5,
            RepositoryMappings = SampleMappings
        });
        var service = new OpenAiCompatibleClaudeRetargetSuggestionService(new HttpClient(handler), configService);

        IReadOnlyList<MentionNotification> batch =
        [
            SampleNotification,
            SampleNotification with { Id = "wi-124", AuthorDisplayName = "Maya", FullMessage = "Second note" }
        ];

        var result = await service.SuggestAsync(batch);

        Assert.False(result.UsedAi);
        Assert.Contains("HTTP 503", result.FallbackReason, StringComparison.Ordinal);
        Assert.Contains("2 items", result.SuggestedPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildBatchUserPrompt_BoundsMessageBodiesAcrossItemsTo12000Chars()
    {
        var item1Body = new string('X', 7500) + "TAIL_ONE";
        var item2Body = new string('Y', 7500) + "TAIL_TWO";
        var item3Body = new string('Z', 7500) + "TAIL_THREE";

        IReadOnlyList<MentionNotification> batch =
        [
            SampleNotification with { Id = "1", FullMessage = item1Body },
            SampleNotification with { Id = "2", FullMessage = item2Body },
            SampleNotification with { Id = "3", FullMessage = item3Body }
        ];

        var prompt = OpenAiCompatibleClaudeRetargetSuggestionService.BuildBatchUserPrompt(batch, SampleMappings);

        Assert.DoesNotContain("TAIL_ONE", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("TAIL_TWO", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("TAIL_THREE", prompt, StringComparison.Ordinal);

        var countX = prompt.Count(c => c == 'X');
        var countY = prompt.Count(c => c == 'Y');
        var countZ = prompt.Count(c => c == 'Z');
        Assert.Equal(4000, countX);
        Assert.Equal(4000, countY);
        Assert.Equal(4000, countZ);
        Assert.True(countX + countY + countZ <= OpenAiCompatibleClaudeRetargetSuggestionService.MaxBatchTotalChars);
    }

    [Fact]
    public void BuildBatchUserPrompt_WithManyItems_NeverExceedsMaxBatchTotalChars()
    {
        var batch = Enumerable.Range(1, 80)
            .Select(i => SampleNotification with
            {
                Id = $"id-{i}",
                FullMessage = new string('X', 500)
            })
            .ToArray();

        var prompt = OpenAiCompatibleClaudeRetargetSuggestionService.BuildBatchUserPrompt(batch, SampleMappings);
        var countX = prompt.Count(c => c == 'X');

        Assert.Equal(OpenAiCompatibleClaudeRetargetSuggestionService.MaxBatchTotalChars, countX);
    }

    [Fact]
    public async Task SuggestAsync_BatchWithRegenerationContext_IncludesDraftAndExtraInstructions()
    {
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (request, _) =>
        {
            capturedBody = await request.Content!.ReadAsStringAsync();
            var envelope = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        message = new
                        {
                            content = """{"repository":"Addor","prompt":"Consolidated prompt with test plan.","modelLevel":"mid","reasoning":"Included test plan."}"""
                        }
                    }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(envelope, Encoding.UTF8, "application/json")
            };
        });

        var configService = new StubConfigService(new AppConfig
        {
            TriageEnabled = true,
            TriageEndpointUrl = "http://localhost:11434/v1",
            TriageModelName = "qwen2.5:7b",
            TriageTimeoutSeconds = 5,
            RepositoryMappings = SampleMappings
        });
        var service = new OpenAiCompatibleClaudeRetargetSuggestionService(new HttpClient(handler), configService);

        IReadOnlyList<MentionNotification> batch =
        [
            SampleNotification,
            SampleNotification with { Id = "wi-124", AuthorDisplayName = "Maya", FullMessage = "Check dark mode too." }
        ];

        var result = await service.SuggestAsync(
            batch,
            new ClaudeRetargetRegenerationContext(
                ExtraContext: "Group into UI and test checklists",
                CurrentRepositoryName: "Addor",
                CurrentModelLevel: RetargetModelLevel.High,
                CurrentPrompt: "Existing batch draft"));

        Assert.NotNull(capturedBody);
        Assert.Contains("Notification Batch (2 items):", capturedBody!, StringComparison.Ordinal);
        Assert.Contains("Current Draft:", capturedBody!, StringComparison.Ordinal);
        Assert.Contains("Existing batch draft", capturedBody!, StringComparison.Ordinal);
        Assert.Contains("User Extra Instructions:", capturedBody!, StringComparison.Ordinal);
        Assert.Contains("Group into UI and test checklists", capturedBody!, StringComparison.Ordinal);

        Assert.True(result.UsedAi);
        Assert.Equal(RetargetModelLevel.Mid, result.SuggestedModelLevel);
        Assert.Equal("Consolidated prompt with test plan.", result.SuggestedPrompt);
    }

    private sealed class StubProcessRunner(Func<ProcessRunRequest, ProcessRunResult> handler) : IProcessRunner
    {
        public List<ProcessRunRequest> Requests { get; } = [];

        public Task<ProcessRunResult> RunAsync(ProcessRunRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(handler(request));
        }
    }

    private sealed class StubConfigService(AppConfig current) : IConfigService
    {
        public string ConfigFilePath => "config.json";
        public AppConfig Current => current;
#pragma warning disable CS0067
        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged;
#pragma warning restore CS0067
        public ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false) =>
            ConfigValidationResult.Valid;
        public AppConfig Load() => current;
        public AppConfig Save(AppConfig config) => config;
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
