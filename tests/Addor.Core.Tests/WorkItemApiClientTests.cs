using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Addor.Core.Auth;
using Addor.Core.WorkItems;
using Xunit;

namespace Addor.Core.Tests;

public sealed class WorkItemApiClientTests
{
    [Fact]
    public async Task QueryRecentMentionWorkItemIdsAsync_SendsExpectedWiqlPayloadAndParsesDistinctIds()
    {
        HttpMethod? capturedMethod = null;
        string? capturedUri = null;
        string? capturedAccept = null;
        string? capturedFedAuthRedirect = null;
        string? capturedContentType = null;
        string? capturedBody = null;

        var handler = new RecordingHttpMessageHandler(async (req, ct) =>
        {
            capturedMethod = req.Method;
            capturedUri = req.RequestUri?.AbsoluteUri;
            capturedAccept = req.Headers.Accept.ToString();
            capturedFedAuthRedirect = req.Headers.TryGetValues("X-TFS-FedAuthRedirect", out var values)
                ? string.Join(",", values)
                : null;
            capturedContentType = req.Content?.Headers.ContentType?.MediaType;
            capturedBody = req.Content is null
                ? null
                : await req.Content.ReadAsStringAsync(ct);

            return CreateJsonResponse("""
            {
              "queryType": "flat",
              "workItems": [
                { "id": 101, "url": "https://dev.azure.com/contoso/_apis/wit/workItems/101" },
                { "id": 202, "url": "https://dev.azure.com/contoso/_apis/wit/workItems/202" },
                { "id": 101, "url": "https://dev.azure.com/contoso/_apis/wit/workItems/101" },
                { "id": 0, "url": "https://dev.azure.com/contoso/_apis/wit/workItems/0" }
              ]
            }
            """);
        });

        using var httpClient = new HttpClient(handler);
        var client = new WorkItemApiClient(httpClient);

        var ids = await client.QueryRecentMentionWorkItemIdsAsync("https://dev.azure.com/contoso/", "My Project");

        Assert.Equal(HttpMethod.Post, capturedMethod);
        Assert.Equal("https://dev.azure.com/contoso/My%20Project/_apis/wit/wiql?api-version=7.1", capturedUri);
        Assert.Contains("application/json", capturedAccept);
        Assert.Equal("Suppress", capturedFedAuthRedirect);
        Assert.Equal("application/json", capturedContentType);

        Assert.NotNull(capturedBody);
        using (var doc = JsonDocument.Parse(capturedBody!))
        {
            Assert.Equal(
                "SELECT [System.Id] FROM WorkItems WHERE [System.Id] IN (@RecentMentions)",
                doc.RootElement.GetProperty("query").GetString());
        }

        Assert.Equal([101, 202], ids);
    }

    [Fact]
    public async Task QueryRecentMentionWorkItemIdsAsync_NullOrWhitespaceProject_UsesOrgLevelEndpoint()
    {
        var capturedUris = new List<string?>();
        var handler = new RecordingHttpMessageHandler((req, _) =>
        {
            capturedUris.Add(req.RequestUri?.AbsoluteUri);
            return Task.FromResult(CreateJsonResponse("""{ "workItems": [ { "id": 42 } ] }"""));
        });

        using var httpClient = new HttpClient(handler);
        var client = new WorkItemApiClient(httpClient);

        var idsNull = await client.QueryRecentMentionWorkItemIdsAsync("contoso", null);
        var idsWhitespace = await client.QueryRecentMentionWorkItemIdsAsync("https://dev.azure.com/contoso", "   ");

        Assert.Equal([42], idsNull);
        Assert.Equal([42], idsWhitespace);
        Assert.All(
            capturedUris,
            uri => Assert.Equal("https://dev.azure.com/contoso/_apis/wit/wiql?api-version=7.1", uri));
    }

    [Theory]
    [InlineData("""{ "workItems": [] }""")]
    [InlineData("""{ "workItems": null }""")]
    [InlineData("""{}""")]
    public async Task QueryRecentMentionWorkItemIdsAsync_EmptyOrMissingWorkItems_ReturnsEmptyList(string json)
    {
        var handler = new RecordingHttpMessageHandler((_, _) => Task.FromResult(CreateJsonResponse(json)));
        using var httpClient = new HttpClient(handler);
        var client = new WorkItemApiClient(httpClient);

        var ids = await client.QueryRecentMentionWorkItemIdsAsync("https://dev.azure.com/contoso", "Core");

        Assert.Empty(ids);
    }

    [Fact]
    public async Task GetWorkItemMetadataAsync_DeserializesFieldsAndLinksWithFallbackHtmlUrl()
    {
        string? capturedUri = null;
        string? capturedBody = null;

        var handler = new RecordingHttpMessageHandler(async (req, ct) =>
        {
            capturedUri = req.RequestUri?.AbsoluteUri;
            capturedBody = req.Content is null
                ? null
                : await req.Content.ReadAsStringAsync(ct);

            return CreateJsonResponse("""
            {
              "count": 2,
              "value": [
                {
                  "id": 1001,
                  "fields": {
                    "System.Id": 1001,
                    "System.Title": "Fix login timeout",
                    "System.WorkItemType": "Bug",
                    "System.TeamProject": "Core Platform"
                  },
                  "_links": {
                    "html": {
                      "href": "https://dev.azure.com/contoso/Core%20Platform/_workitems/edit/1001"
                    }
                  }
                },
                {
                  "id": 1002,
                  "fields": {
                    "System.Id": 1002,
                    "System.Title": "Add tray icon",
                    "System.WorkItemType": "User Story",
                    "System.TeamProject": "Core Platform"
                  }
                }
              ]
            }
            """);
        });

        using var httpClient = new HttpClient(handler);
        var client = new WorkItemApiClient(httpClient);

        var metadata = await client.GetWorkItemMetadataAsync(
            "https://dev.azure.com/contoso",
            "Core Platform",
            [1001, 1002]);

        Assert.Equal("https://dev.azure.com/contoso/Core%20Platform/_apis/wit/workitemsbatch?api-version=7.1", capturedUri);
        Assert.NotNull(capturedBody);

        using (var doc = JsonDocument.Parse(capturedBody!))
        {
            var ids = doc.RootElement.GetProperty("ids").EnumerateArray().Select(e => e.GetInt32()).ToArray();
            var fields = doc.RootElement.GetProperty("fields").EnumerateArray().Select(e => e.GetString()!).ToArray();
            var errorPolicy = doc.RootElement.GetProperty("errorPolicy").GetString();

            Assert.Equal([1001, 1002], ids);
            Assert.Equal<string>(
                [
                    "System.Id",
                    "System.Title",
                    "System.WorkItemType",
                    "System.TeamProject",
                    "System.Rev",
                    "System.AssignedTo",
                    "System.ChangedBy",
                    "System.ChangedDate",
                    "System.State"
                ],
                fields);
            Assert.Equal("Omit", errorPolicy);
        }

        Assert.Equal(2, metadata.Count);

        Assert.Equal(1001, metadata[0].Id);
        Assert.Equal("Fix login timeout", metadata[0].Title);
        Assert.Equal("Bug", metadata[0].WorkItemType);
        Assert.Equal("Core Platform", metadata[0].TeamProject);
        Assert.Equal("https://dev.azure.com/contoso/Core%20Platform/_workitems/edit/1001", metadata[0].HtmlUrl);

        Assert.Equal(1002, metadata[1].Id);
        Assert.Equal("Add tray icon", metadata[1].Title);
        Assert.Equal("User Story", metadata[1].WorkItemType);
        Assert.Equal("Core Platform", metadata[1].TeamProject);
        Assert.Equal("https://dev.azure.com/contoso/Core%20Platform/_workitems/edit/1002", metadata[1].HtmlUrl);
    }

    [Fact]
    public async Task GetWorkItemMetadataAsync_ChunksOver200IdsAndDeduplicatesInvalidIds()
    {
        var requestedBatches = new List<int[]>();

        var handler = new RecordingHttpMessageHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var batchIds = doc.RootElement.GetProperty("ids").EnumerateArray().Select(e => e.GetInt32()).ToArray();
            requestedBatches.Add(batchIds);

            var items = batchIds.Select(id => new
            {
                id,
                fields = new Dictionary<string, object>
                {
                    ["System.Id"] = id,
                    ["System.Title"] = $"Item {id}",
                    ["System.WorkItemType"] = "Task",
                    ["System.TeamProject"] = "Alpha"
                },
                _links = new
                {
                    html = new { href = $"https://dev.azure.com/contoso/Alpha/_workitems/edit/{id}" }
                }
            });

            var responseJson = JsonSerializer.Serialize(new { count = batchIds.Length, value = items });
            return CreateJsonResponse(responseJson);
        });

        using var httpClient = new HttpClient(handler);
        var client = new WorkItemApiClient(httpClient);

        var inputIds = new List<int> { 0, -5, 1, 2, 1 };
        inputIds.AddRange(Enumerable.Range(3, 448)); // total distinct positive IDs = 450

        var metadata = await client.GetWorkItemMetadataAsync("https://dev.azure.com/contoso", "Alpha", inputIds);

        Assert.Equal(3, requestedBatches.Count);
        Assert.Equal(200, requestedBatches[0].Length);
        Assert.Equal(200, requestedBatches[1].Length);
        Assert.Equal(50, requestedBatches[2].Length);
        Assert.Equal(Enumerable.Range(1, 450), requestedBatches.SelectMany(b => b));

        Assert.Equal(450, metadata.Count);
        Assert.Equal(1, metadata[0].Id);
        Assert.Equal(450, metadata[^1].Id);
    }

    [Fact]
    public async Task GetWorkItemMetadataAsync_EmptyOrNonPositiveIds_MakesZeroHttpCalls()
    {
        var callCount = 0;
        var handler = new RecordingHttpMessageHandler((_, _) =>
        {
            callCount++;
            return Task.FromResult(CreateJsonResponse("""{ "count": 0, "value": [] }"""));
        });

        using var httpClient = new HttpClient(handler);
        var client = new WorkItemApiClient(httpClient);

        var emptyResult = await client.GetWorkItemMetadataAsync("https://dev.azure.com/contoso", "Alpha", []);
        var invalidOnlyResult = await client.GetWorkItemMetadataAsync("https://dev.azure.com/contoso", "Alpha", [0, -1, -99]);

        Assert.Empty(emptyResult);
        Assert.Empty(invalidOnlyResult);
        Assert.Equal(0, callCount);
    }

    [Fact]
    public async Task GetWorkItemMetadataAsync_EmptyValueResponse_ReturnsEmptyList()
    {
        var handler = new RecordingHttpMessageHandler((_, _) =>
            Task.FromResult(CreateJsonResponse("""{ "count": 0, "value": [] }""")));

        using var httpClient = new HttpClient(handler);
        var client = new WorkItemApiClient(httpClient);

        var metadata = await client.GetWorkItemMetadataAsync("https://dev.azure.com/contoso", "Alpha", [10, 20]);

        Assert.Empty(metadata);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NonAuthoritativeInformation)]
    public async Task HttpErrorStatusCodes_PropagateHttpRequestExceptionWithStatusCode(HttpStatusCode statusCode)
    {
        var handler = new RecordingHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent("""{"message":"error"}""", Encoding.UTF8, "application/json")
            }));

        using var httpClient = new HttpClient(handler);
        var client = new WorkItemApiClient(httpClient);

        var wiqlEx = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.QueryRecentMentionWorkItemIdsAsync("https://dev.azure.com/contoso", "Alpha"));
        Assert.Equal(statusCode, wiqlEx.StatusCode);

        var batchEx = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetWorkItemMetadataAsync("https://dev.azure.com/contoso", "Alpha", [1, 2]));
        Assert.Equal(statusCode, batchEx.StatusCode);
    }

    [Fact]
    public async Task HtmlSignInResponse_ThrowsHttpRequestExceptionWithUnauthorized()
    {
        var handler = new RecordingHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><body>Sign in</body></html>", Encoding.UTF8, "text/html")
            }));

        using var httpClient = new HttpClient(handler);
        var client = new WorkItemApiClient(httpClient);

        var wiqlEx = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.QueryRecentMentionWorkItemIdsAsync("https://dev.azure.com/contoso", "Alpha"));
        Assert.Equal(HttpStatusCode.Unauthorized, wiqlEx.StatusCode);

        var batchEx = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetWorkItemMetadataAsync("https://dev.azure.com/contoso", "Alpha", [1]));
        Assert.Equal(HttpStatusCode.Unauthorized, batchEx.StatusCode);
    }

    [Fact]
    public async Task BearerTokenAuthentication_ViaAzdoAuthDelegatingHandler_AttachesTokenToBothRequests()
    {
        var capturedAuthHeaders = new List<string?>();

        var innerHandler = new RecordingHttpMessageHandler((req, _) =>
        {
            capturedAuthHeaders.Add(req.Headers.Authorization?.ToString());

            if (req.RequestUri!.AbsolutePath.EndsWith("/wiql", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(CreateJsonResponse("""{ "workItems": [ { "id": 77 } ] }"""));
            }

            return Task.FromResult(CreateJsonResponse("""
            {
              "count": 1,
              "value": [
                {
                  "id": 77,
                  "fields": {
                    "System.Id": 77,
                    "System.Title": "Verify bearer auth",
                    "System.WorkItemType": "Bug",
                    "System.TeamProject": "Core"
                  }
                }
              ]
            }
            """));
        });

        var tokenProvider = new StubCachingTokenProvider(
            new AccessTokenResult("ado-bearer-secret-123", DateTimeOffset.UtcNow.AddHours(1)));
        var authTracker = new AuthStateTracker();

        using var authHandler = new AzdoAuthDelegatingHandler(tokenProvider, authTracker)
        {
            InnerHandler = innerHandler
        };
        using var httpClient = new HttpClient(authHandler);
        var client = new WorkItemApiClient(httpClient);

        var ids = await client.QueryRecentMentionWorkItemIdsAsync("https://dev.azure.com/contoso", "Core");
        var metadata = await client.GetWorkItemMetadataAsync("https://dev.azure.com/contoso", "Core", ids);

        Assert.Equal([77], ids);
        var item = Assert.Single(metadata);
        Assert.Equal("Verify bearer auth", item.Title);
        Assert.Equal(2, capturedAuthHeaders.Count);
        Assert.All(capturedAuthHeaders, header => Assert.Equal("Bearer ado-bearer-secret-123", header));
        Assert.Equal(AuthState.Authenticated, authTracker.CurrentState);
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
