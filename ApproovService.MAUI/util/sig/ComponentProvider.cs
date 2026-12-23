using System.Net;
using System.Net.Http;
using Approov.Util.HttpSfv;

namespace Approov.Util.Sig;

public interface IComponentProvider
{
    string GetComponentValue(string identifier);

    /// <summary>
    /// The value of a component identifier with its parameters. A provider that does not
    /// implement this method ignores the parameters.
    /// </summary>
    string GetComponentValue(StringItem identifier) => GetComponentValue(identifier.Value);
}

public class ApproovHttpMessageComponentProvider : IComponentProvider
{
    private readonly HttpRequestMessage _request;
    private readonly WireFormat _format;

    public ApproovHttpMessageComponentProvider(HttpRequestMessage request)
        : this(request, WireFormats.Of(request)) { }

    internal ApproovHttpMessageComponentProvider(HttpRequestMessage request, WireFormat format)
    {
        _request = request;
        _format = format;
    }

    public string GetComponentValue(StringItem identifier)
    {
        if (identifier.Value != "@query-param") return GetComponentValue(identifier.Value);
        foreach (var (key, name) in identifier.Parameters)
            if (key == "name") return GetQueryParam(name);
        throw new InvalidOperationException("@query-param needs the name parameter");
    }

    public string GetComponentValue(string identifier)
    {
        return identifier switch
        {
            "@method" => GetMethod(),
            "@target-uri" => GetTargetUri(),
            "@path" => GetPath(),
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

    // NSUrlSessionHandler sends each method in upper case. SocketsHttpHandler does this for the
    // standard methods only, which HttpMethod.Parse also does. HttpURLConnection sends the method
    // as it is, and rejects a method that is not a standard one in upper case.
    private string GetMethod() => _format switch
    {
        WireFormat.IosNative => _request.Method.Method.ToUpperInvariant(),
        WireFormat.Sockets => HttpMethod.Parse(_request.Method.Method).Method,
        _ => _request.Method.Method
    };

    private string GetPath() => EncodeAsSent(_request.RequestUri?.AbsolutePath ?? "/");

    // The query with its "?", or an empty string. HttpURLConnection does not send a "?" that has
    // no query after it.
    private string GetSentQuery()
    {
        string uri = _request.RequestUri?.AbsoluteUri ?? "";
        int hash = uri.IndexOf('#');
        if (hash >= 0) uri = uri[..hash];
        int start = uri.IndexOf('?');
        string query = start < 0 ? "" : uri[start..];
        return _format == WireFormat.AndroidNative && query == "?" ? "" : EncodeAsSent(query);
    }

    // NSURL encodes the square brackets, which Uri keeps.
    private string EncodeAsSent(string pathOrQuery)
        => _format == WireFormat.IosNative
            ? pathOrQuery.Replace("[", "%5B").Replace("]", "%5D")
            : pathOrQuery;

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
        int queryStart = uri.IndexOf('?', authorityEnd);
        string path = queryStart < 0 ? uri[authorityEnd..] : uri[authorityEnd..queryStart];
        return uri[..authorityStart] + GetAuthority() + EncodeAsSent(path) + GetSentQuery();
    }

    // The host as the stack sends it: an internationalized name in punycode, and a port only if
    // it is not the default. IdnHost has no brackets for an IPv6 address, so Host is used then.
    private string GetAuthority()
    {
        Uri? uri = _request.RequestUri;
        if (uri == null) return "";
        string host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
        return uri.IsDefaultPort ? host : $"{host}:{uri.Port}";
    }

    private string GetQuery()
    {
        // RFC 9421 §2.2.7: the @query value includes the leading '?', and an absent query
        // is represented by a single '?'.
        string q = GetSentQuery();
        return q.Length > 0 ? q : "?";
    }

    // RFC 9421 section 2.2.8: the name is the encoded name of the parameter. The value is decoded
    // as application/x-www-form-urlencoded and percent-encoded again, with a space as %20. A
    // parameter that occurs more than once cannot be covered, so the app covers @query instead.
    private string GetQueryParam(string name)
    {
        string wanted = WebUtility.UrlDecode(name);
        string? found = null;
        foreach (string parameter in GetQuery()[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = parameter.IndexOf('=');
            string encodedName = equals < 0 ? parameter : parameter[..equals];
            if (WebUtility.UrlDecode(encodedName) != wanted) continue;
            if (found != null)
                throw new InvalidOperationException($"Query parameter occurs more than once: {name}");
            found = equals < 0 ? "" : parameter[(equals + 1)..];
        }
        if (found == null)
            throw new InvalidOperationException($"Query parameter not found: {name}");
        // The form encoding keeps "*" and encodes "~". EscapeDataString does the opposite.
        return Uri.EscapeDataString(WebUtility.UrlDecode(found))
            .Replace("%2A", "*").Replace("~", "%7E");
    }

    private string GetRequestTarget() => GetPath() + GetSentQuery();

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

    private bool TryGetValue(System.Net.Http.Headers.HttpHeaders headers,
        string name, out string value)
    {
        value = "";
        try
        {
            // This call parses the values and stores the result, which is what the stack then
            // sends.
            if (!headers.TryGetValues(name, out var parsed)) return false;
            if (_format != WireFormat.Sockets)
            {
                // the native handlers join the values of each other header with "," only
                bool products = name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase);
                value = string.Join(products ? " " : ",", parsed);
                return true;
            }
            // NonValidated joins them with the separator of the header, as SocketsHttpHandler
            // does: a space for a User-Agent, "; " for a Cookie and ", " for most headers.
            if (!headers.NonValidated.TryGetValues(name, out var values)) return false;
            value = values.ToString();
            return true;
        }
        catch (InvalidOperationException) { return false; }
    }
}
