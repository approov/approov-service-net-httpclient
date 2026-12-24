using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Approov.Util.Sig;

namespace Approov;

public class ApproovMessageHandler : DelegatingHandler
{
    private const int MaximumAutomaticRedirects = 50;

    // True when this handler built its transport and can replace it when the pins change.
    private readonly bool _ownsTransport;
    // The pin generation of the last request through a caller-supplied transport, or -1.
    private long _callerTransportPinGeneration = -1;

    public ApproovMessageHandler() : this(CreatePlatformHandler) { }

    // The transport is made by the factory, and made again when the Approov pins change.
    internal ApproovMessageHandler(Func<HttpMessageHandler> transportFactory)
        : base(new PinGenerationTransport(transportFactory))
    {
        _ownsTransport = true;
    }

    public ApproovMessageHandler(HttpMessageHandler inner)
        : base(EnsurePinningOnTerminal(DisableInnerAutomaticRedirects(inner))) { }

    // Explicit escape hatch for custom terminal handlers whose redirect behavior cannot
    // be inspected. Callers must only set this to true after disabling redirects on the
    // entire inner chain, so every target re-enters the Approov pipeline. The flag
    // acknowledges the redirect requirement only: pinning is still installed here for every
    // terminal handler type that exposes a certificate callback, and its absence is logged
    // at error level for types that do not.
    public ApproovMessageHandler(HttpMessageHandler inner,
        bool automaticRedirectsAlreadyDisabled)
        : base(automaticRedirectsAlreadyDisabled
            ? EnsurePinningOnTerminal(inner)
            : throw new ArgumentException(
                "The inner handler must have automatic redirects disabled", nameof(inner)))
    { }

    // DelegatingHandler.Send forwards straight to the inner handler. Inheriting it would let
    // any synchronous caller (HttpClient.Send, added in .NET 5) reach the network with no
    // Approov token, no message signature and no secure-string substitution, so placeholder
    // values would be transmitted verbatim while the connection is still pinned: a silent
    // bypass. Supporting it properly would require a second copy of the redirect loop and
    // would block the caller's thread on attestation, so this fails loudly instead.
    protected override HttpResponseMessage Send(
        HttpRequestMessage request, CancellationToken cancellationToken)
        => throw new NotSupportedException(
            "ApproovMessageHandler does not support synchronous HttpClient.Send. Use the "
            + "asynchronous API (SendAsync, GetAsync, PostAsync) so the request receives its "
            + "Approov token, secure string substitutions and message signature.");

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!_ownsTransport) WarnIfCallerTransportHasOldPins();
        HttpRequestMessage currentRequest = request;
        HttpRequestMessage? ownedRedirectRequest = null;
        try
        {
            for (int redirectCount = 0; ; redirectCount++)
            {
                var sent = await SendOnceWithApproovAsync(
                    currentRequest, cancellationToken).ConfigureAwait(false);
                HttpResponseMessage response = sent.Response;

                if (redirectCount >= MaximumAutomaticRedirects
                    || !TryGetRedirectUri(response, sent.Request, out Uri redirectUri))
                    return response;

                HttpRequestMessage redirectedRequest;
                try
                {
                    redirectedRequest = await CreateRedirectRequestAsync(
                        sent.Request, redirectUri, response.StatusCode,
                        cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    response.Dispose();
                    throw;
                }

                // Intermediate responses are transport details, just as with the native
                // automatic redirect handlers. The next request re-enters the full Approov
                // token/substitution/signing flow for its effective URI.
                response.Dispose();
                ownedRedirectRequest?.Dispose();
                ownedRedirectRequest = redirectedRequest;
                currentRequest = redirectedRequest;
            }
        }
        catch
        {
            // Intermediate generated requests are owned by this handler. The final
            // generated request remains alive through response.RequestMessage so callers
            // can inspect it for the response lifetime.
            ownedRedirectRequest?.Dispose();
            throw;
        }
    }

    private async Task<SentRequest> SendOnceWithApproovAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // the signature covers the values as this transport writes them
        request.Options.Set(WireFormats.Option, _ownsTransport
            ? WireFormats.OwnTransport : WireFormats.Of(TerminalHandlerOf(InnerHandler!)));

        // The token fetch can block for the time of a network request, so it does not run on the
        // caller's thread, which can be the UI thread of the app. A token that is already
        // cancelled stops the step before it starts. A step that has started is always awaited,
        // because it changes the request.
        var update = await Task.Run(
            () => ApproovService.UpdateRequestWithApproov(request), cancellationToken)
            .ConfigureAwait(false);

        switch (update.Decision)
        {
            case ApproovFetchDecision.ShouldIgnore:
            case ApproovFetchDecision.ShouldProceed:
            {
                HttpRequestMessage updatedRequest = update.Request!;
                HttpResponseMessage response = await base.SendAsync(
                    updatedRequest, cancellationToken).ConfigureAwait(false);
                response.RequestMessage ??= updatedRequest;
                return new SentRequest(response, updatedRequest);
            }

            case ApproovFetchDecision.ShouldRetry:
                if (update.Error != null) throw update.Error;
                throw new NetworkingErrorException(
                    update.SdkMessage ?? "Approov request should be retried");

            case ApproovFetchDecision.ShouldFail:
            default:
                if (update.Error != null) throw update.Error;
                throw new ApproovException(update.SdkMessage ?? "Approov request rejected");
        }
    }

    private static bool TryGetRedirectUri(HttpResponseMessage response,
        HttpRequestMessage request, out Uri redirectUri)
    {
        redirectUri = null!;
        int status = (int)response.StatusCode;
        if (status is not (301 or 302 or 303 or 307 or 308)
            || response.Headers.Location == null
            || request.RequestUri == null)
            return false;

        redirectUri = response.Headers.Location.IsAbsoluteUri
            ? response.Headers.Location
            : new Uri(request.RequestUri, response.Headers.Location);
        if (redirectUri.Scheme != Uri.UriSchemeHttp
            && redirectUri.Scheme != Uri.UriSchemeHttps)
            return false;

        // Match HttpClient's secure default: never automatically downgrade HTTPS.
        if (request.RequestUri.Scheme == Uri.UriSchemeHttps
            && redirectUri.Scheme == Uri.UriSchemeHttp)
            return false;
        return true;
    }

    private static async Task<HttpRequestMessage> CreateRedirectRequestAsync(
        HttpRequestMessage previous, Uri redirectUri, HttpStatusCode statusCode,
        CancellationToken cancellationToken)
    {
        bool rewriteToGet = (statusCode == HttpStatusCode.SeeOther
                && previous.Method != HttpMethod.Head)
            || ((statusCode == HttpStatusCode.MovedPermanently
                    || statusCode == HttpStatusCode.Found)
                && previous.Method == HttpMethod.Post);
        HttpMethod method = rewriteToGet ? HttpMethod.Get : previous.Method;
        bool sameOrigin = previous.RequestUri != null
            && IsSameOrigin(previous.RequestUri, redirectUri);

        // The target URL is left exactly as the server sent it: the layer never
        // rewrites it, and its query is the server's, so no value in it is looked up.
        var redirected = new HttpRequestMessage(method, redirectUri)
        {
            Version = previous.Version,
            VersionPolicy = previous.VersionPolicy
        };
        foreach (var option in previous.Options)
            redirected.Options.Set(
                new HttpRequestOptionsKey<object?>(option.Key), option.Value);
        redirected.Options.Set(ApproovService.ServerQueryOption, true);

        // The protection record of the previous hop travels in the options, so the Approov
        // pipeline strips what it added (the token and trace headers, the signatures and each
        // substituted value, restored to the app's placeholder) and then protects the target
        // as a new request. The signature headers are removed here as well, as before.
        string tokenHeader = ApproovService.GetTokenHeader();
        string? traceHeader = ApproovService.GetTraceIDHeader();
        var strippedHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            tokenHeader,
            "Signature",
            "Signature-Input",
            "Signature-Base-Digest",
            "Host"
        };
        if (traceHeader != null) strippedHeaders.Add(traceHeader);
        if (rewriteToGet)
        {
            strippedHeaders.Add("Transfer-Encoding");
            strippedHeaders.Add("Expect");
        }
        if (!sameOrigin)
        {
            // The layer follows redirects in place of the framework, so it drops what the
            // framework drops: .NET 9 SocketsHttpHandler drops Authorization on a cross-origin
            // redirect and keeps Cookie and the app's other headers. The binding
            // header stays too, and binds the target's token. The app's secure string placeholders stay, and are substituted
            // only if the target is a protected channel.
            strippedHeaders.Add("Authorization");
            strippedHeaders.Add("Proxy-Authorization");
        }

        foreach (var header in previous.Headers)
            if (!strippedHeaders.Contains(header.Key))
                redirected.Headers.TryAddWithoutValidation(header.Key, header.Value);

        if (!rewriteToGet && previous.Content != null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // ByteArrayContent and its framework subclasses (StringContent and
            // FormUrlEncodedContent) remain repeatable after transport. Do not eagerly
            // buffer arbitrary known-length content: that would turn large uploads into
            // unbounded memory use merely because redirects are enabled.
            if (previous.Content is not ByteArrayContent)
                throw new HttpRequestException(
                    "The redirected request body is not replayable");

            byte[] body;
            try
            {
                body = await previous.Content.ReadAsByteArrayAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new HttpRequestException(
                    "The redirected request body could not be replayed", ex);
            }

            var content = new ByteArrayContent(body);
            foreach (var header in previous.Content.Headers)
                if (!header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    && !header.Key.Equals("Content-Digest", StringComparison.OrdinalIgnoreCase))
                    content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            redirected.Content = content;
        }

        return redirected;
    }

    private static bool IsSameOrigin(Uri first, Uri second)
        => string.Equals(first.Scheme, second.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(first.IdnHost, second.IdnHost,
                StringComparison.OrdinalIgnoreCase)
            && first.Port == second.Port;

    private sealed record SentRequest(HttpResponseMessage Response,
        HttpRequestMessage Request);

    // A caller-supplied transport cannot be made again, so its pooled connections stay in
    // use after the pins change. The layer cannot see which connection a request uses, so it
    // logs the condition once for each change.
    private void WarnIfCallerTransportHasOldPins()
    {
        long generation = ApproovService.PinGeneration;
        long previous = Interlocked.Exchange(ref _callerTransportPinGeneration, generation);
        if (previous != -1 && previous != generation)
            ApproovService.Log(ApproovLogLevel.Warning,
                "Approov pins changed: a caller-supplied handler keeps the connections it "
                + "has open, and they were checked against the old pins. Use the "
                + "parameterless ApproovMessageHandler, or set a PooledConnectionLifetime "
                + "on the handler.");
    }

    /// <summary>
    /// The transport the layer builds for itself. When the pin generation changes, new
    /// requests go to a new transport, so that a pooled connection checked against the old
    /// pins is not used again. A replaced transport is kept until this handler is disposed:
    /// a request on it can still be reading its response, and its idle connections close at
    /// its idle timeout. Pin changes are rare, so few transports are kept. Each new transport
    /// gets the cookie container of the first one, so that a pin change keeps the cookies.
    /// The iOS handler uses the cookie storage of the system, so it needs no container.
    /// </summary>
    private sealed class PinGenerationTransport : HttpMessageHandler
    {
        private readonly Func<HttpMessageHandler> _factory;
        private readonly object _lock = new();
        private readonly List<HttpMessageInvoker> _replaced = new();
        private HttpMessageInvoker? _current;
        private System.Net.CookieContainer? _cookies;
        private long _generation;
        private bool _disposed;

        internal PinGenerationTransport(Func<HttpMessageHandler> factory) => _factory = factory;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Current().SendAsync(request, cancellationToken);

        private HttpMessageInvoker Current()
        {
            long generation = ApproovService.PinGeneration;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_current == null || generation != _generation)
                {
                    if (_current != null)
                    {
                        _replaced.Add(_current);
                        ApproovService.Log(ApproovLogLevel.Debug,
                            "Approov pins changed: new transport for new connections");
                    }
                    _current = new HttpMessageInvoker(ShareCookies(_factory()), disposeHandler: true);
                    _generation = generation;
                }
                return _current;
            }
        }

        // Called under _lock, before the new handler sends a request: a cookie container
        // cannot change after that.
        private HttpMessageHandler ShareCookies(HttpMessageHandler handler)
        {
            switch (handler)
            {
                case HttpClientHandler h when h.UseCookies:
                    if (_cookies == null) _cookies = h.CookieContainer;
                    else h.CookieContainer = _cookies;
                    break;
                case SocketsHttpHandler h when h.UseCookies:
                    if (_cookies == null) _cookies = h.CookieContainer;
                    else h.CookieContainer = _cookies;
                    break;
#if ANDROID
                case Xamarin.Android.Net.AndroidMessageHandler h when h.UseCookies:
                    if (_cookies == null) _cookies = h.CookieContainer;
                    else h.CookieContainer = _cookies;
                    break;
#endif
            }
            return handler;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (_lock)
                {
                    if (!_disposed)
                    {
                        _disposed = true;
                        _current?.Dispose();
                        foreach (var invoker in _replaced) invoker.Dispose();
                        _replaced.Clear();
                    }
                }
            }
            base.Dispose(disposing);
        }
    }

    private static HttpMessageHandler CreatePlatformHandler()
    {
#if IOS
        return ApproovIosHttpMessageHandler.Create();
#else
#if ANDROID
        // HttpClientHandler is SocketsHttpHandler if the app turned the native handler off.
        if (WireFormats.OwnTransport == WireFormat.AndroidNative)
            return new ApproovAndroidHttpMessageHandler();
#endif
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        handler.ServerCertificateCustomValidationCallback =
            (message, cert, chain, errors) =>
                ApproovService.VerifyServerTrust(message, cert, chain, errors);
        return handler;
#endif
    }

    // The parameterless constructor installs Approov pinning via CreatePlatformHandler, but
    // the constructors that accept a caller-supplied handler previously installed none, so
    // requests carried a valid token and signature over an unpinned connection with no error
    // and no log.
    //
    // A caller-supplied callback is composed with Approov pinning rather than left in place:
    // skipping installation meant a permissive callback (including `(_, _, _, _) => true`)
    // silently disabled pin enforcement while requests were still tokenized and signed.
    // Approov pinning always runs first and short-circuits, so a pin failure rejects the
    // connection without consulting the caller's callback. The callback documented in
    // USAGE.md keeps working: it re-runs VerifyServerTrust, which is a pure function of the
    // supplied certificate, chain and policy errors.
    private static void EnsurePinning(HttpClientHandler handler)
    {
        var existing = handler.ServerCertificateCustomValidationCallback;
        if (existing != null)
            ApproovService.Log(ApproovLogLevel.Warning,
                "caller-supplied ServerCertificateCustomValidationCallback found; "
                + "Approov pinning now runs before it and both must accept the connection");
        handler.ServerCertificateCustomValidationCallback =
            (message, cert, chain, errors) =>
                ApproovService.VerifyServerTrust(message, cert, chain, errors)
                && (existing == null || existing(message, cert, chain, errors));
    }

    // SocketsHttpHandler validates through SslOptions.RemoteCertificateValidationCallback,
    // which is handed the SslStream rather than the HttpRequestMessage. Its TargetHostName
    // carries the SNI host, which is what pinning is keyed by, so pinning is installable here
    // too. Verified against the framework rather than assumed.
    private static void EnsurePinning(SocketsHttpHandler handler)
    {
        var existing = handler.SslOptions.RemoteCertificateValidationCallback;
        if (existing != null)
            ApproovService.Log(ApproovLogLevel.Warning,
                "caller-supplied SslOptions.RemoteCertificateValidationCallback found; "
                + "Approov pinning now runs before it and both must accept the connection");
        handler.SslOptions.RemoteCertificateValidationCallback =
            (sender, cert, chain, errors) =>
                ApproovService.VerifyServerTrustForStream(sender, cert, chain, errors)
                && (existing == null || existing(sender, cert, chain, errors));
    }

#if ANDROID
    // AndroidMessageHandler is the default MAUI transport on Android and terminates its own
    // chain, so it reached this switch with redirects disabled and no pinning at all: the
    // same hole the HttpClientHandler/SocketsHttpHandler cases were fixed for. It exposes the
    // request-aware callback, so the identical composition applies.
    private static void EnsurePinning(Xamarin.Android.Net.AndroidMessageHandler handler)
    {
        var existing = handler.ServerCertificateCustomValidationCallback;
        if (existing != null)
            ApproovService.Log(ApproovLogLevel.Warning,
                "caller-supplied AndroidMessageHandler certificate callback found; "
                + "Approov pinning now runs before it and both must accept the connection");
        handler.ServerCertificateCustomValidationCallback =
            (message, cert, chain, errors) =>
                ApproovService.VerifyServerTrust(message, cert, chain, errors)
                && (existing == null || existing(message, cert, chain, errors));
    }
#endif

#if IOS
    // A caller-supplied NSUrlSessionHandler also received no pinning. Use TrustOverrideForUrl
    // rather than ServerCertificateCustomValidationCallback for the reason documented in
    // ApproovIosHttpMessageHandler: it evaluates the original native SecTrust instead of
    // applying the stricter managed X509Chain policy.
    private static void EnsurePinning(NSUrlSessionHandler handler)
    {
        var existing = handler.TrustOverrideForUrl;
        if (existing != null)
            ApproovService.Log(ApproovLogLevel.Warning,
                "caller-supplied NSUrlSessionHandler.TrustOverrideForUrl found; "
                + "Approov pinning now runs before it and both must accept the connection");
        handler.TrustOverrideForUrl = (sender, requestUrl, serverTrust) =>
            ApproovService.VerifyNativeServerTrust(requestUrl, serverTrust)
            && (existing == null || existing(sender, requestUrl, serverTrust));
    }
#endif

    private static HttpMessageHandler TerminalHandlerOf(HttpMessageHandler inner)
    {
        HttpMessageHandler terminal = inner;
        while (terminal is DelegatingHandler delegating
            && delegating.InnerHandler != null)
            terminal = delegating.InnerHandler;
        return terminal;
    }

    // Pinning and redirect control are separate concerns, and the escape-hatch constructor
    // acknowledges only the redirect one. It therefore installed no pinning at all, so even
    // a well-known handler passed that way — new ApproovMessageHandler(new HttpClientHandler
    // { AllowAutoRedirect = false }, true) — carried a token and a signature over an unpinned
    // connection with no error and no log. Both constructors now run this pass, which installs
    // pinning on every terminal handler type that exposes a certificate callback.
    private static HttpMessageHandler EnsurePinningOnTerminal(HttpMessageHandler inner)
    {
        ArgumentNullException.ThrowIfNull(inner);

        switch (TerminalHandlerOf(inner))
        {
            case HttpClientHandler httpClientHandler:
                EnsurePinning(httpClientHandler);
                break;
            case SocketsHttpHandler socketsHttpHandler:
                EnsurePinning(socketsHttpHandler);
                break;
#if ANDROID
            case Xamarin.Android.Net.AndroidMessageHandler androidMessageHandler:
                EnsurePinning(androidMessageHandler);
                break;
#endif
#if IOS
            case NSUrlSessionHandler urlSessionHandler:
                EnsurePinning(urlSessionHandler);
                break;
#endif
            case var unsupported:
                // Nothing to install into: this handler type exposes no certificate
                // callback, so the caller must enforce the Approov pins themselves. Only
                // reachable through the automaticRedirectsAlreadyDisabled constructor,
                // because the other one rejects unknown terminal handlers outright.
                ApproovService.Log(ApproovLogLevel.Error,
                    $"cannot install Approov pinning on {unsupported.GetType().FullName}: "
                    + "it exposes no certificate validation callback. Requests through this "
                    + "handler are tokenized and signed but NOT pin-checked by the service "
                    + "layer; enforce the Approov pins in the handler itself, for example "
                    + "with ApproovService.VerifyServerTrust.");
                break;
        }

        return inner;
    }

    private static HttpMessageHandler DisableInnerAutomaticRedirects(
        HttpMessageHandler inner)
    {
        ArgumentNullException.ThrowIfNull(inner);

        switch (TerminalHandlerOf(inner))
        {
            case HttpClientHandler httpClientHandler:
                httpClientHandler.AllowAutoRedirect = false;
                return inner;
            case SocketsHttpHandler socketsHttpHandler:
                socketsHttpHandler.AllowAutoRedirect = false;
                return inner;
#if ANDROID
            case Xamarin.Android.Net.AndroidMessageHandler androidMessageHandler:
                androidMessageHandler.AllowAutoRedirect = false;
                return inner;
#endif
#if IOS
            case NSUrlSessionHandler urlSessionHandler:
                urlSessionHandler.AllowAutoRedirect = false;
                return inner;
#endif
            default:
                throw new ArgumentException(
                    "The custom handler must terminate in HttpClientHandler, "
                    + "SocketsHttpHandler, or NSUrlSessionHandler so automatic "
                    + "redirects can be disabled safely.", nameof(inner));
        }
    }
}
