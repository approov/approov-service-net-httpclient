// ApproovService.MAUI/Platforms/Android/ApproovServicePlatform.cs
using System.Security.Cryptography.X509Certificates;
using Android.Runtime;
using Com.Criticalblue.Approovsdk;
using Java.Security.Cert;

namespace Approov;

public static partial class ApproovService
{
    private static partial bool PlatformInitializeSdk(string config, string? comment)
    {
        var context = Android.App.Application.Context;
        try
        {
            // false means the SDK is already initialized, which is not a failure
            return global::Com.Criticalblue.Approovsdk.Approov.Initialize(
                context, config, "auto", comment);
        }
        catch (Java.Lang.Exception ex)
        {
            throw new InitializationFailureException(
                $"Approov SDK initialization failed: {ex.Message}", ex);
        }
    }

    private static partial void PlatformSetUserProperty(string property)
        => global::Com.Criticalblue.Approovsdk.Approov.SetUserProperty(property);

    private static partial IApproovTokenFetchResult PlatformFetchApproovTokenAndWait(string url)
        => RequireTokenFetchResult(
            global::Com.Criticalblue.Approovsdk.Approov.FetchApproovTokenAndWait(url),
            "fetching an Approov token");

    private static partial IApproovTokenFetchResult PlatformFetchSecureStringAndWait(string key, string? newDef)
        => RequireTokenFetchResult(
            global::Com.Criticalblue.Approovsdk.Approov.FetchSecureStringAndWait(key, newDef),
            "fetching a secure string");

    private static partial IApproovTokenFetchResult PlatformFetchCustomJWTAndWait(string payload)
        => RequireTokenFetchResult(
            global::Com.Criticalblue.Approovsdk.Approov.FetchCustomJWTAndWait(payload),
            "fetching a custom JWT");

    private static AndroidTokenFetchResult RequireTokenFetchResult(
        global::Com.Criticalblue.Approovsdk.Approov.TokenFetchResult? result,
        string operation)
        => result == null
            ? throw new PermanentException($"Approov SDK returned no result while {operation}")
            : new AndroidTokenFetchResult(result);

    private static partial void PlatformSetDataHashInToken(string data)
        => global::Com.Criticalblue.Approovsdk.Approov.SetDataHashInToken(data);

    private static partial void PlatformSetDevKey(string devKey)
        => global::Com.Criticalblue.Approovsdk.Approov.SetDevKey(devKey);

    private static partial void PlatformSetInstallAttrsInToken(string attrs)
        => global::Com.Criticalblue.Approovsdk.Approov.SetInstallAttrsInToken(attrs);

    private static partial long PlatformGetServerAdjustedCurrentTimeMS()
        => global::Com.Criticalblue.Approovsdk.Approov.ServerAdjustedCurrentTimeMS;

    private static partial string? PlatformGetDeviceID()
        => global::Com.Criticalblue.Approovsdk.Approov.DeviceID;

    private static partial string? PlatformGetAccountMessageSignature(string message)
        => global::Com.Criticalblue.Approovsdk.Approov.GetAccountMessageSignature(message);

    private static partial string? PlatformGetInstallMessageSignature(string message)
        => global::Com.Criticalblue.Approovsdk.Approov.GetInstallMessageSignature(message);

    private static partial string? PlatformGetPinsJSON(string pinType)
        => global::Com.Criticalblue.Approovsdk.Approov.GetPinsJSON(pinType);

    private static partial string? PlatformFetchConfig()
        => global::Com.Criticalblue.Approovsdk.Approov.FetchConfig();

    /// <summary>The certificate validation of the platform, with its network security configuration.</summary>
    internal static Javax.Net.Ssl.IX509TrustManager PlatformTrustManager()
    {
        var factory = Javax.Net.Ssl.TrustManagerFactory.GetInstance(
                Javax.Net.Ssl.TrustManagerFactory.DefaultAlgorithm)
            ?? throw new InvalidOperationException("The platform has no TrustManagerFactory");
        factory.Init((Java.Security.KeyStore?)null);
        // On API 23 the platform trust manager does not match the interface with a C# cast.
        return factory.GetTrustManagers()?.FirstOrDefault()?.JavaCast<Javax.Net.Ssl.IX509TrustManager>()
            ?? throw new InvalidOperationException("The platform has no X509TrustManager");
    }

    private static partial IReadOnlyList<X509Certificate2>? PlatformValidatedChain(
        string host, IReadOnlyList<X509Certificate2> sent)
    {
        try
        {
            var factory = CertificateFactory.GetInstance("X.509")!;
            var chain = sent.Select(certificate => (Java.Security.Cert.X509Certificate)
                factory.GenerateCertificate(new System.IO.MemoryStream(certificate.RawData))!).ToArray();
            return new Android.Net.Http.X509TrustManagerExtensions(PlatformTrustManager())
                .CheckServerTrusted(chain, "GENERIC", host)!
                .Select(certificate => X509CertificateLoader.LoadCertificate(certificate.GetEncoded()!)).ToList();
        }
        catch (Exception e)
        {
            // for example, a handler with its own trusted certificates
            Log(ApproovLogLevel.Debug, $"No validated chain for {host}, "
                + $"pins checked against the certificates of the server: {e.GetType().Name}");
            return null;
        }
    }

    private static partial byte[]? PlatformExtractPublicKeyBytes(X509Certificate2 cert)
    {
        try
        {
            var cf = CertificateFactory.GetInstance("X.509")!;
            using var ms = new System.IO.MemoryStream(cert.RawData);
            var jc = cf.GenerateCertificate(ms) as Java.Security.Cert.X509Certificate;
            return jc?.PublicKey?.GetEncoded();
        }
        catch (Exception ex)
        {
            Log(ApproovLogLevel.Error, $"PlatformExtractPublicKeyBytes (Android): {ex.Message}");
            return null;
        }
    }

    private const string LogTag = "ApproovService";

    // Routed to logcat so the messages survive a release build and are visible with
    // `adb logcat -s ApproovService`.
    private static partial void PlatformLog(ApproovLogLevel level, string message)
    {
        const string tag = LogTag;
        switch (level)
        {
            case ApproovLogLevel.Error: Android.Util.Log.Error(tag, message); break;
            case ApproovLogLevel.Warning: Android.Util.Log.Warn(tag, message); break;
            case ApproovLogLevel.Info: Android.Util.Log.Info(tag, message); break;
            default: Android.Util.Log.Debug(tag, message); break;
        }
    }

    // `adb shell setprop log.tag.ApproovService DEBUG` raises the level to debug without a
    // rebuild
    private static partial bool PlatformIsDebugLoggingForced()
    {
        try { return Android.Util.Log.IsLoggable(LogTag, Android.Util.LogPriority.Debug); }
        catch (Exception) { return false; }
    }
}

internal sealed class AndroidTokenFetchResult : IApproovTokenFetchResult
{
    private readonly global::Com.Criticalblue.Approovsdk.Approov.TokenFetchResult _r;
    internal AndroidTokenFetchResult(global::Com.Criticalblue.Approovsdk.Approov.TokenFetchResult r) => _r = r;

    public ApproovTokenFetchStatus Status => _r.Status?.Name() switch
    {
        "SUCCESS" => ApproovTokenFetchStatus.Success,
        "NO_NETWORK" => ApproovTokenFetchStatus.NoNetwork,
        "MITM_DETECTED" => ApproovTokenFetchStatus.MitmDetected,
        "POOR_NETWORK" => ApproovTokenFetchStatus.PoorNetwork,
        "DISABLED" => ApproovTokenFetchStatus.Disabled,
        "UNKNOWN_KEY" => ApproovTokenFetchStatus.UnknownKey,
        "REJECTED" => ApproovTokenFetchStatus.Rejected,
        "UNKNOWN_URL" => ApproovTokenFetchStatus.UnknownUrl,
        "UNPROTECTED_URL" => ApproovTokenFetchStatus.UnprotectedUrl,
        "NO_APPROOV_SERVICE" => ApproovTokenFetchStatus.NoApproovService,
        "BAD_PAYLOAD" => ApproovTokenFetchStatus.BadPayload,
        "BAD_URL" => ApproovTokenFetchStatus.BadUrl,
        "BAD_KEY" => ApproovTokenFetchStatus.BadKey,
        "NOT_INITIALIZED" => ApproovTokenFetchStatus.NotInitialized,
        "NO_NETWORK_PERMISSION" => ApproovTokenFetchStatus.NoNetworkPermission,
        "MISSING_LIB_DEPENDENCY" => ApproovTokenFetchStatus.MissingLibDependency,
        _ => ApproovTokenFetchStatus.InternalError
    };
    public string Token => _r.Token ?? "";
    public string? SecureString => _r.SecureString;
    public string ARC => _r.ARC ?? "";
    public string RejectionReasons => _r.RejectionReasons ?? "";
    public bool IsConfigChanged => _r.IsConfigChanged;
    public bool IsForceApplyPins => _r.IsForceApplyPins;
    public string LoggableToken => _r.LoggableToken ?? "";
    public string? TraceID => _r.TraceID;
}
