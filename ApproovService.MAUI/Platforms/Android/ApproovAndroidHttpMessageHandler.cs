// ApproovService.MAUI/Platforms/Android/ApproovAndroidHttpMessageHandler.cs
using System.Collections.Concurrent;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using Android.Net.Http;
using Android.Runtime;
using Javax.Net.Ssl;
using Xamarin.Android.Net;
using JavaCertificateException = Java.Security.Cert.CertificateException;
using JavaX509Certificate = Java.Security.Cert.X509Certificate;

namespace Approov;

/// <summary>
/// The platform handler with Approov pinning that keeps its connections open between requests.
/// With a certificate callback, AndroidMessageHandler makes a new SSLSocketFactory for each
/// request. HttpURLConnection reuses a connection only for the same factory, so each request
/// then needs a new TLS handshake. This handler makes one factory for each host instead.
/// It sets no hostname verifier, so the platform verifies the hostname of each connection.
/// </summary>
internal sealed class ApproovAndroidHttpMessageHandler : AndroidMessageHandler
{
    private readonly ConcurrentDictionary<string, SSLSocketFactory> _factories =
        new(StringComparer.OrdinalIgnoreCase);

    internal ApproovAndroidHttpMessageHandler() => AllowAutoRedirect = false;

    protected override SSLSocketFactory? ConfigureCustomSSLSocketFactory(HttpsURLConnection connection)
    {
        string? host = connection.URL?.Host;
        // The base class continues with the platform trust alone if this method returns null.
        if (string.IsNullOrEmpty(host))
            throw new HttpRequestException("The connection has no host, so its pins cannot be checked");
        return _factories.GetOrAdd(host, CreateFactory);
    }

    private static SSLSocketFactory CreateFactory(string host)
    {
        var factory = TrustManagerFactory.GetInstance(TrustManagerFactory.DefaultAlgorithm)
            ?? throw new InvalidOperationException("The platform has no TrustManagerFactory");
        factory.Init((Java.Security.KeyStore?)null);
        // On API 23 the platform trust manager does not match the interface with a C# cast.
        var platform = factory.GetTrustManagers()?.FirstOrDefault()?.JavaCast<IX509TrustManager>()
            ?? throw new InvalidOperationException("The platform has no X509TrustManager");
        var context = SSLContext.GetInstance("TLS")
            ?? throw new InvalidOperationException("The platform has no TLS SSLContext");
        context.Init(null, new ITrustManager[] { new PinningTrustManager(host, platform) }, null);
        return context.SocketFactory
            ?? throw new InvalidOperationException("The platform has no SSLSocketFactory");
    }

    /// <summary>
    /// Runs the certificate validation of the platform for the host, with its network security
    /// configuration, and then checks the Approov pins.
    /// </summary>
    private sealed class PinningTrustManager : Java.Lang.Object, IX509TrustManager
    {
        private readonly string _host;
        private readonly string _pinHost;
        private readonly IX509TrustManager _platform;
        private readonly X509TrustManagerExtensions _validator;

        internal PinningTrustManager(string host, IX509TrustManager platform)
        {
            _host = host;
            // Approov keys the pins by the punycode form of the host.
            _pinHost = new UriBuilder(Uri.UriSchemeHttps, host).Uri.IdnHost;
            _platform = platform;
            _validator = new X509TrustManagerExtensions(platform);
        }

        public void CheckServerTrusted(JavaX509Certificate[]? chain, string? authType)
        {
            _validator.CheckServerTrusted(chain, authType, _host);

            bool trusted;
            try
            {
                trusted = ApproovService.VerifyValidatedChain(_pinHost, chain!
                    .Select(certificate => X509CertificateLoader.LoadCertificate(certificate.GetEncoded()!)).ToList());
            }
            catch (Exception e) when (e is not JavaCertificateException)
            {
                throw new JavaCertificateException($"The Approov pins could not be checked: {e.GetType().Name}");
            }
            if (!trusted)
                throw new JavaCertificateException("The certificate does not match the Approov pins");
        }

        public void CheckClientTrusted(JavaX509Certificate[]? chain, string? authType)
            => _platform.CheckClientTrusted(chain, authType);

        public JavaX509Certificate[]? GetAcceptedIssuers() => _platform.GetAcceptedIssuers();
    }
}
