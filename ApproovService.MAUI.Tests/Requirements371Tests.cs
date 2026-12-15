// 3.7.1 acceptance tests: each test asserts one 3.7.1 requirement (SPECIFICATION / TESTING_REQUIREMENTS
// on spec/okhttp-release-3.7.0). Names are Pnn_<gap id>_<requirement id>_<behavior>.
// A Ctl test is a control that 3.5.5 already met.
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Approov.Util.Sig;
using Xunit;

namespace Approov.Tests;

[Collection("ApproovService")]
public class Requirements371Tests : IDisposable
{
    private const string PinsListed =
        "{\"api.listed.com\":[\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\"],"
        + "\"api2.listed.com\":[\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\"],\"*\":[]}";

    public Requirements371Tests()
    {
        ApproovService.ResetPlatformStub();
        ApproovService.ResetForTesting();
    }

    public void Dispose()
    {
        ApproovService.ResetPlatformStub();
        ApproovService.ResetForTesting();
    }

    // ---------------- helpers ----------------

    private static void Init(string? pins = PinsListed)
    {
        ApproovService.Initialize("cfg");
        ApproovService.PinsJson = pins;
    }

    private sealed record Seen(Uri Uri, HttpMethod Method, Dictionary<string, string> Headers);

    private sealed class Recorder : HttpMessageHandler
    {
        public readonly List<Seen> Requests = new();
        public Func<HttpRequestMessage, int, HttpResponseMessage>? Respond;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(
                h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            Requests.Add(new Seen(request.RequestUri!, request.Method, headers));
            var response = Respond?.Invoke(request, Requests.Count)
                ?? new HttpResponseMessage(HttpStatusCode.OK);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }

    private static HttpMessageInvoker Invoker(Recorder recorder)
        => new(new ApproovMessageHandler(recorder, automaticRedirectsAlreadyDisabled: true));

    private static async Task<(Recorder Rec, HttpResponseMessage? Resp, Exception? Err)> Send(
        HttpRequestMessage request, Recorder? recorder = null)
    {
        recorder ??= new Recorder();
        try
        {
            var response = await Invoker(recorder).SendAsync(request, default);
            return (recorder, response, null);
        }
        catch (Exception ex)
        {
            return (recorder, null, ex);
        }
    }

    private static HttpRequestMessage Get(string url, params (string, string)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (name, value) in headers)
            request.Headers.TryAddWithoutValidation(name, value);
        return request;
    }

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location);
        return response;
    }

    private static StubTokenFetchResult Token(ApproovTokenFetchStatus status,
        string token = "", string arc = "", bool forceApplyPins = false)
        => new() { Status = status, Token = token, ARC = arc, IsForceApplyPins = forceApplyPins };

    private static StubTokenFetchResult Secret(ApproovTokenFetchStatus status, string? value = null)
        => new() { Status = status, SecureString = value };

    private static string DerSignature()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return Convert.ToBase64String(key.SignData(new byte[] { 1 }, HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence));
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=probe", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
    }

    private static bool HasPublicStatic(Type type, string name)
        => type.GetMember(name, BindingFlags.Public | BindingFlags.Static).Length > 0;

    private static bool AnyTypeHasPublicStatic(string name)
        => typeof(IApproovServiceMutator).Assembly.GetTypes()
            .Where(t => t.Namespace == "Approov" || t.Namespace == "Approov.Util.Sig")
            .Any(t => HasPublicStatic(t, name));

    private static void InstallSigner()
        => ApproovService.SetServiceMutator(new ApproovDefaultMessageSigning()
            .SetDefaultFactory(ApproovDefaultMessageSigning.GenerateDefaultSignatureParametersFactory()));

    private class Mutator : ApproovServiceMutatorDefault
    {
        public string? Mark;
        public Exception? ThrowFromFetch;

        public override bool HandleInterceptorFetchTokenResult(IApproovTokenFetchResult r, string url)
        {
            if (ThrowFromFetch != null) throw ThrowFromFetch;
            return base.HandleInterceptorFetchTokenResult(r, url);
        }

        public override HttpRequestMessage HandleInterceptorProcessedRequest(
            HttpRequestMessage request, ApproovRequestMutations changes)
        {
            if (Mark != null)
            {
                request.Headers.Remove("X-Mutator");
                request.Headers.Add("X-Mutator", Mark);
            }
            return request;
        }
    }

    // ---------------- B: request outcomes and mutators ----------------

    [Fact]
    public async Task P01_B6_T37_28_UnlistedHostNoNetworkIsDeliveredUntouched()
    {
        Init();
        ApproovService.NextFetchResult = Token(ApproovTokenFetchStatus.NoNetwork);
        var (rec, _, err) = await Send(Get("https://other.example.com/x"));
        Assert.Null(err);
        Assert.Single(rec.Requests);
        Assert.False(rec.Requests[0].Headers.ContainsKey("Approov-Token"));
    }

    [Fact]
    public async Task P02_B6_T37_28_UnlistedHostRejectedIsDeliveredUntouched()
    {
        Init();
        ApproovService.NextFetchResult = Token(ApproovTokenFetchStatus.Rejected);
        var (rec, _, err) = await Send(Get("https://other.example.com/x"));
        Assert.Null(err);
        Assert.Single(rec.Requests);
    }

    [Fact]
    public async Task P03_B6_SPEC2_4_EmptyPinsMapNoNetworkIsDeliveredUntouched()
    {
        Init("{}");
        ApproovService.NextFetchResult = Token(ApproovTokenFetchStatus.NoNetwork);
        var (rec, _, err) = await Send(Get("https://api.listed.com/x"));
        Assert.Null(err);
        Assert.Single(rec.Requests);
    }

    [Fact]
    public async Task Ctl01_T37_28_ListedHostNoNetworkAbortsWithNothingSent()
    {
        Init();
        ApproovService.NextFetchResult = Token(ApproovTokenFetchStatus.NoNetwork);
        var (rec, _, err) = await Send(Get("https://api.listed.com/x"));
        Assert.IsType<NetworkingErrorException>(err);
        Assert.Empty(rec.Requests);
    }

    [Fact]
    public async Task P05_B3_T37_01a_NoApproovServiceSendsEmptyTokenHeader()
    {
        Init();
        ApproovService.NextFetchResult = Token(ApproovTokenFetchStatus.NoApproovService);
        var (rec, _, err) = await Send(Get("https://api.listed.com/x"));
        Assert.Null(err);
        Assert.True(rec.Requests[0].Headers.TryGetValue("Approov-Token", out var value));
        Assert.Equal("", value);
    }

    [Fact]
    public async Task P06_B4_T37_06_StatusFlagLetsNetworkFailureProceedWithStatus()
    {
        Init();
        ApproovService.SetUseApproovStatusIfNoToken(true);
        ApproovService.NextFetchResult = Token(ApproovTokenFetchStatus.NoNetwork);
        var (rec, _, err) = await Send(Get("https://api.listed.com/x"));
        Assert.Null(err);
        Assert.Equal("NO_NETWORK", rec.Requests[0].Headers["Approov-Token"]);
    }

    [Fact]
    public void P08_B1_T37_01a_NamedDecisionSetsExist()
    {
        Assert.True(AnyTypeHasPublicStatic("CLOSE_FAILURE"), "CLOSE_FAILURE missing");
        Assert.True(AnyTypeHasPublicStatic("ALWAYS_PROCEED"), "ALWAYS_PROCEED missing");
        Assert.True(AnyTypeHasPublicStatic("DEFAULT"), "DEFAULT missing");
    }

    [Fact]
    public async Task P09_B2_T37_04_SigningIsOffOutOfTheBox()
    {
        Init();
        ApproovService.InstallSignatureResult = DerSignature();
        var (rec, _, err) = await Send(Get("https://api.listed.com/x"));
        Assert.Null(err);
        Assert.Equal("stub-token", rec.Requests[0].Headers["Approov-Token"]);
        Assert.False(rec.Requests[0].Headers.ContainsKey("Signature"));
    }

    [Fact]
    public async Task P21_B9_SPEC5_7f_RequestBeforeInitializeGoesOutUnprocessed()
    {
        var (rec, _, err) = await Send(Get("https://api.listed.com/x"));
        Assert.Null(err);
        Assert.Single(rec.Requests);
        Assert.False(rec.Requests[0].Headers.ContainsKey("Approov-Token"));
    }

    [Fact]
    public async Task P30_B12_T37_37_OneRequestOneMutator()
    {
        Init();
        ApproovService.SetServiceMutator(new Mutator { Mark = "A" });
        var recorder = new Recorder
        {
            Respond = (_, n) =>
            {
                if (n != 1) return new HttpResponseMessage(HttpStatusCode.OK);
                ApproovService.SetServiceMutator(new Mutator { Mark = "B" });
                return Redirect("https://api.listed.com/next");
            }
        };
        var (rec, _, err) = await Send(Get("https://api.listed.com/first"), recorder);
        Assert.Null(err);
        Assert.Equal(2, rec.Requests.Count);
        Assert.Equal("A", rec.Requests[1].Headers["X-Mutator"]);
    }

    [Fact]
    public async Task P31_B13_T37_31_WebSocketUpgradeIsForwardedUntouched()
    {
        Init();
        var (rec, _, err) = await Send(Get("https://api.listed.com/ws",
            ("Upgrade", "websocket"), ("Connection", "Upgrade")));
        Assert.Null(err);
        Assert.Equal(0, ApproovService.FetchCallCount);
        Assert.False(rec.Requests[0].Headers.ContainsKey("Approov-Token"));
    }

    [Fact]
    public async Task P32_B10_SPEC1_1_ForceApplyPinsDoesNotAbortTheRequest()
    {
        Init();
        ApproovService.NextFetchResult = Token(ApproovTokenFetchStatus.Success, "t1",
            forceApplyPins: true);
        var (rec, _, err) = await Send(Get("https://api.listed.com/x"));
        Assert.Null(err);
        Assert.Equal("t1", rec.Requests[0].Headers["Approov-Token"]);
    }

    [Fact]
    public async Task P33_B11_SPEC1_6_1_AppMutatorErrorReachesAppAsNetworkException()
    {
        Init();
        ApproovService.SetServiceMutator(new Mutator
            { ThrowFromFetch = new InvalidOperationException("boom") });
        var (rec, _, err) = await Send(Get("https://api.listed.com/x"));
        Assert.Empty(rec.Requests);
        // Per decision D2: HttpRequestException naming the hook, original as inner.
        var wrapped = Assert.IsType<HttpRequestException>(err);
        Assert.IsType<InvalidOperationException>(wrapped.InnerException);
        Assert.Contains("HandleInterceptorFetchTokenResult", wrapped.Message);
    }

    [Fact]
    public void P34_B7_B8_SPEC4_3_StatusEnumCarriesEverySdkStatus()
    {
        foreach (var name in new[] { "BadUrl", "BadKey", "NotInitialized",
                     "NoNetworkPermission", "MissingLibDependency" })
            Assert.True(Enum.TryParse<ApproovTokenFetchStatus>(name, out _), name + " missing");
    }

    // ---------------- C: secure strings ----------------

    [Fact]
    public async Task P13_C2_TR2_SecretsOnlyApiGetsItsSecureStrings()
    {
        Init();
        ApproovService.AddSubstitutionHeader("X-Api-Key", null);
        ApproovService.NextFetchResult = Token(ApproovTokenFetchStatus.UnprotectedUrl);
        var (rec, _, err) = await Send(Get("https://api.listed.com/x", ("X-Api-Key", "api_key")));
        Assert.Null(err);
        Assert.Equal("stub-secret", rec.Requests[0].Headers["X-Api-Key"]);
        Assert.False(rec.Requests[0].Headers.ContainsKey("Approov-Token"));
    }

    [Fact]
    public async Task P14_C1_T37_25_NoSecureStringOnProceedingFailure()
    {
        Init();
        ApproovService.SetUseApproovStatusIfNoToken(true);
        ApproovService.AddSubstitutionHeader("X-Api-Key", null);
        ApproovService.NextFetchResult = Token(ApproovTokenFetchStatus.NoApproovService);
        var (rec, _, err) = await Send(Get("https://api.listed.com/x", ("X-Api-Key", "api_key")));
        Assert.Null(err);
        Assert.Equal(0, ApproovService.SecureStringCallCount);
        Assert.Equal("api_key", rec.Requests[0].Headers["X-Api-Key"]);
    }

    [Fact]
    public async Task P15_C3_T37_07_RejectedSecureStringIsWrittenAndDelivered()
    {
        Init();
        ApproovService.AddSubstitutionHeader("X-Api-Key", null);
        ApproovService.NextSecureStringResult = Secret(ApproovTokenFetchStatus.Rejected);
        var (rec, _, err) = await Send(Get("https://api.listed.com/x", ("X-Api-Key", "api_key")));
        Assert.Null(err);
        Assert.Equal("REJECTED", rec.Requests[0].Headers["X-Api-Key"]);
        Assert.Equal("stub-token", rec.Requests[0].Headers["Approov-Token"]);
    }

    [Fact]
    public async Task P16_C3_T37_30_NetworkStatusWrittenAfterRequiredPrefix()
    {
        Init();
        ApproovService.AddSubstitutionHeader("X-Auth", "Bearer ");
        ApproovService.NextSecureStringResult = Secret(ApproovTokenFetchStatus.NoNetwork);
        var (rec, _, err) = await Send(Get("https://api.listed.com/x", ("X-Auth", "Bearer api_key")));
        Assert.Null(err);
        Assert.Equal("Bearer NO_NETWORK", rec.Requests[0].Headers["X-Auth"]);
    }

    [Fact]
    public async Task Ctl02_T37_30_UnknownKeyLeavesValueAsWritten()
    {
        Init();
        ApproovService.AddSubstitutionHeader("X-Api-Key", null);
        ApproovService.NextSecureStringResult = Secret(ApproovTokenFetchStatus.UnknownKey);
        var (rec, _, err) = await Send(Get("https://api.listed.com/x", ("X-Api-Key", "not_a_key")));
        Assert.Null(err);
        Assert.Equal("not_a_key", rec.Requests[0].Headers["X-Api-Key"]);
    }

    [Fact]
    public async Task P18_C5_TR2_ValueThatCannotBeAKeyIsNotLookedUp()
    {
        Init();
        ApproovService.AddSubstitutionHeader("X-Api-Key", null);
        string value = new('a', 65);
        var (rec, _, err) = await Send(Get("https://api.listed.com/x", ("X-Api-Key", value)));
        Assert.Null(err);
        Assert.Equal(0, ApproovService.SecureStringCallCount);
        Assert.Equal(value, rec.Requests[0].Headers["X-Api-Key"]);
    }

    [Fact]
    public async Task P19_C6_SPEC1_4_UncarriableSecretKeepsPlaceholderAndDelivers()
    {
        Init();
        ApproovService.AddSubstitutionHeader("X-Api-Key", null);
        ApproovService.NextSecureStringResult = Secret(ApproovTokenFetchStatus.Success, "a\r\nb");
        var (rec, _, err) = await Send(Get("https://api.listed.com/x", ("X-Api-Key", "api_key")));
        Assert.Null(err);
        Assert.Equal("api_key", rec.Requests[0].Headers["X-Api-Key"]);
        Assert.Contains(ApproovService.LogLines,
            l => l.StartsWith("[Warning]") && l.Contains("X-Api-Key"));
    }

    [Fact]
    public async Task P20_C7_SPEC1_4_QuerySubstitutionKeepsRestOfUrl()
    {
        Init();
        ApproovService.AddSubstitutionQueryParam("key");
        const string sent = "https://api.listed.com/p?a=%7e&key=api_key&b=x+y&c=%2F&d=%3D";
        string expected = new Uri(sent.Replace("api_key", "stub-secret")).AbsoluteUri;
        var (rec, _, err) = await Send(Get(sent));
        Assert.Null(err);
        Assert.Equal(expected, rec.Requests[0].Uri.AbsoluteUri);
    }

    [Fact]
    public async Task P20b_C7_SPEC1_4_PlusInSecretIsCarriedUnchanged()
    {
        Init();
        ApproovService.AddSubstitutionQueryParam("key");
        ApproovService.NextSecureStringResult = Secret(ApproovTokenFetchStatus.Success, "a+b");
        var (rec, _, err) = await Send(Get("https://api.listed.com/p?key=api_key"));
        Assert.Null(err);
        Assert.Equal("?key=a+b", rec.Requests[0].Uri.Query);
    }

    [Fact]
    public async Task P20c_C7_SPEC1_4_QueryKeyIsMatchedAsLiteralString()
    {
        // The key is matched literally against the query the stack sends: no case folding, no
        // prefix or suffix match. (.NET Uri itself decodes an escaped unreserved character such
        // as %65 before sending, so that case is the stack's normalisation, not the layer's.)
        Init();
        ApproovService.AddSubstitutionQueryParam("key");
        var (rec, _, err) = await Send(Get("https://api.listed.com/p?KEY=api_key&keys=api_key&akey=api_key"));
        Assert.Null(err);
        Assert.Equal(0, ApproovService.SecureStringCallCount);
        Assert.Equal("?KEY=api_key&keys=api_key&akey=api_key", rec.Requests[0].Uri.Query);
    }

    // ---------------- D: pinning ----------------

    [Fact]
    public void P22_D1_SPEC2_4_UnreadablePinsFallBackToOsTrust()
    {
        Init(null);
        using var cert = Certificate();
        Assert.True(ApproovService.VerifyPinsForHost("api.listed.com", new[] { cert }));
        Assert.Contains(ApproovService.LogLines,
            l => l.StartsWith("[Error]") && l.Contains("api.listed.com"));
    }

    [Fact]
    public void P23_D2_T37_22_WildcardKeyDoesNotPinASubdomain()
    {
        Init("{\"*.listed.com\":[\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\"]}");
        using var cert = Certificate();
        Assert.True(ApproovService.VerifyPinsForHost("a.listed.com", new[] { cert }));
    }

    [Fact]
    public void P24_D2_T37_22_KeyCaseAndTrailingDotAreNormalised()
    {
        Init("{\"API.Listed.COM.\":[\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\"]}");
        using var cert = Certificate();
        // The key pins this host, and the pin does not match, so the check must fail.
        Assert.False(ApproovService.VerifyPinsForHost("api.listed.com", new[] { cert }));
    }

    [Fact]
    public void P25_D3_T37_21_NoPinsAndNoManagedRootsWarnsOncePerHost()
    {
        Init("{\"api.listed.com\":[]}");
        using var cert = Certificate();
        Assert.True(ApproovService.VerifyPinsForHost("api.listed.com", new[] { cert }));
        Assert.True(ApproovService.VerifyPinsForHost("api.listed.com", new[] { cert }));
        Assert.Single(ApproovService.LogLines,
            l => l.StartsWith("[Warning]") && l.Contains("api.listed.com"));
    }

    // ---------------- E: message signing ----------------

    [Fact]
    public void P10_E1_T37_04_InstallAndAccountSigningCanBeSelected()
        => Assert.NotNull(typeof(ApproovDefaultMessageSigning.SignatureParametersFactory)
            .GetMethod("SetUseInstallAndAccountMessageSigning"));

    [Fact]
    public void P11_E2_SPEC3_1_CombinedSignerExists()
        => Assert.True(HasPublicStatic(typeof(ApproovDefaultMessageSigning), "Combined"));

    [Fact]
    public void P12_E4_T37_32_ServerAdjustedTimeIsPublic()
        => Assert.True(HasPublicStatic(typeof(ApproovService), "GetServerAdjustedCurrentTimeMS"));

    [Fact]
    public void P35_E6_T37_39_TargetUriHasNoFragment()
    {
        var request = Get("https://h.example/p%2Fx?q=a%20b#f");
        var provider = new ApproovHttpMessageComponentProvider(request);
        Assert.Equal("https://h.example/p%2Fx?q=a%20b", provider.GetComponentValue("@target-uri"));
    }

    [Fact]
    public async Task P36_E5_T37_40_UnsignedRequestLoggedAsErrorOnce()
    {
        Init();
        InstallSigner();
        ApproovService.InstallSignatureResult = null;
        var invoker = Invoker(new Recorder());
        await invoker.SendAsync(Get("https://api.listed.com/a"), default);
        await invoker.SendAsync(Get("https://api.listed.com/b"), default);
        Assert.Single(ApproovService.LogLines,
            l => l.StartsWith("[Error]") && l.Contains("proceeding unsigned"));
    }

    [Fact]
    public async Task Ctl03_SPEC3_3_InstalledSignerEmitsByteSequence()
    {
        Init();
        InstallSigner();
        ApproovService.InstallSignatureResult = DerSignature();
        var (rec, _, err) = await Send(Get("https://api.listed.com/x"));
        Assert.Null(err);
        Assert.Matches(new Regex("^install=:[A-Za-z0-9+/=]+:$"), rec.Requests[0].Headers["Signature"]);
    }

    // ---------------- F: redirects and resends ----------------

    [Fact]
    public async Task P26_F1_T37_13a_RedirectTargetUrlIsNeverRewritten()
    {
        Init();
        ApproovService.AddSubstitutionQueryParam("api_key");
        ApproovService.FetchResults.Enqueue(Token(ApproovTokenFetchStatus.Success, "t1"));
        ApproovService.FetchResults.Enqueue(Token(ApproovTokenFetchStatus.UnknownUrl));
        const string location = "https://other.example.com/cb?api_key=abc&x=1";
        var recorder = new Recorder
        {
            Respond = (_, n) => n == 1 ? Redirect(location) : new HttpResponseMessage(HttpStatusCode.OK)
        };
        var (rec, _, err) = await Send(Get("https://api.listed.com/a?api_key=k1"), recorder);
        Assert.Null(err);
        Assert.Equal(new Uri(location).AbsoluteUri, rec.Requests[1].Uri.AbsoluteUri);
    }

    [Fact]
    public async Task P27_F2_T37_13_CrossOriginProtectedTargetGetsFreshSecret()
    {
        Init();
        ApproovService.AddSubstitutionHeader("X-Api-Key", null);
        ApproovService.NextSecureStringResult = Secret(ApproovTokenFetchStatus.Success, "secret-1");
        var recorder = new Recorder
        {
            Respond = (_, n) => n == 1 ? Redirect("https://api2.listed.com/b")
                : new HttpResponseMessage(HttpStatusCode.OK)
        };
        var (rec, _, err) = await Send(Get("https://api.listed.com/a", ("X-Api-Key", "api_key")), recorder);
        Assert.Null(err);
        Assert.True(rec.Requests[1].Headers.TryGetValue("X-Api-Key", out var value), "header dropped");
        Assert.Equal("stub-secret", value);
        Assert.Equal("api_key", ApproovService.LastSecureStringKey);
    }

    [Fact]
    public async Task P28_F2_T37_13_SameOriginRedirectIsProtectedAfresh()
    {
        Init();
        ApproovService.AddSubstitutionHeader("X-Api-Key", null);
        ApproovService.NextSecureStringResult = Secret(ApproovTokenFetchStatus.Success, "secret-1");
        var recorder = new Recorder
        {
            Respond = (_, n) => n == 1 ? Redirect("https://api.listed.com/b")
                : new HttpResponseMessage(HttpStatusCode.OK)
        };
        var (rec, _, err) = await Send(Get("https://api.listed.com/a", ("X-Api-Key", "api_key")), recorder);
        Assert.Null(err);
        Assert.Equal("stub-secret", rec.Requests[1].Headers["X-Api-Key"]);
    }

    [Fact]
    public async Task P29_F5_T37_38_ResentRequestIsNotLookedUpByItsSecret()
    {
        Init();
        ApproovService.AddSubstitutionHeader("X-Api-Key", null);
        var recorder = new Recorder();
        var invoker = Invoker(recorder);
        var request = Get("https://api.listed.com/x", ("X-Api-Key", "api_key"));
        await invoker.SendAsync(request, default);
        await invoker.SendAsync(request, default); // e.g. a retry handler outside the layer
        Assert.Equal("api_key", ApproovService.LastSecureStringKey);
        Assert.Equal("stub-secret", recorder.Requests[1].Headers["X-Api-Key"]);
    }

    // ---------------- G, H: common interface and logging ----------------

    [Fact]
    public async Task P37_G3_T37_09_TokenFailuresAreNotCached()
    {
        Init();
        ApproovService.FetchResults.Enqueue(Token(ApproovTokenFetchStatus.NoNetwork));
        ApproovService.FetchResults.Enqueue(Token(ApproovTokenFetchStatus.Success, "t2"));
        await Send(Get("https://api.listed.com/x"));
        var (rec, _, err) = await Send(Get("https://api.listed.com/x"));
        Assert.Null(err);
        Assert.Equal(2, ApproovService.FetchCallCount);
        Assert.Equal("t2", rec.Requests[0].Headers["Approov-Token"]);
    }

    [Fact]
    public void P37b_G3_SPEC5_4_FailureCacheApiIsRemoved()
        => Assert.False(HasPublicStatic(typeof(ApproovService), "SetFailureCacheTTL"));

    [Fact]
    public void P38_G4_SPEC5_3_LastArcComesFromDirectFetchToo()
    {
        Init();
        ApproovService.NextFetchResult = Token(ApproovTokenFetchStatus.Rejected, arc: "arc-1");
        try { ApproovService.FetchApproovToken("https://api.listed.com/x"); } catch (ApproovException) { }
        Assert.Equal("arc-1", ApproovService.GetLastARC());
    }

    [Fact]
    public async Task P39_G4_SPEC5_7b_InitializeClearsLastArc()
    {
        Init();
        ApproovService.NextFetchResult = Token(ApproovTokenFetchStatus.Rejected, arc: "arc-2");
        await Send(Get("https://api.listed.com/x"));
        Assert.Equal("arc-2", ApproovService.GetLastARC());
        ApproovService.Initialize("cfg");
        Assert.Equal("", ApproovService.GetLastARC());
    }

    [Fact]
    public void P40_G5_SPEC1_8_PrecheckIsDeprecatedAndFetchesNothing()
    {
        Init();
        ApproovService.NextSecureStringResult = Secret(ApproovTokenFetchStatus.Rejected);
        var err = Record.Exception(ApproovService.Precheck);
        Assert.Null(err);
        Assert.Equal(0, ApproovService.SecureStringCallCount);
    }

    [Fact]
    public void P41_G6_T37_34_InvalidExclusionPatternDoesNotThrow()
    {
        Init();
        ApproovService.AddExclusionURLRegex("good", "^https://excluded\\.example\\.com/");
        var err = Record.Exception(() => ApproovService.AddExclusionURLRegex("bad", "("));
        Assert.Null(err);
        Assert.True(ApproovService.GetExclusionURLRegexs().ContainsKey("good"));
        Assert.Contains(ApproovService.LogLines, l => l.StartsWith("[Error]"));
    }

    [Fact]
    public void P42_G1_SPEC5_1_CommonHeaderMethodsArePublic()
    {
        foreach (var name in new[] { "SetTokenHeader", "GetTokenHeader", "GetTokenPrefix",
                     "SetTraceIDHeader", "GetTraceIDHeader", "GetUseApproovStatusIfNoToken" })
            Assert.True(HasPublicStatic(typeof(ApproovService), name), name + " missing");
    }

    [Fact]
    public void P43_G2_TR7_CommonLifecycleAndSigningMethodsArePublic()
    {
        foreach (var name in new[] { "IsApproovServiceEnabled", "IsApproovProtectionEnabled",
                     "SetInstallAttributes", "GetMessageSignature" })
            Assert.True(HasPublicStatic(typeof(ApproovService), name), name + " missing");
    }

    [Fact]
    public async Task P44_G7_TokenFetchErrorOmitsQuery()
    {
        Init();
        ApproovService.NextFetchResult = Token(ApproovTokenFetchStatus.Rejected);
        var (_, _, err) = await Send(Get("https://api.listed.com/p?secret=1"));
        Assert.NotNull(err);
        Assert.DoesNotContain("secret=1", err!.Message);
    }

    [Fact]
    public async Task P45_H1_T37_29_SecureStringNonDeliveryLoggedAtDebug()
    {
        Init();
        ApproovService.SetLoggingLevel(ApproovLogLevel.Debug);
        ApproovService.AddSubstitutionHeader("X-Api-Key", null);
        ApproovService.NextSecureStringResult = Secret(ApproovTokenFetchStatus.NoNetwork);
        await Send(Get("https://api.listed.com/x", ("X-Api-Key", "api_key")));
        Assert.Contains(ApproovService.LogLines,
            l => l.StartsWith("[Debug]") && l.Contains("X-Api-Key") && l.Contains("NO_NETWORK"));
    }

    // ---------------- controls that 3.5.5 already meets ----------------

    [Fact]
    public async Task Ctl04_TR2_UnknownUrlIsUntouched()
    {
        Init();
        ApproovService.AddSubstitutionHeader("X-Api-Key", null);
        ApproovService.NextFetchResult = Token(ApproovTokenFetchStatus.UnknownUrl);
        var (rec, _, err) = await Send(Get("https://other.example.com/x", ("X-Api-Key", "api_key")));
        Assert.Null(err);
        Assert.Equal(0, ApproovService.SecureStringCallCount);
        Assert.Equal("api_key", rec.Requests[0].Headers["X-Api-Key"]);
        Assert.False(rec.Requests[0].Headers.ContainsKey("Approov-Token"));
    }

    [Fact]
    public async Task Ctl05_SPEC6_4_LayerReplacesAppTokenHeader()
    {
        Init();
        var (rec, _, err) = await Send(Get("https://api.listed.com/x", ("Approov-Token", "app-value")));
        Assert.Null(err);
        Assert.Equal("stub-token", rec.Requests[0].Headers["Approov-Token"]);
    }

    [Fact]
    public async Task Ctl06_TR2_ExcludedUrlGetsNoToken()
    {
        Init();
        ApproovService.AddExclusionURLRegex("^https://api\\.listed\\.com/health");
        var (rec, _, err) = await Send(Get("https://api.listed.com/health"));
        Assert.Null(err);
        Assert.False(rec.Requests[0].Headers.ContainsKey("Approov-Token"));
    }

    [Fact]
    public async Task Ctl07_TR1_BypassModeSendsNothing()
    {
        ApproovService.Initialize("");
        var (rec, _, err) = await Send(Get("https://api.listed.com/x"));
        Assert.Null(err);
        Assert.False(rec.Requests[0].Headers.ContainsKey("Approov-Token"));
        Assert.Equal(0, ApproovService.FetchCallCount);
    }

    // ---------------- A4: per-status tables (TESTING_REQUIREMENTS section 3, T37-27) ----------------

    public static IEnumerable<object[]> TokenTableRows()
    {
        foreach (ApproovTokenFetchStatus status in Enum.GetValues<ApproovTokenFetchStatus>())
            foreach (bool alwaysProceed in new[] { false, true })
                foreach (bool statusIfNoToken in new[] { false, true })
                    foreach (bool listed in new[] { true, false })
                        yield return new object[] { status, alwaysProceed, statusIfNoToken, listed };
    }

    // (a) One row per token fetch status, with header and query placeholders, signing on and
    // the secure string fetch returning SUCCESS. Each row asserts abort or delivery on the wire.
    [Theory]
    [MemberData(nameof(TokenTableRows))]
    public async Task A4a_T37_27_TokenStatusTable(ApproovTokenFetchStatus status,
        bool alwaysProceed, bool statusIfNoToken, bool listed)
    {
        Init();
        ApproovService.SetUseApproovStatusIfNoToken(statusIfNoToken);
        ApproovService.AddSubstitutionHeader("X-Key", null);
        ApproovService.AddSubstitutionQueryParam("k");
        ApproovService.SetServiceMutator(new ApproovDefaultMessageSigning(alwaysProceed
                ? IApproovServiceMutator.ALWAYS_PROCEED : IApproovServiceMutator.CLOSE_FAILURE)
            .SetDefaultFactory(ApproovDefaultMessageSigning.GenerateDefaultSignatureParametersFactory()));
        ApproovService.InstallSignatureResult = DerSignature();
        ApproovService.FetchResults.Enqueue(new StubTokenFetchResult
        {
            Status = status,
            Token = status == ApproovTokenFetchStatus.Success ? "tok" : "",
            TraceID = "trace-1"
        });
        string host = listed ? "api.listed.com" : "other.example";

        var (rec, _, err) = await Send(Get($"https://{host}/p?k=key-q", ("X-Key", "key-h")));

        bool success = status == ApproovTokenFetchStatus.Success;
        bool secretsOnly = status == ApproovTokenFetchStatus.UnprotectedUrl;
        bool unknown = status == ApproovTokenFetchStatus.UnknownUrl;
        bool failure = !success && !secretsOnly && !unknown;
        bool network = ApproovServiceMutatorDefault.IsNetworkFailure(status);
        bool aborted = failure && listed && !alwaysProceed
            && status != ApproovTokenFetchStatus.NoApproovService
            && !(statusIfNoToken && network);

        if (aborted)
        {
            Type expected = status == ApproovTokenFetchStatus.Rejected ? typeof(RejectionException)
                : network ? typeof(NetworkingErrorException) : typeof(PermanentException);
            Assert.NotNull(err);
            Assert.IsType(expected, err);
            Assert.Empty(rec.Requests);
            return;
        }

        Assert.Null(err);
        var wire = Assert.Single(rec.Requests);
        string query = Uri.UnescapeDataString(wire.Uri.Query);
        // spec 2.3, 1.5: a BAD_URL request that proceeds gets no Approov change at all
        // (okhttp release/3.7.1 ApproovService.java:1852). The requirements table lists it
        // with the other failure statuses, and the spec is the more specific rule.
        bool badUrl = status == ApproovTokenFetchStatus.BadUrl;
        bool tokenHeaders = success || (failure && listed && !badUrl);
        bool secrets = success || secretsOnly;

        if (!tokenHeaders)
        {
            Assert.False(wire.Headers.ContainsKey("Approov-Token"));
            Assert.False(wire.Headers.ContainsKey("Approov-TraceID"));
            Assert.False(wire.Headers.ContainsKey("Signature"));
            Assert.False(wire.Headers.ContainsKey("Signature-Input"));
        }
        else
        {
            string expectedToken = success ? "tok"
                : statusIfNoToken ? ApproovService.StatusToString(status) : "";
            Assert.True(wire.Headers.ContainsKey("Approov-Token"));
            Assert.Equal(expectedToken, wire.Headers["Approov-Token"]);
            Assert.Equal("trace-1", wire.Headers["Approov-TraceID"]);
            // spec 1.3, 3.4: a proceeding failure is signed over the token header as sent
            Assert.True(wire.Headers.ContainsKey("Signature"));
            Assert.True(wire.Headers.ContainsKey("Signature-Input"));
        }
        Assert.Equal(secrets ? "stub-secret" : "key-h", wire.Headers["X-Key"]);
        Assert.Equal(secrets ? "?k=stub-secret" : "?k=key-q", query);
    }

    public static IEnumerable<object[]> SecureStringTableRows()
    {
        foreach (ApproovTokenFetchStatus status in Enum.GetValues<ApproovTokenFetchStatus>())
            foreach (bool alwaysProceed in new[] { false, true })
                foreach (var token in new[] { ApproovTokenFetchStatus.Success, ApproovTokenFetchStatus.UnprotectedUrl })
                    yield return new object[] { status, alwaysProceed, token };
    }

    // (b) One row per secure string status, on a token-protected and a secrets-only request.
    // Nothing is thrown, and each value on the wire is the secret, the app's value or the
    // status name after any prefix.
    [Theory]
    [MemberData(nameof(SecureStringTableRows))]
    public async Task A4b_T37_27_SecureStringStatusTable(ApproovTokenFetchStatus status,
        bool alwaysProceed, ApproovTokenFetchStatus tokenStatus)
    {
        Init();
        ApproovService.AddSubstitutionHeader("X-Key", null);
        ApproovService.AddSubstitutionHeader("Authorization", "Bearer ");
        ApproovService.AddSubstitutionQueryParam("k");
        ApproovService.SetServiceMutator(alwaysProceed
            ? IApproovServiceMutator.ALWAYS_PROCEED : IApproovServiceMutator.CLOSE_FAILURE);
        ApproovService.FetchResults.Enqueue(new StubTokenFetchResult
            { Status = tokenStatus, Token = tokenStatus == ApproovTokenFetchStatus.Success ? "tok" : "" });
        ApproovService.SecureStringResultFor = _ => new StubTokenFetchResult
            { Status = status, SecureString = status == ApproovTokenFetchStatus.Success ? "secret" : null };

        var (rec, _, err) = await Send(Get("https://api.listed.com/p?k=key-q",
            ("X-Key", "key-h"), ("Authorization", "Bearer key-a")));

        Assert.Null(err);
        var wire = Assert.Single(rec.Requests);
        string name = ApproovService.StatusToString(status);
        (string plain, string prefixed, string query) = status switch
        {
            ApproovTokenFetchStatus.Success => ("secret", "Bearer secret", "secret"),
            ApproovTokenFetchStatus.UnknownKey => ("key-h", "Bearer key-a", "key-q"),
            _ => (name, "Bearer " + name, name)
        };
        Assert.Equal(plain, wire.Headers["X-Key"]);
        Assert.Equal(prefixed, wire.Headers["Authorization"]);
        Assert.Equal("?k=" + query, Uri.UnescapeDataString(wire.Uri.Query));
        if (tokenStatus == ApproovTokenFetchStatus.Success)
            Assert.Equal("tok", wire.Headers["Approov-Token"]);
        else
            Assert.False(wire.Headers.ContainsKey("Approov-Token"));
    }

    // ---------------- A4: signing and transport rows the tables do not cover ----------------

    [Fact]
    public async Task A4c_SPEC3_2_BothSignaturesOnTheWire()
    {
        Init();
        ApproovService.SetServiceMutator(
            ApproovDefaultMessageSigning.Combined(IApproovServiceMutator.CLOSE_FAILURE));
        ApproovService.InstallSignatureResult = DerSignature();
        ApproovService.AccountSignatureResult = Convert.ToBase64String(new byte[32]);

        var (rec, _, err) = await Send(Get("https://api.listed.com/x"));

        Assert.Null(err);
        var wire = Assert.Single(rec.Requests);
        Assert.Matches(new Regex("^install=:[A-Za-z0-9+/=]+:, account=:[A-Za-z0-9+/=]+:$"),
            wire.Headers["Signature"]);
        Assert.Matches(new Regex("^install=\\(.*\\);.*, account=\\(.*\\);.*$"),
            wire.Headers["Signature-Input"]);
    }

    [Fact]
    public async Task A4d_SPEC3_2_OneSignatureMissing_SignsWithTheOther()
    {
        Init();
        ApproovService.SetServiceMutator(
            ApproovDefaultMessageSigning.Combined(IApproovServiceMutator.CLOSE_FAILURE));
        ApproovService.InstallSignatureResult = DerSignature();
        ApproovService.AccountSignatureResult = null;

        var (rec, _, err) = await Send(Get("https://api.listed.com/x"));

        Assert.Null(err);
        var wire = Assert.Single(rec.Requests);
        Assert.Matches(new Regex("^install=:[A-Za-z0-9+/=]+:$"), wire.Headers["Signature"]);
        Assert.StartsWith("install=", wire.Headers["Signature-Input"]);
        Assert.DoesNotContain("account=", wire.Headers["Signature-Input"]);
        Assert.Contains(ApproovService.LogLines,
            l => l.StartsWith("[Warning]") && l.Contains("account signature"));
    }

    [Fact]
    public async Task A4e_SPEC3_8_SignatureTimesFollowTheServerAdjustedClock()
    {
        Init();
        InstallSigner();
        ApproovService.InstallSignatureResult = DerSignature();
        ApproovService.ServerAdjustedTimeMS = 1_900_000_000_123;

        var (rec, _, err) = await Send(Get("https://api.listed.com/x"));

        Assert.Null(err);
        string input = Assert.Single(rec.Requests).Headers["Signature-Input"];
        Assert.Contains("created=1900000000", input);
        Assert.Contains("expires=1900000015", input);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A4f_SPEC1_5_HttpRequestToAListedHost_GetsNoSecretAndNoToken(bool alwaysProceed)
    {
        // the SDK answers a cleartext URL with BAD_URL; the stub answers SUCCESS here, so the
        // layer's own https check is what keeps the secret off the wire
        Init();
        ApproovService.AddSubstitutionHeader("X-Key", null);
        ApproovService.AddSubstitutionQueryParam("k");
        ApproovService.SetServiceMutator(alwaysProceed
            ? IApproovServiceMutator.ALWAYS_PROCEED : IApproovServiceMutator.CLOSE_FAILURE);

        var (rec, _, err) = await Send(Get("http://api.listed.com/p?k=key-q", ("X-Key", "key-h")));

        Assert.Null(err);
        var wire = Assert.Single(rec.Requests);
        Assert.False(wire.Headers.ContainsKey("Approov-Token"));
        Assert.Equal("key-h", wire.Headers["X-Key"]);
        Assert.Equal("?k=key-q", wire.Uri.Query);
        Assert.Equal(0, ApproovService.SecureStringCallCount);
        Assert.Contains(ApproovService.LogLines,
            l => l.StartsWith("[Warning]") && l.Contains("not https"));
    }

    // ---------------- A7 to A13 and the untested items of the audit ----------------

    private sealed class FetchSecretInHook : ApproovServiceMutatorDefault
    {
        public override bool HandleInterceptorFetchTokenResult(IApproovTokenFetchResult r, string url)
        {
            ApproovService.FetchSecureString("key");
            return base.HandleInterceptorFetchTokenResult(r, url);
        }
    }

    [Theory]
    [InlineData("api.listed.com", ApproovTokenFetchStatus.Success)]
    [InlineData("other.example", ApproovTokenFetchStatus.NoNetwork)]
    public async Task A7_SPEC1_6_1_AppHookRethrowOfADirectMethodError_IsTheHooksFailure(
        string host, ApproovTokenFetchStatus tokenStatus)
    {
        // SPEC 1.6.1: an Approov error that an app hook rethrows from a direct method is the
        // hook's failure. SPEC 1.3: on a host that is not listed, the app's own throw aborts.
        Init();
        ApproovService.SetServiceMutator(new FetchSecretInHook());
        ApproovService.FetchResults.Enqueue(Token(tokenStatus, "tok"));
        ApproovService.NextSecureStringResult = Secret(ApproovTokenFetchStatus.Rejected);

        var (rec, _, err) = await Send(Get($"https://{host}/p"));

        var failure = Assert.IsType<HttpRequestException>(err);
        Assert.IsType<RejectionException>(failure.InnerException);
        Assert.Contains("HandleInterceptorFetchTokenResult", failure.Message);
        Assert.Empty(rec.Requests);
    }

    [Fact]
    public void A7_SPEC1_8_DirectMethodOutsideAHook_KeepsItsApproovType()
    {
        Init();
        ApproovService.NextSecureStringResult = Secret(ApproovTokenFetchStatus.Rejected);
        Assert.Throws<RejectionException>(() => ApproovService.FetchSecureString("key"));
    }

    [Fact]
    public void A8_SPEC5_7b_SubstitutionAndExclusionGettersThrowBeforeInitialize()
    {
        Assert.Throws<InitializationFailureException>(() => ApproovService.GetSubstitutionHeaders());
        Assert.Throws<InitializationFailureException>(() => ApproovService.GetSubstitutionQueryParams());
        Assert.Throws<InitializationFailureException>(() => ApproovService.GetExclusionURLRegexs());
    }

    [Fact]
    public void A9_SPEC5_7a_TheLayerDoesNotStoreTheAccountId()
    {
        ApproovService.Initialize("account-id-value");
        foreach (var field in typeof(ApproovService).GetFields(
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
        {
            if (field.IsLiteral || field.FieldType != typeof(string)) continue;
            Assert.NotEqual("account-id-value", field.GetValue(null) as string);
        }
    }

    [Fact]
    public void A10_FailedInitializeWritesAnErrorLine()
    {
        ApproovService.NextInitShouldThrow = true;
        Assert.ThrowsAny<Exception>(() => ApproovService.Initialize("cfg"));
        Assert.Contains(ApproovService.LogLines,
            l => l.StartsWith("[Error]") && l.Contains("initialization failed"));
        Assert.False(ApproovService.IsApproovServiceEnabled());
    }

    [Fact]
    public void A10_SetInstallAttributes_SdkErrorIsAnApproovExceptionWithTheCause()
    {
        Init();
        var sdkError = new InvalidOperationException("sdk");
        ApproovService.InstallAttrsException = sdkError;
        var e = Assert.Throws<ApproovException>(() => ApproovService.SetInstallAttributes("{}"));
        Assert.Same(sdkError, e.InnerException);
    }

    [Fact]
    public void A11_SPEC5_7b_EmptyInitializeInBypassModeResetsConfiguration()
    {
        ApproovService.Initialize("");
        ApproovService.AddSubstitutionHeader("X-Key", null);
        ApproovService.Initialize("");
        Assert.Empty(ApproovService.GetSubstitutionHeaders());
        Assert.False(ApproovService.IsApproovProtectionEnabled());

        // after protection is enabled, an empty initialize is ignored and resets nothing
        ApproovService.Initialize("cfg");
        ApproovService.AddSubstitutionHeader("X-Key", null);
        ApproovService.Initialize("");
        Assert.True(ApproovService.GetSubstitutionHeaders().ContainsKey("X-Key"));
        Assert.True(ApproovService.IsApproovProtectionEnabled());
    }

    [Fact]
    public async Task A12_SPEC7_3_CrossOriginRedirect_KeepsTheAppsHeadersAsTheStackDoes()
    {
        // .NET 9 SocketsHttpHandler drops Authorization only on a cross-origin redirect, and
        // keeps Cookie and custom headers. The binding header then binds the target's token.
        Init();
        ApproovService.SetBindingHeader("X-Bind");
        ApproovService.FetchResults.Enqueue(Token(ApproovTokenFetchStatus.Success, "t1"));
        ApproovService.FetchResults.Enqueue(Token(ApproovTokenFetchStatus.Success, "t2"));
        var rec = new Recorder { Respond = (_, n) => n == 1
            ? Redirect("https://api2.listed.com/final") : new HttpResponseMessage(HttpStatusCode.OK) };

        var (_, _, err) = await Send(Get("https://api.listed.com/p",
            ("Authorization", "Bearer s"), ("Cookie", "sid=1"), ("X-Bind", "bind-value")), rec);

        Assert.Null(err);
        var hop2 = rec.Requests[1].Headers;
        Assert.False(hop2.ContainsKey("Authorization"));
        Assert.Equal("sid=1", hop2["Cookie"]);
        Assert.Equal("bind-value", hop2["X-Bind"]);
        Assert.Equal("t2", hop2["Approov-Token"]);
        Assert.Equal(2, ApproovService.SetDataHashCallCount);
        Assert.Equal("bind-value", ApproovService.LastDataHashValue);
    }

    [Fact]
    public async Task A13_ContentLengthIsSignedWheneverTheBodyHasAKnownLength()
    {
        Init();
        InstallSigner();
        ApproovService.InstallSignatureResult = DerSignature();
        var request = new HttpRequestMessage(HttpMethod.Post, "https://api.listed.com/x")
            { Content = new StringContent("body") };

        var (rec, _, err) = await Send(request);

        Assert.Null(err);
        Assert.Contains("\"content-length\"", Assert.Single(rec.Requests).Headers["Signature-Input"]);
    }

    // ---------------- PR 13 review (Copilot) ----------------

    [Fact]
    public async Task R6_ChunkedRequest_DoesNotSignContentLength()
    {
        // SocketsHttpHandler sends no Content-Length on a chunked HTTP/1.1 request, even after
        // ContentLength is read, so a signature that covers it cannot verify.
        Init();
        InstallSigner();
        ApproovService.InstallSignatureResult = DerSignature();
        var request = new HttpRequestMessage(HttpMethod.Post, "https://api.listed.com/x")
            { Content = new StringContent("body") };
        request.Headers.TransferEncodingChunked = true;

        var (rec, _, err) = await Send(request);

        Assert.Null(err);
        var input = Assert.Single(rec.Requests).Headers["Signature-Input"];
        Assert.DoesNotContain("\"content-length\"", input);
    }

    private sealed class NullProcessedRequest : ApproovServiceMutatorDefault
    {
        public override HttpRequestMessage HandleInterceptorProcessedRequest(
            HttpRequestMessage request, ApproovRequestMutations changes) => null!;
    }

    [Fact]
    public async Task R5_CombinedDecisionsReturnNull_FailsTheRequestAsWithoutCombined()
    {
        Init();
        ApproovService.SetServiceMutator(ApproovDefaultMessageSigning.Combined(new NullProcessedRequest()));
        ApproovService.FetchResults.Enqueue(Token(ApproovTokenFetchStatus.Success, "tok"));

        var (rec, _, err) = await Send(Get("https://api.listed.com/p"));

        Assert.NotNull(err);
        Assert.Empty(rec.Requests);
    }

    [Fact]
    public async Task R2_SPEC2_4_PinsUnreadableAfterForceApply_RequestProceedsAndLogsTheHost()
    {
        // spec 2.4: pins that cannot be read leave the connection on OS trust, and the token
        // status and the mutator decide the request. The forced pin refresh is no exception.
        Init();
        ApproovService.PinsException = new InvalidOperationException("pins unavailable");
        ApproovService.FetchResults.Enqueue(Token(ApproovTokenFetchStatus.Success, "tok", forceApplyPins: true));

        var (rec, _, err) = await Send(Get("https://api.listed.com/p"));

        Assert.Null(err);
        Assert.Equal("tok", Assert.Single(rec.Requests).Headers["Approov-Token"]);
        Assert.Contains(ApproovService.LogLines, l => l.StartsWith("[Error]")
            && l.Contains("api.listed.com") && l.Contains("OS trust"));
    }

    [Fact]
    public async Task Tst_NullTokenPrefixIsNoPrefix()
    {
        Init();
        ApproovService.SetTokenHeader("X-Token", null);
        ApproovService.FetchResults.Enqueue(Token(ApproovTokenFetchStatus.Success, "tok"));
        var (rec, _, _) = await Send(Get("https://api.listed.com/p"));
        Assert.Equal("tok", Assert.Single(rec.Requests).Headers["X-Token"]);
        Assert.Equal("", ApproovService.GetTokenPrefix());
    }

    [Fact]
    public async Task Tst_NullTraceHeaderSendsNoTraceId()
    {
        Init();
        ApproovService.SetTraceIDHeader(null);
        ApproovService.FetchResults.Enqueue(new StubTokenFetchResult
            { Status = ApproovTokenFetchStatus.Success, Token = "tok", TraceID = "trace-1" });
        var (rec, _, _) = await Send(Get("https://api.listed.com/p"));
        var headers = Assert.Single(rec.Requests).Headers;
        Assert.DoesNotContain(headers.Values, v => v.Contains("trace-1"));
    }

    [Fact]
    public void Tst_GetMessageSignatureWarnsOnce()
    {
        Init();
        ApproovService.AccountSignatureResult = "sig";
#pragma warning disable CS0618
        Assert.Equal("sig", ApproovService.GetMessageSignature("m"));
        Assert.Equal("sig", ApproovService.GetMessageSignature("m"));
#pragma warning restore CS0618
        Assert.Single(ApproovService.LogLines,
            l => l.StartsWith("[Warning]") && l.Contains("GetMessageSignature is deprecated"));
    }

    [Fact]
    public void Tst_SPEC5_7b_LoggingLevelSurvivesInitialize()
    {
        ApproovService.SetLoggingLevel(ApproovLogLevel.Error);
        ApproovService.Initialize("cfg");
        ApproovService.Initialize("cfg");
        Assert.DoesNotContain(ApproovService.LogLines, l => l.StartsWith("[Info]"));
    }
}
