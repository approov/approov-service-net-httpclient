// ApproovService.MAUI/util/sig/ApproovDefaultMessageSigning.cs
//
// HTTP message signing mirroring approov-service-okhttp's ApproovDefaultMessageSigning.
// It is off until the app installs it as the service mutator; it then adds RFC 9421
// Signature / Signature-Input headers to any request that carries the Approov token header.
//
// Two signatures are supported, selected per request by the SignatureParametersFactory, one
// or both (SetUseInstallAndAccountMessageSigning), as members of the same dictionaries:
//   * install signing  -> alg "ecdsa-p256-sha256", signature id "install".
//                         The SDK returns a base64 ASN.1 DER ES256 signature which is
//                         decoded to the raw R||S (64 byte) form required by RFC 9421 §3.3.4.
//   * account signing  -> alg "hmac-sha256", signature id "account". The SDK returns the
//                         base64 HMAC which is used directly.
using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.Net.Http;
using System.Numerics;
using System.Security.Cryptography;
using Approov.Util.HttpSfv;

namespace Approov.Util.Sig;

public class ApproovDefaultMessageSigning : IApproovServiceMutator
{
    public const string DIGEST_SHA256 = "sha-256";
    public const string DIGEST_SHA512 = "sha-512";
    public const string ALG_ES256 = "ecdsa-p256-sha256"; // install (device) private key
    public const string ALG_HS256 = "hmac-sha256";       // account signing key

    private SignatureParametersFactory? _defaultFactory;
    private readonly Dictionary<string, SignatureParametersFactory> _hostFactories =
        new(StringComparer.OrdinalIgnoreCase);

    private const string REQUIRED_BODY_DIGEST_ERROR = "Failed to create required body digest";
    private const string UNSUPPORTED_ALGORITHM_ERROR = "Unsupported algorithm identifier: ";
    // Marker set on Exception.Data to flag a deliberate fail-CLOSED signing error
    // (required body digest could not be produced, or an unsupported algorithm) so the
    // layer can distinguish it from operational fail-OPEN failures without matching on
    // exception message text, which is brittle across refactors.
    private const string FAIL_CLOSED_MARKER = Approov.ApproovService.FailClosedMarker;

    // the mutator whose decisions the signer makes, or null for the CLOSE_FAILURE decisions
    private readonly IApproovServiceMutator? _decisions;

    // 1 once a missing install signature, a missing account signature, and a request left
    // unsigned have been logged at a visible level; after that they are logged at debug level
    private static int _installMissingLogged;
    private static int _accountMissingLogged;
    private static int _unsignedLogged;

    internal static void ResetMissingSignatureLogsForTesting()
    {
        _installMissingLogged = 0;
        _accountMissingLogged = 0;
        _unsignedLogged = 0;
    }

    /// <summary>
    /// A signer that makes the CLOSE_FAILURE decisions and has no factory until one is set.
    /// </summary>
    public ApproovDefaultMessageSigning() { }

    // a signer that makes the decisions of another mutator; apps use Combined
    internal ApproovDefaultMessageSigning(IApproovServiceMutator decisions)
        => _decisions = decisions ?? throw new ArgumentNullException(nameof(decisions));

    /// <summary>
    /// A new signer whose default factory selects both the install and the account signature,
    /// and whose decision hooks are those of <paramref name="decisions"/>. The processed request
    /// hook of the decisions runs before the signer signs, so the signature covers its changes.
    /// </summary>
    public static ApproovDefaultMessageSigning Combined(IApproovServiceMutator decisions)
        => new ApproovDefaultMessageSigning(decisions).SetDefaultFactory(
            GenerateDefaultSignatureParametersFactory().SetUseInstallAndAccountMessageSigning());

    /// <summary>
    /// A new signer that selects both signatures and makes the
    /// <see cref="IApproovServiceMutator.DEFAULT"/> decisions. See <see cref="Combined(IApproovServiceMutator)"/>.
    /// </summary>
    public static ApproovDefaultMessageSigning Combined() => Combined(IApproovServiceMutator.DEFAULT);

    public override string ToString()
        => _decisions == null ? "ApproovDefaultMessageSigning" : $"ApproovDefaultMessageSigning({_decisions})";

    // logs that a request proceeds unsigned: an error the first time in the process, then debug
    private static void LogUnsigned(string line)
    {
        if (Approov.ApproovService.IsLogEnabled(Approov.ApproovLogLevel.Error)
            && Interlocked.Exchange(ref _unsignedLogged, 1) == 0)
            Approov.ApproovService.Log(Approov.ApproovLogLevel.Error, line);
        else
            Approov.ApproovService.Log(Approov.ApproovLogLevel.Debug, line);
    }

    // the factory for a host with no factory of its own, or null
    internal SignatureParametersFactory? DefaultFactory => _defaultFactory;

    public ApproovDefaultMessageSigning SetDefaultFactory(SignatureParametersFactory factory)
    {
        _defaultFactory = factory;
        return this;
    }

    public ApproovDefaultMessageSigning PutHostFactory(string hostName, SignatureParametersFactory factory)
    {
        _hostFactories[hostName] = factory;
        return this;
    }

    private SignatureParametersFactory? SelectFactory(string host)
        => _hostFactories.TryGetValue(host, out var f) ? f : _defaultFactory;

    // ---- IApproovServiceMutator: delegate everything except the signing step ----
    private IApproovServiceMutator Base => _decisions ?? IApproovServiceMutator.CLOSE_FAILURE;
    public virtual void HandlePrecheckResult(IApproovTokenFetchResult r)
        => Base.HandlePrecheckResult(r);
    public virtual void HandleFetchTokenResult(IApproovTokenFetchResult r)
        => Base.HandleFetchTokenResult(r);
    public virtual void HandleFetchSecureStringResult(
        IApproovTokenFetchResult r, string op, string key)
        => Base.HandleFetchSecureStringResult(r, op, key);
    public virtual void HandleFetchCustomJWTResult(IApproovTokenFetchResult r)
        => Base.HandleFetchCustomJWTResult(r);
    public virtual bool HandleInterceptorShouldProcessRequest(HttpRequestMessage req)
        => Base.HandleInterceptorShouldProcessRequest(req);
    public virtual bool HandleInterceptorFetchTokenResult(
        IApproovTokenFetchResult r, string url)
        => Base.HandleInterceptorFetchTokenResult(r, url);
    public virtual bool HandleInterceptorHeaderSubstitutionResult(
        IApproovTokenFetchResult r, string h)
        => Base.HandleInterceptorHeaderSubstitutionResult(r, h);
    public virtual bool HandleInterceptorQueryParamSubstitutionResult(
        IApproovTokenFetchResult r, string k)
        => Base.HandleInterceptorQueryParamSubstitutionResult(r, k);
    public virtual bool HandlePinningShouldProcessRequest(HttpRequestMessage req)
        => Base.HandlePinningShouldProcessRequest(req);

    /// <summary>
    /// Signs a request that carries the Approov token header with the signatures configured
    /// for its host. The processed request hook of the decisions runs first. Any failure other
    /// than a configuration error leaves the request unsigned (fail open).
    /// </summary>
    public virtual HttpRequestMessage HandleInterceptorProcessedRequest(
        HttpRequestMessage request, ApproovRequestMutations changes)
    {
        // read first, because the hook can return a new request without the option
        WireFormat format = WireFormats.Of(request);

        // the decisions make their changes before signing, so the signature covers them
        if (_decisions != null)
        {
            var processed = _decisions.HandleInterceptorProcessedRequest(request, changes);
            // a null result is a failure of the hook: the pipeline reports it, as it does
            // for a mutator that is not combined
            if (processed == null) return null!;
            request = processed;
        }

        if (changes?.TokenHeaderKey == null)
            return request; // no Approov token was added, so nothing to sign

        // IdnHost, not Host: an internationalized host registered via PutHostFactory is
        // keyed in punycode, which is also what the pinning and same-origin paths use.
        var factory = SelectFactory(request.RequestUri?.IdnHost ?? "");
        if (factory == null)
            return request;

        try
        {
            SignatureParameters baseParams = factory.BuildSignatureParameters(request, changes);
            var provider = new ApproovHttpMessageComponentProvider(request, format);
            IReadOnlyList<string> algs = factory.GetAlgorithms();
            if (algs.Count == 0)
            {
                LogUnsigned("message signing failed; proceeding unsigned (no algorithm enabled)");
                return RemoveSignatureHeaders(request);
            }
            foreach (string alg in algs)
                if (alg != ALG_ES256 && alg != ALG_HS256)
                    throw new InvalidOperationException(UNSUPPORTED_ALGORITHM_ERROR + alg)
                        { Data = { [FAIL_CLOSED_MARKER] = true } };

            var signatures = new List<string>();
            var inputs = new List<string>();
            var missing = new List<(string SigId, string Reason)>();
            foreach (string alg in algs)
            {
                SignatureParameters sigParams = WithAlgorithm(baseParams, alg);
                // WARNING: never log the message - it contains the Approov token.
                string message = SignatureBaseBuilder.Build(sigParams, provider);
                string sigId = alg == ALG_ES256 ? "install" : "account";
                byte[]? signature = alg == ALG_ES256
                    ? InstallSignature(message, missing)
                    : AccountSignature(message, missing);
                if (signature == null) continue;
                signatures.Add(SFV.SerializeDictionary(sigId, signature));
                inputs.Add($"{sigId}={SignatureBaseBuilder.BuildSignatureParamsValue(sigParams)}");
            }

            if (signatures.Count == 0)
            {
                LogUnsigned("message signing failed; proceeding unsigned ("
                    + string.Join(", ", missing.Select(m => $"{m.SigId} signature {m.Reason}")) + ")");
                return RemoveSignatureHeaders(request);
            }
            foreach (var (sigId, reason) in missing)
            {
                string line = $"message signing: {sigId} signature {reason}, signed without it";
                bool first = Approov.ApproovService.IsLogEnabled(Approov.ApproovLogLevel.Warning)
                    && (sigId == "install"
                        ? Interlocked.Exchange(ref _installMissingLogged, 1)
                        : Interlocked.Exchange(ref _accountMissingLogged, 1)) == 0;
                Approov.ApproovService.Log(
                    first ? Approov.ApproovLogLevel.Warning : Approov.ApproovLogLevel.Debug, line);
            }

            request.Headers.Remove("Signature");
            request.Headers.Remove("Signature-Input");
            request.Headers.TryAddWithoutValidation("Signature-Input", string.Join(", ", inputs));
            request.Headers.TryAddWithoutValidation("Signature", string.Join(", ", signatures));
            return request;
        }
        catch (InvalidOperationException exception)
            when (exception.Data.Contains(FAIL_CLOSED_MARKER))
        {
            // Deliberate fail-closed: required body digest unavailable or unsupported
            // algorithm. Propagate so the interceptor aborts the request.
            throw;
        }
        catch (Exception exception)
        {
            // Signing is enforced by the backend. Operational SDK, encoding and
            // serialization failures must not prevent the request from being sent.
            LogUnsigned($"message signing failed; proceeding unsigned ({exception.GetType().Name})");
            return RemoveSignatureHeaders(request);
        }
    }

    // the parameters with the alg parameter set to one algorithm, in the same position
    private static SignatureParameters WithAlgorithm(SignatureParameters source, string alg)
    {
        var copy = new SignatureParameters();
        foreach (var component in source.ToComponentValue())
            copy.AddComponentIdentifier(component);
        foreach (var (key, value) in source.GetParameters())
            copy.AddParameter(key, key == "alg" ? alg : value);
        if (copy.GetParameterValue("alg") == null) copy.AddParameter("alg", alg);
        return copy;
    }

    private static byte[]? InstallSignature(string message, List<(string, string)> missing)
    {
        string? base64;
        try { base64 = Approov.ApproovService.GetInstallMessageSignature(message); }
        catch (Exception e) { missing.Add(("install", "unavailable: " + e.GetType().Name)); return null; }
        if (string.IsNullOrEmpty(base64)) { missing.Add(("install", "unavailable")); return null; }
        try
        {
            // The SDK returns base64 ASN.1 DER; RFC 9421 section 3.3.4 requires raw R||S.
            return DerEcdsaToRaw(Convert.FromBase64String(base64));
        }
        catch (Exception e) { missing.Add(("install", "not ASN.1 DER ES256: " + e.GetType().Name)); return null; }
    }

    private static byte[]? AccountSignature(string message, List<(string, string)> missing)
    {
        string? base64;
        try { base64 = Approov.ApproovService.GetAccountMessageSignature(message); }
        catch (Exception e) { missing.Add(("account", "unavailable: " + e.GetType().Name)); return null; }
        if (string.IsNullOrEmpty(base64)) { missing.Add(("account", "unavailable")); return null; }
        try { return Convert.FromBase64String(base64); }
        catch (Exception e) { missing.Add(("account", "not base64: " + e.GetType().Name)); return null; }
    }

    private static HttpRequestMessage RemoveSignatureHeaders(HttpRequestMessage request)
    {
        request.Headers.Remove("Signature");
        request.Headers.Remove("Signature-Input");
        return request;
    }

    /// <summary>
    /// Converts an ASN.1 DER encoded ECDSA P-256 signature to the raw R||S (64 byte)
    /// concatenation required by RFC 9421 §3.3.4 for the "ecdsa-p256-sha256" algorithm.
    /// </summary>
    internal static byte[] DerEcdsaToRaw(byte[] der)
    {
        var reader = new AsnReader(der, AsnEncodingRules.DER);
        AsnReader seq = reader.ReadSequence();
        reader.ThrowIfNotEmpty(); // reject trailing data after the outer SEQUENCE
        BigInteger r = seq.ReadInteger();
        BigInteger s = seq.ReadInteger();
        seq.ThrowIfNotEmpty();
        var raw = new byte[64];
        WriteUnsigned32(r, raw, 0);
        WriteUnsigned32(s, raw, 32);
        return raw;
    }

    private static void WriteUnsigned32(BigInteger value, byte[] dest, int offset)
    {
        byte[] be = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (be.Length > 32)
            throw new InvalidOperationException("ECDSA signature integer exceeds 32 bytes");
        Array.Copy(be, 0, dest, offset + (32 - be.Length), be.Length);
    }

    /// <summary>
    /// The default factory mirrors approov-service-okhttp: install signing over
    /// @method, @target-uri and the Approov token header, with created and a 15 second
    /// expiry, plus optional Authorization / Content-Length / Content-Type and a body digest.
    /// </summary>
    public static SignatureParametersFactory GenerateDefaultSignatureParametersFactory()
    {
        const long defaultExpiresLifetime = 15; // seconds - covers retry time and clock skew
        var baseParameters = new SignatureParameters();
        baseParameters.AddComponentIdentifier(new StringItem("@method"));
        baseParameters.AddComponentIdentifier(new StringItem("@target-uri"));
        return new SignatureParametersFactory()
            .SetBaseParameters(baseParameters)
            .SetUseInstallMessageSigning()
            .SetAddCreated(true)
            .SetExpiresLifetime(defaultExpiresLifetime)
            .SetAddApproovTokenHeader(true)
            .SetAddApproovTraceIDHeader(true)
            .AddOptionalHeaders("Authorization", "Content-Length", "Content-Type")
            .SetBodyDigestConfig(DIGEST_SHA256, false);
    }

    /// <summary>
    /// Builds a per-request <see cref="SignatureParameters"/> from configurable settings.
    /// </summary>
    public class SignatureParametersFactory
    {
        private SignatureParameters? _baseParameters;
        private string? _bodyDigestAlgorithm;
        private bool _bodyDigestRequired;
        private string[] _algorithms = { ALG_ES256 };
        private bool _addCreated;
        private long _expiresLifetime;
        private bool _addApproovTokenHeader;
        private bool _addApproovTraceIDHeader;
        private readonly List<string> _optionalHeaders = new();

#if APPROOV_TESTING
        // Test seam so created/expires are deterministic in unit tests. Compiled only when
        // APPROOV_TESTING is defined, which the test project does and no shipped build does.
        internal Func<long> NowSeconds { get; set; } = () => Approov.ApproovService.SignatureTimeMillis() / 1000;
#else
        // The created and expires times follow the Approov servers' clock.
        private static long NowSeconds() => Approov.ApproovService.SignatureTimeMillis() / 1000;
#endif

        public SignatureParametersFactory SetBaseParameters(SignatureParameters baseParameters)
        {
            _baseParameters = baseParameters;
            return this;
        }

        public SignatureParametersFactory SetBodyDigestConfig(string? bodyDigestAlgorithm, bool required)
        {
            if (bodyDigestAlgorithm == null)
                required = false;
            else if (bodyDigestAlgorithm != DIGEST_SHA256 && bodyDigestAlgorithm != DIGEST_SHA512)
                throw new ArgumentException("Unsupported body digest algorithm: " + bodyDigestAlgorithm);
            _bodyDigestAlgorithm = bodyDigestAlgorithm;
            _bodyDigestRequired = required;
            return this;
        }

        /// <summary>Selects the install signature only (the default).</summary>
        public SignatureParametersFactory SetUseInstallMessageSigning() { _algorithms = new[] { ALG_ES256 }; return this; }
        /// <summary>Selects the account signature only.</summary>
        public SignatureParametersFactory SetUseAccountMessageSigning() { _algorithms = new[] { ALG_HS256 }; return this; }
        /// <summary>
        /// Selects both signatures, as two members of the same Signature and Signature-Input
        /// dictionaries over the same components. If one cannot be produced, the request is
        /// signed with the other.
        /// </summary>
        public SignatureParametersFactory SetUseInstallAndAccountMessageSigning()
        {
            _algorithms = new[] { ALG_ES256, ALG_HS256 };
            return this;
        }

        /// <summary>The selected signature algorithms, install first.</summary>
        public IReadOnlyList<string> GetAlgorithms() => _algorithms;
        public SignatureParametersFactory SetAddCreated(bool addCreated) { _addCreated = addCreated; return this; }
        public SignatureParametersFactory SetExpiresLifetime(long seconds) { _expiresLifetime = seconds; return this; }
        public SignatureParametersFactory SetAddApproovTokenHeader(bool v) { _addApproovTokenHeader = v; return this; }
        public SignatureParametersFactory SetAddApproovTraceIDHeader(bool v) { _addApproovTraceIDHeader = v; return this; }

        public SignatureParametersFactory AddOptionalHeaders(params string[] headers)
        {
            _optionalHeaders.AddRange(headers);
            return this;
        }

        public SignatureParameters BuildSignatureParameters(HttpRequestMessage request, ApproovRequestMutations changes)
        {
            var p = new SignatureParameters();

            // base components (and any base parameters) first
            if (_baseParameters != null)
            {
                foreach (var component in _baseParameters.ToComponentValue())
                    p.AddComponentIdentifier(component);
                foreach (var (key, value) in _baseParameters.GetParameters())
                    p.AddParameter(key, value);
            }

            // algorithm - inserted before created/expires to match the reference ordering
            // the first selected algorithm; the signer sets each algorithm in turn
            p.AddParameter("alg", _algorithms.Length > 0 ? _algorithms[0] : ALG_ES256);

            if (_addCreated || _expiresLifetime > 0)
            {
                long now = NowSeconds();
                if (_addCreated) p.AddParameter("created", now);
                if (_expiresLifetime > 0) p.AddParameter("expires", now + _expiresLifetime);
            }

            if (_addApproovTokenHeader && changes.TokenHeaderKey != null)
                p.AddComponentIdentifier(new StringItem(changes.TokenHeaderKey.ToLowerInvariant()));

            if (_addApproovTraceIDHeader && changes.TraceIDHeaderKey != null)
                p.AddComponentIdentifier(new StringItem(changes.TraceIDHeaderKey.ToLowerInvariant()));

            foreach (var header in _optionalHeaders)
                if (HasHeader(request, header))
                    p.AddComponentIdentifier(new StringItem(header.ToLowerInvariant()));

            if (_bodyDigestAlgorithm != null)
            {
                if (TryGenerateBodyDigest(request, _bodyDigestAlgorithm))
                    p.AddComponentIdentifier(new StringItem("content-digest"));
                else if (_bodyDigestRequired)
                    throw new InvalidOperationException(REQUIRED_BODY_DIGEST_ERROR)
                        { Data = { [FAIL_CLOSED_MARKER] = true } };
            }

            return p;
        }

        private static bool TryGenerateBodyDigest(HttpRequestMessage request, string algorithm)
        {
            HttpContent? content = request.Content;
            if (content?.Headers.ContentLength == null) return false;

            try
            {
                // HttpMessageContent APIs are asynchronous, while the mutator contract is
                // synchronous. Buffering first makes the subsequent read local and keeps
                // the request body replayable for the transport.
                content.LoadIntoBufferAsync().ConfigureAwait(false).GetAwaiter().GetResult();
                byte[] body = content.ReadAsByteArrayAsync().ConfigureAwait(false)
                    .GetAwaiter().GetResult();
                byte[] digest = algorithm switch
                {
                    DIGEST_SHA256 => SHA256.HashData(body),
                    DIGEST_SHA512 => SHA512.HashData(body),
                    _ => throw new ArgumentException(
                        "Unsupported body digest algorithm: " + algorithm)
                };
                content.Headers.Remove("Content-Digest");
                content.Headers.TryAddWithoutValidation(
                    "Content-Digest", SFV.SerializeDictionary(algorithm, digest));
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool HasHeader(HttpRequestMessage request, string name)
        {
            // Content-Length is computed on first read of ContentLength and is not in the
            // header collection before that. Reading it here stores it, so the signed value
            // is the value the stack sends.
            // A chunked request sends no Content-Length, so it is not signed then.
            if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
                return request.Headers.TransferEncodingChunked != true
                    && request.Content?.Headers.ContentLength != null;
            // Content-Length / Content-Type live on HttpContent; calling Contains for them
            // on the request-header collection throws "Misused header name", so guard both.
            if (TryContains(request.Headers, name)) return true;
            var content = request.Content;
            return content != null && TryContains(content.Headers, name);
        }

        private static bool TryContains(System.Net.Http.Headers.HttpHeaders headers, string name)
        {
            try { return headers.Contains(name); }
            catch (InvalidOperationException) { return false; }
        }
    }
}
