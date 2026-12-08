using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Addor.Core.PullRequests;
using Xunit;

namespace Addor.Core.Tests;

public sealed class AzureDevOpsPrClientTests
{
    [Fact]
    public async Task GetActivePullRequestsAsync_PaginatesWithTopAndSkipStopsOnPartialPageAndDeduplicates()
    {
        var requestedUris = new List<string>();
        var acceptHeaders = new List<string>();
        var fedAuthHeaders = new List<string?>();

        var handler = new RecordingHttpMessageHandler((req, _) =>
        {
            requestedUris.Add(req.RequestUri!.AbsoluteUri);
            acceptHeaders.Add(req.Headers.Accept.ToString());
            fedAuthHeaders.Add(req.Headers.TryGetValues("X-TFS-FedAuthRedirect", out var values)
                ? string.Join(",", values)
                : null);

            var query = req.RequestUri.Query;
            if (query.Contains("$skip=0", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateJsonResponse("""
                {
                  "count": 2,
                  "value": [
                    {
                      "pullRequestId": 10,
                      "title": "PR ten",
                      "status": "active",
                      "repository": { "id": "repo-a", "name": "RepoA" }
                    },
                    {
                      "pullRequestId": 20,
                      "title": "PR twenty",
                      "status": "active",
                      "repository": { "id": "repo-a", "name": "RepoA" }
                    }
                  ]
                }
                """));
            }

            if (query.Contains("$skip=2", StringComparison.Ordinal))
            {
                // Contains duplicate (REPO-A, 20) and new (repo-a, 30)
                return Task.FromResult(CreateJsonResponse("""
                {
                  "count": 2,
                  "value": [
                    {
                      "pullRequestId": 20,
                      "title": "PR twenty duplicate",
                      "status": "active",
                      "repository": { "id": "REPO-A", "name": "RepoA" }
                    },
                    {
                      "pullRequestId": 30,
                      "title": "PR thirty",
                      "status": "active",
                      "repository": { "id": "repo-a", "name": "RepoA" }
                    }
                  ]
                }
                """));
            }

            // Partial page (1 < pageSize 2) with same PR ID in a different repo -> stops pagination
            return Task.FromResult(CreateJsonResponse("""
            {
              "count": 1,
              "value": [
                {
                  "pullRequestId": 20,
                  "title": "PR twenty repo-b",
                  "status": "active",
                  "repository": { "id": "repo-b", "name": "RepoB" }
                }
              ]
            }
            """));
        });

        using var httpClient = new HttpClient(handler);
        var client = new AzureDevOpsPrClient(httpClient, pageSize: 2);

        var prs = await client.GetActivePullRequestsAsync("https://dev.azure.com/contoso/");

        Assert.Equal(3, requestedUris.Count);
        Assert.Equal(
            "https://dev.azure.com/contoso/_apis/git/pullrequests?searchCriteria.status=active&$top=2&$skip=0&api-version=7.1",
            requestedUris[0]);
        Assert.Equal(
            "https://dev.azure.com/contoso/_apis/git/pullrequests?searchCriteria.status=active&$top=2&$skip=2&api-version=7.1",
            requestedUris[1]);
        Assert.Equal(
            "https://dev.azure.com/contoso/_apis/git/pullrequests?searchCriteria.status=active&$top=2&$skip=4&api-version=7.1",
            requestedUris[2]);

        Assert.All(acceptHeaders, h => Assert.Contains("application/json", h));
        Assert.All(fedAuthHeaders, h => Assert.Equal("Suppress", h));

        Assert.Equal(4, prs.Count);
        Assert.Equal(("repo-a", 10), (prs[0].RepositoryId, prs[0].PullRequestId));
        Assert.Equal(("repo-a", 20), (prs[1].RepositoryId, prs[1].PullRequestId));
        Assert.Equal("PR twenty", prs[1].Title);
        Assert.Equal(("repo-a", 30), (prs[2].RepositoryId, prs[2].PullRequestId));
        Assert.Equal(("repo-b", 20), (prs[3].RepositoryId, prs[3].PullRequestId));
    }

    [Fact]
    public async Task GetActivePullRequestsAsync_StopsOnEmptySecondPage()
    {
        var requestedUris = new List<string>();
        var handler = new RecordingHttpMessageHandler((req, _) =>
        {
            requestedUris.Add(req.RequestUri!.AbsoluteUri);
            if (req.RequestUri.Query.Contains("$skip=0", StringComparison.Ordinal))
            {
                return Task.FromResult(CreateJsonResponse("""
                {
                  "count": 2,
                  "value": [
                    { "pullRequestId": 1, "repository": { "id": "r1" } },
                    { "pullRequestId": 2, "repository": { "id": "r1" } }
                  ]
                }
                """));
            }

            return Task.FromResult(CreateJsonResponse("""{ "count": 0, "value": [] }"""));
        });

        using var httpClient = new HttpClient(handler);
        var client = new AzureDevOpsPrClient(httpClient, pageSize: 2);

        var prs = await client.GetActivePullRequestsAsync("contoso");

        Assert.Equal(2, requestedUris.Count);
        Assert.Equal(2, prs.Count);
    }

    [Fact]
    public async Task GetActivePullRequestsAsync_ScopesProjectAndRepositoryIdInRequestUrl()
    {
        var capturedUris = new List<string>();
        var handler = new RecordingHttpMessageHandler((req, _) =>
        {
            capturedUris.Add(req.RequestUri!.AbsoluteUri);
            return Task.FromResult(CreateJsonResponse("""{ "count": 0, "value": [] }"""));
        });

        using var httpClient = new HttpClient(handler);
        var client = new AzureDevOpsPrClient(httpClient, pageSize: 50);

        await client.GetActivePullRequestsAsync("contoso", project: "Core Platform", repositoryId: "repo/with space");
        await client.GetActivePullRequestsAsync("https://dev.azure.com/contoso/", project: "Core Platform", repositoryId: null);
        await client.GetActivePullRequestsAsync("https://dev.azure.com/contoso", project: null, repositoryId: "11111111-2222-3333-4444-555555555555");

        Assert.Equal(
            "https://dev.azure.com/contoso/Core%20Platform/_apis/git/pullrequests?searchCriteria.status=active&searchCriteria.repositoryId=repo%2Fwith%20space&$top=50&$skip=0&api-version=7.1",
            capturedUris[0]);
        Assert.Equal(
            "https://dev.azure.com/contoso/Core%20Platform/_apis/git/pullrequests?searchCriteria.status=active&$top=50&$skip=0&api-version=7.1",
            capturedUris[1]);
        Assert.Equal(
            "https://dev.azure.com/contoso/_apis/git/pullrequests?searchCriteria.status=active&searchCriteria.repositoryId=11111111-2222-3333-4444-555555555555&$top=50&$skip=0&api-version=7.1",
            capturedUris[2]);
    }

    [Fact]
    public async Task GetActivePullRequestsAsync_DeserializesMetadataRepoCreatorReviewersAndWebUrl()
    {
        var handler = new RecordingHttpMessageHandler((_, _) => Task.FromResult(CreateJsonResponse("""
        {
          "count": 2,
          "value": [
            {
              "pullRequestId": 421,
              "title": "Add PR poller",
              "status": "active",
              "creationDate": "2026-12-01T14:30:00Z",
              "url": "https://dev.azure.com/contoso/proj-1/_apis/git/repositories/repo-1/pullRequests/421",
              "repository": {
                "id": "repo-1",
                "name": "addor-repo",
                "url": "https://dev.azure.com/contoso/proj-1/_apis/git/repositories/repo-1",
                "webUrl": "https://dev.azure.com/contoso/Core%20Platform/_git/addor-repo",
                "project": {
                  "id": "proj-1",
                  "name": "Core Platform"
                }
              },
              "createdBy": {
                "id": "user-1",
                "displayName": "Alice Dev",
                "uniqueName": "alice@contoso.com"
              },
              "reviewers": [
                {
                  "id": "rev-1",
                  "displayName": "Bob Reviewer",
                  "uniqueName": "bob@contoso.com",
                  "vote": 10,
                  "isRequired": true,
                  "isContainer": false
                },
                {
                  "id": "group-1",
                  "displayName": "Platform Team",
                  "vote": 0,
                  "isRequired": false,
                  "isContainer": true
                }
              ]
            },
            {
              "pullRequestId": 422,
              "title": "Fallback URL PR",
              "status": 1,
              "creationDate": "2026-12-02T09:15:00+02:00",
              "repository": {
                "id": "repo-2",
                "name": "other repo",
                "project": {
                  "id": "proj-2",
                  "name": "Alpha Project"
                }
              },
              "createdBy": {
                "id": "user-2",
                "uniqueName": "charlie@contoso.com"
              },
              "reviewers": []
            }
          ]
        }
        """)));

        using var httpClient = new HttpClient(handler);
        var client = new AzureDevOpsPrClient(httpClient);

        var prs = await client.GetActivePullRequestsAsync("https://dev.azure.com/contoso");

        Assert.Equal(2, prs.Count);

        var first = prs[0];
        Assert.Equal(421, first.PullRequestId);
        Assert.Equal("Add PR poller", first.Title);
        Assert.Equal("repo-1", first.RepositoryId);
        Assert.Equal("addor-repo", first.RepositoryName);
        Assert.Equal("Core Platform", first.ProjectName);
        Assert.Equal("active", first.Status);
        Assert.Equal("user-1", first.CreatedById);
        Assert.Equal("Alice Dev", first.CreatedByDisplayName);
        Assert.Equal("alice@contoso.com", first.CreatedByUniqueName);
        Assert.Equal(DateTimeOffset.Parse("2026-12-01T14:30:00Z"), first.CreationDate);
        Assert.Equal("https://dev.azure.com/contoso/Core%20Platform/_git/addor-repo/pullrequest/421", first.WebUrl);

        Assert.Equal(2, first.Reviewers.Count);
        Assert.Equal("rev-1", first.Reviewers[0].Id);
        Assert.Equal("Bob Reviewer", first.Reviewers[0].DisplayName);
        Assert.Equal("bob@contoso.com", first.Reviewers[0].UniqueName);
        Assert.Equal(10, first.Reviewers[0].Vote);
        Assert.True(first.Reviewers[0].IsRequired);
        Assert.False(first.Reviewers[0].IsContainer);

        Assert.Equal("group-1", first.Reviewers[1].Id);
        Assert.Equal("Platform Team", first.Reviewers[1].DisplayName);
        Assert.Null(first.Reviewers[1].UniqueName);
        Assert.Equal(0, first.Reviewers[1].Vote);
        Assert.False(first.Reviewers[1].IsRequired);
        Assert.True(first.Reviewers[1].IsContainer);

        var second = prs[1];
        Assert.Equal(422, second.PullRequestId);
        Assert.Equal("active", second.Status);
        Assert.Equal("charlie@contoso.com", second.CreatedByDisplayName);
        Assert.Equal("https://dev.azure.com/contoso/Alpha%20Project/_git/other%20repo/pullrequest/422", second.WebUrl);
    }

    [Fact]
    public async Task GetPullRequestThreadsAsync_EscapesProjectAndRepoAndDeserializesStringAndNumericCommentTypes()
    {
        string? capturedUri = null;
        string? capturedAccept = null;
        string? capturedFedAuth = null;

        var handler = new RecordingHttpMessageHandler((req, _) =>
        {
            capturedUri = req.RequestUri!.AbsoluteUri;
            capturedAccept = req.Headers.Accept.ToString();
            capturedFedAuth = req.Headers.TryGetValues("X-TFS-FedAuthRedirect", out var values)
                ? string.Join(",", values)
                : null;

            return Task.FromResult(CreateJsonResponse("""
            {
              "count": 2,
              "value": [
                {
                  "id": 100,
                  "publishedDate": "2026-12-03T10:00:00Z",
                  "lastUpdatedDate": "2026-12-03T11:00:00Z",
                  "status": "active",
                  "isDeleted": false,
                  "comments": [
                    {
                      "id": 1,
                      "parentCommentId": 0,
                      "content": "Looks good @<user-2>",
                      "publishedDate": "2026-12-03T10:00:00Z",
                      "lastUpdatedDate": "2026-12-03T10:05:00Z",
                      "lastContentUpdatedDate": "2026-12-03T10:04:00Z",
                      "commentType": "text",
                      "isDeleted": false,
                      "author": {
                        "id": "user-1",
                        "displayName": "Alice",
                        "uniqueName": "alice@contoso.com"
                      }
                    },
                    {
                      "id": 2,
                      "parentCommentId": 1,
                      "content": "Deleted reply",
                      "publishedDate": "2026-12-03T10:30:00Z",
                      "lastUpdatedDate": "2026-12-03T11:00:00Z",
                      "lastContentUpdatedDate": "2026-12-03T10:35:00Z",
                      "commentType": 1,
                      "isDeleted": true,
                      "author": {
                        "id": "user-2",
                        "displayName": "Bob",
                        "uniqueName": "bob@contoso.com"
                      }
                    }
                  ]
                },
                {
                  "id": 101,
                  "publishedDate": "2026-12-03T12:00:00Z",
                  "status": 2,
                  "isDeleted": false,
                  "comments": [
                    { "id": 10, "content": "Unknown type", "commentType": 0, "publishedDate": "2026-12-03T12:00:00Z" },
                    { "id": 11, "content": "Code change", "commentType": 2, "publishedDate": "2026-12-03T12:01:00Z" },
                    { "id": 12, "content": "System event", "commentType": 3, "publishedDate": "2026-12-03T12:02:00Z" },
                    { "id": 13, "content": "String system", "commentType": "system", "publishedDate": "2026-12-03T12:03:00Z" }
                  ]
                }
              ]
            }
            """));
        });

        using var httpClient = new HttpClient(handler);
        var client = new AzureDevOpsPrClient(httpClient);

        var threads = await client.GetPullRequestThreadsAsync(
            "https://dev.azure.com/contoso/",
            "Core Platform",
            "repo/id with spaces",
            421);

        Assert.Equal(
            "https://dev.azure.com/contoso/Core%20Platform/_apis/git/repositories/repo%2Fid%20with%20spaces/pullRequests/421/threads?api-version=7.1",
            capturedUri);
        Assert.Contains("application/json", capturedAccept);
        Assert.Equal("Suppress", capturedFedAuth);

        Assert.Equal(2, threads.Count);

        var t1 = threads[0];
        Assert.Equal(100, t1.Id);
        Assert.Equal(421, t1.PullRequestId);
        Assert.Equal("repo/id with spaces", t1.RepositoryId);
        Assert.Equal("active", t1.Status);
        Assert.False(t1.IsDeleted);
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T10:00:00Z"), t1.PublishedDate);
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T11:00:00Z"), t1.LastUpdatedDate);
        Assert.Equal(2, t1.Comments.Count);

        var c1 = t1.Comments[0];
        Assert.Equal(1, c1.Id);
        Assert.Equal(100, c1.ThreadId);
        Assert.Equal(0, c1.ParentCommentId);
        Assert.Equal("Looks good @<user-2>", c1.Content);
        Assert.Equal("text", c1.CommentType);
        Assert.False(c1.IsDeleted);
        Assert.Equal("user-1", c1.AuthorId);
        Assert.Equal("Alice", c1.AuthorDisplayName);
        Assert.Equal("alice@contoso.com", c1.AuthorUniqueName);
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T10:00:00Z"), c1.PublishedDate);
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T10:05:00Z"), c1.LastUpdatedDate);
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T10:04:00Z"), c1.LastContentUpdatedDate);

        var c2 = t1.Comments[1];
        Assert.Equal(2, c2.Id);
        Assert.Equal(1, c2.ParentCommentId);
        Assert.Equal("text", c2.CommentType);
        Assert.True(c2.IsDeleted);

        var t2 = threads[1];
        Assert.Equal("fixed", t2.Status);
        Assert.Equal("unknown", t2.Comments[0].CommentType);
        Assert.Equal("codeChange", t2.Comments[1].CommentType);
        Assert.Equal("system", t2.Comments[2].CommentType);
        Assert.Equal("system", t2.Comments[3].CommentType);
    }

    [Fact]
    public async Task GetPullRequestThreadsAsync_WithoutProject_UsesOrgLevelEndpoint()
    {
        string? capturedUri = null;
        var handler = new RecordingHttpMessageHandler((req, _) =>
        {
            capturedUri = req.RequestUri!.AbsoluteUri;
            return Task.FromResult(CreateJsonResponse("""{ "count": 0, "value": [] }"""));
        });

        using var httpClient = new HttpClient(handler);
        var client = new AzureDevOpsPrClient(httpClient);

        var threads = await client.GetPullRequestThreadsAsync("contoso", null, "repo-guid", 77);

        Assert.Empty(threads);
        Assert.Equal(
            "https://dev.azure.com/contoso/_apis/git/repositories/repo-guid/pullRequests/77/threads?api-version=7.1",
            capturedUri);
    }

    [Fact]
    public async Task Http429_WithDeltaRetryAfter_RetriesClampedAndSucceeds()
    {
        var now = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);
        var timeProvider = new RecordingTimeProvider(now, autoFire: true);
        var attemptCount = 0;

        var handler = new RecordingHttpMessageHandler((_, _) =>
        {
            attemptCount++;
            if (attemptCount == 1)
            {
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(5));
                return Task.FromResult(r);
            }

            if (attemptCount == 2)
            {
                // Exceeds maxRetryDelay (15s) -> should clamp to 15s
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
                return Task.FromResult(r);
            }

            return Task.FromResult(CreateJsonResponse("""{ "count": 1, "value": [ { "pullRequestId": 99, "repository": { "id": "repo-1" } } ] }"""));
        });

        using var httpClient = new HttpClient(handler);
        var client = new AzureDevOpsPrClient(
            httpClient,
            timeProvider,
            maxRetries: 2,
            maxRetryDelay: TimeSpan.FromSeconds(15));

        var prs = await client.GetActivePullRequestsAsync("https://dev.azure.com/contoso");

        Assert.Equal(3, attemptCount);
        Assert.Single(prs);
        Assert.Equal(99, prs[0].PullRequestId);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)], timeProvider.RecordedDelays);
    }

    [Fact]
    public async Task Http429_WithHttpDateRetryAfter_RetriesUsingTimeProviderAndSucceeds()
    {
        var now = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);
        var timeProvider = new RecordingTimeProvider(now, autoFire: true);
        var attemptCount = 0;

        var handler = new RecordingHttpMessageHandler((_, _) =>
        {
            attemptCount++;
            if (attemptCount == 1)
            {
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(7));
                return Task.FromResult(r);
            }

            return Task.FromResult(CreateJsonResponse("""{ "count": 0, "value": [] }"""));
        });

        using var httpClient = new HttpClient(handler);
        var client = new AzureDevOpsPrClient(httpClient, timeProvider, maxRetries: 2);

        var threads = await client.GetPullRequestThreadsAsync("https://dev.azure.com/contoso", "Core", "repo-1", 12);

        Assert.Empty(threads);
        Assert.Equal(2, attemptCount);
        Assert.Equal([TimeSpan.FromSeconds(7)], timeProvider.RecordedDelays);
    }

    [Fact]
    public async Task Http429_WhenRetriesExhausted_ThrowsHttpRequestExceptionWith429()
    {
        var now = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);
        var timeProvider = new RecordingTimeProvider(now, autoFire: true);
        var attemptCount = 0;

        var handler = new RecordingHttpMessageHandler((_, _) =>
        {
            attemptCount++;
            var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"message":"rate limited"}""", Encoding.UTF8, "application/json")
            };
            r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(2));
            return Task.FromResult(r);
        });

        using var httpClient = new HttpClient(handler);
        var client = new AzureDevOpsPrClient(httpClient, timeProvider, maxRetries: 2);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetActivePullRequestsAsync("https://dev.azure.com/contoso"));

        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.Equal(3, attemptCount);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)], timeProvider.RecordedDelays);
    }

    [Fact]
    public async Task Transient503AndTransientNetworkError_RetryWithExponentialBackoffAndSucceed()
    {
        var now = new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);
        var timeProvider = new RecordingTimeProvider(now, autoFire: true);
        var attemptCount = 0;

        var handler = new RecordingHttpMessageHandler((_, _) =>
        {
            attemptCount++;
            if (attemptCount == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            if (attemptCount == 2)
            {
                throw new HttpRequestException("Connection reset by peer");
            }

            return Task.FromResult(CreateJsonResponse("""{ "count": 1, "value": [ { "pullRequestId": 55, "repository": { "id": "repo-1" } } ] }"""));
        });

        using var httpClient = new HttpClient(handler);
        var client = new AzureDevOpsPrClient(
            httpClient,
            timeProvider,
            maxRetries: 2,
            baseRetryDelay: TimeSpan.FromSeconds(2),
            maxRetryDelay: TimeSpan.FromSeconds(30));

        var prs = await client.GetActivePullRequestsAsync("https://dev.azure.com/contoso");

        Assert.Equal(3, attemptCount);
        Assert.Single(prs);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], timeProvider.RecordedDelays);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task NonRetryable4xxErrors_FailImmediatelyWithoutRetrying(HttpStatusCode statusCode)
    {
        var timeProvider = new RecordingTimeProvider(DateTimeOffset.UtcNow, autoFire: true);
        var attemptCount = 0;

        var handler = new RecordingHttpMessageHandler((_, _) =>
        {
            attemptCount++;
            return Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent("""{"message":"error"}""", Encoding.UTF8, "application/json")
            });
        });

        using var httpClient = new HttpClient(handler);
        var client = new AzureDevOpsPrClient(httpClient, timeProvider, maxRetries: 2);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetActivePullRequestsAsync("https://dev.azure.com/contoso"));

        Assert.Equal(statusCode, ex.StatusCode);
        Assert.Equal(1, attemptCount);
        Assert.Empty(timeProvider.RecordedDelays);
    }

    [Theory]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.NonAuthoritativeInformation)]
    public async Task AuthRedirectStatusCodes_ThrowHttpRequestExceptionWithoutRetrying(HttpStatusCode statusCode)
    {
        var timeProvider = new RecordingTimeProvider(DateTimeOffset.UtcNow, autoFire: true);
        var attemptCount = 0;

        var handler = new RecordingHttpMessageHandler((_, _) =>
        {
            attemptCount++;
            return Task.FromResult(new HttpResponseMessage(statusCode));
        });

        using var httpClient = new HttpClient(handler);
        var client = new AzureDevOpsPrClient(httpClient, timeProvider, maxRetries: 2);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetPullRequestThreadsAsync("https://dev.azure.com/contoso", "Core", "repo-1", 10));

        Assert.Equal(statusCode, ex.StatusCode);
        Assert.Equal(1, attemptCount);
        Assert.Empty(timeProvider.RecordedDelays);
    }

    [Fact]
    public async Task HtmlSignInResponse_ThrowsHttpRequestExceptionWithUnauthorizedWithoutRetrying()
    {
        var timeProvider = new RecordingTimeProvider(DateTimeOffset.UtcNow, autoFire: true);
        var attemptCount = 0;

        var handler = new RecordingHttpMessageHandler((_, _) =>
        {
            attemptCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><body>Sign in</body></html>", Encoding.UTF8, "text/html")
            });
        });

        using var httpClient = new HttpClient(handler);
        var client = new AzureDevOpsPrClient(httpClient, timeProvider, maxRetries: 2);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetActivePullRequestsAsync("https://dev.azure.com/contoso"));

        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.Equal(1, attemptCount);
        Assert.Empty(timeProvider.RecordedDelays);
    }

    [Fact]
    public async Task CancellationToken_PreCancelledAndCancelledDuringRetryDelay_PropagatesCleanly()
    {
        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();

        var callCount = 0;
        var handler = new RecordingHttpMessageHandler((_, _) =>
        {
            callCount++;
            return Task.FromResult(CreateJsonResponse("""{ "count": 0, "value": [] }"""));
        });

        using var httpClient = new HttpClient(handler);
        var client = new AzureDevOpsPrClient(httpClient);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.GetActivePullRequestsAsync("https://dev.azure.com/contoso", cancellationToken: preCancelled.Token));
        Assert.Equal(0, callCount);

        // Cancel during retry backoff delay
        var manualTimeProvider = new RecordingTimeProvider(DateTimeOffset.UtcNow, autoFire: false);
        using var delayCts = new CancellationTokenSource();
        var retryHandler = new RecordingHttpMessageHandler((_, _) =>
        {
            callCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });

        using var retryHttpClient = new HttpClient(retryHandler);
        var retryClient = new AzureDevOpsPrClient(
            retryHttpClient,
            manualTimeProvider,
            maxRetries: 2,
            baseRetryDelay: TimeSpan.FromSeconds(10));

        var task = retryClient.GetPullRequestThreadsAsync(
            "https://dev.azure.com/contoso",
            "Core",
            "repo-1",
            10,
            delayCts.Token);

        await manualTimeProvider.WaitForTimerRegistrationAsync();
        delayCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(1, callCount);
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

    private sealed class RecordingTimeProvider(DateTimeOffset initialUtcNow, bool autoFire) : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<TimeSpan> _recordedDelays = [];
        private readonly TaskCompletionSource _timerRegistered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private DateTimeOffset _utcNow = initialUtcNow;

        public IReadOnlyList<TimeSpan> RecordedDelays
        {
            get
            {
                lock (_lock)
                {
                    return _recordedDelays.ToArray();
                }
            }
        }

        public Task WaitForTimerRegistrationAsync() => _timerRegistered.Task;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _utcNow;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                lock (_lock)
                {
                    _recordedDelays.Add(dueTime);
                }

                _timerRegistered.TrySetResult();

                if (autoFire)
                {
                    ThreadPool.QueueUserWorkItem(static tuple =>
                    {
                        var (cb, st) = ((TimerCallback, object?))tuple!;
                        cb(st);
                    }, (callback, state));
                }
            }

            return NoopTimer.Instance;
        }

        private sealed class NoopTimer : ITimer
        {
            public static readonly NoopTimer Instance = new();

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
