// ApproovService.MAUI/ApproovServiceMutator.cs
using System.Net.Http;

namespace Approov;

/// <summary>
/// The single place where an app changes the decisions of the service layer. Three standard
/// mutators are provided. <see cref="CLOSE_FAILURE"/> aborts a request on a token fetch failure
/// other than NO_APPROOV_SERVICE, as in 3.5.x. <see cref="ALWAYS_PROCEED"/> never aborts a
/// request. <see cref="DEFAULT"/> is the mutator in force until the app installs its own, and is
/// CLOSE_FAILURE in 3.7.x. Under both standard mutators a secure string that cannot be obtained
/// never aborts a request, and the fetch status is written in place of the placeholder.
/// <para>
/// An app that wants a request aborted for some further outcome overrides the relevant
/// interceptor hook and throws an <see cref="HttpRequestException"/>. Any other exception a hook
/// throws, an <see cref="ApproovException"/> included, fails the request with an
/// <see cref="HttpRequestException"/> that names the hook and has the original exception as its
/// <see cref="Exception.InnerException"/>. Only the exceptions of the standard decisions keep their
/// <see cref="ApproovException"/> types.
/// </para>
/// </summary>
public interface IApproovServiceMutator
{
    /// <summary>Aborts a request on a token fetch failure, as in 3.5.x.</summary>
    public static readonly IApproovServiceMutator CLOSE_FAILURE = ApproovServiceMutatorDefault.Shared;

    /// <summary>Never aborts a request.</summary>
    public static readonly IApproovServiceMutator ALWAYS_PROCEED = new ApproovServiceMutatorAlwaysProceed();

    /// <summary>
    /// The decisions in force until the app installs its own mutator, which
    /// <c>ApproovService.SetServiceMutator(null)</c> reinstates. This is CLOSE_FAILURE in 3.7.x and
    /// is planned to be ALWAYS_PROCEED in 4.0.0. An app that needs a fixed behavior names
    /// CLOSE_FAILURE or ALWAYS_PROCEED.
    /// </summary>
    public static readonly IApproovServiceMutator DEFAULT = CLOSE_FAILURE;

    /// <summary>Deprecated: ApproovService.Precheck no longer calls this hook.</summary>
    void HandlePrecheckResult(IApproovTokenFetchResult result);
    void HandleFetchTokenResult(IApproovTokenFetchResult result);
    void HandleFetchSecureStringResult(IApproovTokenFetchResult result, string operation, string key);
    void HandleFetchCustomJWTResult(IApproovTokenFetchResult result);
    bool HandleInterceptorShouldProcessRequest(HttpRequestMessage request);

    /// <summary>
    /// Decides how the token fetch result is applied to a request. True on SUCCESS adds the token
    /// and trace headers, and the signatures when message signing is installed. True on a failure
    /// status sends the request with the token header holding an empty token, or the status when
    /// <c>SetUseApproovStatusIfNoToken(true)</c> is set, and any trace header. False sends the
    /// request with no Approov headers. A throw aborts the request. For a failure status on a host
    /// that is not a key of the SDK pin set, the request is sent untouched whatever this returns,
    /// and only the app's own throw aborts it.
    /// </summary>
    bool HandleInterceptorFetchTokenResult(IApproovTokenFetchResult result, string url);

    /// <summary>
    /// Decides a header substitution. Called only for a request to a token-protected or
    /// secrets-only API over https. True on SUCCESS substitutes the secure string. For any other
    /// status the status name is written in place of the placeholder, after any required prefix,
    /// except UNKNOWN_KEY, which leaves the value as the app wrote it.
    /// </summary>
    bool HandleInterceptorHeaderSubstitutionResult(IApproovTokenFetchResult result, string header);

    /// <summary>Decides a query parameter substitution, with the same rules as headers.</summary>
    bool HandleInterceptorQueryParamSubstitutionResult(IApproovTokenFetchResult result, string queryKey);

    HttpRequestMessage HandleInterceptorProcessedRequest(HttpRequestMessage request,
                                                         ApproovRequestMutations changes);
    /// <summary>
    /// NOT CONSULTED in this layer. Kept for source compatibility with the okhttp and React
    /// Native mutator interfaces, which do honour it. TLS pinning here is enforced for every
    /// request and cannot be switched off by a mutator. The return value has no effect on .NET
    /// MAUI. See the platform limits in REFERENCE.md.
    /// </summary>
    bool HandlePinningShouldProcessRequest(HttpRequestMessage request);
}

/// <summary>
/// The CLOSE_FAILURE decisions, which are the 3.5.x token decisions. Subclass it to change some
/// of them. <see cref="Shared"/> is <see cref="IApproovServiceMutator.CLOSE_FAILURE"/>.
/// </summary>
public class ApproovServiceMutatorDefault : IApproovServiceMutator
{
    public static readonly ApproovServiceMutatorDefault Shared = new();
    public ApproovServiceMutatorDefault() { }

    /// <summary>True for NO_NETWORK, POOR_NETWORK and MITM_DETECTED.</summary>
    public static bool IsNetworkFailure(ApproovTokenFetchStatus status)
        => status is ApproovTokenFetchStatus.NoNetwork or ApproovTokenFetchStatus.PoorNetwork
            or ApproovTokenFetchStatus.MitmDetected;

    public virtual void HandlePrecheckResult(IApproovTokenFetchResult r)
    {
        string status = ApproovService.StatusToString(r.Status);
        if (IsNetworkFailure(r.Status))
            throw ApproovService.StandardDecision(new NetworkingErrorException("precheck: " + status));
        switch (r.Status)
        {
            case ApproovTokenFetchStatus.Rejected:
                throw ApproovService.StandardDecision(
                    new RejectionException("precheck: rejected", r.ARC, r.RejectionReasons));
            case ApproovTokenFetchStatus.Success:
            case ApproovTokenFetchStatus.UnknownKey:
                return;
            default:
                throw ApproovService.StandardDecision(new PermanentException("precheck: " + status));
        }
    }

    public virtual void HandleFetchTokenResult(IApproovTokenFetchResult r)
    {
        string status = ApproovService.StatusToString(r.Status);
        if (r.Status == ApproovTokenFetchStatus.Success) return;
        if (IsNetworkFailure(r.Status))
            throw ApproovService.StandardDecision(new NetworkingErrorException("fetchToken: " + status));
        throw ApproovService.StandardDecision(new PermanentException("fetchToken: " + status));
    }

    public virtual void HandleFetchSecureStringResult(
        IApproovTokenFetchResult r, string operation, string key)
    {
        string what = $"fetchSecureString {operation} for {key}: ";
        string status = ApproovService.StatusToString(r.Status);
        if (IsNetworkFailure(r.Status))
            throw ApproovService.StandardDecision(new NetworkingErrorException(what + status));
        switch (r.Status)
        {
            case ApproovTokenFetchStatus.Rejected:
                throw ApproovService.StandardDecision(
                    new RejectionException(what + "rejected", r.ARC, r.RejectionReasons));
            case ApproovTokenFetchStatus.Success:
            case ApproovTokenFetchStatus.UnknownKey:
                return;
            default:
                throw ApproovService.StandardDecision(new PermanentException(what + status));
        }
    }

    public virtual void HandleFetchCustomJWTResult(IApproovTokenFetchResult r)
    {
        string status = ApproovService.StatusToString(r.Status);
        if (IsNetworkFailure(r.Status))
            throw ApproovService.StandardDecision(new NetworkingErrorException("fetchCustomJWT: " + status));
        switch (r.Status)
        {
            case ApproovTokenFetchStatus.Rejected:
                throw ApproovService.StandardDecision(
                    new RejectionException("fetchCustomJWT: rejected", r.ARC, r.RejectionReasons));
            case ApproovTokenFetchStatus.Success:
                return;
            default:
                throw ApproovService.StandardDecision(new PermanentException("fetchCustomJWT: " + status));
        }
    }

    public virtual bool HandleInterceptorShouldProcessRequest(HttpRequestMessage request)
    {
        string urlString = request.RequestUri?.AbsoluteUri ?? "";
        foreach (var (_, regex) in ApproovService.GetExclusionURLRegexs())
        {
            if (regex.IsMatch(urlString)) return false;
        }
        return true;
    }

    public virtual bool HandleInterceptorFetchTokenResult(
        IApproovTokenFetchResult r, string url)
    {
        switch (r.Status)
        {
            case ApproovTokenFetchStatus.Success:
            case ApproovTokenFetchStatus.NoApproovService:
                // NO_APPROOV_SERVICE proceeds with an empty token header (or the status) and any
                // trace header, as evidence that Approov processing occurred
                return true;
            case ApproovTokenFetchStatus.UnknownUrl:
            case ApproovTokenFetchStatus.UnprotectedUrl:
                // no Approov headers: UNKNOWN_URL is a host not added to Approov, and
                // UNPROTECTED_URL is a secrets-only API that needs no token
                return false;
        }
        string message = $"Approov token fetch for {ApproovService.LoggableUrl(url)}: "
            + ApproovService.StatusToString(r.Status);
        if (IsNetworkFailure(r.Status))
        {
            // a network failure proceeds if the status is to be sent in the token header instead
            if (ApproovService.GetUseApproovStatusIfNoToken()) return true;
            throw ApproovService.StandardDecision(new NetworkingErrorException(message));
        }
        if (r.Status == ApproovTokenFetchStatus.Rejected)
            throw ApproovService.StandardDecision(
                new RejectionException(message, r.ARC, r.RejectionReasons));
        throw ApproovService.StandardDecision(new PermanentException(message));
    }

    public virtual bool HandleInterceptorHeaderSubstitutionResult(
        IApproovTokenFetchResult r, string header)
        => r.Status == ApproovTokenFetchStatus.Success;

    public virtual bool HandleInterceptorQueryParamSubstitutionResult(
        IApproovTokenFetchResult r, string queryKey)
        => r.Status == ApproovTokenFetchStatus.Success;

    public virtual HttpRequestMessage HandleInterceptorProcessedRequest(
        HttpRequestMessage request, ApproovRequestMutations changes)
        => request;

    public virtual bool HandlePinningShouldProcessRequest(HttpRequestMessage request) => true;

    public override string ToString() => "IApproovServiceMutator.CLOSE_FAILURE";
}

/// <summary>
/// The ALWAYS_PROCEED decisions. Every token fetch status except UNKNOWN_URL and UNPROTECTED_URL
/// proceeds with the token header, which holds the token on SUCCESS and otherwise an empty token
/// or the status. Secure strings follow the CLOSE_FAILURE rules.
/// </summary>
public class ApproovServiceMutatorAlwaysProceed : ApproovServiceMutatorDefault
{
    public override bool HandleInterceptorFetchTokenResult(IApproovTokenFetchResult r, string url)
        => r.Status is not (ApproovTokenFetchStatus.UnknownUrl or ApproovTokenFetchStatus.UnprotectedUrl);

    public override string ToString() => "IApproovServiceMutator.ALWAYS_PROCEED";
}
