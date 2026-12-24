using System.Net;
using System.Net.Http;
using Xunit;

namespace Approov.Tests;

/// <summary>What a request carries when it is sent again or redirected after a substitution.</summary>
[Collection("ApproovService")]
public class ApproovServiceResendTests : IDisposable
{
    public ApproovServiceResendTests()
    {
        ApproovService.ResetPlatformStub();
        ApproovService.ResetForTesting();
        ApproovService.Initialize("dummy-config");
        ApproovService.AddSubstitutionQueryParam("key");
        ApproovService.SecureStringResultFor = key => Result(ApproovTokenFetchStatus.Success, "secret-of-" + key);
    }

    public void Dispose()
    {
        ApproovService.ResetPlatformStub();
        ApproovService.ResetForTesting();
    }

    private static StubTokenFetchResult Result(ApproovTokenFetchStatus status, string? secureString = null)
        => new() { Status = status, Token = "token", SecureString = secureString };

    private static HttpRequestMessage Protected(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApproovService.UpdateRequestWithApproov(request);
        return request;
    }

    [Fact]
    public void Resend_ToAnUnlistedHost_CarriesThePlaceholder()
    {
        var request = Protected("https://a.example/x?key=k1&other=1");
        Assert.Equal("https://a.example/x?key=secret-of-k1&other=1", request.RequestUri!.AbsoluteUri);

        request.RequestUri = new UriBuilder(request.RequestUri) { Host = "b.example" }.Uri;
        ApproovService.FetchResults.Enqueue(Result(ApproovTokenFetchStatus.UnknownUrl));
        ApproovService.UpdateRequestWithApproov(request);

        Assert.Equal("https://b.example/x?key=k1&other=1", request.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public void Resend_WithAnAddedParameter_LooksUpThePlaceholderAgain()
    {
        var request = Protected("https://a.example/x?key=k1");
        request.RequestUri = new Uri(request.RequestUri!.AbsoluteUri + "&retry=1");
        var lookedUp = new List<string>();
        ApproovService.SecureStringResultFor = key =>
        {
            lookedUp.Add(key);
            return Result(ApproovTokenFetchStatus.Success, "new-secret");
        };

        ApproovService.UpdateRequestWithApproov(request);

        Assert.Equal(new[] { "k1" }, lookedUp);
        Assert.Equal("https://a.example/x?key=new-secret&retry=1", request.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public void Resend_ValueWithEscapes_IsRestored()
    {
        ApproovService.SecureStringResultFor = _ => Result(ApproovTokenFetchStatus.Success, "a/b c");
        var request = Protected("https://a.example/x?key=k1");
        Assert.Equal("https://a.example/x?key=a/b%20c", request.RequestUri!.AbsoluteUri);
        // the app decodes and encodes the query again, with other escapes
        request.RequestUri = new Uri("https://b.example/x?key="
            + Uri.EscapeDataString(Uri.UnescapeDataString(request.RequestUri!.Query["?key=".Length..])));
        ApproovService.FetchResults.Enqueue(Result(ApproovTokenFetchStatus.UnknownUrl));
        ApproovService.UpdateRequestWithApproov(request);

        Assert.Equal("https://b.example/x?key=k1", request.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public void Resend_EqualValuesOfOneParameter_EachGetsItsOwnPlaceholder()
    {
        ApproovService.SecureStringResultFor = _ => Result(ApproovTokenFetchStatus.Rejected);
        ApproovService.SetServiceMutator(IApproovServiceMutator.ALWAYS_PROCEED);
        var request = Protected("https://a.example/x?key=k1&key=k2");
        Assert.Equal("https://a.example/x?key=REJECTED&key=REJECTED", request.RequestUri!.AbsoluteUri);

        request.RequestUri = new UriBuilder(request.RequestUri) { Host = "b.example" }.Uri;
        ApproovService.FetchResults.Enqueue(Result(ApproovTokenFetchStatus.UnknownUrl));
        ApproovService.UpdateRequestWithApproov(request);
        Assert.Equal("https://b.example/x?key=k1&key=k2", request.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public void Resend_ValueTheAppChanged_IsKept()
    {
        var request = Protected("https://a.example/x?key=k1");
        request.RequestUri = new Uri("https://b.example/x?key=app-value");
        ApproovService.FetchResults.Enqueue(Result(ApproovTokenFetchStatus.UnknownUrl));
        ApproovService.UpdateRequestWithApproov(request);

        Assert.Equal("https://b.example/x?key=app-value", request.RequestUri!.AbsoluteUri);
    }

    [Theory]
    [InlineData("User-Agent", "Example/1.0 Product/2.0")]
    [InlineData("Accept-Language", "en, fr")]
    [InlineData("Via", "1.1 a, 1.1 b")]
    [InlineData("X-Api-Key", "a, b c")]
    public async Task Redirect_HeaderThatParsesToSeveralFields_CarriesThePlaceholder(string header, string secret)
    {
        ApproovService.AddSubstitutionHeader(header, "");
        ApproovService.SecureStringResultFor = _ => Result(ApproovTokenFetchStatus.Success, secret);
        ApproovService.FetchResults.Enqueue(Result(ApproovTokenFetchStatus.Success));
        ApproovService.FetchResults.Enqueue(Result(ApproovTokenFetchStatus.UnknownUrl));
        var server = new RedirectOnce(new Uri("https://b.example/y"));
        using var client = new HttpMessageInvoker(new ApproovMessageHandler(server, true));
        var request = new HttpRequestMessage(HttpMethod.Get, "https://a.example/x");
        request.Headers.TryAddWithoutValidation(header, "the-key");

        await client.SendAsync(request, default);

        Assert.Equal(new[] { secret, "the-key" }, server.Received(header));
    }

    [Fact]
    public void Resend_FieldThatAHandlerAppended_IsKept()
    {
        ApproovService.AddSubstitutionHeader("User-Agent", "");
        ApproovService.SecureStringResultFor = _ => Result(ApproovTokenFetchStatus.Success, "Example/1.0 Product/2.0");
        var request = new HttpRequestMessage(HttpMethod.Get, "https://a.example/x");
        request.Headers.TryAddWithoutValidation("User-Agent", "the-key");
        ApproovService.UpdateRequestWithApproov(request);
        request.Headers.UserAgent.ParseAdd("Added/3");

        ApproovService.StripProtection(request);

        Assert.Equal(new[] { "the-key", "Added/3" }, request.Headers.GetValues("User-Agent"));
    }

    [Theory]
    [InlineData("https://a.example/x#frag?key=k1")]
    [InlineData("https://a.example/x?a=1#frag?key=k1&key=k1")]
    public void Fragment_IsNotSearchedForParameters(string url)
    {
        var request = Protected(url);

        Assert.Equal(0, ApproovService.SecureStringCallCount);
        Assert.Equal(url, request.RequestUri!.AbsoluteUri);
    }

    private sealed class RedirectOnce : HttpMessageHandler
    {
        private readonly Uri _target;
        private readonly List<HttpRequestMessage> _requests = new();

        internal RedirectOnce(Uri target) => _target = target;

        // the header of each request as the transport writes it
        internal string[] Received(string header) => _requests.Select(request => string.Join(
            header == "User-Agent" ? " " : ", ", request.Headers.GetValues(header))).ToArray();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _requests.Add(request);
            var response = new HttpResponseMessage(
                _requests.Count == 1 ? HttpStatusCode.Found : HttpStatusCode.OK) { RequestMessage = request };
            if (_requests.Count == 1) response.Headers.Location = _target;
            return Task.FromResult(response);
        }
    }
}
