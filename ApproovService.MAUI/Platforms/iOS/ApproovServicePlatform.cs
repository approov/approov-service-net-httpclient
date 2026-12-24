using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Approov;

using ApproovNative = global::ApproovSDK.Approov;

public static partial class ApproovService
{
    private static partial bool PlatformInitializeSdk(string config, string? comment)
    {
        // Match the React Native service: the supplied configuration is the complete
        // initial configuration and SDK-managed updates are enabled automatically.
        bool ok = ApproovNative.Initialize(config, "auto", comment, out var err);
        if (err != null)
            throw new InitializationFailureException(
                $"Approov SDK init error: {err.LocalizedDescription}", new Foundation.NSErrorException(err));
        // ok == false with no error means the SDK is already initialized
        return ok;
    }

    private static partial void PlatformSetUserProperty(string property)
        => ApproovNative.SetUserProperty(property);

    private static partial IApproovTokenFetchResult PlatformFetchApproovTokenAndWait(string url)
        => new iOSTokenFetchResult(ApproovNative.FetchApproovTokenAndWait(url));

    private static partial IApproovTokenFetchResult PlatformFetchSecureStringAndWait(string key, string? newDef)
        => new iOSTokenFetchResult(ApproovNative.FetchSecureStringAndWait(key, newDef));

    private static partial IApproovTokenFetchResult PlatformFetchCustomJWTAndWait(string payload)
        => new iOSTokenFetchResult(ApproovNative.FetchCustomJWTAndWait(payload));

    private static partial void PlatformSetDataHashInToken(string data)
        => ApproovNative.SetDataHashInToken(data);

    private static partial void PlatformSetDevKey(string devKey)
        => ApproovNative.SetDevKey(devKey);

    private static partial void PlatformSetInstallAttrsInToken(string attrs)
        => ApproovNative.SetInstallAttrsInToken(attrs);

    private static partial long PlatformGetServerAdjustedCurrentTimeMS()
        => ApproovNative.GetServerAdjustedCurrentTimeMS();

    private static partial string? PlatformGetDeviceID()
        => ApproovNative.DeviceID();

    private static partial string? PlatformGetAccountMessageSignature(string message)
        => ApproovNative.GetAccountMessageSignature(message);

    private static partial string? PlatformGetInstallMessageSignature(string message)
        => ApproovNative.GetInstallMessageSignature(message);

    private static partial string? PlatformGetPinsJSON(string pinType)
        => ApproovNative.GetPinsJSON(pinType);

    private static partial string? PlatformFetchConfig()
        => ApproovNative.FetchConfig();

    private static partial byte[]? PlatformExtractPublicKeyBytes(X509Certificate2 cert)
    {
        try
        {
            using var rsa = cert.GetRSAPublicKey();
            if (rsa != null) return rsa.ExportSubjectPublicKeyInfo();
            using var ecdsa = cert.GetECDsaPublicKey();
            if (ecdsa != null) return ecdsa.ExportSubjectPublicKeyInfo();
            return null;
        }
        catch (Exception ex)
        {
            Log(ApproovLogLevel.Error, $"PlatformExtractPublicKeyBytes (iOS): {ex.Message}");
            return null;
        }
    }

    // Console.WriteLine reaches the device log on iOS and, unlike Debug.WriteLine, is not
    // compiled out of release builds.
    // the certificate callbacks on iOS get the validated chain
    private static partial IReadOnlyList<X509Certificate2>? PlatformValidatedChain(
        string host, IReadOnlyList<X509Certificate2> sent) => null;

    private static partial void PlatformLog(ApproovLogLevel level, string message)
        => Console.WriteLine($"[ApproovService] [{level}] {message}");

    // iOS has no system property that support can set without a rebuild
    private static partial bool PlatformIsDebugLoggingForced() => false;
}

internal sealed class iOSTokenFetchResult : IApproovTokenFetchResult
{
    private readonly ApproovSDK.ApproovTokenFetchResult _r;
    internal iOSTokenFetchResult(ApproovSDK.ApproovTokenFetchResult r) => _r = r;

    public ApproovTokenFetchStatus Status => _r.Status() switch
    {
        ApproovSDK.ApproovTokenFetchStatus.Success => ApproovTokenFetchStatus.Success,
        ApproovSDK.ApproovTokenFetchStatus.NoNetwork => ApproovTokenFetchStatus.NoNetwork,
        ApproovSDK.ApproovTokenFetchStatus.MitmDetected => ApproovTokenFetchStatus.MitmDetected,
        ApproovSDK.ApproovTokenFetchStatus.PoorNetwork => ApproovTokenFetchStatus.PoorNetwork,
        ApproovSDK.ApproovTokenFetchStatus.NoApproovService => ApproovTokenFetchStatus.NoApproovService,
        ApproovSDK.ApproovTokenFetchStatus.UnknownUrl => ApproovTokenFetchStatus.UnknownUrl,
        ApproovSDK.ApproovTokenFetchStatus.UnprotectedUrl => ApproovTokenFetchStatus.UnprotectedUrl,
        ApproovSDK.ApproovTokenFetchStatus.Rejected => ApproovTokenFetchStatus.Rejected,
        ApproovSDK.ApproovTokenFetchStatus.Disabled => ApproovTokenFetchStatus.Disabled,
        ApproovSDK.ApproovTokenFetchStatus.UnknownKey => ApproovTokenFetchStatus.UnknownKey,
        ApproovSDK.ApproovTokenFetchStatus.BadPayload => ApproovTokenFetchStatus.BadPayload,
        ApproovSDK.ApproovTokenFetchStatus.BadUrl => ApproovTokenFetchStatus.BadUrl,
        ApproovSDK.ApproovTokenFetchStatus.NotInitialized => ApproovTokenFetchStatus.NotInitialized,
        ApproovSDK.ApproovTokenFetchStatus.BadKey => ApproovTokenFetchStatus.BadKey,
        // an unknown status is a failure, so it never passes for a proceed status
        _ => ApproovTokenFetchStatus.InternalError
    };
    public string Token => _r.Token() ?? "";
    public string? SecureString => _r.SecureString();
    public string ARC => _r.ARC() ?? "";
    public string RejectionReasons => _r.RejectionReasons() ?? "";
    public bool IsConfigChanged => _r.IsConfigChanged();
    public bool IsForceApplyPins => _r.IsForceApplyPins();
    public string LoggableToken => _r.LoggableToken() ?? "";
    public string? TraceID => _r.TraceID();
}
