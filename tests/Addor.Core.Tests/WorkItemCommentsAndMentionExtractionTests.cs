using System.Net;
using System.Net.Http;
using System.Text;
using Addor.Core.Auth;
using Addor.Core.WorkItems;
using Xunit;

namespace Addor.Core.Tests;

public sealed class WorkItemCommentsAndMentionExtractionTests
{
    private static readonly Guid CurrentUserId = Guid.Parse("a1b2c3d4-e5f6-4789-abcd-ef0123456789");
    private static readonly Guid OtherUserId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Fact]
    public async Task GetWorkItemCommentsAsync_SendsExpectedGetRequestHeadersAndBearerToken()
    {
        HttpMethod? capturedMethod = null;
        string? capturedUri = null;
        string? capturedAccept = null;
        string? capturedFedAuthRedirect = null;
        string? capturedAuthHeader = null;

        var innerHandler = new RecordingHttpMessageHandler((req, _) =>
        {
            capturedMethod = req.Method;
            capturedUri = req.RequestUri?.AbsoluteUri;
            capturedAccept = req.Headers.Accept.ToString();
            capturedFedAuthRedirect = req.Headers.TryGetValues("X-TFS-FedAuthRedirect", out var values)
                ? string.Join(",", values)
                : null;
            capturedAuthHeader = req.Headers.Authorization?.ToString();

            return Task.FromResult(CreateJsonResponse("""
            {
              "totalCount": 1,
              "count": 1,
              "comments": [
                {
                  "id": 10,
                  "workItemId": 42,
                  "text": "<div>Hello <a data-vss-mention=\"version:2.0,a1b2c3d4-e5f6-4789-abcd-ef0123456789\">@User</a></div>",
                  "createdBy": {
                    "id": "11111111-2222-3333-4444-555555555555",
                    "displayName": "Ada Lovelace",
                    "uniqueName": "ada@contoso.com"
                  },
                  "createdDate": "2026-12-07T12:00:00Z",
                  "mentions": [
                    {
                      "targetId": "A1B2C3D4-E5F6-4789-ABCD-EF0123456789",
                      "artifactId": "42",
                      "artifactType": "WorkItem",
                      "commentId": 10
                    }
                  ]
                }
              ]
            }
            """));
        });

        var tokenProvider = new StubCachingTokenProvider(
            new AccessTokenResult("ado-comments-token-xyz", DateTimeOffset.UtcNow.AddHours(1)));
        var authTracker = new AuthStateTracker();

        using var authHandler = new AzdoAuthDelegatingHandler(tokenProvider, authTracker)
        {
            InnerHandler = innerHandler
        };
        using var httpClient = new HttpClient(authHandler);
        var client = new WorkItemApiClient(httpClient);

        var comments = await client.GetWorkItemCommentsAsync("https://dev.azure.com/contoso/", "My Project", 42);

        Assert.Equal(HttpMethod.Get, capturedMethod);
        Assert.Equal(
            "https://dev.azure.com/contoso/My%20Project/_apis/wit/workitems/42/comments?api-version=7.1-preview.4",
            capturedUri);
        Assert.Contains("application/json", capturedAccept);
        Assert.Equal("Suppress", capturedFedAuthRedirect);
        Assert.Equal("Bearer ado-comments-token-xyz", capturedAuthHeader);
        Assert.Equal(AuthState.Authenticated, authTracker.CurrentState);

        var comment = Assert.Single(comments);
        Assert.Equal(10, comment.Id);
        Assert.Equal(42, comment.WorkItemId);
        Assert.Equal("Ada Lovelace", comment.AuthorDisplayName);
        Assert.Equal("ada@contoso.com", comment.AuthorUniqueName);
        var mention = Assert.Single(comment.Mentions);
        Assert.Equal("A1B2C3D4-E5F6-4789-ABCD-EF0123456789", mention.TargetId);
    }

    [Fact]
    public async Task GetWorkItemCommentsAsync_FollowsJsonAndHeaderContinuationTokensAndDeduplicates()
    {
        var requestedUris = new List<string>();

        var handler = new RecordingHttpMessageHandler((req, _) =>
        {
            var uri = req.RequestUri!.AbsoluteUri;
            requestedUris.Add(uri);

            if (!uri.Contains("continuationToken=", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateJsonResponse("""
                {
                  "totalCount": 3,
                  "count": 1,
                  "continuationToken": "page+2/token=abc",
                  "comments": [
                    {
                      "id": 101,
                      "text": "First page comment",
                      "createdDate": "2026-12-07T10:00:00Z"
                    }
                  ]
                }
                """));
            }

            if (uri.Contains("continuationToken=page%2B2%2Ftoken%3Dabc", StringComparison.Ordinal))
            {
                var response = CreateJsonResponse("""
                {
                  "totalCount": 3,
                  "count": 2,
                  "comments": [
                    {
                      "id": 101,
                      "text": "Duplicate from page 1",
                      "createdDate": "2026-12-07T10:00:00Z"
                    },
                    {
                      "id": 102,
                      "text": "Second page comment",
                      "createdDate": "2026-12-07T10:05:00Z"
                    }
                  ]
                }
                """);
                response.Headers.Add("x-ms-continuationtoken", "page3-header-token");
                return Task.FromResult(response);
            }

            return Task.FromResult(CreateJsonResponse("""
            {
              "totalCount": 3,
              "count": 1,
              "comments": [
                {
                  "id": 103,
                  "text": "Third page comment",
                  "createdDate": "2026-12-07T10:10:00Z"
                }
              ]
            }
            """));
        });

        using var httpClient = new HttpClient(handler);
        var client = new WorkItemApiClient(httpClient);

        var comments = await client.GetWorkItemCommentsAsync("https://dev.azure.com/contoso", "Core", 500);

        Assert.Equal(3, requestedUris.Count);
        Assert.Equal(
            "https://dev.azure.com/contoso/Core/_apis/wit/workitems/500/comments?api-version=7.1-preview.4",
            requestedUris[0]);
        Assert.Equal(
            "https://dev.azure.com/contoso/Core/_apis/wit/workitems/500/comments?api-version=7.1-preview.4&continuationToken=page%2B2%2Ftoken%3Dabc",
            requestedUris[1]);
        Assert.Equal(
            "https://dev.azure.com/contoso/Core/_apis/wit/workitems/500/comments?api-version=7.1-preview.4&continuationToken=page3-header-token",
            requestedUris[2]);

        Assert.Equal([101, 102, 103], comments.Select(c => c.Id).ToArray());
        Assert.Equal("First page comment", comments[0].Text);
    }

    [Fact]
    public async Task GetWorkItemCommentsAsync_RepeatedContinuationToken_StopsGracefully()
    {
        var callCount = 0;
        var handler = new RecordingHttpMessageHandler((_, _) =>
        {
            callCount++;
            return Task.FromResult(CreateJsonResponse("""
            {
              "count": 1,
              "continuationToken": "stuck-token",
              "comments": [
                {
                  "id": 1,
                  "text": "Comment 1",
                  "createdDate": "2026-12-07T10:00:00Z"
                }
              ]
            }
            """));
        });

        using var httpClient = new HttpClient(handler);
        var client = new WorkItemApiClient(httpClient);

        var comments = await client.GetWorkItemCommentsAsync("https://dev.azure.com/contoso", "Core", 77);

        Assert.Equal(2, callCount);
        Assert.Single(comments);
    }

    [Fact]
    public async Task GetWorkItemCommentsAsync_HandlesMissingNullMentionsFallbacksAndDeletedComments()
    {
        var handler = new RecordingHttpMessageHandler((_, _) => Task.FromResult(CreateJsonResponse("""
        {
          "count": 5,
          "comments": [
            {
              "id": 1,
              "text": "No mentions property at all"
            },
            {
              "id": 2,
              "renderedText": "<p>Fallback rendered text</p>",
              "mentions": null,
              "createdBy": {
                "uniqueName": "fallback@contoso.com"
              },
              "modifiedDate": "2026-12-07T11:30:00Z"
            },
            {
              "id": 3,
              "text": "Empty mentions array and null entry",
              "mentions": [ null, { "targetId": "  " }, { "targetId": "a1b2c3d4-e5f6-4789-abcd-ef0123456789" } ]
            },
            {
              "id": 4,
              "text": "Deleted comment",
              "isDeleted": true,
              "mentions": [ { "targetId": "a1b2c3d4-e5f6-4789-abcd-ef0123456789" } ]
            },
            null
          ]
        }
        """)));

        using var httpClient = new HttpClient(handler);
        var client = new WorkItemApiClient(httpClient);

        var comments = await client.GetWorkItemCommentsAsync("https://dev.azure.com/contoso", "Core", 88);

        Assert.Equal(4, comments.Count);

        Assert.Empty(comments[0].Mentions);
        Assert.Equal("Unknown", comments[0].AuthorDisplayName);
        Assert.Equal(88, comments[0].WorkItemId);

        Assert.Equal("<p>Fallback rendered text</p>", comments[1].Text);
        Assert.Equal("fallback@contoso.com", comments[1].AuthorDisplayName);
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 11, 30, 0, TimeSpan.Zero), comments[1].CreatedAt);
        Assert.Empty(comments[1].Mentions);

        var mention = Assert.Single(comments[2].Mentions);
        Assert.Equal(CurrentUserId.ToString("D"), mention.TargetId);

        Assert.True(comments[3].IsDeleted);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NonAuthoritativeInformation)]
    public async Task GetWorkItemCommentsAsync_HttpErrorStatusCodes_PropagateHttpRequestException(HttpStatusCode statusCode)
    {
        var handler = new RecordingHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent("""{"message":"error"}""", Encoding.UTF8, "application/json")
            }));

        using var httpClient = new HttpClient(handler);
        var client = new WorkItemApiClient(httpClient);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetWorkItemCommentsAsync("https://dev.azure.com/contoso", "Core", 12));

        Assert.Equal(statusCode, ex.StatusCode);
    }

    [Fact]
    public async Task GetWorkItemCommentsAsync_HtmlSignInResponse_ThrowsUnauthorized()
    {
        var handler = new RecordingHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><body>Sign in</body></html>", Encoding.UTF8, "text/html")
            }));

        using var httpClient = new HttpClient(handler);
        var client = new WorkItemApiClient(httpClient);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetWorkItemCommentsAsync("https://dev.azure.com/contoso", "Core", 12));

        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
    }

    [Fact]
    public void ExtractMentions_MatchesGuidsCaseInsensitivelyDeduplicatesPerCommentAndIncludesSelfMentions()
    {
        var workItem = CreateWorkItemMetadata(htmlUrl: "https://dev.azure.com/contoso/Core/_workitems/edit/300");
        var comments = new List<WorkItemComment>
        {
            new()
            {
                Id = 1,
                WorkItemId = 300,
                Text = "Uppercase GUID mention",
                AuthorId = OtherUserId.ToString("D"),
                AuthorDisplayName = "Grace Hopper",
                CreatedAt = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero),
                Mentions =
                [
                    new WorkItemCommentMention { TargetId = CurrentUserId.ToString("D").ToUpperInvariant() },
                    new WorkItemCommentMention { TargetId = $"{{{CurrentUserId:D}}}" }
                ]
            },
            new()
            {
                Id = 2,
                WorkItemId = 300,
                Text = "Other user mentioned",
                AuthorId = OtherUserId.ToString("D"),
                AuthorDisplayName = "Grace Hopper",
                CreatedAt = new DateTimeOffset(2026, 12, 7, 12, 5, 0, TimeSpan.Zero),
                Mentions =
                [
                    new WorkItemCommentMention { TargetId = OtherUserId.ToString("D") }
                ]
            },
            new()
            {
                Id = 3,
                WorkItemId = 300,
                Text = "Self mention",
                AuthorId = $" {CurrentUserId.ToString("D").ToUpperInvariant()} ",
                AuthorDisplayName = "Current User",
                CreatedAt = new DateTimeOffset(2026, 12, 7, 12, 10, 0, TimeSpan.Zero),
                Mentions =
                [
                    new WorkItemCommentMention { TargetId = CurrentUserId.ToString("D") }
                ]
            },
            new()
            {
                Id = 4,
                WorkItemId = 300,
                Text = "Deleted mention",
                AuthorId = OtherUserId.ToString("D"),
                AuthorDisplayName = "Grace Hopper",
                IsDeleted = true,
                CreatedAt = new DateTimeOffset(2026, 12, 7, 12, 15, 0, TimeSpan.Zero),
                Mentions =
                [
                    new WorkItemCommentMention { TargetId = CurrentUserId.ToString("D") }
                ]
            },
            new()
            {
                Id = 5,
                WorkItemId = 300,
                Text = "No mentions",
                AuthorId = OtherUserId.ToString("D"),
                AuthorDisplayName = "Grace Hopper",
                CreatedAt = new DateTimeOffset(2026, 12, 7, 12, 20, 0, TimeSpan.Zero),
                Mentions = []
            }
        };

        var extractor = new WorkItemMentionExtractor();

        var extracted = extractor.ExtractMentions(workItem, comments, CurrentUserId);
        Assert.Equal([1, 3], extracted.Select(m => m.CommentId).ToArray());
        Assert.Equal("wi:300:comment:1", extracted[0].MentionKey);
        Assert.Equal("wi:300:comment:3", extracted[1].MentionKey);
    }

    [Fact]
    public void FormatSnippet_StripsHtmlTagsScriptsStylesDecodesEntitiesAndTruncates()
    {
        const string html = """
            <div>
              <style>.mention { color: red; }</style>
              <script>alert('xss')</script>
              <p>Hello <a href="#" data-vss-mention="version:2.0,a1b2c3d4">@Jaroslaw</a>,</p>
              <p>Please check &amp; review &lt;ConfigService&gt; &quot;path&quot; &#39;A&#39;&nbsp;&nbsp;&nbsp;ASAP.<br/>Thanks!</p>
            </div>
            """;

        var full = HtmlSnippetFormatter.FormatSnippet(html);
        Assert.Equal(
            "Hello @Jaroslaw, Please check & review <ConfigService> \"path\" 'A' ASAP. Thanks!",
            full);

        var truncated = HtmlSnippetFormatter.FormatSnippet(html, maxLength: 35);
        Assert.Equal("Hello @Jaroslaw, Please check &...", truncated);
        Assert.True(truncated.Length <= 35);

        Assert.Equal(string.Empty, HtmlSnippetFormatter.FormatSnippet("   <div><br/></div>  "));
        Assert.Equal(string.Empty, HtmlSnippetFormatter.FormatSnippet(null));
    }

    [Fact]
    public void ExtractMentions_DeepLinkUsesMetadataHtmlUrlOrFallsBackToOrgAndEscapedProject()
    {
        var extractor = new WorkItemMentionExtractor();
        var comments = new[]
        {
            new WorkItemComment
            {
                Id = 9,
                WorkItemId = 42,
                Text = "Ping",
                AuthorId = OtherUserId.ToString("D"),
                AuthorDisplayName = "Ada",
                CreatedAt = DateTimeOffset.UtcNow,
                Mentions = [new WorkItemCommentMention { TargetId = CurrentUserId.ToString("D") }]
            }
        };

        var withHtmlUrl = CreateWorkItemMetadata(
            id: 42,
            project: "Core Platform",
            htmlUrl: "https://dev.azure.com/contoso/Core%20Platform/_workitems/edit/42");
        var explicitLinkResult = extractor.ExtractMentions(withHtmlUrl, comments, CurrentUserId);
        Assert.Equal(
            "https://dev.azure.com/contoso/Core%20Platform/_workitems/edit/42",
            Assert.Single(explicitLinkResult).DeepLinkUrl);

        var withoutHtmlUrl = CreateWorkItemMetadata(id: 42, project: "Core Platform", htmlUrl: string.Empty);
        var fallbackLinkResult = extractor.ExtractMentions(
            withoutHtmlUrl,
            comments,
            CurrentUserId,
            organizationUrl: "contoso");
        Assert.Equal(
            "https://dev.azure.com/contoso/Core%20Platform/_workitems/edit/42",
            Assert.Single(fallbackLinkResult).DeepLinkUrl);
    }

    [Fact]
    public async Task EndToEnd_FetchesSampleAdoCommentsAndExtractsStructuredMentions()
    {
        var handler = new RecordingHttpMessageHandler((req, _) =>
        {
            var uri = req.RequestUri!.AbsoluteUri;
            if (!uri.Contains("continuationToken=", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateJsonResponse("""
                {
                  "totalCount": 3,
                  "count": 2,
                  "continuationToken": "next-page-2",
                  "comments": [
                    {
                      "id": 1001,
                      "workItemId": 789,
                      "text": "<div>Just an update without mentions.</div>",
                      "createdBy": {
                        "id": "11111111-2222-3333-4444-555555555555",
                        "displayName": "Ada Lovelace",
                        "uniqueName": "ada@contoso.com"
                      },
                      "createdDate": "2026-12-07T09:00:00Z"
                    },
                    {
                      "id": 1002,
                      "workItemId": 789,
                      "text": "<p>Hey <a href=\"#\" data-vss-mention=\"version:2.0,a1b2c3d4-e5f6-4789-abcd-ef0123456789\">@Jaroslaw</a>, can you verify the <b>429 retry</b> &amp; tray icon?</p>",
                      "createdBy": {
                        "id": "11111111-2222-3333-4444-555555555555",
                        "displayName": "Ada Lovelace",
                        "uniqueName": "ada@contoso.com"
                      },
                      "createdDate": "2026-12-07T09:15:00Z",
                      "mentions": [
                        {
                          "targetId": "A1B2C3D4-E5F6-4789-ABCD-EF0123456789",
                          "artifactId": "789",
                          "artifactType": "WorkItem",
                          "commentId": 1002
                        }
                      ]
                    }
                  ]
                }
                """));
            }

            var testUserDisplayName = Environment.GetEnvironmentVariable("TEST_USER_DISPLAY_NAME");
            if (string.IsNullOrWhiteSpace(testUserDisplayName))
            {
                testUserDisplayName = "Alex Example";
            }

            return Task.FromResult(CreateJsonResponse("""
            {
              "totalCount": 3,
              "count": 1,
              "comments": [
                {
                  "id": 1003,
                  "workItemId": 789,
                  "text": "<div><a data-vss-mention=\"version:2.0,a1b2c3d4-e5f6-4789-abcd-ef0123456789\">@Jaroslaw</a> self note</div>",
                  "createdBy": {
                    "id": "a1b2c3d4-e5f6-4789-abcd-ef0123456789",
                    "displayName": "__TEST_USER_DISPLAY_NAME__",
                    "uniqueName": "jaroslaw@contoso.com"
                  },
                  "createdDate": "2026-12-07T09:30:00Z",
                  "mentions": [
                    {
                      "targetId": "a1b2c3d4-e5f6-4789-abcd-ef0123456789",
                      "artifactId": "789",
                      "artifactType": "WorkItem",
                      "commentId": 1003
                    }
                  ]
                }
              ]
            }
            """.Replace("__TEST_USER_DISPLAY_NAME__", testUserDisplayName, StringComparison.Ordinal)));
        });

        using var httpClient = new HttpClient(handler);
        var client = new WorkItemApiClient(httpClient);
        var extractor = new WorkItemMentionExtractor();

        var workItem = CreateWorkItemMetadata(
            id: 789,
            title: "Verify ADO comment polling",
            workItemType: "User Story",
            project: "Addor Core",
            htmlUrl: string.Empty);

        var comments = await client.GetWorkItemCommentsAsync("https://dev.azure.com/contoso", "Addor Core", 789);
        var mentions = extractor.ExtractMentions(
            workItem,
            comments,
            CurrentUserId,
            organizationUrl: "https://dev.azure.com/contoso");

        Assert.Equal(3, comments.Count);
        Assert.Equal(2, mentions.Count);
        var extracted = mentions[0];

        Assert.Equal("wi:789:comment:1002", extracted.MentionKey);
        Assert.Equal(789, extracted.WorkItemId);
        Assert.Equal("User Story", extracted.WorkItemType);
        Assert.Equal("Verify ADO comment polling", extracted.Title);
        Assert.Equal("Addor Core", extracted.Project);
        Assert.Equal(1002, extracted.CommentId);
        Assert.Equal("Ada Lovelace", extracted.AuthorDisplayName);
        Assert.Equal("ada@contoso.com", extracted.AuthorUniqueName);
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 9, 15, 0, TimeSpan.Zero), extracted.MentionedAt);
        Assert.Equal("Hey @Jaroslaw, can you verify the 429 retry & tray icon?", extracted.Snippet);
        Assert.Equal("Hey @Jaroslaw, can you verify the 429 retry & tray icon?", extracted.FullMessage);
        Assert.Equal("https://dev.azure.com/contoso/Addor%20Core/_workitems/edit/789", extracted.DeepLinkUrl);
    }

    [Fact]
    public void FormatFullMessage_PreservesParagraphsLineBreaksEntitiesAndCollapsesBlankLines()
    {
        const string html = """
            <div>
              <style>.mention { color: red; }</style>
              <script>alert('xss')</script>
              <h2>Status&nbsp;&nbsp;Update</h2>
              <p>Hello   <a href="#" data-vss-mention="version:2.0,a1b2c3d4">@Jaroslaw</a>,<br/>Line&nbsp;&nbsp;two   here.</p>
              <blockquote>Quoted &amp; verified</blockquote>
              <ul>
                <li>Item &lt;1&gt;</li>
                <li>Item 2</li>
              </ul>
              <table><tr><td>Row A</td></tr>
              <tr><td>Row B</td></tr></table>
              <pre>code line 1
              code line 2</pre>
            </div>
            """;

        var formatted = HtmlSnippetFormatter.FormatFullMessage(html);

        var expected = string.Join("\n", [
            "Status Update",
            "",
            "Hello @Jaroslaw,",
            "Line two here.",
            "",
            "Quoted & verified",
            "",
            "Item <1>",
            "Item 2",
            "",
            "Row A",
            "Row B",
            "",
            "code line 1",
            "code line 2"
        ]);

        Assert.Equal(expected, formatted);
        Assert.Equal(string.Empty, HtmlSnippetFormatter.FormatFullMessage(null));
        Assert.Equal(string.Empty, HtmlSnippetFormatter.FormatFullMessage("   \t  \r\n  "));
        Assert.Equal(string.Empty, HtmlSnippetFormatter.FormatFullMessage("  <div><br/><p>&nbsp;</p></div> "));
        Assert.Throws<ArgumentOutOfRangeException>(() => HtmlSnippetFormatter.FormatFullMessage("hi", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => HtmlSnippetFormatter.FormatFullMessage("hi", -5));
    }

    [Fact]
    public void FormatFullMessage_NormalizesRawNewlinesAndCapsLength()
    {
        const string plain = "  First\t\tline  \r\n\r\n\r\n\r\n  Second\u00A0\u00A0line  \r\n  Third line  ";
        Assert.Equal("First line\n\nSecond line\nThird line", HtmlSnippetFormatter.FormatFullMessage(plain));

        var capped = HtmlSnippetFormatter.FormatFullMessage("Hello\n\nWorld and more text", maxLength: 16);
        Assert.Equal("Hello\n\nWorld...", capped);
        Assert.True(capped.Length <= 16);

        Assert.Equal("Hel", HtmlSnippetFormatter.FormatFullMessage("Hello", maxLength: 3));
        Assert.Equal("H", HtmlSnippetFormatter.FormatFullMessage("Hello", maxLength: 1));
    }

    [Fact]
    public void ExtractMentions_PopulatesFullMessageAndNullWhenEmptyAfterFormatting()
    {
        var extractor = new WorkItemMentionExtractor();
        var workItem = CreateWorkItemMetadata(id: 501);
        var comments = new[]
        {
            new WorkItemComment
            {
                Id = 1,
                WorkItemId = 501,
                Text = "<p>First paragraph</p><p>Second<br/>line &amp; more</p>",
                AuthorId = OtherUserId.ToString("D"),
                AuthorDisplayName = "Ada",
                CreatedAt = DateTimeOffset.UtcNow,
                Mentions = [new WorkItemCommentMention { TargetId = CurrentUserId.ToString("D") }]
            },
            new WorkItemComment
            {
                Id = 2,
                WorkItemId = 501,
                Text = "<div><script>alert(1)</script><br/></div>",
                AuthorId = OtherUserId.ToString("D"),
                AuthorDisplayName = "Ada",
                CreatedAt = DateTimeOffset.UtcNow,
                Mentions = [new WorkItemCommentMention { TargetId = CurrentUserId.ToString("D") }]
            }
        };

        var extracted = extractor.ExtractMentions(workItem, comments, CurrentUserId);

        Assert.Equal(2, extracted.Count);
        Assert.Equal("First paragraph\n\nSecond\nline & more", extracted[0].FullMessage);
        Assert.Equal("First paragraph Second line & more", extracted[0].Snippet);
        Assert.Null(extracted[1].FullMessage);
        Assert.Equal(string.Empty, extracted[1].Snippet);
    }

    private static WorkItemMetadata CreateWorkItemMetadata(
        int id = 300,
        string title = "Fix tray icon",
        string workItemType = "Bug",
        string project = "Core",
        string htmlUrl = "https://dev.azure.com/contoso/Core/_workitems/edit/300")
    {
        return new WorkItemMetadata
        {
            Id = id,
            Title = title,
            WorkItemType = workItemType,
            TeamProject = project,
            HtmlUrl = htmlUrl
        };
    }

    private static HttpResponseMessage CreateJsonResponse(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class RecordingHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return handler(request, cancellationToken);
        }
    }

    private sealed class StubCachingTokenProvider(AccessTokenResult token) : ICachingAzdoTokenProvider
    {
        public Task<AccessTokenResult> GetAccessTokenAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(token);

        public Task<AccessTokenResult> RefreshAccessTokenAsync(
            string? staleAccessToken = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(token);

        public void Invalidate(string? staleAccessToken = null)
        {
        }
    }
}
