using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Approov.Tests;

[Collection("ApproovService")]
public class ApproovMessageHandlerTests : IDisposable
{
    private static readonly HttpRequestOptionsKey<string> CorrelationOption =
        new("Approov.Tests.Correlation");

    public ApproovMessageHandlerTests()
    {
        ApproovService.ResetPlatformStub();
        ApproovService.ResetForTesting();
    }

    public void Dispose()
    {
        ApproovService.ResetPlatformStub();
        ApproovService.ResetForTesting();
    }

    [Fact]
    public async Task SendAsync_BypassMode_RequestPassesThrough()
    {
        ApproovService.Initialize("");
        var inner = new FakeHandler(HttpStatusCode.OK);
        var handler = new ApproovMessageHandler(inner, automaticRedirectsAlreadyDisabled: true);
        var client = new HttpClient(handler);
        var response = await client.GetAsync("https://example.com");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void Constructor_CustomHttpClientHandler_InstallsPinningCallback()
    {
        // Previously only the parameterless constructor wired pinning, so a caller-supplied
        // handler produced tokenized, signed requests over an unpinned connection.
        var inner = new HttpClientHandler();
        Assert.Null(inner.ServerCertificateCustomValidationCallback);

        _ = new ApproovMessageHandler(inner);

        Assert.NotNull(inner.ServerCertificateCustomValidationCallback);
        Assert.False(inner.AllowAutoRedirect);
    }

    [Fact]
    public void Constructor_CustomSocketsHttpHandler_InstallsPinningCallback()
    {
        // SocketsHttpHandler validates through SslOptions rather than the request-aware
        // callback, so it previously received no pinning at all.
        var inner = new SocketsHttpHandler();
        Assert.Null(inner.SslOptions.RemoteCertificateValidationCallback);

        _ = new ApproovMessageHandler(inner);

        Assert.NotNull(inner.SslOptions.RemoteCertificateValidationCallback);
        Assert.False(inner.AllowAutoRedirect);
    }

    [Fact]
    public void Constructor_RedirectsAlreadyDisabled_StillInstallsPinning()
    {
        // The automaticRedirectsAlreadyDisabled flag acknowledges the redirect requirement
        // only. It previously bypassed pinning installation entirely, so this documented
        // constructor produced tokenized, signed requests over an unpinned connection with no
        // log at all.
        var inner = new HttpClientHandler { AllowAutoRedirect = false };
        Assert.Null(inner.ServerCertificateCustomValidationCallback);

        _ = new ApproovMessageHandler(inner, automaticRedirectsAlreadyDisabled: true);

        Assert.NotNull(inner.ServerCertificateCustomValidationCallback);
    }

    [Fact]
    public void Constructor_RedirectsAlreadyDisabled_InstallsPinningOnSocketsHttpHandler()
    {
        var inner = new SocketsHttpHandler { AllowAutoRedirect = false };
        Assert.Null(inner.SslOptions.RemoteCertificateValidationCallback);

        _ = new ApproovMessageHandler(inner, automaticRedirectsAlreadyDisabled: true);

        Assert.NotNull(inner.SslOptions.RemoteCertificateValidationCallback);
    }

    [Fact]
    public void Constructor_RedirectsAlreadyDisabled_InstallsPinningThroughDelegatingChain()
    {
        // Pinning must be installed on the terminal handler, not on the first one seen.
        var terminal = new HttpClientHandler { AllowAutoRedirect = false };
        var wrapper = new PassThroughHandler { InnerHandler = terminal };

        _ = new ApproovMessageHandler(wrapper, automaticRedirectsAlreadyDisabled: true);

        Assert.NotNull(terminal.ServerCertificateCustomValidationCallback);
    }

    [Fact]
    public void Constructor_RedirectsAlreadyDisabled_UnsupportedTerminalStillAccepted()
    {
        // A handler type with no certificate callback cannot be pinned by the layer, so the
        // escape hatch remains available (test doubles and custom transports depend on it);
        // the missing pinning is reported at error level instead.
        var inner = new FakeHandler(HttpStatusCode.OK);

        _ = new ApproovMessageHandler(inner, automaticRedirectsAlreadyDisabled: true);
    }

    private sealed class PassThroughHandler : DelegatingHandler
    {
    }

    [Fact]
    public void Constructor_CustomSocketsHttpHandler_ComposesCallerSuppliedCallback()
    {
        // Leaving a caller-supplied callback in place meant an always-true callback disabled
        // pin enforcement while requests were still tokenized and signed. Approov pinning is
        // composed in front of it instead.
        bool callerInvoked = false;
        System.Net.Security.RemoteCertificateValidationCallback callerCallback =
            (sender, cert, chain, errors) => { callerInvoked = true; return true; };
        var inner = new SocketsHttpHandler();
        inner.SslOptions.RemoteCertificateValidationCallback = callerCallback;

        _ = new ApproovMessageHandler(inner);

        var installed = inner.SslOptions.RemoteCertificateValidationCallback;
        Assert.NotNull(installed);
        Assert.NotSame(callerCallback, installed);

        // A certificate that failed normal TLS validation is rejected by Approov first, so
        // the caller's callback never gets the chance to accept it.
        Assert.False(installed!(this, null, null,
            System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.False(callerInvoked);
    }

    [Fact]
    public void Constructor_CustomHttpClientHandler_ComposesCallerSuppliedCallback()
    {
        // USAGE.md documents wiring VerifyServerTrust by hand; that callback keeps working
        // because VerifyServerTrust is a pure function of the supplied certificate, chain and
        // policy errors. What is no longer possible is replacing pinning with a permissive
        // callback of one's own.
        bool callerInvoked = false;
        Func<HttpRequestMessage, System.Security.Cryptography.X509Certificates.X509Certificate2?,
            System.Security.Cryptography.X509Certificates.X509Chain?,
            System.Net.Security.SslPolicyErrors, bool> callerCallback =
            (request, cert, chain, errors) => { callerInvoked = true; return true; };
        var inner = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = callerCallback
        };

        _ = new ApproovMessageHandler(inner);

        var installed = inner.ServerCertificateCustomValidationCallback;
        Assert.NotNull(installed);
        Assert.NotSame(callerCallback, installed);

        var request = new HttpRequestMessage(HttpMethod.Get, "https://example.com");
        Assert.False(installed!(request, null, null,
            System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.False(callerInvoked);
    }

    [Fact]
    public void Constructor_CustomHttpClientHandler_CallerCallbackStillRejects()
    {
        // Composition is an AND: with pinning satisfied, a caller callback that refuses the
        // connection is still honoured.
        using var cert = CreateSelfSignedCert();
        ApproovService.Initialize("dummy-config");
        ApproovService.PinsJson = $"{{\"example.com\":[\"{PinForCert(cert)}\"]}}";

        bool callerInvoked = false;
        var inner = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback =
                (request, c, chain, errors) => { callerInvoked = true; return false; }
        };

        _ = new ApproovMessageHandler(inner);

        var installed = inner.ServerCertificateCustomValidationCallback;
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");
        using var builtChain = ChainFor(cert);

        Assert.False(installed!(req, cert, builtChain,
            System.Net.Security.SslPolicyErrors.None));
        Assert.True(callerInvoked);
    }

    private static System.Security.Cryptography.X509Certificates.X509Certificate2
        CreateSelfSignedCert()
    {
        using var rsa = RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(365));
    }

    private static System.Security.Cryptography.X509Certificates.X509Chain ChainFor(
        System.Security.Cryptography.X509Certificates.X509Certificate2 cert)
    {
        var chain = new System.Security.Cryptography.X509Certificates.X509Chain();
        chain.ChainPolicy.RevocationMode =
            System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = System.Security.Cryptography.X509Certificates
            .X509VerificationFlags.AllowUnknownCertificateAuthority;
        chain.Build(cert);
        return chain;
    }

    private static string PinForCert(
        System.Security.Cryptography.X509Certificates.X509Certificate2 cert)
        => Convert.ToBase64String(
            SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo()));

    [Fact]
    public void Send_Synchronous_ThrowsRatherThanBypassingApproov()
    {
        // The transport deliberately supports synchronous Send. Without the override on
        // ApproovMessageHandler, DelegatingHandler.Send forwards straight to it and the
        // request reaches the network with no token and the placeholder secret intact.
        ApproovService.Initialize("test-config");
        ApproovService.AddSubstitutionHeader("X-Api-Key", null);
        var inner = new SyncCapableHandler(HttpStatusCode.OK);
        var handler = new ApproovMessageHandler(inner, automaticRedirectsAlreadyDisabled: true);
        var client = new HttpClient(handler);
        var request = new HttpRequestMessage(HttpMethod.Get, "https://example.com");
        request.Headers.TryAddWithoutValidation("X-Api-Key", "PLACEHOLDER-SECRET");

        Assert.Throws<NotSupportedException>(() => client.Send(request));

        Assert.False(inner.Reached);
        Assert.Null(inner.LastRequest);
        Assert.Equal(0, ApproovService.FetchCallCount);
    }

    [Fact]
    public async Task SendAsync_Initialized_TokenHeaderAdded()
    {
        ApproovService.Initialize("dummy-config");
        HttpRequestMessage? captured = null;
        var inner = new FakeHandler(HttpStatusCode.OK, req => { captured = req; });
        var handler = new ApproovMessageHandler(inner, automaticRedirectsAlreadyDisabled: true);
        var client = new HttpClient(handler);
        await client.GetAsync("https://example.com");
        Assert.NotNull(captured);
        Assert.True(captured!.Headers.Contains("Approov-Token"));
    }

    [Fact]
    public async Task SendAsync_ShouldRetryDecision_ThrowsRetryableErrorWithoutSending()
    {
        ApproovService.Initialize("dummy-config");
        ApproovService.ListHosts("example.com");
        ApproovService.NextFetchResult = new StubTokenFetchResult
            { Status = ApproovTokenFetchStatus.NoNetwork, Token = "" };
        var inner = new FakeHandler(HttpStatusCode.OK);
        var handler = new ApproovMessageHandler(inner, automaticRedirectsAlreadyDisabled: true);
        var client = new HttpClient(handler);
        var exception = await Assert.ThrowsAsync<NetworkingErrorException>(
            () => client.GetAsync("https://example.com"));

        Assert.True(exception.ShouldRetry);
        Assert.False(inner.Reached);
    }

    [Fact]
    public async Task SendAsync_ShouldFailDecision_ThrowsApproovException()
    {
        ApproovService.Initialize("dummy-config");
        ApproovService.ListHosts("example.com");
        ApproovService.NextFetchResult = new StubTokenFetchResult
            { Status = ApproovTokenFetchStatus.Rejected, ARC = "ARC1", RejectionReasons = "r1" };
        var inner = new FakeHandler(HttpStatusCode.OK);
        var handler = new ApproovMessageHandler(inner, automaticRedirectsAlreadyDisabled: true);
        var client = new HttpClient(handler);
        await Assert.ThrowsAsync<RejectionException>(() => client.GetAsync("https://example.com"));
    }

    [Fact]
    public async Task SendAsync_NotInitialized_SendsRequestUntouched()
    {
        // a request before any Initialize goes out without Approov processing
        var inner = new FakeHandler(HttpStatusCode.OK);
        var handler = new ApproovMessageHandler(inner, automaticRedirectsAlreadyDisabled: true);
        var client = new HttpClient(handler);
        var response = await client.GetAsync("https://example.com");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(inner.Reached);
    }

    // A connection checked against old pins must not carry requests after the pins change. .NET gives the layer no
    // access to the certificate of a pooled connection, so the transport the layer owns is
    // replaced, and its pooled connections are no longer used.
    [Fact]
    public async Task OwnedTransport_PinSetChanges_NextRequestUsesANewTransport()
    {
        ApproovService.Initialize("dummy-config");
        ApproovService.PinsJson = "{\"example.com\":[\"pin-a\"]}";
        var transports = new List<CountingTransport>();
        using var client = new HttpClient(new ApproovMessageHandler(
            () => { var t = new CountingTransport(); transports.Add(t); return t; }));

        await client.GetAsync("https://example.com/1");
        await client.GetAsync("https://example.com/2");
        ApproovService.PinsJson = "{\"example.com\":[\"pin-b\"]}";
        ApproovService.FetchResults.Enqueue(new StubTokenFetchResult
            { Status = ApproovTokenFetchStatus.Success, Token = "t", IsForceApplyPins = true });
        await client.GetAsync("https://example.com/3");
        await client.GetAsync("https://example.com/4");

        Assert.Equal(2, transports.Count);
        Assert.Equal(2, transports[0].Requests);
        Assert.Equal(2, transports[1].Requests);
    }

    [Fact]
    public async Task OwnedTransport_PinSetChanges_CookiesCarryToTheNewTransport()
    {
        // A pin change replaces the transport, which must not drop the cookies of the old one.
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
        }
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var cookieSeen = new List<string?>();
        var server = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                var context = await listener.GetContextAsync();
                cookieSeen.Add(context.Request.Headers["Cookie"]);
                if (i == 0) context.Response.AppendHeader("Set-Cookie", "sid=1; Path=/");
                context.Response.StatusCode = 200;
                context.Response.Close();
            }
        });
        ApproovService.Initialize("dummy-config");
        int transports = 0;
        using var client = new HttpClient(new ApproovMessageHandler(
            () => { transports++; return new HttpClientHandler { AllowAutoRedirect = false }; }));

        ApproovService.NotePins("{\"example.com\":[\"pin-a\"]}");
        await client.GetAsync($"http://127.0.0.1:{port}/1");
        ApproovService.NotePins("{\"example.com\":[\"pin-b\"]}");
        await client.GetAsync($"http://127.0.0.1:{port}/2");
        await server;

        Assert.Equal(2, transports);
        Assert.Null(cookieSeen[0]);
        Assert.Equal("sid=1", cookieSeen[1]);
    }

    [Fact]
    public async Task OwnedTransport_ForceApplyPinsWithTheSamePins_KeepsTheTransport()
    {
        ApproovService.Initialize("dummy-config");
        ApproovService.PinsJson = "{\"example.com\":[\"pin-a\"]}";
        var transports = new List<CountingTransport>();
        using var client = new HttpClient(new ApproovMessageHandler(
            () => { var t = new CountingTransport(); transports.Add(t); return t; }));

        await client.GetAsync("https://example.com/1");
        ApproovService.FetchResults.Enqueue(new StubTokenFetchResult
            { Status = ApproovTokenFetchStatus.Success, Token = "t", IsForceApplyPins = true });
        await client.GetAsync("https://example.com/2");

        Assert.Single(transports);
    }

    [Fact]
    public async Task OwnedTransport_FirstPinsArriveAfterTheFirstRequest_NextRequestUsesANewTransport()
    {
        // The 3.7.0 SDK can return no pins until the first token fetch. A connection
        // made on OS trust alone must not carry requests once the pins are known.
        ApproovService.Initialize("dummy-config");
        ApproovService.PinsJson = "{}";
        var transports = new List<CountingTransport>();
        using var client = new HttpClient(new ApproovMessageHandler(
            () => { var t = new CountingTransport(); transports.Add(t); return t; }));

        await client.GetAsync("https://example.com/1");
        ApproovService.PinsJson = "{\"example.com\":[\"pin-a\"]}";
        await client.GetAsync("https://example.com/2");
        await client.GetAsync("https://example.com/3");

        Assert.Equal(2, transports.Count);
        Assert.Equal(2, transports[1].Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnedTransport_PinCheckCouldNotReadThePins_NextRequestAfterRecoveryUsesANewTransport(
        bool pinsKnownBefore)
    {
        const string pins = "{\"example.com\":[\"pin-a\"]}";
        ApproovService.Initialize("dummy-config");
        var transports = new List<CountingTransport>();
        using var client = new HttpClient(new ApproovMessageHandler(
            () => { var t = new CountingTransport(); transports.Add(t); return t; }));
        if (pinsKnownBefore)
        {
            ApproovService.PinsJson = pins;
            await client.GetAsync("https://example.com/0");
        }

        ApproovService.PinsException = new InvalidOperationException("stub");
        await client.GetAsync("https://example.com/1");
        // the TLS check of that connection cannot read the pins, so it relies on OS trust
        Assert.True(ApproovService.VerifyPinsForHost("example.com",
            Array.Empty<System.Security.Cryptography.X509Certificates.X509Certificate2>()));
        Assert.Single(transports);

        ApproovService.PinsException = null;
        ApproovService.PinsJson = pins;
        await client.GetAsync("https://example.com/2");
        await client.GetAsync("https://example.com/3");

        Assert.Equal(2, transports.Count);
        Assert.Equal(2, transports[1].Requests);
    }

    [Fact]
    public async Task CallerSuppliedTransport_PinSetChanges_LogsAWarningOnce()
    {
        ApproovService.Initialize("dummy-config");
        ApproovService.PinsJson = "{\"example.com\":[\"pin-a\"]}";
        var inner = new CountingTransport();
        using var client = new HttpClient(new ApproovMessageHandler(
            inner, automaticRedirectsAlreadyDisabled: true));

        await client.GetAsync("https://example.com/1");
        ApproovService.PinsJson = "{\"example.com\":[\"pin-b\"]}";
        ApproovService.FetchResults.Enqueue(new StubTokenFetchResult
            { Status = ApproovTokenFetchStatus.Success, Token = "t", IsForceApplyPins = true });
        await client.GetAsync("https://example.com/2");
        await client.GetAsync("https://example.com/3");

        Assert.Equal(3, inner.Requests);
        Assert.Single(ApproovService.LogLines, l => l.StartsWith("[Warning]")
            && l.Contains("caller-supplied handler") && l.Contains("pins changed"));
    }

    [Fact]
    public void ApproovHttpClient_DefaultCtor_UsesApproovMessageHandler()
    {
        var client = new ApproovHttpClient();
        Assert.NotNull(client);
    }

    [Fact]
    public void CustomHttpClientHandler_DisablesAutomaticRedirects()
    {
        using var inner = new HttpClientHandler { AllowAutoRedirect = true };
        using var handler = new ApproovMessageHandler(inner);

        Assert.False(inner.AllowAutoRedirect);
    }

    [Fact]
    public void CustomHandlerWithoutRedirectControl_IsRejected()
    {
        Assert.Throws<ArgumentException>(
            () => new ApproovMessageHandler(new FakeHandler(HttpStatusCode.OK)));
    }

    [Fact]
    public async Task ApproovHttpClient_CustomHandlerCtor_SendsThroughHandler()
    {
        ApproovService.Initialize("");
        var inner = new FakeHandler(HttpStatusCode.Accepted);
        var handler = new ApproovMessageHandler(inner, automaticRedirectsAlreadyDisabled: true);
        using var client = new ApproovHttpClient(handler);

        var response = await client.GetAsync("https://example.com");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact]
    public async Task SendAsync_Redirect_ReprocessesFinalUriWithoutStaleApproovHeaders()
    {
        ApproovService.Initialize("dummy-config");
        ApproovService.SetServiceMutator(Approov.Util.Sig.ApproovDefaultMessageSigning.Combined());
        SetInstallSignatureResult();
        ApproovService.FetchResults.Enqueue(new StubTokenFetchResult
        {
            Status = ApproovTokenFetchStatus.Success,
            Token = "first-token"
        });
        ApproovService.FetchResults.Enqueue(new StubTokenFetchResult
        {
            Status = ApproovTokenFetchStatus.UnknownUrl
        });
        var inner = new RedirectHandler(new Uri("https://example.com/final"));
        using var client = new HttpClient(new ApproovMessageHandler(
            inner, automaticRedirectsAlreadyDisabled: true));

        var response = await client.GetAsync("https://example.com/start");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, ApproovService.FetchCallCount);
        Assert.Equal(new[]
        {
            "https://example.com/start",
            "https://example.com/final"
        }, ApproovService.FetchedUrls.ToArray());
        Assert.Equal(2, inner.Requests.Count);
        Assert.True(inner.Requests[0].Headers.Contains("Approov-Token"));
        Assert.True(inner.Requests[0].Headers.Contains("Signature"));
        Assert.False(inner.Requests[1].Headers.Contains("Approov-Token"));
        Assert.False(inner.Requests[1].Headers.Contains("Approov-TraceID"));
        Assert.False(inner.Requests[1].Headers.Contains("Signature"));
        Assert.False(inner.Requests[1].Headers.Contains("Signature-Input"));
    }

    [Fact]
    public async Task SendAsync_CrossOriginRedirect_StripsAuthorizationAndSubstitutionHeader()
    {
        ApproovService.Initialize("dummy-config");
        ApproovService.AddSubstitutionHeader("X-Api-Key", null);
        ApproovService.FetchResults.Enqueue(new StubTokenFetchResult
        {
            Status = ApproovTokenFetchStatus.Success,
            Token = "first-token"
        });
        ApproovService.FetchResults.Enqueue(new StubTokenFetchResult
        {
            Status = ApproovTokenFetchStatus.UnknownUrl
        });
        var inner = new RedirectHandler(new Uri("https://other.example/final"));
        using var client = new HttpClient(new ApproovMessageHandler(
            inner, automaticRedirectsAlreadyDisabled: true));
        using var request = new HttpRequestMessage(
            HttpMethod.Get, "https://example.com/start");
        request.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "secret");
        request.Headers.Add("X-Api-Key", "secure-string-key");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Requests.Count);
        Assert.True(inner.Requests[0].Headers.Contains("Authorization"));
        Assert.True(inner.Requests[0].Headers.Contains("X-Api-Key"));
        Assert.False(inner.Requests[1].Headers.Contains("Authorization"));
        // the secret is stripped and the app's placeholder restored; the target
        // is not an Approov API, so the placeholder goes out as the app wrote it
        Assert.Equal("secure-string-key",
            Assert.Single(inner.Requests[1].Headers.GetValues("X-Api-Key")));
        Assert.Equal(1, ApproovService.SecureStringCallCount);
    }

    [Fact]
    public async Task SendAsync_SameOriginRedirect_SubstitutesFromPlaceholderNotFromSecret()
    {
        ApproovService.Initialize("dummy-config");
        ApproovService.AddSubstitutionHeader("X-Api-Key", null);
        var inner = new RedirectHandler(new Uri("https://example.com/final"));
        using var client = new HttpClient(new ApproovMessageHandler(
            inner, automaticRedirectsAlreadyDisabled: true));
        using var request = new HttpRequestMessage(
            HttpMethod.Get, "https://example.com/start");
        request.Headers.Add("X-Api-Key", "secure-string-key");

        var response = await client.SendAsync(request);

        // the redirect is protected as a new request from the app's placeholder,
        // so the key (never the secret) is looked up again for the second hop
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, ApproovService.SecureStringCallCount);
        Assert.Equal("secure-string-key", ApproovService.LastSecureStringKey);
        Assert.Equal(2, inner.Requests.Count);
        Assert.Equal("stub-secret",
            Assert.Single(inner.Requests[1].Headers.GetValues("X-Api-Key")));
    }

    [Fact]
    public async Task SendAsync_SameUrlRedirect_RestoresAndSubstitutesQueryAgain()
    {
        ApproovService.Initialize("dummy-config");
        ApproovService.AddSubstitutionQueryParam("k");
        var inner = new ScriptedHandler((req, hop) => hop == 1
            ? ScriptedHandler.Redirect(req.RequestUri!, HttpStatusCode.TemporaryRedirect)
            : new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(new ApproovMessageHandler(
            inner, automaticRedirectsAlreadyDisabled: true));

        var response = await client.GetAsync("https://example.com/p?k=key1");

        // the attempt's URL is the one the protection was applied to, so the
        // query placeholder is restored and the secure string is fetched again
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Sent.Count);
        Assert.Equal("https://example.com/p?k=stub-secret", inner.Sent[0].Url);
        Assert.Equal("https://example.com/p?k=stub-secret", inner.Sent[1].Url);
        Assert.Equal(2, ApproovService.SecureStringCallCount);
    }

    [Fact]
    public async Task SendAsync_RedirectEchoingSecretToAnotherUrl_IsLeftAsTheServerSentIt()
    {
        ApproovService.Initialize("dummy-config");
        ApproovService.AddSubstitutionQueryParam("k");
        var inner = new ScriptedHandler((req, hop) => hop == 1
            ? ScriptedHandler.Redirect(new Uri("https://example.com/next?k=stub-secret"))
            : new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(new ApproovMessageHandler(
            inner, automaticRedirectsAlreadyDisabled: true));

        await client.GetAsync("https://example.com/p?k=key1");

        // a value the server echoed into another URL is the server's; the
        // layer neither restores nor looks it up
        Assert.Equal("https://example.com/next?k=stub-secret", inner.Sent[1].Url);
        Assert.Equal(1, ApproovService.SecureStringCallCount);
    }

    [Fact]
    public async Task SendAsync_CrossOriginRedirect_FieldAppendedToSubstitutedHeader_SecretDoesNotLeak()
    {
        ApproovService.Initialize("dummy-config");
        ApproovService.AddSubstitutionHeader("X-Api-Key", null);
        ApproovService.FetchResults.Enqueue(new StubTokenFetchResult
            { Status = ApproovTokenFetchStatus.Success, Token = "first-token" });
        ApproovService.FetchResults.Enqueue(new StubTokenFetchResult
            { Status = ApproovTokenFetchStatus.UnknownUrl });
        var inner = new ScriptedHandler(
            (req, hop) => hop == 1
                ? ScriptedHandler.Redirect(new Uri("https://other.example/final"))
                : new HttpResponseMessage(HttpStatusCode.OK),
            touch: (req, hop) =>
            {
                if (hop == 1) req.Headers.TryAddWithoutValidation("X-Api-Key", "extra");
            });
        using var client = new HttpClient(new ApproovMessageHandler(
            inner, automaticRedirectsAlreadyDisabled: true));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.com/start");
        request.Headers.Add("X-Api-Key", "secure-string-key");

        await client.SendAsync(request);

        // No value the layer installed reaches another host, compared field by field. The
        // field another handler added is kept.
        Assert.Equal(new[] { "stub-secret", "extra" }, inner.Sent[0].Headers["X-Api-Key"]);
        Assert.Equal("https://other.example/final", inner.Sent[1].Url);
        Assert.Equal(new[] { "secure-string-key", "extra" }, inner.Sent[1].Headers["X-Api-Key"]);
    }

    [Fact]
    public async Task SendAsync_Redirect_PreservesRequestOptions()
    {
        ApproovService.Initialize("");
        var inner = new RedirectHandler(new Uri("https://example.com/final"));
        using var client = new HttpClient(new ApproovMessageHandler(
            inner, automaticRedirectsAlreadyDisabled: true));
        using var request = new HttpRequestMessage(
            HttpMethod.Get, "https://example.com/start");
        request.Options.Set(CorrelationOption, "correlation-value");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(inner.Requests[1].Options.TryGetValue(
            CorrelationOption, out string? correlation));
        Assert.Equal("correlation-value", correlation);
    }

    [Fact]
    public async Task SendAsync_CrossOriginRedirect_LeavesServerQueryUntouched()
    {
        ApproovService.Initialize("dummy-config");
        ApproovService.AddSubstitutionQueryParam("api_key");
        var inner = new RedirectHandler(new Uri(
            "https://other.example/final?api_key=reflected&keep=a%20b&encoded%2Dname=value"));
        using var client = new HttpClient(new ApproovMessageHandler(
            inner, automaticRedirectsAlreadyDisabled: true));

        var response = await client.GetAsync(
            "https://example.com/start?api_key=first&api_key=second");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, ApproovService.SecureStringCallCount);
        Assert.Equal(2, inner.Requests.Count);
        // the layer never rewrites the Location URL, and the server's query is
        // not the app's, so no value in it is looked up
        string finalQuery = Uri.UnescapeDataString(
            inner.Requests[1].RequestUri!.Query);
        Assert.Contains("api_key=reflected", finalQuery);
        Assert.Contains("keep=a b", finalQuery);
        Assert.Contains("encoded-name=value", finalQuery);
    }

    [Fact]
    public async Task SendAsync_TemporaryRedirect_ReplaysInMemoryBodyExactly()
    {
        ApproovService.Initialize("");
        var inner = new BodyRedirectHandler(new Uri("https://example.com/final"));
        using var client = new HttpClient(new ApproovMessageHandler(
            inner, automaticRedirectsAlreadyDisabled: true));
        using var request = new HttpRequestMessage(
            HttpMethod.Post, "https://example.com/start")
        {
            Content = new StringContent("redirect-body")
        };

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new[] { "redirect-body", "redirect-body" }, inner.Bodies);
        Assert.Equal("redirect-body",
            await response.RequestMessage!.Content!.ReadAsStringAsync());
    }

    [Fact]
    public async Task SendAsync_TemporaryRedirect_UnknownLengthBodyFailsClosed()
    {
        ApproovService.Initialize("");
        var inner = new BodyRedirectHandler(new Uri("https://example.com/final"));
        using var client = new HttpClient(new ApproovMessageHandler(
            inner, automaticRedirectsAlreadyDisabled: true));
        using var request = new HttpRequestMessage(
            HttpMethod.Post, "https://example.com/start")
        {
            Content = new StreamContent(
                new NonSeekableStream(System.Text.Encoding.UTF8.GetBytes("one-shot")))
        };

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.SendAsync(request));

        Assert.Contains("not replayable", exception.Message);
        Assert.Single(inner.Bodies);
    }

    [Fact]
    public async Task SendAsync_KnownLengthCustomContent_IsNotEagerlyBuffered()
    {
        ApproovService.Initialize("");
        var inner = new SerializationProbeHandler();
        using var client = new HttpClient(new ApproovMessageHandler(
            inner, automaticRedirectsAlreadyDisabled: true));
        using var request = new HttpRequestMessage(
            HttpMethod.Post, "https://example.com/upload")
        {
            Content = new KnownLengthContent("stream-at-transport")
        };

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(inner.WasSerializedBeforeTransport);
    }

    private static void SetInstallSignatureResult()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ApproovService.InstallSignatureResult = Convert.ToBase64String(
            ec.SignData(new byte[] { 4, 5, 6 }, HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence));
    }

    [Fact]
    public async Task SendAsync_TokenFetchBlocked_ReturnsTheTaskToTheCallerAtOnce()
    {
        // An app that awaits a request in a UI event handler must not block its UI thread for
        // the time of the token fetch.
        ApproovService.Initialize("dummy-config");
        ApproovService.ReleaseTokenFetch.Reset();
        ApproovService.BlockTokenFetch = true;
        var inner = new FakeHandler(HttpStatusCode.OK);
        using var client = new HttpClient(
            new ApproovMessageHandler(inner, automaticRedirectsAlreadyDisabled: true));

        // The caller has its own thread, so that a call that blocks fails the test and does
        // not hang it.
        var call = Task.Factory.StartNew(() => client.GetAsync("https://example.com"),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Task<HttpResponseMessage> response = await call.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(ApproovService.TokenFetchStarted.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(response.IsCompleted);
            Assert.False(inner.Reached);

            ApproovService.ReleaseTokenFetch.Set();
            Assert.Equal(HttpStatusCode.OK,
                (await response.WaitAsync(TimeSpan.FromSeconds(5))).StatusCode);
            Assert.True(inner.Reached);
        }
        finally
        {
            ApproovService.ReleaseTokenFetch.Set();
        }
    }

    [Fact]
    public async Task SendAsync_TokenAlreadyCancelled_MakesNoFetch()
    {
        ApproovService.Initialize("dummy-config");
        var inner = new FakeHandler(HttpStatusCode.OK);
        using var invoker = new HttpMessageInvoker(
            new ApproovMessageHandler(inner, automaticRedirectsAlreadyDisabled: true));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invoker.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "https://example.com"),
            new CancellationToken(canceled: true)));

        Assert.Equal(0, ApproovService.FetchCallCount);
        Assert.False(inner.Reached);
    }

    [Fact]
    public async Task SendAsync_CancelledDuringARedirect_MakesNoFetchForTheTarget()
    {
        ApproovService.Initialize("dummy-config");
        using var cancellation = new CancellationTokenSource();
        var inner = new ScriptedHandler((request, hop) =>
        {
            cancellation.Cancel();
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://example.com/target");
            return redirect;
        });
        using var invoker = new HttpMessageInvoker(
            new ApproovMessageHandler(inner, automaticRedirectsAlreadyDisabled: true));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invoker.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "https://example.com"), cancellation.Token));

        Assert.Equal(1, ApproovService.FetchCallCount);
        Assert.Single(inner.Sent);
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly Action<HttpRequestMessage>? _capture;
        internal bool Reached { get; private set; }
        internal FakeHandler(HttpStatusCode status, Action<HttpRequestMessage>? capture = null)
        {
            _status = status; _capture = capture;
        }
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            Reached = true;
            _capture?.Invoke(request);
            return Task.FromResult(new HttpResponseMessage(_status)
                { RequestMessage = request });
        }
    }

    // Unlike FakeHandler, this overrides the synchronous Send overload, so a request that
    // slips past ApproovMessageHandler.Send would genuinely reach the transport instead of
    // throwing from the HttpMessageHandler base implementation.
    private sealed class SyncCapableHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        internal bool Reached { get; private set; }
        internal HttpRequestMessage? LastRequest { get; private set; }
        internal SyncCapableHandler(HttpStatusCode status) => _status = status;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(Record(request));

        protected override HttpResponseMessage Send(
            HttpRequestMessage request, CancellationToken ct)
            => Record(request);

        private HttpResponseMessage Record(HttpRequestMessage request)
        {
            Reached = true;
            LastRequest = request;
            return new HttpResponseMessage(_status) { RequestMessage = request };
        }
    }

    private sealed class RedirectHandler : HttpMessageHandler
    {
        private readonly Uri _redirectUri;
        internal List<HttpRequestMessage> Requests { get; } = new();

        internal RedirectHandler(Uri redirectUri) => _redirectUri = redirectUri;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Requests.Count == 1)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found)
                    { RequestMessage = request };
                redirect.Headers.Location = _redirectUri;
                return Task.FromResult(redirect);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { RequestMessage = request });
        }
    }

    // Records the URL and header fields of each hop as sent, and answers from a script.
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _respond;
        private readonly Action<HttpRequestMessage, int>? _touch;
        internal List<(string Url, Dictionary<string, string[]> Headers)> Sent { get; } = new();

        internal ScriptedHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond,
            Action<HttpRequestMessage, int>? touch = null)
        {
            _respond = respond;
            _touch = touch;
        }

        internal static HttpResponseMessage Redirect(Uri location,
            HttpStatusCode status = HttpStatusCode.Found)
        {
            var response = new HttpResponseMessage(status);
            response.Headers.Location = location;
            return response;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int hop = Sent.Count + 1;
            _touch?.Invoke(request, hop);
            Sent.Add((request.RequestUri!.AbsoluteUri, request.Headers.ToDictionary(
                h => h.Key, h => h.Value.ToArray(), StringComparer.OrdinalIgnoreCase)));
            var response = _respond(request, hop);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class CountingTransport : HttpMessageHandler
    {
        private int _requests;
        internal int Requests => _requests;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request });
        }
    }

    private sealed class BodyRedirectHandler : HttpMessageHandler
    {
        private readonly Uri _redirectUri;
        internal List<string> Bodies { get; } = new();

        internal BodyRedirectHandler(Uri redirectUri) => _redirectUri = redirectUri;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content == null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken));
            if (Bodies.Count == 1)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
                    { RequestMessage = request };
                redirect.Headers.Location = _redirectUri;
                return redirect;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
                { RequestMessage = request };
        }
    }

    private sealed class NonSeekableStream : Stream
    {
        private readonly MemoryStream _inner;
        internal NonSeekableStream(byte[] data) => _inner = new MemoryStream(data);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
            => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin)
            => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
            => throw new NotSupportedException();
    }

    private sealed class SerializationProbeHandler : HttpMessageHandler
    {
        internal bool WasSerializedBeforeTransport { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = Assert.IsType<KnownLengthContent>(request.Content);
            WasSerializedBeforeTransport = content.SerializeCount != 0;
            await content.ReadAsByteArrayAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
                { RequestMessage = request };
        }
    }

    private sealed class KnownLengthContent : HttpContent
    {
        private readonly byte[] _body;
        internal int SerializeCount { get; private set; }

        internal KnownLengthContent(string body)
            => _body = System.Text.Encoding.UTF8.GetBytes(body);

        protected override async Task SerializeToStreamAsync(
            Stream stream, TransportContext? context)
        {
            SerializeCount++;
            await stream.WriteAsync(_body);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _body.Length;
            return true;
        }
    }
}
