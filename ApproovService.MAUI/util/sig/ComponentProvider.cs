using System.Net.Http;

namespace Approov.Util.Sig;

public interface IComponentProvider
{
    string GetComponentValue(string identifier);
}

public class ApproovHttpMessageComponentProvider : IComponentProvider
{
    private readonly HttpRequestMessage _request;

    public ApproovHttpMessageComponentProvider(HttpRequestMessage request)
        => _request = request;

    public string GetComponentValue(string identifier)
    {
        return identifier switch
        {
            "@method" => _request.Method.Method,
            "@target-uri" => GetTargetUri(),
            "@path" => _request.RequestUri?.AbsolutePath ?? "/",
            "@authority" => GetAuthority(),
            "@scheme" => _request.RequestUri?.Scheme ?? "",
            "@query" => GetQuery(),
            "@request-target" => GetRequestTarget(),
            "@status" => throw new InvalidOperationException(
                "@status is not available on requests"),
            _ when identifier.StartsWith('@') => throw new InvalidOperationException(
                $"Unsupported derived component: {identifier}"),
            _ => GetHeaderValue(identifier)
        };
    }

    // RFC 9421 section 2.2.2: the target URI as the stack sends it. The stack never sends the
    // user information or the fragment, so they are not signed. An "@" in the path or the query
    // stays. AbsoluteUri already leaves out a default port.
    private string GetTargetUri()
    {
        string uri = _request.RequestUri?.AbsoluteUri ?? "";
        int hash = uri.IndexOf('#');
        if (hash >= 0) uri = uri[..hash];
        int schemeEnd = uri.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) return uri;
        int authorityStart = schemeEnd + 3;
        int authorityEnd = uri.IndexOfAny(new[] { '/', '?' }, authorityStart);
        if (authorityEnd < 0) authorityEnd = uri.Length;
        return uri[..authorityStart] + GetAuthority() + uri[authorityEnd..];
    }

    private string GetAuthority() => _request.RequestUri?.Authority ?? "";

    private string GetQuery()
    {
        // RFC 9421 §2.2.7: the @query value includes the leading '?', and an absent query
        // is represented by a single '?'. .NET's Uri.Query already retains the leading '?'.
        string q = _request.RequestUri?.Query ?? "";
        return q.Length > 0 ? q : "?";
    }

    private string GetRequestTarget()
    {
        string path = _request.RequestUri?.AbsolutePath ?? "/";
        string query = _request.RequestUri?.Query ?? "";
        return query.Length > 0 ? path + query : path;
    }

    // RFC 9421 section 2.1: the value of the header as the stack writes it, with the whitespace
    // at the start and at the end removed.
    private string GetHeaderValue(string header)
    {
        if (TryGetValue(_request.Headers, header, out string value)
            || (_request.Content != null
                && TryGetValue(_request.Content.Headers, header, out value)))
            return value.Trim(' ', '\t');
        throw new InvalidOperationException($"Header not found: {header}");
    }

    private static bool TryGetValue(System.Net.Http.Headers.HttpHeaders headers,
        string name, out string value)
    {
        value = "";
        try
        {
            // This call parses the values and stores the result, which is what the stack then
            // sends. NonValidated joins them with the separator of the header: a space for the
            // products of a User-Agent, and ", " for most headers.
            if (!headers.TryGetValues(name, out _)
                || !headers.NonValidated.TryGetValues(name, out var values))
                return false;
            value = values.ToString();
            return true;
        }
        catch (InvalidOperationException) { return false; }
    }
}
