using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace Approov.Tests;

[Collection("ApproovService")]
public class ApproovServiceTlsPinningTests : IDisposable
{
    public ApproovServiceTlsPinningTests()
    {
        ApproovService.ResetPlatformStub();
        ApproovService.ResetForTesting();
    }

    public void Dispose()
    {
        ApproovService.ResetPlatformStub();
        ApproovService.ResetForTesting();
    }

    // ----- VerifyPinning (pinning across the validated chain) -----

    [Fact]
    public void VerifyPinning_BypassMode_AlwaysReturnsTrue()
    {
        ApproovService.Initialize("");
        var cert = CreateSelfSignedCert();
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");
        Assert.True(ApproovService.VerifyPinning(req, new[] { cert }));
    }

    [Fact]
    public void VerifyPinning_NotInitialized_AlwaysReturnsTrue()
    {
        var cert = CreateSelfSignedCert();
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");
        Assert.True(ApproovService.VerifyPinning(req, new[] { cert }));
    }

    [Fact]
    public void VerifyPinning_Initialized_UnreadablePins_UsesOsTrustAndLogsError()
    {
        // pins that cannot be read leave the connection on OS trust, which
        // already validated the chain, with an error log that names the host
        ApproovService.Initialize("dummy-config");
        var cert = CreateSelfSignedCert();
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");

        ApproovService.PinsJson = null;
        Assert.True(ApproovService.VerifyPinning(req, new[] { cert }));

        ApproovService.PinsJson = "";
        Assert.True(ApproovService.VerifyPinning(req, new[] { cert }));
        Assert.Equal("public-key-sha256", ApproovService.LastPinType);
        Assert.Equal(2, ApproovService.LogLines.Count(l => l.Contains("[Error]") && l.Contains("example.com")));
    }

    [Fact]
    public void VerifyPinning_PinsJsonMissingHost_ReturnsTrue()
    {
        ApproovService.Initialize("dummy-config");
        ApproovService.PinsJson = "{\"other.example.com\":[\"pin\"]}";
        var cert = CreateSelfSignedCert();
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");

        Assert.True(ApproovService.VerifyPinning(req, new[] { cert }));
    }

    [Fact]
    public void VerifyPinning_MatchingPin_ReturnsTrue()
    {
        ApproovService.Initialize("dummy-config");
        byte[] publicKeyBytes = { 1, 2, 3, 4 };
        ApproovService.PublicKeyBytes = publicKeyBytes;
        ApproovService.PinsJson = $"{{\"example.com\":[\"{PinFor(publicKeyBytes)}\"]}}";
        var cert = CreateSelfSignedCert();
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");

        Assert.True(ApproovService.VerifyPinning(req, new[] { cert }));
    }

    [Theory]
    [InlineData("*.example.com", "https://api.example.com")]
    [InlineData("*.example.com", "https://example.com")]
    [InlineData("**.example.com", "https://example.com")]
    [InlineData("**.example.com", "https://deep.api.example.com")]
    public void VerifyPinning_WildcardKeys_AreNotPatterns(string key, string url)
    {
        // The pin set is looked up by exact host; a key is never a pattern.
        // The 3.5.x wildcard matching is removed.
        ApproovService.Initialize("dummy-config");
        var cert = CreateSelfSignedCert();
        ApproovService.PinsJson = $"{{\"{key}\":[\"mismatched-pin\"]}}";
        var req = new HttpRequestMessage(HttpMethod.Get, url);

        Assert.True(ApproovService.VerifyPinning(req, new[] { cert }));
    }

    [Theory]
    [InlineData("API.Example.COM")]
    [InlineData("api.example.com.")]
    public void VerifyPinning_ExactLookup_IgnoresCaseAndOneTrailingDot(string key)
    {
        ApproovService.Initialize("dummy-config");
        var cert = CreateSelfSignedCert();
        ApproovService.PinsJson = $"{{\"{key}\":[\"mismatched-pin\"]}}";
        var req = new HttpRequestMessage(HttpMethod.Get, "https://api.example.com");

        Assert.False(ApproovService.VerifyPinning(req, new[] { cert }));
    }

    [Fact]
    public void VerifyPinning_MismatchedPin_ReturnsFalse()
    {
        ApproovService.Initialize("dummy-config");
        ApproovService.PublicKeyBytes = new byte[] { 1, 2, 3, 4 };
        ApproovService.PinsJson = "{\"example.com\":[\"not-the-pin\"]}";
        var cert = CreateSelfSignedCert();
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");

        Assert.False(ApproovService.VerifyPinning(req, new[] { cert }));
    }

    [Fact]
    public void VerifyPinning_ExtractionReturnsNullForAllElements_ReturnsFalse()
    {
        ApproovService.Initialize("dummy-config");
        ApproovService.ExtractReturnsNull = true;
        ApproovService.PinsJson = "{\"example.com\":[\"configured-pin\"]}";
        var cert = CreateSelfSignedCert();
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");

        Assert.False(ApproovService.VerifyPinning(req, new[] { cert }));
    }

    [Fact]
    public void VerifyPinning_MutatorCannotDisablePinning()
    {
        // The return value of VerifyPinning is the TLS trust decision itself, so a mutator
        // answering "do not apply pinning" must not turn it into an unconditional accept.
        // Previously this returned true and never consulted the pin set.
        ApproovService.Initialize("dummy-config");
        ApproovService.SetServiceMutator(new SkipPinningMutator());
        ApproovService.PublicKeyBytes = new byte[] { 1, 2, 3, 4 };
        ApproovService.PinsJson = "{\"example.com\":[\"not-the-pin\"]}";
        var cert = CreateSelfSignedCert();
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");

        Assert.False(ApproovService.VerifyPinning(req, new[] { cert }));
        Assert.Equal("public-key-sha256", ApproovService.LastPinType);
    }

    [Fact]
    public void VerifyPinsForHost_EmptyHost_FailsClosed()
    {
        // No resolvable host means no pin lookup is possible. Accepting was a bypass.
        ApproovService.Initialize("dummy-config");
        ApproovService.PinsJson = "{\"example.com\":[\"configured-pin\"]}";
        using var cert = CreateSelfSignedCert();

        Assert.False(ApproovService.VerifyPinsForHost("", new[] { cert }));
    }

    [Fact]
    public void VerifyPinning_InternationalizedHost_UsesPunycodePinLookup()
    {
        // Uri.Host yields "bücher.example" while pin sets, the token fetch URL and the
        // same-origin check all use punycode, so the lookup missed and fell through to
        // "host not pinned, accept". IdnHost keeps all four in agreement.
        ApproovService.Initialize("dummy-config");
        ApproovService.PublicKeyBytes = new byte[] { 1, 2, 3, 4 };
        ApproovService.PinsJson = "{\"xn--bcher-kva.example\":[\"not-the-pin\"]}";
        using var cert = CreateSelfSignedCert();
        var req = new HttpRequestMessage(HttpMethod.Get, "https://bücher.example/api");

        Assert.False(ApproovService.VerifyPinning(req, new[] { cert }));
        Assert.Equal("public-key-sha256", ApproovService.LastPinType);
    }

    [Fact]
    public void VerifyPinsForHost_NativeChallengeCannotBeSkippedByRequestMutator()
    {
        ApproovService.Initialize("dummy-config");
        ApproovService.SetServiceMutator(new SkipPinningMutator());
        ApproovService.PublicKeyBytes = new byte[] { 1, 2, 3, 4 };
        ApproovService.PinsJson = "{\"example.com\":[\"not-the-pin\"]}";
        using var cert = CreateSelfSignedCert();

        Assert.False(ApproovService.VerifyPinsForHost(
            "example.com", new[] { cert }));
        Assert.Equal("public-key-sha256", ApproovService.LastPinType);
    }

    [Fact]
    public void VerifyPinning_MatchesIntermediateInChain_ReturnsTrue()
    {
        // Only the issuer (CA) public key is pinned, not the leaf. The pin must be
        // matched by walking the whole chain, not just the leaf certificate.
        ApproovService.Initialize("dummy-config");
        using var ca = CreateCaCert();
        using var leaf = CreateCertSignedBy(ca);
        ApproovService.PinsJson = $"{{\"example.com\":[\"{PinForCert(ca)}\"]}}";
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");

        Assert.True(ApproovService.VerifyPinning(req, new[] { leaf, ca }));
    }

    [Fact]
    public void VerifyPinning_EmptyHostPinList_FallsBackToManagedRoots()
    {
        // An empty pin list for the host means "use the managed trust roots" pinned
        // under the "*" entry.
        ApproovService.Initialize("dummy-config");
        var cert = CreateSelfSignedCert();
        ApproovService.PinsJson = $"{{\"example.com\":[],\"*\":[\"{PinForCert(cert)}\"]}}";
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");

        Assert.True(ApproovService.VerifyPinning(req, new[] { cert }));
    }

    [Fact]
    public void VerifyPinning_EmptyHostPinList_NoManagedRoots_ReturnsTrue()
    {
        // Host present but no pins and no "*" managed roots: not actively pinned, so a
        // chain that already passed certificate validation is accepted.
        ApproovService.Initialize("dummy-config");
        var cert = CreateSelfSignedCert();
        ApproovService.PinsJson = "{\"example.com\":[]}";
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");

        Assert.True(ApproovService.VerifyPinning(req, new[] { cert }));
    }

    // ----- VerifyServerTrust (certificate validation + pinning) -----

    [Fact]
    public void VerifyServerTrust_NonNonePolicyErrors_ReturnsFalse()
    {
        // Even when pinning would pass (here: uninitialized => VerifyPinning returns true),
        // a certificate that failed normal TLS validation must be rejected.
        var cert = CreateSelfSignedCert();
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");

        Assert.False(ApproovService.VerifyServerTrust(
            req, cert, ChainFor(cert), SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.False(ApproovService.VerifyServerTrust(
            req, cert, ChainFor(cert), SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public void VerifyServerTrust_NoneErrors_DelegatesToPinning()
    {
        // Valid certificate (no policy errors) and matching pin => trusted.
        ApproovService.Initialize("dummy-config");
        var cert = CreateSelfSignedCert();
        ApproovService.PinsJson = $"{{\"example.com\":[\"{PinForCert(cert)}\"]}}";
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");

        Assert.True(ApproovService.VerifyServerTrust(
            req, cert, ChainFor(cert), SslPolicyErrors.None));
    }

    [Fact]
    public void VerifyServerTrust_EmptyChain_UsesLeafForPinning()
    {
        ApproovService.Initialize("dummy-config");
        var cert = CreateSelfSignedCert();
        ApproovService.PinsJson = $"{{\"example.com\":[\"{PinForCert(cert)}\"]}}";
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");
        using var emptyChain = new X509Chain();

        Assert.Empty(emptyChain.ChainElements);
        Assert.True(ApproovService.VerifyServerTrust(
            req, cert, emptyChain, SslPolicyErrors.None));
    }

    [Fact]
    public void VerifyServerTrust_EmptyChain_UsesExtraStoreIntermediateForPinning()
    {
        ApproovService.Initialize("dummy-config");
        using var ca = CreateCaCert();
        using var leaf = CreateCertSignedBy(ca);
        ApproovService.PinsJson = $"{{\"example.com\":[\"{PinForCert(ca)}\"]}}";
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");
        using var emptyChain = new X509Chain();
        emptyChain.ChainPolicy.ExtraStore.Add(ca);

        Assert.Empty(emptyChain.ChainElements);
        Assert.True(ApproovService.VerifyServerTrust(
            req, leaf, emptyChain, SslPolicyErrors.None));
    }

    // A pin matches only a certificate on the validated path from the server certificate.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void VerifyServerTrust_PeerCertificateOffThePath_DoesNotMatchPin(
        bool chainElementsBuilt, bool pinTheCa)
    {
        ApproovService.Initialize("dummy-config");
        using var realCa = CreateCa("CN=Real CA");
        using var realLeaf = CreateLeafSignedBy(realCa, "CN=example.com");
        using var rogueCa = CreateCa("CN=Rogue CA");
        using var rogueLeaf = CreateLeafSignedBy(rogueCa, "CN=example.com");
        ApproovService.PinsJson =
            $"{{\"example.com\":[\"{PinForCert(pinTheCa ? realCa : realLeaf)}\"]}}";
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");
        using var chain = chainElementsBuilt ? ChainFor(rogueLeaf, rogueCa) : new X509Chain();
        if (!chainElementsBuilt) chain.ChainPolicy.ExtraStore.Add(rogueCa);
        chain.ChainPolicy.ExtraStore.Add(realLeaf);
        chain.ChainPolicy.ExtraStore.Add(realCa);

        Assert.False(ApproovService.VerifyServerTrust(req, rogueLeaf, chain, SslPolicyErrors.None));
    }

    [Fact]
    public void VerifyServerTrust_IssuerWithTheSameNameButAnotherKey_DoesNotMatchPin()
    {
        ApproovService.Initialize("dummy-config");
        using var realCa = CreateCa("CN=Shared CA Name");
        using var realLeaf = CreateLeafSignedBy(realCa, "CN=example.com");
        using var rogueCa = CreateCa("CN=Shared CA Name");
        using var rogueLeaf = CreateLeafSignedBy(rogueCa, "CN=example.com");
        ApproovService.PinsJson = $"{{\"example.com\":[\"{PinForCert(realCa)}\"]}}";
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");

        using var attack = new X509Chain();
        attack.ChainPolicy.ExtraStore.Add(rogueCa);
        attack.ChainPolicy.ExtraStore.Add(realCa);
        Assert.False(ApproovService.VerifyServerTrust(req, rogueLeaf, attack, SslPolicyErrors.None));

        // control: the genuine leaf with the same peer certificates matches the CA pin
        using var genuine = new X509Chain();
        genuine.ChainPolicy.ExtraStore.Add(rogueCa);
        genuine.ChainPolicy.ExtraStore.Add(realCa);
        Assert.True(ApproovService.VerifyServerTrust(req, realLeaf, genuine, SslPolicyErrors.None));
    }

    // The callback of the native Android handler has only the certificates that the server sent.
    [Fact]
    public void VerifyServerTrust_ServerOmitsItsRoot_RootPinMatchesTheValidatedChain()
    {
        ApproovService.Initialize("dummy-config");
        using var root = CreateCa("CN=Root");
        using var intermediate = CreateIntermediateSignedBy(root, "CN=Intermediate", false);
        using var leaf = CreateLeafSignedBy(intermediate, "CN=example.com");
        using var unrelated = CreateCa("CN=Unrelated");
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");
        using var chain = new X509Chain();
        chain.ChainPolicy.ExtraStore.Add(leaf);
        chain.ChainPolicy.ExtraStore.Add(intermediate);
        ApproovService.ValidatedChainFor = (host, sent) =>
        {
            Assert.Equal("example.com", host);
            Assert.Equal(new[] { leaf.Subject, intermediate.Subject }, sent.Select(c => c.Subject));
            return new[] { leaf, intermediate, root };
        };

        ApproovService.PinsJson = $"{{\"example.com\":[\"{PinForCert(root)}\"]}}";
        Assert.True(ApproovService.VerifyServerTrust(req, leaf, chain, SslPolicyErrors.None));
        // the managed trust roots
        ApproovService.PinsJson = $"{{\"example.com\":[],\"*\":[\"{PinForCert(root)}\"]}}";
        Assert.True(ApproovService.VerifyServerTrust(req, leaf, chain, SslPolicyErrors.None));
        ApproovService.PinsJson = $"{{\"example.com\":[\"{PinForCert(unrelated)}\"]}}";
        Assert.False(ApproovService.VerifyServerTrust(req, leaf, chain, SslPolicyErrors.None));

        // no validated chain: the certificates that the server sent
        ApproovService.ValidatedChainFor = (_, _) => null;
        ApproovService.PinsJson = $"{{\"example.com\":[\"{PinForCert(intermediate)}\"]}}";
        Assert.True(ApproovService.VerifyServerTrust(req, leaf, chain, SslPolicyErrors.None));
        ApproovService.PinsJson = $"{{\"example.com\":[\"{PinForCert(root)}\"]}}";
        Assert.False(ApproovService.VerifyServerTrust(req, leaf, chain, SslPolicyErrors.None));
    }

    // The Android handler passes the validated chain without an X509Chain.
    [Fact]
    public void VerifyValidatedChain_MatchesOnlyTheLeafAndItsIssuers()
    {
        ApproovService.Initialize("dummy-config");
        using var realCa = CreateCa("CN=Real CA");
        using var realLeaf = CreateLeafSignedBy(realCa, "CN=example.com");
        using var rogueCa = CreateCa("CN=Rogue CA");
        using var rogueLeaf = CreateLeafSignedBy(rogueCa, "CN=example.com");

        foreach (var pinned in new[] { realLeaf, realCa })
        {
            ApproovService.PinsJson = $"{{\"example.com\":[\"{PinForCert(pinned)}\"]}}";
            Assert.True(ApproovService.VerifyValidatedChain("example.com", new[] { realLeaf, realCa }));
            Assert.False(ApproovService.VerifyValidatedChain("example.com",
                new[] { rogueLeaf, rogueCa, realLeaf, realCa }));
        }
        Assert.False(ApproovService.VerifyValidatedChain("example.com", Array.Empty<X509Certificate2>()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VerifyServerTrust_SignedPathThroughPeerCertificates_MatchesPin(bool ecdsa)
    {
        ApproovService.Initialize("dummy-config");
        using var root = CreateCa("CN=Root", ecdsa);
        using var intermediate = CreateIntermediateSignedBy(root, "CN=Intermediate", ecdsa);
        using var leaf = CreateLeafSignedBy(intermediate, "CN=example.com", ecdsa);
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");
        using var chain = new X509Chain();
        chain.ChainPolicy.ExtraStore.Add(intermediate);
        chain.ChainPolicy.ExtraStore.Add(root);

        foreach (var pinned in new[] { leaf, intermediate, root })
        {
            ApproovService.PinsJson = $"{{\"example.com\":[\"{PinForCert(pinned)}\"]}}";
            Assert.True(ApproovService.VerifyServerTrust(req, leaf, chain, SslPolicyErrors.None),
                pinned.Subject);
        }
    }

    [Fact]
    public void VerifyServerTrust_NullCertOrChain_ReturnsFalse()
    {
        var cert = CreateSelfSignedCert();
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");

        Assert.False(ApproovService.VerifyServerTrust(req, null, ChainFor(cert), SslPolicyErrors.None));
        Assert.False(ApproovService.VerifyServerTrust(req, cert, null, SslPolicyErrors.None));
    }

    // ----- helpers -----

    private static X509Certificate2 CreateSelfSignedCert()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=test", rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(365));
    }

    // A CA key change can issue a certificate whose subject and issuer names are equal but
    // which the old CA key signed. It is self-issued, not self-signed, so the path goes on to
    // the old root, and a pin on that root matches.
    [Fact]
    public void VerifyServerTrust_SelfIssuedRolloverCertificate_PathContinuesToTheOldRoot()
    {
        ApproovService.Initialize("dummy-config");
        using var oldKey = RSA.Create(2048);
        var oldRequest = new CertificateRequest("CN=Rollover CA", oldKey, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        oldRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var oldRoot = oldRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2),
            DateTimeOffset.UtcNow.AddDays(365));
        using var newKey = RSA.Create(2048);
        var crossRequest = new CertificateRequest("CN=Rollover CA", newKey, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        crossRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var crossPublic = crossRequest.Create(oldRoot, DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(300), new byte[] { 5, 5, 5, 5 });
        using var cross = crossPublic.CopyWithPrivateKey(newKey);
        using var leaf = CreateLeafSignedBy(cross, "CN=example.com");
        ApproovService.PinsJson = $"{{\"example.com\":[\"{PinForCert(oldRoot)}\"]}}";
        var req = new HttpRequestMessage(HttpMethod.Get, "https://example.com");
        using var chain = new X509Chain();
        chain.ChainPolicy.ExtraStore.Add(cross);
        chain.ChainPolicy.ExtraStore.Add(oldRoot);

        Assert.True(ApproovService.VerifyServerTrust(req, leaf, chain, SslPolicyErrors.None));
    }

    private static X509Certificate2 CreateCaCert()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=Test CA", rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(365));
    }

    private static X509Certificate2 CreateCertSignedBy(X509Certificate2 issuer)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=leaf", rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var childNotAfter = new DateTimeOffset(issuer.NotAfter.ToUniversalTime())
            .AddMinutes(-1);
        return req.Create(issuer, DateTimeOffset.UtcNow.AddDays(-1),
            childNotAfter, new byte[] { 1, 2, 3, 4 });
    }

    private static X509Certificate2 CreateCa(string subject, bool ecdsa = false)
    {
        CertificateRequest req = ecdsa
            ? new CertificateRequest(subject, ECDsa.Create(ECCurve.NamedCurves.nistP256), HashAlgorithmName.SHA256)
            : new CertificateRequest(subject, RSA.Create(2048), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365));
    }

    private static X509Certificate2 CreateIntermediateSignedBy(X509Certificate2 issuer, string subject, bool ecdsa)
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var rsa = RSA.Create(2048);
        CertificateRequest req = ecdsa
            ? new CertificateRequest(subject, ec, HashAlgorithmName.SHA384)
            : new CertificateRequest(subject, rsa, HashAlgorithmName.SHA384, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var cert = req.Create(issuer, DateTimeOffset.UtcNow.AddDays(-1),
            new DateTimeOffset(issuer.NotAfter.ToUniversalTime()).AddMinutes(-1), new byte[] { 5, 6, 7, 8 });
        return ecdsa ? cert.CopyWithPrivateKey(ec) : cert.CopyWithPrivateKey(rsa);
    }

    private static X509Certificate2 CreateLeafSignedBy(X509Certificate2 issuer, string subject, bool ecdsa = false)
    {
        CertificateRequest req = ecdsa
            ? new CertificateRequest(subject, ECDsa.Create(ECCurve.NamedCurves.nistP256), HashAlgorithmName.SHA256)
            : new CertificateRequest(subject, RSA.Create(2048), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return req.Create(issuer, DateTimeOffset.UtcNow.AddDays(-1),
            new DateTimeOffset(issuer.NotAfter.ToUniversalTime()).AddMinutes(-2), new byte[] { 9, 9, 9, 9 });
    }

    // Build an X509Chain whose ChainElements are the supplied certificates (leaf first).
    // Certificate validity is intentionally not enforced here — VerifyServerTrust owns the
    // trust decision; VerifyPinning only inspects the chain's public keys.
    private static X509Chain ChainFor(params X509Certificate2[] certs)
    {
        var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
        for (int i = 1; i < certs.Length; i++)
            chain.ChainPolicy.ExtraStore.Add(certs[i]);
        chain.Build(certs[0]);
        return chain;
    }

    private static string PinFor(byte[] publicKeyBytes)
    {
        using var sha256 = SHA256.Create();
        return Convert.ToBase64String(sha256.ComputeHash(publicKeyBytes));
    }

    private static string PinForCert(X509Certificate2 cert)
        => PinFor(cert.PublicKey.ExportSubjectPublicKeyInfo());

    private sealed class SkipPinningMutator : IApproovServiceMutator
    {
        public void HandlePrecheckResult(IApproovTokenFetchResult result) { }
        public void HandleFetchTokenResult(IApproovTokenFetchResult result) { }
        public void HandleFetchSecureStringResult(
            IApproovTokenFetchResult result, string operation, string key) { }
        public void HandleFetchCustomJWTResult(IApproovTokenFetchResult result) { }
        public bool HandleInterceptorShouldProcessRequest(HttpRequestMessage request) => true;
        public bool HandleInterceptorFetchTokenResult(
            IApproovTokenFetchResult result, string url) => true;
        public bool HandleInterceptorHeaderSubstitutionResult(
            IApproovTokenFetchResult result, string header) => true;
        public bool HandleInterceptorQueryParamSubstitutionResult(
            IApproovTokenFetchResult result, string queryKey) => true;
        public HttpRequestMessage HandleInterceptorProcessedRequest(
            HttpRequestMessage request, ApproovRequestMutations changes) => request;
        public bool HandlePinningShouldProcessRequest(HttpRequestMessage request) => false;
    }
}
