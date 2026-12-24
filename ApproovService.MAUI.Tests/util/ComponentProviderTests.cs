using System.Net.Http;
using Approov.Util.HttpSfv;
using Approov.Util.Sig;
using Xunit;

namespace Approov.Tests;

public class ComponentProviderTests
{
    private static HttpRequestMessage MakeRequest(string url, HttpMethod? method = null)
        => new HttpRequestMessage(method ?? HttpMethod.Get, url);

    [Fact]
    public void GetComponentValue_Method_ReturnsMethodValue()
    {
        var req = MakeRequest("https://example.com/path");
        var provider = new ApproovHttpMessageComponentProvider(req);
        Assert.Equal("GET", provider.GetComponentValue("@method"));
    }

    [Fact]
    public void GetComponentValue_Method_PreservesCustomMethodCase()
    {
        // RFC 9421 §2.2.1 performs no case transformation; HTTP methods are case-sensitive.
        var req = MakeRequest("https://example.com/path", new HttpMethod("CustomVerb"));
        var provider = new ApproovHttpMessageComponentProvider(req);
        Assert.Equal("CustomVerb", provider.GetComponentValue("@method"));
    }

    [Fact]
    public void GetComponentValue_Path_ReturnsPath()
    {
        var req = MakeRequest("https://example.com/api/v1/data");
        var provider = new ApproovHttpMessageComponentProvider(req);
        Assert.Equal("/api/v1/data", provider.GetComponentValue("@path"));
    }

    [Fact]
    public void GetComponentValue_Authority_ReturnsHost()
    {
        var req = MakeRequest("https://example.com/path");
        var provider = new ApproovHttpMessageComponentProvider(req);
        Assert.Equal("example.com", provider.GetComponentValue("@authority"));
    }

    // The stack never sends the user information, so @target-uri does not carry it. An "@" in
    // the path or the query stays.
    [Theory]
    [InlineData("https://user:pw@example.com/x", "https://example.com/x")]
    [InlineData("https://user@example.com:8443/x?a=1#f", "https://example.com:8443/x?a=1")]
    [InlineData("https://u:p%40q@example.com/a@b?e=x@y", "https://example.com/a@b?e=x@y")]
    [InlineData("https://example.com/a@b?e=x@y#f@g", "https://example.com/a@b?e=x@y")]
    [InlineData("https://user:pw@example.com", "https://example.com/")]
    [InlineData("https://user:pw@example.com?e=x@y", "https://example.com/?e=x@y")]
    [InlineData("https://user:pw@[2001:db8::1]:8443/x", "https://[2001:db8::1]:8443/x")]
    public void GetComponentValue_TargetUri_DropsTheUserInformation(string url, string signed)
    {
        var provider = new ApproovHttpMessageComponentProvider(MakeRequest(url));
        Assert.Equal(signed, provider.GetComponentValue("@target-uri"));
    }

    // The stack sends an internationalized host in punycode, and a signature base is ASCII.
    [Theory]
    [InlineData("https://b\u00fccher.example/x?a=1", "xn--bcher-kva.example")]
    [InlineData("https://user:pw@b\u00fccher.example:8443/x?a=1", "xn--bcher-kva.example:8443")]
    [InlineData("https://b\u00fccher.example:443/x?a=1", "xn--bcher-kva.example")]
    [InlineData("https://EXAMPLE.com:8443/x?a=1", "example.com:8443")]
    [InlineData("https://[2001:db8::1]:8443/x?a=1", "[2001:db8::1]:8443")]
    [InlineData("https://[2001:db8::1]/x?a=1", "[2001:db8::1]")]
    public void GetComponentValue_Host_IsSignedAsTheStackSendsIt(string url, string authority)
    {
        var provider = new ApproovHttpMessageComponentProvider(MakeRequest(url));
        Assert.Equal(authority, provider.GetComponentValue("@authority"));
        Assert.Equal($"https://{authority}/x?a=1", provider.GetComponentValue("@target-uri"));
    }

    [Fact]
    public void GetComponentValue_Query_RetainsLeadingQuestionMark()
    {
        var req = MakeRequest("https://example.com/path?foo=bar&baz=qux");
        var provider = new ApproovHttpMessageComponentProvider(req);
        // RFC 9421 §2.2.7 includes the leading '?' in the @query value.
        Assert.Equal("?foo=bar&baz=qux", provider.GetComponentValue("@query"));
    }

    [Fact]
    public void GetComponentValue_Query_AbsentQuery_ReturnsQuestionMark()
    {
        var req = MakeRequest("https://example.com/path");
        var provider = new ApproovHttpMessageComponentProvider(req);
        // RFC 9421 §2.2.7 represents an absent query as a single '?'.
        Assert.Equal("?", provider.GetComponentValue("@query"));
    }

    private static StringItem QueryParam(string name)
        => new("@query-param", new[] { ("name", name) });

    // RFC 9421 section 2.2.8: the value is decoded and then percent-encoded again, with a space
    // as %20, and the name parameter is the encoded name.
    [Theory]
    [InlineData("?var=this%20is%20a%20big%0Amultiline%20value&bar=with+plus+whitespace", "var",
        "this%20is%20a%20big%0Amultiline%20value")]
    [InlineData("?bar=with+plus+whitespace", "bar", "with%20plus%20whitespace")]
    [InlineData("?fa%C3%A7ade%22%3A%20=something", "fa%C3%A7ade%22%3A%20", "something")]
    [InlineData("?a=1&b=x%3dy", "b", "x%3Dy")]
    [InlineData("?a=x=y", "a", "x%3Dy")]
    [InlineData("?a=~*-._!'()", "a", "%7E*-._%21%27%28%29")]
    [InlineData("?a=100%", "a", "100%25")]
    [InlineData("?a=%252A", "a", "%252A")]
    [InlineData("?a=&b=1", "a", "")]
    [InlineData("?a&b=1", "a", "")]
    [InlineData("?a=1&A=2", "a", "1")]
    [InlineData("?a=1#a=2", "a", "1")]
    public void GetComponentValue_QueryParam_ReturnsTheEncodedValue(
        string query, string name, string expected)
    {
        IComponentProvider provider = new ApproovHttpMessageComponentProvider(
            MakeRequest("https://example.com/path" + query));
        Assert.Equal(expected, provider.GetComponentValue(QueryParam(name)));
    }

    // A parameter that is absent, or that occurs more than once, has no single value to sign.
    [Theory]
    [InlineData("?b=1")]
    [InlineData("")]
    [InlineData("?a=1&a=2")]
    [InlineData("?a=1&%61=1")]
    public void GetComponentValue_QueryParam_WithoutASingleValue_Throws(string query)
    {
        IComponentProvider provider = new ApproovHttpMessageComponentProvider(
            MakeRequest("https://example.com/path" + query));
        Assert.Throws<InvalidOperationException>(() => provider.GetComponentValue(QueryParam("a")));
    }

    [Fact]
    public void GetComponentValue_QueryParam_WithoutTheNameParameter_Throws()
    {
        IComponentProvider provider = new ApproovHttpMessageComponentProvider(
            MakeRequest("https://example.com/path?a=1"));
        Assert.Throws<InvalidOperationException>(
            () => provider.GetComponentValue(new StringItem("@query-param")));
    }

    [Fact]
    public void GetComponentValue_RequestTarget_ReturnsCombined()
    {
        var req = MakeRequest("https://example.com/path?foo=bar");
        var provider = new ApproovHttpMessageComponentProvider(req);
        Assert.Equal("/path?foo=bar", provider.GetComponentValue("@request-target"));
    }

    [Fact]
    public void GetComponentValue_ArbitraryHeader_ReturnsHeaderValue()
    {
        var req = MakeRequest("https://example.com/path");
        req.Headers.Add("X-Custom-Header", "custom-value");
        var provider = new ApproovHttpMessageComponentProvider(req);
        Assert.Equal("custom-value", provider.GetComponentValue("x-custom-header"));
    }

    [Fact]
    public void GetComponentValue_ContentType_FallsBackToContentHeaders()
    {
        var req = MakeRequest("https://example.com/path");
        req.Content = new StringContent("body", System.Text.Encoding.UTF8, "application/json");
        var provider = new ApproovHttpMessageComponentProvider(req);

        Assert.Equal("application/json; charset=utf-8",
            provider.GetComponentValue("content-type"));
    }

    [Fact]
    public void GetComponentValue_ContentLength_FallsBackToContentHeaders()
    {
        var req = MakeRequest("https://example.com/path");
        req.Content = new ByteArrayContent(new byte[] { 1, 2, 3 });
        req.Content.Headers.ContentLength = 3;
        var provider = new ApproovHttpMessageComponentProvider(req);

        Assert.Equal("3", provider.GetComponentValue("content-length"));
    }

    [Fact]
    public void GetComponentValue_UnknownHeader_ThrowsInvalidOperation()
    {
        var req = MakeRequest("https://example.com/path");
        var provider = new ApproovHttpMessageComponentProvider(req);
        Assert.Throws<InvalidOperationException>(
            () => provider.GetComponentValue("x-nonexistent-header"));
    }
}
