// ApproovService.MAUI/ApproovService.cs
using System.Net.Security;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Approov.Util.Sig;

namespace Approov;

public static partial class ApproovService
{
    /// <summary>The version of this service layer.</summary>
    public const string Version = "3.7.1";

    // Locks
    private static readonly object _initLock = new();
    private static readonly object _stateLock = new();
    private static readonly object _loggingLock = new();
    private static readonly object _bindingFetchLock = new();

    // Initialization state. These flags are written under _initLock but read lock-free on
    // hot paths (EnsureInitialized, UpdateRequestWithApproov, VerifyPinning); volatile gives
    // those reads acquire semantics so they observe a completed Initialize. _isBypassMode is
    // written before _sdkInitialized, so a reader that sees _sdkInitialized also sees it.
    private static volatile bool _sdkInitialized = false;
    private static volatile bool _isBypassMode = false;

    // Token configuration
    private static string _approovTokenHeader = "Approov-Token";
    private static string _approovTokenPrefix = "";
    private static string? _approovTraceIDHeader = "Approov-TraceID";
    private static string? _bindingHeader = null;
    private static bool _useApproovStatusIfNoToken = false;

    // Service wiring
    private static IApproovServiceMutator _serviceMutator = IApproovServiceMutator.DEFAULT;

    // Substitution tables
    private static Dictionary<string, string> _substitutionHeaders = new();
    private static HashSet<string> _substitutionQueryParams = new();
    private static Dictionary<string, Regex> _exclusionURLRegexs = new();

    // Audit / logging
    private static string _lastARC = "";

    // The pin generation goes up when the pin set read from the SDK changes, and at each
    // initialization that is not ignored. A transport the layer owns is replaced when the
    // generation changes, so that no request uses a connection checked against old pins.
    private static readonly object _pinGenerationLock = new();
    private static string? _pinsDigest;
    private static volatile bool _pinsHaveEntries;
    // true from a pin check that could not read the pins until the next read that succeeds
    private static volatile bool _pinReadFailed;
    private static long _pinGeneration;
    private static ApproovLogLevel _loggingLevel = ApproovLogLevel.Info;
    // hosts already warned about falling back to OS trust, so the warning is written once each
    private static HashSet<string> _osTrustWarnedHosts = new();
    private static int _precheckDeprecationLogged = 0;
    private static int _messageSignatureDeprecationLogged = 0;

    // Partial method declarations (resolved by Platforms/Android or Platforms/iOS)
    // Returns true if newly initialized, false if the platform SDK reports it is
    // already initialized (treated as success); throws on real failure
    private static partial bool PlatformInitializeSdk(string config, string? comment);
    private static partial void PlatformSetUserProperty(string property);
    private static partial IApproovTokenFetchResult PlatformFetchApproovTokenAndWait(string url);
    private static partial IApproovTokenFetchResult PlatformFetchSecureStringAndWait(string key, string? newDef);
    private static partial IApproovTokenFetchResult PlatformFetchCustomJWTAndWait(string payload);
    private static partial void PlatformSetDataHashInToken(string data);
    private static partial void PlatformSetDevKey(string devKey);
    private static partial void PlatformSetInstallAttrsInToken(string attrs);
    private static partial long PlatformGetServerAdjustedCurrentTimeMS();
    private static partial string? PlatformGetDeviceID();
    private static partial string? PlatformGetAccountMessageSignature(string message);
    private static partial string? PlatformGetInstallMessageSignature(string message);
    private static partial string? PlatformGetPinsJSON(string pinType);
    private static partial string? PlatformFetchConfig();
    private static partial byte[]? PlatformExtractPublicKeyBytes(X509Certificate2 cert);
    // The chain, up to the trusted root, that the platform validates for the certificates a
    // server sent, leaf first. Null if the certificate callback already has it, or on a failure.
    private static partial IReadOnlyList<X509Certificate2>? PlatformValidatedChain(
        string host, IReadOnlyList<X509Certificate2> sent);
    // Writes to the platform log (logcat on Android, the device console on iOS). Must not
    // be compiled out of release builds.
    private static partial void PlatformLog(ApproovLogLevel level, string message);
    // True if support raised the debug level without a rebuild: on Android,
    // `adb shell setprop log.tag.ApproovService DEBUG`.
    private static partial bool PlatformIsDebugLoggingForced();

    // Bypass result — returned for any SDK call in bypass mode
    private sealed record BypassFetchResult(ApproovTokenFetchStatus Status) : IApproovTokenFetchResult
    {
        public string Token => "";
        public string? SecureString => null;
        public string ARC => "";
        public string RejectionReasons => "";
        public bool IsConfigChanged => false;
        public bool IsForceApplyPins => false;
        public string LoggableToken => "";
        public string? TraceID => null;
    }

    // Resets configuration that belongs to the request service layer, including any custom
    // service mutator and so message signing. Every successful initialization is a boundary:
    // an app configures the layer after Initialize.
    private static void ResetRuntimeConfiguration()
    {
        if (_bindingHeader != null)
            Log(ApproovLogLevel.Warning,
                "initialization is discarding the binding header");
        if (!ReferenceEquals(_serviceMutator, IApproovServiceMutator.DEFAULT))
            Log(ApproovLogLevel.Warning,
                "initialization is discarding a custom service mutator");

        _approovTokenHeader = "Approov-Token";
        _approovTokenPrefix = "";
        _approovTraceIDHeader = "Approov-TraceID";
        _bindingHeader = null;
        _useApproovStatusIfNoToken = false;
        _substitutionHeaders = new();
        _substitutionQueryParams = new();
        _exclusionURLRegexs = new();
        _serviceMutator = IApproovServiceMutator.DEFAULT;
        _lastARC = "";
        _osTrustWarnedHosts = new();
    }

    public static void Initialize(string config, string? comment = null)
    {
        lock (_initLock)
        {
            if (string.IsNullOrEmpty(config))
            {
                // An empty account ID is ignored only after protection is
                // enabled. In bypass mode it is a new initialization and resets configuration.
                if (_sdkInitialized && !_isBypassMode)
                {
                    Log(ApproovLogLevel.Info,
                        "Initialize with empty configuration ignored: protection is enabled");
                    return;
                }
                lock (_stateLock) { ResetRuntimeConfiguration(); }
                NewPinGeneration();
                _isBypassMode = true;
                _sdkInitialized = true;
                Log(ApproovLogLevel.Info, "ApproovService initialized in bypass mode");
                return;
            }

            // Non-empty configs are always forwarded to the platform SDK. A throw propagates
            // before any service-layer state is modified.
            bool newlyInitialized;
            try
            {
                newlyInitialized = PlatformInitializeSdk(config, comment);
            }
            catch (Exception e)
            {
                Log(ApproovLogLevel.Error, $"ApproovService initialization failed: {e.Message}");
                throw;
            }
            if (!newlyInitialized)
                Log(ApproovLogLevel.Info,
                    "Platform SDK reports already initialized: treated as success");
            // The SDK accepted the configuration. The version telemetry is optional, so a
            // failure here is logged and initialization goes on.
            try
            {
                PlatformSetUserProperty("approov-service-maui/" + Version);
            }
            catch (Exception e)
            {
                Log(ApproovLogLevel.Warning, $"could not set the Approov user property: {e.Message}");
            }

            // Same-config re-initialization is an initialization boundary too, so runtime
            // configuration and any custom mutator are reset here as well, and only after
            // native success.
            lock (_stateLock) { ResetRuntimeConfiguration(); }
            NewPinGeneration();
            _isBypassMode = false;
            _sdkInitialized = true;
            Log(ApproovLogLevel.Info, "ApproovService initialized");
        }
    }

    /// <summary>
    /// True once any Initialize succeeded, bypass mode included: the layer processes requests.
    /// </summary>
    public static bool IsApproovServiceEnabled()
    {
        lock (_initLock) { return _sdkInitialized; }
    }

    /// <summary>True once the platform SDK is initialized and Approov protection is active.</summary>
    public static bool IsApproovProtectionEnabled()
    {
        lock (_initLock) { return _sdkInitialized && !_isBypassMode; }
    }

    /// <summary>The 3.5.x name of <see cref="IsApproovServiceEnabled"/>.</summary>
    public static bool IsInitialized() => IsApproovServiceEnabled();

    /// <summary>The 3.5.x name of <see cref="IsApproovProtectionEnabled"/>.</summary>
    public static bool IsApproovEnabled() => IsApproovProtectionEnabled();

    private static void EnsureInitialized()
    {
        if (!_sdkInitialized)
            throw new InitializationFailureException("ApproovService has not been initialized");
    }

    private static void EnsureProtectionEnabled(string method)
    {
        EnsureInitialized();
        if (_isBypassMode)
            throw new InitializationFailureException($"{method}: Approov protection is not enabled");
    }

    /// <summary>
    /// Sets the logging level. It may be called at any time, before Initialize included, and
    /// Initialize never resets it.
    /// </summary>
    public static void SetLoggingLevel(ApproovLogLevel level)
    {
        lock (_loggingLock) { _loggingLevel = level; }
    }

    internal static bool IsLogEnabled(ApproovLogLevel level)
    {
        ApproovLogLevel current;
        lock (_loggingLock) { current = _loggingLevel; }
        if (current != ApproovLogLevel.Off && current < ApproovLogLevel.Debug
            && PlatformIsDebugLoggingForced())
            current = ApproovLogLevel.Debug;
        return level != ApproovLogLevel.Off && level <= current;
    }

    internal static void Log(ApproovLogLevel level, string message)
    {
        // Dispatched to a platform sink rather than System.Diagnostics.Debug.WriteLine,
        // which is [Conditional("DEBUG")] and so was erased from every release build.
        if (IsLogEnabled(level))
            PlatformLog(level, message);
    }

    // ---- pin generation ----

    /// <summary>The current pin generation. See <see cref="NotePins"/>.</summary>
    internal static long PinGeneration => Interlocked.Read(ref _pinGeneration);

    private static void NewPinGeneration()
    {
        lock (_pinGenerationLock)
        {
            _pinsDigest = null;
            _pinsHaveEntries = false;
            _pinReadFailed = false;
            Interlocked.Increment(ref _pinGeneration);
        }
    }

    /// <summary>
    /// Records the pin set read from the SDK. If it differs from the last one read, the pin
    /// generation goes up. The first read after initialization sets the baseline only: no
    /// connection was checked against any other pin set of this initialization. If a pin check
    /// could not read the pins before, the generation goes up in each case, so that the
    /// connection that relied on OS trust is not used again.
    /// </summary>
    internal static void NotePins(string? pinsJson)
    {
        string digest = ApproovProtectionRecord.Digest(pinsJson ?? "");
        lock (_pinGenerationLock)
        {
            if (_pinsDigest == digest && !_pinReadFailed) return;
            if (_pinsDigest != null || _pinReadFailed)
            {
                Interlocked.Increment(ref _pinGeneration);
                Log(ApproovLogLevel.Debug,
                    "Approov pins changed: new requests use new connections");
            }
            _pinReadFailed = false;
            _pinsDigest = digest;
            _pinsHaveEntries = HasPinEntries(pinsJson);
        }
    }

    private static bool HasPinEntries(string? pinsJson)
    {
        if (string.IsNullOrEmpty(pinsJson)) return false;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(pinsJson);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
            foreach (var host in document.RootElement.EnumerateObject())
                if (host.Value.ValueKind == System.Text.Json.JsonValueKind.Array
                    && host.Value.GetArrayLength() > 0)
                    return true;
            return false;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    // ---- header configuration ----

    /// <summary>Sets the header for the Approov token and an optional prefix.</summary>
    public static void SetTokenHeader(string header, string? prefix = "")
    {
        lock (_stateLock) { _approovTokenHeader = header; _approovTokenPrefix = prefix ?? ""; }
    }

    public static string GetTokenHeader()
    {
        lock (_stateLock) { return _approovTokenHeader; }
    }

    public static string GetTokenPrefix()
    {
        lock (_stateLock) { return _approovTokenPrefix; }
    }

    /// <summary>Sets the header for the Approov trace ID, or null to send no trace ID.</summary>
    public static void SetTraceIDHeader(string? header)
    {
        lock (_stateLock) { _approovTraceIDHeader = header; }
    }

    public static string? GetTraceIDHeader()
    {
        lock (_stateLock) { return _approovTraceIDHeader; }
    }

    [Obsolete("Use SetTokenHeader.")]
    public static void SetApproovTokenHeader(string header, string prefix = "")
        => SetTokenHeader(header, prefix);

    [Obsolete("Use GetTokenHeader and GetTokenPrefix.")]
    public static (string header, string prefix) GetApproovTokenHeader()
    {
        lock (_stateLock) { return (_approovTokenHeader, _approovTokenPrefix); }
    }

    [Obsolete("Use SetTraceIDHeader.")]
    public static void SetApproovTraceIDHeader(string? header) => SetTraceIDHeader(header);

    [Obsolete("Use GetTraceIDHeader.")]
    public static string? GetApproovTraceIDHeader() => GetTraceIDHeader();

    public static void SetBindingHeader(string? header)
    {
        lock (_stateLock) { _bindingHeader = header; }
    }

    public static string? GetBindingHeader()
    {
        lock (_stateLock) { return _bindingHeader; }
    }

    /// <summary>
    /// With true, a request that proceeds with no token carries the token fetch status name in
    /// the token header, and under CLOSE_FAILURE the network failures proceed instead of aborting.
    /// </summary>
    public static void SetUseApproovStatusIfNoToken(bool use)
    {
        lock (_stateLock) { _useApproovStatusIfNoToken = use; }
    }

    public static bool GetUseApproovStatusIfNoToken()
    {
        lock (_stateLock) { return _useApproovStatusIfNoToken; }
    }

    /// <summary>
    /// Configures the SHA-256 body digest on the default factory of the installed
    /// <see cref="ApproovDefaultMessageSigning"/>. Message signing is off until the app installs
    /// a signer, so with no signer installed this method only logs a warning. Use
    /// <see cref="ApproovDefaultMessageSigning.SignatureParametersFactory.SetBodyDigestConfig"/>.
    /// </summary>
    [Obsolete("Configure the body digest on the signer's factory with SetBodyDigestConfig.")]
    public static void SetBodyDigestEnabled(bool enabled) => SetBodyDigestEnabled(enabled, false);

    [Obsolete("Configure the body digest on the signer's factory with SetBodyDigestConfig.")]
    public static void SetBodyDigestEnabled(bool enabled, bool required)
    {
        if (GetServiceMutator() is ApproovDefaultMessageSigning { DefaultFactory: { } factory })
        {
            factory.SetBodyDigestConfig(
                enabled ? ApproovDefaultMessageSigning.DIGEST_SHA256 : null, enabled && required);
            return;
        }
        Log(ApproovLogLevel.Warning,
            "SetBodyDigestEnabled has no effect: no message signer with a default factory is installed");
    }

    /// <summary>
    /// The Attestation Response Code of the most recent fetch the layer made, from the request
    /// path or a direct method, or "" if there is none. It makes no fetch of its own.
    /// </summary>
    public static string GetLastARC()
    {
        lock (_stateLock) { return _lastARC; }
    }

    private static void RecordLastARC(IApproovTokenFetchResult? result)
    {
        lock (_stateLock) { _lastARC = result?.ARC ?? ""; }
    }

    /// <summary>
    /// Installs the service mutator, or with null reinstates <see cref="IApproovServiceMutator.DEFAULT"/>.
    /// Message signing is itself a mutator, so installing another mutator removes it.
    /// </summary>
    public static void SetServiceMutator(IApproovServiceMutator? mutator)
    {
        lock (_stateLock) { _serviceMutator = mutator ?? IApproovServiceMutator.DEFAULT; }
        Log(ApproovLogLevel.Debug, $"SetServiceMutator {_serviceMutator}");
    }

    public static IApproovServiceMutator GetServiceMutator()
    {
        lock (_stateLock) { return _serviceMutator; }
    }

    public static Dictionary<string, Regex> GetExclusionURLRegexs()
    {
        EnsureInitialized(); // the getters throw before any Initialize
        lock (_stateLock) { return new Dictionary<string, Regex>(_exclusionURLRegexs); }
    }

#if APPROOV_TESTING
    // Resets every piece of service-layer state, including _sdkInitialized. Both TLS entry
    // points (VerifyPinning, VerifyPinsForHost) accept any certificate while uninitialized,
    // so this method disables token injection and certificate pinning process-wide in a
    // single call. It must never be reachable in a shipped build, in any configuration:
    // APPROOV_TESTING is defined only by ApproovService.MAUI.Tests.csproj. Do not relax this
    // to #if DEBUG, because the unit suite is also run in Release.
    internal static void ResetForTesting()
    {
        lock (_initLock) lock (_stateLock) lock (_loggingLock)
        {
            _sdkInitialized = false; _isBypassMode = false;
            _approovTokenHeader = "Approov-Token"; _approovTokenPrefix = "";
            _approovTraceIDHeader = "Approov-TraceID"; _bindingHeader = null;
            _useApproovStatusIfNoToken = false;
            _serviceMutator = IApproovServiceMutator.DEFAULT;
            _substitutionHeaders = new(); _substitutionQueryParams = new();
            _exclusionURLRegexs = new(); _lastARC = "";
            _pinsDigest = null; _pinsHaveEntries = false;
            _loggingLevel = ApproovLogLevel.Info;
            _osTrustWarnedHosts = new();
            _precheckDeprecationLogged = 0;
            _messageSignatureDeprecationLogged = 0;
        }
        ApproovDefaultMessageSigning.ResetMissingSignatureLogsForTesting();
    }
#endif
}

public static partial class ApproovService
{
    // === Substitution management ===

    /// <summary>
    /// Adds a header whose value is a secure string key, after any required prefix. The secure
    /// string is substituted only into a request to a token-protected or secrets-only API over
    /// https. If the secure string fetch fails, the status name is written after the prefix.
    /// </summary>
    public static void AddSubstitutionHeader(string header, string? requiredPrefix)
    {
        lock (_stateLock)
        {
            _substitutionHeaders[header] = requiredPrefix ?? "";
        }
        Log(ApproovLogLevel.Info, $"AddSubstitutionHeader: {header}");
    }

    public static void RemoveSubstitutionHeader(string header)
    {
        lock (_stateLock) { _substitutionHeaders.Remove(header); }
    }

    public static Dictionary<string, string> GetSubstitutionHeaders()
    {
        EnsureInitialized(); // the getters throw before any Initialize
        lock (_stateLock) { return new Dictionary<string, string>(_substitutionHeaders); }
    }

    public static void AddSubstitutionQueryParam(string key)
    {
        lock (_stateLock)
        {
            _substitutionQueryParams.Add(key);
        }
        Log(ApproovLogLevel.Info, $"AddSubstitutionQueryParam: {key}");
    }

    public static void RemoveSubstitutionQueryParam(string key)
    {
        lock (_stateLock) { _substitutionQueryParams.Remove(key); }
    }

    public static HashSet<string> GetSubstitutionQueryParams()
    {
        EnsureInitialized(); // the getters throw before any Initialize
        lock (_stateLock) { return new HashSet<string>(_substitutionQueryParams); }
    }

    /// <summary>
    /// Adds a named exclusion pattern. A pattern that cannot be compiled logs an error and adds
    /// nothing. It does not throw.
    /// </summary>
    public static void AddExclusionURLRegex(string name, string pattern)
    {
        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.Compiled);
        }
        catch (ArgumentException e)
        {
            Log(ApproovLogLevel.Error,
                $"AddExclusionURLRegex: invalid pattern {pattern}, nothing added: {e.GetType().Name}");
            return;
        }
        lock (_stateLock)
        {
            _exclusionURLRegexs[name] = regex;
        }
    }

    // Common service-layer API. The pattern is also a stable removal key; retain the
    // named overload above for source compatibility with existing MAUI consumers.
    public static void AddExclusionURLRegex(string pattern)
        => AddExclusionURLRegex(pattern, pattern);

    public static void RemoveExclusionURLRegex(string name)
    {
        lock (_stateLock) { _exclusionURLRegexs.Remove(name); }
    }

    // === SDK operations ===

    /// <summary>
    /// Deprecated: makes no Approov fetch, logs one warning and returns. Removed in a future
    /// major version.
    /// </summary>
    [Obsolete("Precheck makes no fetch and is removed in a future major version.")]
    public static void Precheck()
    {
        if (Interlocked.Exchange(ref _precheckDeprecationLogged, 1) == 0)
            Log(ApproovLogLevel.Warning, "Precheck is deprecated and makes no Approov fetch");
    }

    // a direct method fetch: the ARC is recorded and an SDK exception is reported with the
    // original as its inner exception
    private static IApproovTokenFetchResult DirectFetch(string call, Func<IApproovTokenFetchResult> fetch)
    {
        IApproovTokenFetchResult result;
        try
        {
            result = SnapshotTokenFetchResult.Of(fetch());
        }
        catch (ApproovException)
        {
            RecordLastARC(null);
            throw;
        }
        catch (Exception e)
        {
            RecordLastARC(null);
            Log(ApproovLogLevel.Error, $"Approov SDK {call} failed: {e.GetType().Name}");
            throw new ApproovException($"Approov SDK {call} failed: {e.GetType().Name}", e);
        }
        RecordLastARC(result);
        return result;
    }

    // The decision of a direct method goes to the app as an ordinary Approov exception. If an
    // app hook rethrows it, the request path reports it as that hook's failure,
    // and on a host that is not listed it aborts the request, so the standard
    // decision mark is removed here.
    private static void DirectDecision(Action decide)
    {
        try
        {
            decide();
        }
        catch (Exception e) when (e.Data.Contains(StandardDecisionMarker))
        {
            e.Data.Remove(StandardDecisionMarker);
            throw;
        }
    }

    public static IApproovTokenFetchResult FetchApproovToken(string url)
    {
        EnsureInitialized();
        if (_isBypassMode) return new BypassFetchResult(ApproovTokenFetchStatus.UnknownUrl);
        IApproovTokenFetchResult result;
        // Serialize direct token fetches with interceptor binding updates so they cannot
        // observe or disturb the SDK data hash halfway through a bound request.
        lock (_bindingFetchLock)
            result = DirectFetch("fetchApproovTokenAndWait", () => PlatformFetchApproovTokenAndWait(url));
        DirectDecision(() => GetServiceMutator().HandleFetchTokenResult(result));
        return result;
    }

    public static IApproovTokenFetchResult FetchSecureString(string key, string? newDef = null)
    {
        EnsureInitialized();
        if (_isBypassMode) return new BypassFetchResult(ApproovTokenFetchStatus.UnknownKey);
        var result = DirectFetch("fetchSecureStringAndWait", () => PlatformFetchSecureStringAndWait(key, newDef));
        DirectDecision(() => GetServiceMutator().HandleFetchSecureStringResult(
            result, newDef == null ? "fetch" : "set", key));
        return result;
    }

    public static IApproovTokenFetchResult FetchCustomJWT(string payload)
    {
        EnsureInitialized();
        if (_isBypassMode) return new BypassFetchResult(ApproovTokenFetchStatus.Disabled);
        var result = DirectFetch("fetchCustomJWTAndWait", () => PlatformFetchCustomJWTAndWait(payload));
        DirectDecision(() => GetServiceMutator().HandleFetchCustomJWTResult(result));
        return result;
    }

    public static string? GetDeviceID()
    {
        EnsureInitialized();
        return _isBypassMode ? null : RequestSdk("getDeviceID", PlatformGetDeviceID);
    }

    public static string? GetAccountMessageSignature(string message)
    {
        EnsureInitialized();
        return RequestSdk("getAccountMessageSignature", () => SignerAccountSignature(message));
    }

    // For the signer, which reports an SDK exception itself and sends the request unsigned.
    internal static string? SignerAccountSignature(string message)
        => _isBypassMode ? null : PlatformGetAccountMessageSignature(message);

    internal static string? SignerInstallSignature(string message)
        => _isBypassMode ? null : PlatformGetInstallMessageSignature(message);

    /// <summary>
    /// Deprecated alias of <see cref="GetAccountMessageSignature"/>. It returns the same value
    /// and logs a deprecation warning the first time it is called in the process.
    /// </summary>
    [Obsolete("Use GetAccountMessageSignature.")]
    public static string? GetMessageSignature(string message)
    {
        if (Interlocked.Exchange(ref _messageSignatureDeprecationLogged, 1) == 0)
            Log(ApproovLogLevel.Warning,
                "GetMessageSignature is deprecated: use GetAccountMessageSignature");
        return GetAccountMessageSignature(message);
    }

    public static string? GetInstallMessageSignature(string message)
    {
        EnsureInitialized();
        return RequestSdk("getInstallMessageSignature", () => SignerInstallSignature(message));
    }

    /// <summary>
    /// The device clock adjusted by the offset to the Approov servers' clock, in milliseconds
    /// since the epoch. Before the first attestation it is the device clock. Throws if Approov
    /// protection is not enabled.
    /// </summary>
    public static long GetServerAdjustedCurrentTimeMS()
    {
        EnsureProtectionEnabled(nameof(GetServerAdjustedCurrentTimeMS));
        return RequestSdk("getServerAdjustedCurrentTimeMS", PlatformGetServerAdjustedCurrentTimeMS);
    }

    /// <summary>
    /// The time for the created and expires parameters of a message signature: the
    /// server-adjusted time while protection is enabled, otherwise the device clock. A signature
    /// is never dropped for want of the server time.
    /// </summary>
    internal static long SignatureTimeMillis()
    {
        if (_sdkInitialized && !_isBypassMode)
        {
            try
            {
                return PlatformGetServerAdjustedCurrentTimeMS();
            }
            catch (Exception e)
            {
                Log(ApproovLogLevel.Warning,
                    $"getServerAdjustedCurrentTimeMS failed, device clock used: {e.GetType().Name}");
            }
        }
        else
        {
            Log(ApproovLogLevel.Warning,
                "Approov protection is not enabled, device clock used for the signature time");
        }
        return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    public static void SetDataHashInToken(string data)
    {
        EnsureInitialized();
        if (!_isBypassMode)
        {
            // The SDK data hash is global persistent state. Use the same lock as bound
            // request processing and direct token fetches to prevent mid-fetch changes.
            lock (_bindingFetchLock)
                RequestSdk("setDataHashInToken", () => { PlatformSetDataHashInToken(data); return true; });
        }
    }

    /// <summary>
    /// Sets installation attributes that the SDK places in the token. Throws if Approov
    /// protection is not enabled.
    /// </summary>
    public static void SetInstallAttributes(string attrs)
    {
        EnsureProtectionEnabled(nameof(SetInstallAttributes));
        RequestSdk("setInstallAttrsInToken", () => { PlatformSetInstallAttrsInToken(attrs); return true; });
    }

    public static void SetDevKey(string devKey)
    {
        EnsureInitialized();
        if (!_isBypassMode) RequestSdk("setDevKey", () => { PlatformSetDevKey(devKey); return true; });
    }

    public static string? FetchConfig()
    {
        EnsureInitialized();
        return _isBypassMode ? null : RequestSdk("fetchConfig", PlatformFetchConfig);
    }
}

public static partial class ApproovService
{
    /// <summary>
    /// Applies Approov protection to a request: the token and trace headers, the secure strings
    /// and, through the processed request hook, the message signature. The token fetch status
    /// decides the channel. SUCCESS is a token-protected API, UNPROTECTED_URL a secrets-only API,
    /// UNKNOWN_URL a host not added to Approov, and every other status is a failure.
    /// </summary>
    public static ApproovUpdateResponse UpdateRequestWithApproov(HttpRequestMessage request)
    {
        // a request the layer protected before (sent again by a retry handler, or the source
        // of a redirect) loses that protection first, so it is protected afresh from the app's
        // placeholders and a secret is never looked up as a key
        bool appUrlRestored = StripProtection(request);

        if (!_sdkInitialized)
        {
            // a request made before any Initialize goes out without Approov processing
            Log(ApproovLogLevel.Debug,
                $"ApproovService is not initialized, {LoggableUrl(request.RequestUri)} proceeding untouched");
            return new ApproovUpdateResponse { Request = request,
                Decision = ApproovFetchDecision.ShouldIgnore };
        }

        if (_isBypassMode)
            return new ApproovUpdateResponse { Request = request,
                Decision = ApproovFetchDecision.ShouldIgnore };

        if (IsWebSocketUpgrade(request))
        {
            // WebSockets are not supported: the upgrade request is forwarded untouched
            Log(ApproovLogLevel.Debug,
                $"WebSocket upgrade to {LoggableUrl(request.RequestUri)} forwarded untouched");
            return new ApproovUpdateResponse { Request = request,
                Decision = ApproovFetchDecision.ShouldIgnore };
        }

        // one request, one mutator: the mutator in force when the layer first processes a
        // request governs its redirects and resends too
        if (!request.Options.TryGetValue(MutatorOption, out var mutator) || mutator == null)
        {
            mutator = GetServiceMutator();
            request.Options.Set(MutatorOption, mutator);
        }
        // the query of a redirect target is the server's, unless the target is the URL the
        // protection was applied to: then it was restored to the app's URL
        bool appQuery = appUrlRestored
            || !(request.Options.TryGetValue(ServerQueryOption, out bool serverQuery) && serverQuery);

        try
        {
            return ApplyProtection(request, mutator, appQuery);
        }
        catch (NetworkingErrorException ex)
        {
            Log(ApproovLogLevel.Warning, $"UpdateRequestWithApproov networking error: {ex.Message}");
            return new ApproovUpdateResponse { Request = request,
                Decision = ApproovFetchDecision.ShouldRetry, SdkMessage = ex.Message, Error = ex };
        }
        catch (RejectionException ex)
        {
            Log(ApproovLogLevel.Warning, $"UpdateRequestWithApproov rejection: {ex.Message}");
            return new ApproovUpdateResponse { Request = request,
                Decision = ApproovFetchDecision.ShouldFail, SdkMessage = ex.Message, Error = ex };
        }
        catch (Exception ex)
        {
            Log(ApproovLogLevel.Error, $"UpdateRequestWithApproov error: {ex.Message}");
            return new ApproovUpdateResponse { Request = request,
                Decision = ApproovFetchDecision.ShouldFail, SdkMessage = ex.Message, Error = ex };
        }
    }

    private static bool IsWebSocketUpgrade(HttpRequestMessage request)
        => TryGetRequestHeader(request, "Upgrade", out var values)
            && values.Any(v => v.Split(',').Any(p => p.Trim().Equals("websocket",
                StringComparison.OrdinalIgnoreCase)));

    private static ApproovUpdateResponse Untouched(HttpRequestMessage request, string message)
        => new() { Request = request, Decision = ApproovFetchDecision.ShouldProceed, SdkMessage = message };

    private static ApproovUpdateResponse ApplyProtection(HttpRequestMessage request,
        IApproovServiceMutator mutator, bool appQuery)
    {
        if (!CallMutator("HandleInterceptorShouldProcessRequest",
                () => mutator.HandleInterceptorShouldProcessRequest(request)))
        {
            Log(ApproovLogLevel.Debug, $"UpdateRequestWithApproov: excluded {LoggableUrl(request.RequestUri)}");
            return new ApproovUpdateResponse { Request = request,
                Decision = ApproovFetchDecision.ShouldIgnore };
        }

        Uri? uri = request.RequestUri;
        string url = uri?.AbsoluteUri ?? "";
        string host = uri?.IdnHost ?? "";
        bool isHttps = uri != null && uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps;

        IApproovTokenFetchResult tokenResult = BindAndFetchToken(request, url);
        Log(ApproovLogLevel.Debug, $"Token for {LoggableUrl(uri)}: {tokenResult.LoggableToken}");

        if (tokenResult.IsConfigChanged)
        {
            RequestSdk("fetchConfig", PlatformFetchConfig);
            Log(ApproovLogLevel.Debug, "Dynamic Approov configuration update received");
        }
        if (tokenResult.IsConfigChanged || tokenResult.IsForceApplyPins)
        {
            // Pins are read from the SDK for every connection the layer checks, so the new
            // pins apply to the next handshake. Reading them here also clears the SDK force
            // flag, and a changed pin set retires the connections checked against the old
            // one (okhttp rebuildPins).
            // Pins that cannot be read leave the connection on OS trust, and the
            // token status and the mutator decide the request, so this read never aborts it.
            try { NotePins(PlatformGetPinsJSON("public-key-sha256")); }
            catch (Exception e)
            {
                Log(ApproovLogLevel.Error, $"Approov pins for {host} could not be read after a pin "
                    + $"refresh request, connection relies on OS trust: {e.GetType().Name}");
            }
            Log(ApproovLogLevel.Debug, "Approov pins refresh requested");
        }
        else if (!_pinsHaveEntries || _pinReadFailed)
        {
            // The 3.7.0 SDK holds no pins until the first token fetch, and it does
            // not always flag their arrival. Until pins are known, and after a pin check that
            // could not read them, read them at each request, so that a connection made on OS
            // trust alone is retired once pins arrive.
            try { NotePins(PlatformGetPinsJSON("public-key-sha256")); }
            catch (Exception e)
            {
                Log(ApproovLogLevel.Debug, $"Approov pins could not be read: {e.GetType().Name}");
            }
        }

        var status = tokenResult.Status;
        bool tokenProtected = status == ApproovTokenFetchStatus.Success;
        bool secretsOnly = status == ApproovTokenFetchStatus.UnprotectedUrl;
        bool failure = !tokenProtected && !secretsOnly && status != ApproovTokenFetchStatus.UnknownUrl;
        string? undelivered = !isHttps ? "request is not https"
            : (tokenProtected || secretsOnly) ? null
            : "token fetch status " + DescribeStatus(tokenResult);
        bool configurationReason = !isHttps || status == ApproovTokenFetchStatus.BadUrl;

        if (failure && !IsApproovApiHost(host))
        {
            // a failure status says nothing about the host, so a host that is not an Approov
            // API domain is treated like UNKNOWN_URL and sent untouched; the hook is still
            // consulted so that an app's own mutator may abort it
            CallMutator("HandleInterceptorFetchTokenResult",
                () => mutator.HandleInterceptorFetchTokenResult(tokenResult, url),
                ignoreStandard: true, out _);
            Log(ApproovLogLevel.Debug, $"Approov token fetch for {host}: {DescribeStatus(tokenResult)}, "
                + "not an Approov API domain, proceeding untouched");
            LogUndeliveredPlaceholders(request, undelivered, configurationReason, appQuery);
            return Untouched(request, StatusToString(status));
        }

        bool proceedWithHeaders = CallMutator("HandleInterceptorFetchTokenResult",
            () => mutator.HandleInterceptorFetchTokenResult(tokenResult, url));
        if (status == ApproovTokenFetchStatus.UnknownUrl)
        {
            LogUndeliveredPlaceholders(request, undelivered, configurationReason, appQuery);
            return Untouched(request, StatusToString(status));
        }
        if (status == ApproovTokenFetchStatus.BadUrl || !isHttps)
        {
            // a request that is not https, or whose URL the SDK reports as BAD_URL, is sent
            // exactly as the app wrote it: no token or trace header, secure string or signature
            Log(ApproovLogLevel.Debug,
                $"Approov token fetch for {host}: {DescribeStatus(tokenResult)}, proceeding untouched");
            LogUndeliveredPlaceholders(request, undelivered, configurationReason, appQuery);
            return Untouched(request, StatusToString(status));
        }
        if (failure && !proceedWithHeaders)
        {
            Log(ApproovLogLevel.Debug, $"Approov token fetch for {host}: {DescribeStatus(tokenResult)}, "
                + "proceeding with no Approov header");
            LogUndeliveredPlaceholders(request, undelivered, configurationReason, appQuery);
            return Untouched(request, StatusToString(status));
        }
        bool useStatus = GetUseApproovStatusIfNoToken();
        if (failure)
            Log(ApproovLogLevel.Debug, $"Approov token fetch for {host}: {DescribeStatus(tokenResult)}, "
                + (useStatus ? "proceeding with the status in the token header"
                    : "proceeding with an empty token header"));

        var record = new ApproovProtectionRecord();
        request.Options.Set(ProtectionOption, record);
        var mutations = new ApproovRequestMutations { OriginalURL = url };

        // the token and trace headers, on any request the mutator lets proceed with them, and
        // none on a secrets-only request
        if (proceedWithHeaders && !secretsOnly)
        {
            string tokenHeader, tokenPrefix;
            lock (_stateLock) { tokenHeader = _approovTokenHeader; tokenPrefix = _approovTokenPrefix; }
            if (!IsSafeHeaderValue(tokenPrefix))
                throw new ApproovException(
                    $"The prefix of the Approov token header {tokenHeader} has a character a header cannot carry");
            if (!IsSafeHeaderValue(tokenResult.Token))
                throw new ApproovException(
                    $"The Approov SDK issued a token that the header {tokenHeader} cannot carry");
            string tokenValue = tokenResult.Token.Length == 0 && useStatus
                ? tokenPrefix + StatusName(tokenResult)
                : tokenPrefix + tokenResult.Token;
            SetRequestHeader(request, tokenHeader, tokenValue);
            record.TokenHeader = tokenHeader;
            mutations.TokenHeaderKey = tokenHeader;

            string? traceHeader = GetTraceIDHeader();
            string? traceID = tokenResult.TraceID;
            if (traceHeader != null && !string.IsNullOrEmpty(traceID))
            {
                if (!IsSafeHeaderValue(traceID))
                    throw new ApproovException(
                        $"The Approov SDK issued a trace ID that the header {traceHeader} cannot carry");
                SetRequestHeader(request, traceHeader, traceID);
                record.TraceHeader = traceHeader;
                mutations.TraceIDHeaderKey = traceHeader;
            }
        }

        // secure strings only on a protected channel: SUCCESS or UNPROTECTED_URL over https; a
        // request that proceeds on a failure status keeps its placeholders as the app wrote them
        if (undelivered == null)
        {
            SubstituteHeaders(request, mutator, record, mutations);
            if (appQuery) SubstituteQueryParams(request, mutator, record, mutations);
        }
        else
        {
            LogUndeliveredPlaceholders(request, undelivered, configurationReason, appQuery);
        }

        // the processed request hook makes the final changes, message signing included; the
        // headers it adds are recorded so that a redirect or a resend can remove them
        var namesBefore = new HashSet<string>(request.Headers.Select(h => h.Key),
            StringComparer.OrdinalIgnoreCase);
        HttpRequestMessage processed = CallMutator("HandleInterceptorProcessedRequest",
            () => mutator.HandleInterceptorProcessedRequest(request, mutations))
            ?? throw new ApproovException("ApproovServiceMutator.HandleInterceptorProcessedRequest returned null");
        foreach (var header in processed.Headers)
            if (!namesBefore.Contains(header.Key)) record.AddedHeaders.Add(header.Key);
        if (!ReferenceEquals(processed, request))
        {
            processed.Options.Set(ProtectionOption, record);
            processed.Options.Set(MutatorOption, mutator);
        }

        return new ApproovUpdateResponse { Request = processed,
            Decision = ApproovFetchDecision.ShouldProceed,
            SdkMessage = tokenResult.LoggableToken };
    }

    // Fetches the token for a request, bound to the value of the binding header if the request
    // carries it. The SDK holds one binding value for the process, so setting the value and
    // fetching the token are done under one lock while binding is configured.
    private static IApproovTokenFetchResult BindAndFetchToken(HttpRequestMessage request, string url)
    {
        string? bindingHeader = GetBindingHeader();
        if (bindingHeader == null)
            return RequestFetch("fetchApproovTokenAndWait", () => PlatformFetchApproovTokenAndWait(url));
        lock (_bindingFetchLock)
        {
            if (TryGetRequestHeader(request, bindingHeader, out var bindingValues))
                RequestSdk("setDataHashInToken", () =>
                {
                    PlatformSetDataHashInToken(string.Join(",", bindingValues));
                    return true;
                });
            return RequestFetch("fetchApproovTokenAndWait", () => PlatformFetchApproovTokenAndWait(url));
        }
    }

    // A fetch on the request path. The ARC is recorded. An SDK exception is reported as an
    // ApproovException with the original as its inner exception and leaves no ARC.
    private static IApproovTokenFetchResult RequestFetch(string call, Func<IApproovTokenFetchResult?> fetch)
    {
        IApproovTokenFetchResult? result = RequestSdk(call, fetch);
        if (result == null)
        {
            RecordLastARC(null);
            Log(ApproovLogLevel.Error, $"Approov SDK {call} returned no result");
            throw new ApproovException($"Approov SDK {call} returned no result");
        }
        var snapshot = SnapshotTokenFetchResult.Of(result);
        RecordLastARC(snapshot);
        return snapshot;
    }

    private static T RequestSdk<T>(string call, Func<T> sdkCall)
    {
        try
        {
            return sdkCall();
        }
        catch (ApproovException)
        {
            throw;
        }
        catch (Exception e)
        {
            if (call.StartsWith("fetch", StringComparison.Ordinal)) RecordLastARC(null);
            Log(ApproovLogLevel.Error, $"Approov SDK {call} failed: {e.GetType().Name}");
            throw new ApproovException($"Approov SDK {call} failed: {e.GetType().Name}", e);
        }
    }

    // fetches the secure string for a placeholder and decides what replaces it: the secure
    // string, the failure status, or nothing (null) to leave the placeholder
    private static (IApproovTokenFetchResult Result, bool Substitute) FetchPlaceholder(
        string key, string hook, Func<IApproovTokenFetchResult, bool> decide)
    {
        var result = RequestFetch("fetchSecureStringAndWait", () => PlatformFetchSecureStringAndWait(key, null));
        bool substitute = CallMutator(hook, () => decide(result));
        return (result, substitute);
    }

    private static void SubstituteHeaders(HttpRequestMessage request, IApproovServiceMutator mutator,
        ApproovProtectionRecord record, ApproovRequestMutations mutations)
    {
        foreach (var (header, prefix) in GetSubstitutionHeaders())
        {
            if (!TryGetRequestHeader(request, header, out var originalValues)) continue;
            string value = string.Join(",", originalValues);
            if (!value.StartsWith(prefix, StringComparison.Ordinal) || value.Length <= prefix.Length) continue;
            string key = value[prefix.Length..];
            if (!IsPossibleKey(key))
            {
                Log(ApproovLogLevel.Debug,
                    $"Secure string not substituted in header {header}: value is not a secure string key, not looked up");
                continue;
            }
            var (result, substitute) = FetchPlaceholder(key, "HandleInterceptorHeaderSubstitutionResult",
                r => mutator.HandleInterceptorHeaderSubstitutionResult(r, header));
            string? secureString = result.Status == ApproovTokenFetchStatus.Success ? result.SecureString : null;
            string? failureStatus = FailureStatusValue(result);
            string installed;
            if (substitute && secureString != null)
            {
                if (!IsSafeHeaderValue(secureString))
                {
                    Log(ApproovLogLevel.Warning, $"Secure string not substituted in header {header}: "
                        + "invalid character in value, placeholder left");
                    continue;
                }
                installed = prefix + secureString;
                mutations.AddSubstitutionHeaderKey(header);
            }
            else if (failureStatus != null)
            {
                Log(ApproovLogLevel.Debug, $"Secure string not substituted in header {header}: "
                    + $"secure string fetch status {DescribeStatus(result)}, status sent in its place");
                installed = prefix + failureStatus;
            }
            else
            {
                Log(ApproovLogLevel.Debug, $"Secure string not substituted in header {header}: "
                    + (result.Status == ApproovTokenFetchStatus.UnknownKey
                        ? "value is not a secure string key" : "substitution declined")
                    + ", placeholder left");
                continue;
            }
            SetRequestHeader(request, header, installed);
            record.Headers.Add((header, originalValues, InstalledFieldDigests(header, installed)));
        }
    }

    private static void SubstituteQueryParams(HttpRequestMessage request, IApproovServiceMutator mutator,
        ApproovProtectionRecord record, ApproovRequestMutations mutations)
    {
        if (request.RequestUri == null) return;
        string originalUrl = request.RequestUri.AbsoluteUri;
        string url = originalUrl;
        var replaced = new List<(string Key, int Occurrence, string Placeholder)>();
        foreach (string queryKey in GetSubstitutionQueryParams())
        {
            // every occurrence is substituted, each value looked up as its own key
            for (int occurrence = 0; ; occurrence++)
            {
                var occurrences = FindQueryParameter(url, queryKey);
                if (occurrence >= occurrences.Count) break;
                var at = occurrences[occurrence];
                string value = url[at.ValueStart..at.ValueEnd];
                if (!IsPossibleKey(value))
                {
                    Log(ApproovLogLevel.Debug, $"Secure string not substituted in query parameter {queryKey}: "
                        + "value is not a secure string key, not looked up");
                    continue;
                }
                var (result, substitute) = FetchPlaceholder(value, "HandleInterceptorQueryParamSubstitutionResult",
                    r => mutator.HandleInterceptorQueryParamSubstitutionResult(r, queryKey));
                string? secureString = result.Status == ApproovTokenFetchStatus.Success ? result.SecureString : null;
                string? failureStatus = FailureStatusValue(result);
                if (substitute && secureString != null)
                {
                    string candidate = url[..at.ValueStart] + secureString + url[at.ValueEnd..];
                    if (IsCarriedInQuery(candidate, queryKey, occurrence, secureString))
                    {
                        url = candidate;
                        replaced.Add((queryKey, occurrence, value));
                        if (!mutations.SubstitutionQueryParamKeys.Contains(queryKey))
                            mutations.AddSubstitutionQueryParamKey(queryKey);
                    }
                    else
                    {
                        Log(ApproovLogLevel.Warning, $"Secure string not substituted in query parameter {queryKey}: "
                            + "value cannot be carried in the URL, placeholder left");
                    }
                }
                else if (failureStatus != null)
                {
                    Log(ApproovLogLevel.Debug, $"Secure string not substituted in query parameter {queryKey}: "
                        + $"secure string fetch status {DescribeStatus(result)}, status sent in its place");
                    url = url[..at.ValueStart] + failureStatus + url[at.ValueEnd..];
                    replaced.Add((queryKey, occurrence, value));
                }
                else
                {
                    Log(ApproovLogLevel.Debug, $"Secure string not substituted in query parameter {queryKey}: "
                        + (result.Status == ApproovTokenFetchStatus.UnknownKey
                            ? "value is not a secure string key" : "substitution declined")
                        + ", placeholder left");
                }
            }
        }
        if (url == originalUrl) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var applied))
            throw new ApproovException("Query parameter substitution: invalid URL");
        record.OriginalUri = request.RequestUri;
        record.AppliedUriDigest = ApproovProtectionRecord.Digest(applied.AbsoluteUri);
        foreach (var (key, occurrence, placeholder) in replaced)
        {
            var at = FindQueryParameter(applied.AbsoluteUri, key)[occurrence];
            record.QueryValues.Add((key, placeholder, ApproovProtectionRecord.Digest(
                Uri.UnescapeDataString(applied.AbsoluteUri[at.ValueStart..at.ValueEnd]))));
        }
        request.RequestUri = applied;
    }

    /// <summary>The SDK name of a status, which the layer writes into a header or placeholder.</summary>
    internal static string StatusToString(ApproovTokenFetchStatus status) => status switch
    {
        ApproovTokenFetchStatus.Success => "SUCCESS",
        ApproovTokenFetchStatus.NoNetwork => "NO_NETWORK",
        ApproovTokenFetchStatus.MitmDetected => "MITM_DETECTED",
        ApproovTokenFetchStatus.PoorNetwork => "POOR_NETWORK",
        ApproovTokenFetchStatus.Disabled => "DISABLED",
        ApproovTokenFetchStatus.UnknownKey => "UNKNOWN_KEY",
        ApproovTokenFetchStatus.Rejected => "REJECTED",
        ApproovTokenFetchStatus.UnknownUrl => "UNKNOWN_URL",
        ApproovTokenFetchStatus.UnprotectedUrl => "UNPROTECTED_URL",
        ApproovTokenFetchStatus.NoApproovService => "NO_APPROOV_SERVICE",
        ApproovTokenFetchStatus.BadPayload => "BAD_PAYLOAD",
        ApproovTokenFetchStatus.BadUrl => "BAD_URL",
        ApproovTokenFetchStatus.BadKey => "BAD_KEY",
        ApproovTokenFetchStatus.NotInitialized => "NOT_INITIALIZED",
        ApproovTokenFetchStatus.NoNetworkPermission => "NO_NETWORK_PERMISSION",
        ApproovTokenFetchStatus.MissingLibDependency => "MISSING_LIB_DEPENDENCY",
        _ => "INTERNAL_ERROR"
    };


    /// <summary>
    /// Decides whether to trust the server for a TLS handshake. Enforces normal certificate
    /// validation first (rejecting expired, hostname-mismatched or otherwise untrusted
    /// certificates), then applies Approov public-key pinning across the validated chain.
    /// Intended for use as an <see cref="System.Net.Http.HttpClientHandler"/>
    /// ServerCertificateCustomValidationCallback.
    /// </summary>
    public static bool VerifyServerTrust(HttpRequestMessage request,
        X509Certificate2? serverCert, X509Chain? chain, SslPolicyErrors sslPolicyErrors)
    {
        // Preserve the platform's own certificate validation: any chain, hostname or
        // name/expiry failure it reported must reject the connection before pinning.
        if (sslPolicyErrors != SslPolicyErrors.None) return false;
        if (serverCert == null || chain == null) return false;
        if (chain.ChainElements.Count == 0 && _sdkInitialized && !_isBypassMode)
        {
            // The callback of the native Android handler has only the certificates that the
            // server sent. A server does not have to send its root, and a pin can match it.
            var sent = new List<X509Certificate2> { serverCert };
            foreach (var certificate in chain.ChainPolicy.ExtraStore)
                AddCertificateIfMissing(sent, certificate);
            var validated = PlatformValidatedChain(request.RequestUri?.Host ?? "", sent);
            if (validated != null)
                return VerifyPinning(request, CollectIssuerPath(serverCert, validated));
        }
        return VerifyPinning(request, CollectChainCertificates(serverCert, chain));
    }

    /// <summary>
    /// Trust callback for <see cref="System.Net.Http.SocketsHttpHandler"/>, whose
    /// SslOptions.RemoteCertificateValidationCallback receives the <see cref="SslStream"/>
    /// rather than the request. The SNI target host is all that is needed, because pinning
    /// is keyed by host.
    /// </summary>
    internal static bool VerifyServerTrustForStream(object? sender,
        X509Certificate? certificate, X509Chain? chain, SslPolicyErrors sslPolicyErrors)
    {
        if (sslPolicyErrors != SslPolicyErrors.None) return false;
        if (certificate is not X509Certificate2 serverCert || chain == null) return false;
        string host = (sender as SslStream)?.TargetHostName ?? "";
        return VerifyPinsForHost(host, CollectChainCertificates(serverCert, chain));
    }

    // The longest path from the leaf that pinning follows.
    private const int MaxPinPathLength = 10;

    /// <summary>
    /// Returns the certificates a pin may match: the leaf and the issuers above it, where each
    /// issuer is a certificate the platform or the peer supplied whose name matches and whose
    /// key verifies the signature of the certificate below. A certificate that is not on that
    /// path is never a candidate. ChainElements and ExtraStore are both searched, because some
    /// Android callbacks pass the peer intermediates only in ExtraStore.
    /// </summary>
    private static List<X509Certificate2> CollectChainCertificates(
        X509Certificate2 serverCert, X509Chain chain)
    {
        var candidates = new List<X509Certificate2>();
        foreach (var element in chain.ChainElements)
            AddCertificateIfMissing(candidates, element.Certificate);
        foreach (var certificate in chain.ChainPolicy.ExtraStore)
            AddCertificateIfMissing(candidates, certificate);
        return CollectIssuerPath(serverCert, candidates);
    }

    /// <summary>
    /// Checks the pins of a host against the chain that the platform validated, leaf first.
    /// Only the leaf and its issuers can match a pin.
    /// </summary>
    internal static bool VerifyValidatedChain(string host, IReadOnlyList<X509Certificate2> certificates)
        => certificates.Count > 0
            && VerifyPinsForHost(host, CollectIssuerPath(certificates[0], certificates));

    private static List<X509Certificate2> CollectIssuerPath(
        X509Certificate2 serverCert, IReadOnlyList<X509Certificate2> candidates)
    {
        var path = new List<X509Certificate2> { serverCert };
        X509Certificate2 current = serverCert;
        while (path.Count < MaxPinPathLength && !IsSelfSigned(current))
        {
            X509Certificate2? issuer = null;
            foreach (var candidate in candidates)
            {
                if (path.Any(onPath => onPath.RawData.AsSpan().SequenceEqual(candidate.RawData)))
                    continue;
                if (!candidate.SubjectName.RawData.AsSpan().SequenceEqual(current.IssuerName.RawData))
                    continue;
                if (!IsSignedBy(current, candidate)) continue;
                issuer = candidate;
                break;
            }
            if (issuer == null) break;
            path.Add(issuer);
            current = issuer;
        }
        return path;
    }

    // A self-issued certificate is not always self-signed: a CA key change can issue one
    // that the old key signed. The path stops only where the certificate signs itself.
    private static bool IsSelfSigned(X509Certificate2 certificate)
        => certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData)
            && IsSignedBy(certificate, certificate);

    /// <summary>
    /// True if the public key of <paramref name="issuer"/> verifies the signature of
    /// <paramref name="certificate"/>. Supports RSA PKCS#1 v1.5, RSA-PSS and ECDSA with SHA-256,
    /// SHA-384 and SHA-512. Any other algorithm, or a parse failure, gives false, so the path
    /// stops there and pinning fails closed for certificates above it.
    /// </summary>
    internal static bool IsSignedBy(X509Certificate2 certificate, X509Certificate2 issuer)
    {
        try
        {
            var reader = new AsnReader(certificate.RawData, AsnEncodingRules.DER);
            AsnReader outer = reader.ReadSequence();
            ReadOnlyMemory<byte> tbs = outer.ReadEncodedValue();
            AsnReader algorithm = outer.ReadSequence();
            string oid = algorithm.ReadObjectIdentifier();
            byte[] signature = outer.ReadBitString(out int unusedBits);
            if (unusedBits != 0) return false;

            switch (oid)
            {
                case "1.2.840.113549.1.1.11":
                    return VerifyRsa(issuer, tbs, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                case "1.2.840.113549.1.1.12":
                    return VerifyRsa(issuer, tbs, signature, HashAlgorithmName.SHA384, RSASignaturePadding.Pkcs1);
                case "1.2.840.113549.1.1.13":
                    return VerifyRsa(issuer, tbs, signature, HashAlgorithmName.SHA512, RSASignaturePadding.Pkcs1);
                case "1.2.840.113549.1.1.10":
                    HashAlgorithmName? pssHash = ReadPssHash(algorithm);
                    return pssHash != null
                        && VerifyRsa(issuer, tbs, signature, pssHash.Value, RSASignaturePadding.Pss);
                case "1.2.840.10045.4.3.2":
                    return VerifyEcdsa(issuer, tbs, signature, HashAlgorithmName.SHA256);
                case "1.2.840.10045.4.3.3":
                    return VerifyEcdsa(issuer, tbs, signature, HashAlgorithmName.SHA384);
                case "1.2.840.10045.4.3.4":
                    return VerifyEcdsa(issuer, tbs, signature, HashAlgorithmName.SHA512);
                default:
                    return false;
            }
        }
        catch (Exception e) when (e is AsnContentException or CryptographicException
            or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool VerifyRsa(X509Certificate2 issuer, ReadOnlyMemory<byte> data,
        byte[] signature, HashAlgorithmName hash, RSASignaturePadding padding)
    {
        using RSA? rsa = issuer.GetRSAPublicKey();
        return rsa != null && rsa.VerifyData(data.Span, signature, hash, padding);
    }

    private static bool VerifyEcdsa(X509Certificate2 issuer, ReadOnlyMemory<byte> data,
        byte[] signature, HashAlgorithmName hash)
    {
        using ECDsa? ecdsa = issuer.GetECDsaPublicKey();
        return ecdsa != null && ecdsa.VerifyData(data.Span, signature, hash,
            DSASignatureFormat.Rfc3279DerSequence);
    }

    // The hash of RSASSA-PSS parameters ([0] hashAlgorithm). The default, SHA-1, is not
    // accepted. RSASignaturePadding.Pss uses a salt as long as the hash, the common profile.
    private static HashAlgorithmName? ReadPssHash(AsnReader algorithm)
    {
        if (!algorithm.HasData) return null;
        AsnReader parameters = algorithm.ReadSequence();
        var hashTag = new Asn1Tag(TagClass.ContextSpecific, 0);
        if (!parameters.HasData || !parameters.PeekTag().HasSameClassAndValue(hashTag)) return null;
        string hashOid = parameters.ReadSequence(hashTag).ReadSequence().ReadObjectIdentifier();
        return hashOid switch
        {
            "2.16.840.1.101.3.4.2.1" => HashAlgorithmName.SHA256,
            "2.16.840.1.101.3.4.2.2" => HashAlgorithmName.SHA384,
            "2.16.840.1.101.3.4.2.3" => HashAlgorithmName.SHA512,
            _ => null
        };
    }

    private static void AddCertificateIfMissing(
        List<X509Certificate2> certificates, X509Certificate2 candidate)
    {
        if (!certificates.Any(existing =>
                existing.RawData.AsSpan().SequenceEqual(candidate.RawData)))
            certificates.Add(candidate);
    }

    public static bool VerifyPinning(HttpRequestMessage request,
        IReadOnlyList<X509Certificate2> chainCertificates)
    {
        if (!_sdkInitialized || _isBypassMode) return true;

        // The service mutator is deliberately NOT consulted here. This method's return value
        // is the TLS trust decision itself, so honouring a "skip pinning" answer would mean
        // accepting the certificate outright. This is a decision of this layer. The
        // hook can only remove pinning, so not asking it is stricter.

        // IdnHost, not Host: for an internationalized domain Host yields the Unicode form
        // while Approov pin sets, the token fetch URL and the same-origin check all use
        // punycode.
        return VerifyPinsForHost(request.RequestUri?.IdnHost ?? "", chainCertificates);
    }

    // Native iOS trust callbacks do not provide the original HttpRequestMessage. Apply
    // pins directly to the authentication challenge host instead.
    internal static bool VerifyPinsForHost(string host,
        IReadOnlyList<X509Certificate2> chainCertificates)
    {
        if (!_sdkInitialized || _isBypassMode) return true;

        // No resolvable host means no pin lookup is possible. Fail closed: the native iOS
        // path rejects this condition before reaching here.
        if (string.IsNullOrEmpty(host)) return false;

        // Pins that cannot be read leave the connection on OS trust: the chain
        // already passed the platform's certificate validation.
        string? pinsJson;
        try { pinsJson = PlatformGetPinsJSON("public-key-sha256"); NotePins(pinsJson); }
        catch (Exception e)
        {
            lock (_pinGenerationLock) _pinReadFailed = true;
            Log(ApproovLogLevel.Error, $"Approov pins for {host} could not be read, "
                + $"connection relies on OS trust: {e.GetType().Name}");
            return true;
        }
        if (pinsJson == null)
        {
            Log(ApproovLogLevel.Error,
                $"Approov pins for {host} could not be read, connection relies on OS trust: no pin set");
            return true;
        }

        HashSet<string> pins;
        try
        {
            using var pinsDoc = System.Text.Json.JsonDocument.Parse(pinsJson);
            var root = pinsDoc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
                throw new System.Text.Json.JsonException("the pin set is not an object");
            // Host not a key of the pin set: this host is not pinned (exact lookup).
            if (!TryGetPinsForHost(root, host, out var pinArray)) return true;
            pins = ReadPins(pinArray);
            // A listed host with no pins of its own uses the managed trust roots under "*".
            if (pins.Count == 0 && root.TryGetProperty("*", out var managedRoots))
                pins = ReadPins(managedRoots);
        }
        catch (System.Text.Json.JsonException e)
        {
            Log(ApproovLogLevel.Error, $"Approov pins for {host} could not be read, "
                + $"connection relies on OS trust: {e.GetType().Name}");
            return true;
        }

        if (pins.Count == 0)
        {
            // no pins and no managed trust roots: OS trust, with one warning per host
            bool first;
            lock (_stateLock) { first = _osTrustWarnedHosts.Add(NormalizeHost(host)); }
            if (first)
                Log(ApproovLogLevel.Warning,
                    $"Approov API domain {host} has no pins and no managed trust roots, connection relies on OS trust");
            return true;
        }

        // Match a pin against the public key of any certificate in the validated chain
        // (leaf, intermediates or root), mirroring the other Approov service libraries.
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        foreach (var certificate in chainCertificates)
        {
            byte[]? certKeyBytes = PlatformExtractPublicKeyBytes(certificate);
            if (certKeyBytes == null) continue; // cannot pin this element; already validated
            string certPinBase64 = Convert.ToBase64String(sha256.ComputeHash(certKeyBytes));
            if (pins.Contains(certPinBase64)) return true;
        }
        return false;
    }

    private static HashSet<string> ReadPins(System.Text.Json.JsonElement element)
    {
        var pins = new HashSet<string>();
        if (element.ValueKind != System.Text.Json.JsonValueKind.Array) return pins;
        foreach (var pin in element.EnumerateArray())
            if (pin.ValueKind == System.Text.Json.JsonValueKind.String && pin.GetString() is { Length: > 0 } s)
                pins.Add(s);
        return pins;
    }

    // Exact lookup, without regard to case and ignoring one trailing dot on both sides. Keys
    // are never patterns, and "*" is never a host.
    private static bool TryGetPinsForHost(System.Text.Json.JsonElement root,
        string host, out System.Text.Json.JsonElement pins)
    {
        string wanted = NormalizeHost(host);
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name == "*") continue;
            if (NormalizeHost(property.Name) == wanted)
            {
                pins = property.Value;
                return true;
            }
        }
        pins = default;
        return false;
    }
}
