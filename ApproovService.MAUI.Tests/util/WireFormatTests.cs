using System.Net;
using System.Net.Http;
using Approov.Util.HttpSfv;
using Approov.Util.Sig;
using Xunit;

namespace Approov.Tests;

/// <summary>
/// The expected values are the bytes that a socket server received from each transport, on an
/// iOS 27.0 simulator and an Android API 36 emulator with .NET 9.
/// </summary>
[Collection("ApproovService")]
public class WireFormatTests : IDisposable
{
    public WireFormatTests()
    {
        ApproovService.ResetPlatformStub();
        ApproovService.ResetForTesting();
    }

    public void Dispose()
    {
        ApproovService.ResetPlatformStub();
        ApproovService.ResetForTesting();
    }

    private static string Signed(string format, HttpRequestMessage request, string component)
    {
        request.Options.Set(WireFormats.Option, Enum.Parse<WireFormat>(format));
        return new ApproovHttpMessageComponentProvider(request).GetComponentValue(component);
    }

    [Theory]
    [InlineData("Accept", new[] { "text/plain", "text/html" }, "text/plain,text/html", "text/plain, text/html")]
    [InlineData("Accept", new[] { "text/plain, text/html" }, "text/plain,text/html", "text/plain, text/html")]
    [InlineData("Accept-Language", new[] { "en-GB, de;q=0.8" }, "en-GB,de; q=0.8", "en-GB, de; q=0.8")]
    [InlineData("Cache-Control", new[] { "no-cache, max-age=0" }, "no-cache, max-age=0", "no-cache, max-age=0")]
    [InlineData("X-Several", new[] { "one", "two", "three" }, "one,two,three", "one, two, three")]
    [InlineData("X-Single", new[] { "a, b" }, "a, b", "a, b")]
    [InlineData("X-Padded", new[] { " one ", " two " }, "one , two", "one ,  two")]
    [InlineData("X-Empty", new[] { "", "b" }, ",b", ", b")]
    [InlineData("Cookie", new[] { "a=1", "b=2" }, "a=1,b=2", "a=1; b=2")]
    [InlineData("User-Agent", new[] { "App/1.0 (iOS 18) Extra/2" }, "App/1.0 (iOS 18) Extra/2", "App/1.0 (iOS 18) Extra/2")]
    public void HeaderWithSeveralValues_IsSignedAsTheTransportJoinsIt(
        string name, string[] values, string native, string sockets)
    {
        HttpRequestMessage Request()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "https://example.com/");
            Assert.True(request.Headers.TryAddWithoutValidation(name, values));
            return request;
        }
        string component = name.ToLowerInvariant();
        Assert.Equal(native, Signed("IosNative", Request(), component));
        Assert.Equal(native, Signed("AndroidNative", Request(), component));
        Assert.Equal(sockets, Signed("Sockets", Request(), component));
    }

    [Fact]
    public void ContentHeaderWithSeveralValues_IsSignedAsTheTransportJoinsIt()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "https://example.com/")
            { Content = new ByteArrayContent(new byte[] { 1 }) };
        request.Content.Headers.ContentLanguage.Add("en");
        request.Content.Headers.ContentLanguage.Add("de");
        Assert.Equal("en,de", Signed("IosNative", request, "content-language"));
        Assert.Equal("en,de", Signed("AndroidNative", request, "content-language"));
        Assert.Equal("en, de", Signed("Sockets", request, "content-language"));
    }

    [Theory]
    [InlineData("IosNative", "/a[b]?f[n]=a%20b%5Bd%5D", "/a%5Bb%5D", "?f%5Bn%5D=a%20b%5Bd%5D")]
    [InlineData("AndroidNative", "/a[b]?f[n]=a%20b%5Bd%5D", "/a[b]", "?f[n]=a%20b%5Bd%5D")]
    [InlineData("Sockets", "/a[b]?f[n]=a%20b%5Bd%5D", "/a[b]", "?f[n]=a%20b%5Bd%5D")]
    [InlineData("IosNative", "/x?", "/x", "?")]
    [InlineData("AndroidNative", "/x?", "/x", "")]
    [InlineData("Sockets", "/x?", "/x", "?")]
    [InlineData("AndroidNative", "/x", "/x", "")]
    [InlineData("AndroidNative", "/x?a=?", "/x", "?a=?")]
    public void Url_IsSignedAsTheTransportSendsIt(string format, string url, string path, string query)
    {
        HttpRequestMessage Request() => new(HttpMethod.Get, "https://[2001:db8::1]:8443" + url);
        Assert.Equal("https://[2001:db8::1]:8443" + path + query, Signed(format, Request(), "@target-uri"));
        Assert.Equal(path + query, Signed(format, Request(), "@request-target"));
        Assert.Equal(path, Signed(format, Request(), "@path"));
        // RFC 9421 section 2.2.7: an absent query is "?"
        Assert.Equal(query.Length == 0 ? "?" : query, Signed(format, Request(), "@query"));
    }

    [Theory]
    [InlineData("get", "GET", "GET")]
    [InlineData("Patch", "PATCH", "PATCH")]
    [InlineData("CustomVerb", "CUSTOMVERB", "CustomVerb")]
    public void Method_IsSignedAsTheTransportSendsIt(string method, string ios, string sockets)
    {
        HttpRequestMessage Request() => new(new HttpMethod(method), "https://example.com/");
        Assert.Equal(ios, Signed("IosNative", Request(), "@method"));
        Assert.Equal(sockets, Signed("Sockets", Request(), "@method"));
        Assert.Equal(method, Signed("AndroidNative", Request(), "@method"));
    }

    [Theory]
    [InlineData("IosNative")]
    [InlineData("AndroidNative")]
    public void TerminalHandler_SelectsTheFormat(string platformName)
    {
        var platform = Enum.Parse<WireFormat>(platformName);
        Assert.Equal(WireFormat.Sockets, WireFormats.Of(new SocketsHttpHandler(), platform, true));
        Assert.Equal(platform, WireFormats.Of(new HttpClientHandler(), platform, true));
        Assert.Equal(WireFormat.Sockets, WireFormats.Of(new HttpClientHandler(), platform, false));
        Assert.Equal(platform, WireFormats.Of(new OkHandler(), platform, false));
    }

    // Returns a new request, as an app hook can, with none of the options of the first one.
    private sealed class NewRequest : ApproovServiceMutatorDefault
    {
        public override HttpRequestMessage HandleInterceptorProcessedRequest(
            HttpRequestMessage request, ApproovRequestMutations changes)
        {
            var copy = new HttpRequestMessage(request.Method, request.RequestUri);
            foreach (var header in request.Headers)
                copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
            return copy;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Signer_UsesTheFormatOfTheRequest(bool hookReturnsANewRequest)
    {
        ApproovService.Initialize("dummy-config");
        ApproovService.AccountSignatureResult = Convert.ToBase64String(new byte[32]);
        ApproovService.SetServiceMutator(ApproovDefaultMessageSigning.Combined(
            hookReturnsANewRequest ? new NewRequest() : IApproovServiceMutator.DEFAULT));
        var request = new HttpRequestMessage(HttpMethod.Get, "https://example.com/x?f[n]=1");
        request.Options.Set(WireFormats.Option, WireFormat.IosNative);

        ApproovService.UpdateRequestWithApproov(request);

        Assert.Contains("\"@target-uri\": https://example.com/x?f%5Bn%5D=1\n",
            ApproovService.LastAccountSignatureMessage);
    }

    [Fact]
    public async Task MessageHandler_SetsTheFormatOfItsOwnTransport()
    {
        // a request sent before by another handler still has the format of that handler
        ApproovService.Initialize("dummy-config");
        ApproovService.AccountSignatureResult = Convert.ToBase64String(new byte[32]);
        ApproovService.SetServiceMutator(ApproovDefaultMessageSigning.Combined());
        using var invoker = new HttpMessageInvoker(
            new ApproovMessageHandler(new OkHandler(), automaticRedirectsAlreadyDisabled: true));
        var request = new HttpRequestMessage(HttpMethod.Get, "https://example.com/x?f[n]=1");
        request.Options.Set(WireFormats.Option, WireFormat.IosNative);

        await invoker.SendAsync(request, default);

        Assert.Contains("\"@target-uri\": https://example.com/x?f[n]=1\n",
            ApproovService.LastAccountSignatureMessage);
    }

    private sealed class OkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request });
    }
}
