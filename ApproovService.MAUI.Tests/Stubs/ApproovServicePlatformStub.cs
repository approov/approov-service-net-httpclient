// ApproovService.MAUI.Tests/Stubs/ApproovServicePlatformStub.cs
using System.Security.Cryptography.X509Certificates;
using System.Collections.Concurrent;
using Approov.Tests;

namespace Approov;

public static partial class ApproovService
{
    // Token fetch stub controls (pre-existing)
    internal static StubTokenFetchResult? NextFetchResult = null;
    internal static int FetchCallCount = 0;
    internal static string? LastFetchUrl = null;
    internal static ConcurrentQueue<string> FetchedUrls = new();
    internal static ConcurrentQueue<StubTokenFetchResult> FetchResults = new();
    // When set, the next platform token fetch throws this exception (one-shot).
    internal static Exception? NextFetchException = null;

    // New: SDK init tracking
    internal static int InitCallCount = 0;
    internal static bool NextInitShouldThrow = false;
    internal static bool NextInitReturnsFalse = false;
    internal static string? LastInitComment = null;
    internal static bool LastInitCommentWasNull = false;

    // New: user-property tracking (for telemetry tests)
    internal static string? LastUserProperty = null;
    internal static bool UserPropertyShouldThrow = false;

    // New: data-hash tracking (for binding header tests)
    internal static int SetDataHashCallCount = 0;
    internal static string? LastDataHashValue = null;
    internal static bool BlockTokenFetch = false;
    internal static ManualResetEventSlim TokenFetchStarted = new(false);
    internal static ManualResetEventSlim ReleaseTokenFetch = new(false);

    // New: secure-string result override (for substitution edge-case tests)
    internal static StubTokenFetchResult? NextSecureStringResult = null;
    // When set, answers every secure string fetch (after NextSecureStringResult).
    internal static Func<string, StubTokenFetchResult>? SecureStringResultFor = null;
    internal static int SecureStringCallCount = 0;
    internal static string? LastSecureStringKey = null;
    internal static string? LastSecureStringNewDef = null;

    // New: custom JWT call tracking (for bypass guard tests)
    internal static int CustomJWTCallCount = 0;
    internal static StubTokenFetchResult? NextCustomJWTResult = null;
    internal static string? LastCustomJWTPayload = null;

    // New: SDK helper call tracking
    internal static int DevKeyCallCount = 0;
    internal static string? LastDevKey = null;
    internal static int AccountSignatureCallCount = 0;
    internal static int InstallSignatureCallCount = 0;
    internal static string? AccountSignatureResult = null;
    internal static string? InstallSignatureResult = null;
    internal static Exception? AccountSignatureException = null;
    internal static Exception? InstallSignatureException = null;
    internal static string? LastAccountSignatureMessage = null;
    internal static string? LastInstallSignatureMessage = null;
    internal static string? FetchConfigResult = null;
    internal static int FetchConfigCallCount = 0;

    // 3.7: install attributes, server time and forced debug logging
    internal static string? LastInstallAttrs = null;
    internal static Exception? InstallAttrsException = null;
    internal static long? ServerAdjustedTimeMS = null;
    internal static Exception? ServerAdjustedTimeException = null;
    internal static bool DebugLoggingForced = false;

    // New: pinning controls
    internal static string? PinsJson = null;
    internal static Exception? PinsException = null;
    internal static string? LastPinType = null;
    internal static int PinsCallCount = 0;
    internal static byte[]? PublicKeyBytes = null;
    // When true, public-key extraction fails for every certificate (cannot pin it).
    internal static bool ExtractReturnsNull = false;
    // Answers the platform validation of the certificates that a server sent.
    internal static Func<string, IReadOnlyList<X509Certificate2>, IReadOnlyList<X509Certificate2>?>? ValidatedChainFor = null;
    // Thrown by the direct SDK calls that have no exception of their own.
    internal static Exception? DirectCallException = null;

    private static partial IReadOnlyList<X509Certificate2>? PlatformValidatedChain(
        string host, IReadOnlyList<X509Certificate2> sent) => ValidatedChainFor?.Invoke(host, sent);

    // Captures everything written through ApproovService.Log so tests can assert that a
    // fail-open path is actually reported rather than proceeding silently.
    internal static ConcurrentQueue<string> LogLines = new();

    private static partial void PlatformLog(ApproovLogLevel level, string message)
        => LogLines.Enqueue($"[{level}] {message}");

    internal static void ResetPlatformStub()
    {
        LogLines = new();
        NextFetchResult = null;
        FetchCallCount = 0;
        LastFetchUrl = null;
        FetchedUrls = new();
        FetchResults = new();
        NextFetchException = null;
        InitCallCount = 0;
        NextInitShouldThrow = false;
        NextInitReturnsFalse = false;
        LastInitComment = null;
        LastInitCommentWasNull = false;
        LastUserProperty = null;
        UserPropertyShouldThrow = false;
        SecureStringResultFor = null;
        InstallAttrsException = null;
        SetDataHashCallCount = 0;
        LastDataHashValue = null;
        BlockTokenFetch = false;
        TokenFetchStarted.Reset();
        ReleaseTokenFetch.Set();
        NextSecureStringResult = null;
        SecureStringCallCount = 0;
        LastSecureStringKey = null;
        LastSecureStringNewDef = null;
        CustomJWTCallCount = 0;
        NextCustomJWTResult = null;
        LastCustomJWTPayload = null;
        DevKeyCallCount = 0;
        LastDevKey = null;
        AccountSignatureCallCount = 0;
        InstallSignatureCallCount = 0;
        AccountSignatureResult = null;
        InstallSignatureResult = null;
        AccountSignatureException = null;
        InstallSignatureException = null;
        LastAccountSignatureMessage = null;
        LastInstallSignatureMessage = null;
        FetchConfigResult = null;
        FetchConfigCallCount = 0;
        PinsJson = null;
        PinsException = null;
        LastPinType = null;
        PinsCallCount = 0;
        PublicKeyBytes = null;
        ExtractReturnsNull = false;
        ValidatedChainFor = null;
        DirectCallException = null;
        LastInstallAttrs = null;
        ServerAdjustedTimeMS = null;
        ServerAdjustedTimeException = null;
        DebugLoggingForced = false;
    }

    // Makes hosts Approov API domains (keys of the SDK pin set) with no pins of their own.
    // A token fetch failure is decided by the mutator only for a listed host.
    internal static void ListHosts(params string[] hosts)
        => PinsJson = "{" + string.Join(",", hosts.Select(h => $"\"{h}\":[]")) + "}";

    private static partial void PlatformSetInstallAttrsInToken(string attrs)
    {
        if (InstallAttrsException != null) throw InstallAttrsException;
        LastInstallAttrs = attrs;
    }

    private static partial long PlatformGetServerAdjustedCurrentTimeMS()
    {
        if (ServerAdjustedTimeException != null) throw ServerAdjustedTimeException;
        return ServerAdjustedTimeMS ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    private static partial bool PlatformIsDebugLoggingForced() => DebugLoggingForced;

    private static partial bool PlatformInitializeSdk(string config, string? comment)
    {
        InitCallCount++;
        LastInitComment = comment;
        LastInitCommentWasNull = comment == null;
        if (NextInitShouldThrow)
        {
            NextInitShouldThrow = false;
            throw new Exception("Stub: PlatformInitializeSdk forced failure");
        }
        if (NextInitReturnsFalse)
        {
            NextInitReturnsFalse = false;
            return false;
        }
        return true;
    }

    private static partial void PlatformSetUserProperty(string property)
    {
        if (UserPropertyShouldThrow) throw new InvalidOperationException("stub setUserProperty failure");
        LastUserProperty = property;
    }

    private static partial IApproovTokenFetchResult PlatformFetchApproovTokenAndWait(string url)
    {
        FetchCallCount++;
        LastFetchUrl = url;
        FetchedUrls.Enqueue(url);
        TokenFetchStarted.Set();
        if (BlockTokenFetch) ReleaseTokenFetch.Wait();
        if (NextFetchException != null) { var e = NextFetchException; NextFetchException = null; throw e; }
        if (FetchResults.TryDequeue(out var queuedResult)) return queuedResult;
        if (NextFetchResult != null) { var r = NextFetchResult; NextFetchResult = null; return r; }
        return new StubTokenFetchResult { Status = ApproovTokenFetchStatus.Success, Token = "stub-token" };
    }

    private static partial IApproovTokenFetchResult PlatformFetchSecureStringAndWait(string key, string? newDef)
    {
        SecureStringCallCount++;
        LastSecureStringKey = key;
        LastSecureStringNewDef = newDef;
        if (NextSecureStringResult != null) { var r = NextSecureStringResult; NextSecureStringResult = null; return r; }
        if (SecureStringResultFor != null) return SecureStringResultFor(key);
        return new StubTokenFetchResult { Status = ApproovTokenFetchStatus.Success, SecureString = "stub-secret" };
    }

    private static partial IApproovTokenFetchResult PlatformFetchCustomJWTAndWait(string payload)
    {
        CustomJWTCallCount++;
        LastCustomJWTPayload = payload;
        if (NextCustomJWTResult != null) { var r = NextCustomJWTResult; NextCustomJWTResult = null; return r; }
        return new StubTokenFetchResult { Status = ApproovTokenFetchStatus.Success, Token = "stub-jwt" };
    }

    private static partial void PlatformSetDataHashInToken(string data)
    {
        if (DirectCallException != null) throw DirectCallException;
        SetDataHashCallCount++;
        LastDataHashValue = data;
    }

    private static partial void PlatformSetDevKey(string devKey)
    {
        if (DirectCallException != null) throw DirectCallException;
        DevKeyCallCount++;
        LastDevKey = devKey;
    }

    private static partial string? PlatformGetDeviceID()
        => DirectCallException != null ? throw DirectCallException : "test-device-id";

    private static partial string? PlatformGetAccountMessageSignature(string message)
    {
        AccountSignatureCallCount++;
        LastAccountSignatureMessage = message;
        if (AccountSignatureException != null)
        {
            var exception = AccountSignatureException;
            AccountSignatureException = null;
            throw exception;
        }
        return AccountSignatureResult;
    }

    private static partial string? PlatformGetInstallMessageSignature(string message)
    {
        InstallSignatureCallCount++;
        LastInstallSignatureMessage = message;
        if (InstallSignatureException != null)
        {
            var exception = InstallSignatureException;
            InstallSignatureException = null;
            throw exception;
        }
        return InstallSignatureResult;
    }

    private static partial string? PlatformGetPinsJSON(string pinType)
    {
        PinsCallCount++;
        LastPinType = pinType;
        if (PinsException != null) throw PinsException;
        return PinsJson;
    }

    private static partial string? PlatformFetchConfig()
    {
        if (DirectCallException != null) throw DirectCallException;
        FetchConfigCallCount++;
        return FetchConfigResult;
    }

    // When PublicKeyBytes is set, return it for every certificate (single-cert tests).
    // Otherwise return the certificate's real DER SubjectPublicKeyInfo, matching the
    // native platforms (Java publicKey.GetEncoded() / RSA|ECDsa.ExportSubjectPublicKeyInfo),
    // so distinct chain elements yield distinct pins.
    private static partial byte[]? PlatformExtractPublicKeyBytes(X509Certificate2 cert)
        => ExtractReturnsNull ? null : (PublicKeyBytes ?? cert.PublicKey.ExportSubjectPublicKeyInfo());
}
