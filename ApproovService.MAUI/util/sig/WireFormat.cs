using System.Net.Http;

namespace Approov.Util.Sig;

/// <summary>
/// The transports whose requests differ on the wire. .NET gives each transport the same
/// request, but they write header values, the URL and the method in different ways, and a
/// signature must cover the values the server receives.
/// </summary>
internal enum WireFormat
{
    /// <summary>SocketsHttpHandler.</summary>
    Sockets,
    /// <summary>AndroidMessageHandler, which uses HttpURLConnection.</summary>
    AndroidNative,
    /// <summary>NSUrlSessionHandler, which uses NSURLSession.</summary>
    IosNative
}

internal static class WireFormats
{
    // Set by ApproovMessageHandler on each request it sends.
    internal static readonly HttpRequestOptionsKey<WireFormat> Option = new("Approov.WireFormat");

    internal const WireFormat PlatformDefault =
#if ANDROID
        WireFormat.AndroidNative;
#elif IOS
        WireFormat.IosNative;
#else
        WireFormat.Sockets;
#endif

    /// <summary>The format of a request: the one its handler set, or that of the platform.</summary>
    internal static WireFormat Of(HttpRequestMessage request)
        => request.Options.TryGetValue(Option, out WireFormat format) ? format : PlatformDefault;

    /// <summary>The format of the requests that a terminal handler sends.</summary>
    internal static WireFormat Of(HttpMessageHandler terminal)
        => Of(terminal, PlatformDefault, HttpClientHandlerIsNative);

    /// <summary>
    /// The format of the transport that ApproovMessageHandler builds: AndroidMessageHandler on
    /// Android (HttpClientHandler if UseNativeHttpHandler is off), NSUrlSessionHandler on iOS.
    /// </summary>
    internal static WireFormat OwnTransport
        => PlatformDefault == WireFormat.AndroidNative && !HttpClientHandlerIsNative
            ? WireFormat.Sockets : PlatformDefault;

    private static bool HttpClientHandlerIsNative
        => AppContext.TryGetSwitch("System.Net.Http.UseNativeHttpHandler", out bool native) && native;

    // HttpClientHandler wraps the native handler of the platform only while the build property
    // UseNativeHttpHandler is on, which is the default of an Android or iOS app. A handler of
    // another type gets the format of the platform.
    internal static WireFormat Of(HttpMessageHandler terminal, WireFormat platform, bool httpClientHandlerIsNative)
        => terminal switch
        {
            SocketsHttpHandler => WireFormat.Sockets,
            HttpClientHandler when !httpClientHandlerIsNative => WireFormat.Sockets,
            _ => platform
        };
}
