// ApproovService.MAUI/ApproovService.Protection.cs
//
// Bookkeeping for the protection the layer applies to a request: which mutator governs it,
// which headers the layer added or substituted, and the URL before any query substitution.
// The record lets the layer remove exactly what it added when a request is redirected or
// sent again, so that a secret is never looked up as a key and never reaches a host that is
// not a protected channel.
using System.Text;
using System.Text.Json;

namespace Approov;

/// <summary>What the layer applied to one request attempt.</summary>
internal sealed class ApproovProtectionRecord
{
    public string? TokenHeader;
    public string? TraceHeader;
    // header names added by the processed request hook, message signing included
    public readonly List<string> AddedHeaders = new();
    // substituted headers: the values the app wrote and a digest of each field of the value the
    // layer installed. The layer keeps no copy of a secret.
    public readonly List<(string Name, string[] Original, string[] InstalledDigests)> Headers = new();
    // substituted query parameters: the value the app wrote and a digest of the decoded value
    // the layer installed
    public readonly List<(string Key, string Original, string InstalledDigest)> QueryValues = new();
    // the app's URL, and a digest of the URL after query substitution, or null if the query
    // is unchanged
    public Uri? OriginalUri;
    public string? AppliedUriDigest;

    internal static string Digest(string value)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(value)));
}

public static partial class ApproovService
{
    internal static readonly HttpRequestOptionsKey<ApproovProtectionRecord> ProtectionOption =
        new("Approov.Protection");
    internal static readonly HttpRequestOptionsKey<IApproovServiceMutator> MutatorOption =
        new("Approov.Mutator");
    // set on a redirect hop: the query of its URL is the server's, so no value in it is a
    // placeholder of the app
    internal static readonly HttpRequestOptionsKey<bool> ServerQueryOption =
        new("Approov.ServerQuery");

    private const string StandardDecisionMarker = "ApproovStandardDecision";
    internal const string FailClosedMarker = "ApproovSigningFailClosed";

    /// <summary>
    /// Marks an exception raised by a standard decision (CLOSE_FAILURE, ALWAYS_PROCEED, or a
    /// custom mutator that inherits or calls them) so that it keeps its Approov type when a hook
    /// call reports it.
    /// </summary>
    internal static T StandardDecision<T>(T exception) where T : Exception
    {
        exception.Data[StandardDecisionMarker] = true;
        return exception;
    }

    private static bool IsStandardDecision(Exception exception)
        => exception.Data.Contains(StandardDecisionMarker)
            || exception.Data.Contains(FailClosedMarker);

    /// <summary>
    /// Calls a hook of the governing mutator on the request path. A standard decision and an
    /// <see cref="HttpRequestException"/> pass through unchanged. Any other exception is logged
    /// naming the hook and reported as an <see cref="HttpRequestException"/> with the original as
    /// its inner exception, so that it fails the request and never crashes the app.
    /// </summary>
    internal static T CallMutator<T>(string hook, Func<T> call)
        => CallMutator(hook, call, ignoreStandard: false, out _);

    /// <summary>
    /// As <see cref="CallMutator{T}(string, Func{T})"/>, but with ignoreStandard a standard
    /// decision's exception is ignored and <paramref name="ignored"/> is set.
    /// </summary>
    internal static T CallMutator<T>(string hook, Func<T> call, bool ignoreStandard, out bool ignored)
    {
        ignored = false;
        try
        {
            return call();
        }
        catch (Exception e) when (IsStandardDecision(e))
        {
            if (!ignoreStandard) throw;
            ignored = true;
            return default!;
        }
        catch (HttpRequestException)
        {
            // the platform network exception is how an app's own mutator aborts a request
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            string message = $"ApproovServiceMutator.{hook} failed: {e.GetType().Name}";
            Log(ApproovLogLevel.Error, message);
            throw new HttpRequestException(message, e);
        }
    }

    /// <summary>
    /// A URL for a log line or an exception message: scheme, host, port and path only, never
    /// the user information, the query or the fragment.
    /// </summary>
    internal static string LoggableUrl(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? LoggableUrl(uri) : "an invalid URL";

    internal static string LoggableUrl(Uri? uri)
    {
        if (uri == null || !uri.IsAbsoluteUri) return "an invalid URL";
        try { return uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped); }
        catch (InvalidOperationException) { return "an invalid URL"; }
    }

    /// <summary>
    /// The value a header can carry: horizontal tab and printable ASCII only.
    /// </summary>
    internal static bool IsSafeHeaderValue(string? value)
    {
        if (value == null) return true;
        foreach (char c in value)
            if (c != '\t' && (c < 0x20 || c > 0x7e)) return false;
        return true;
    }

    /// <summary>
    /// A value that can be a secure string key: 1 to 64 bytes of the URL-unreserved characters
    /// A-Z, a-z, 0-9, '.', '_', '~' and '-'. The SDK rejects any other key with an exception,
    /// and a real credential in a substitution header must not fail the request.
    /// </summary>
    internal static bool IsPossibleKey(string value)
    {
        if (value.Length == 0 || value.Length > 64) return false;
        foreach (char c in value)
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9'
                    or '.' or '_' or '~' or '-'))
                return false;
        return true;
    }

    /// <summary>Lowercase, with one trailing dot removed, for pin lookup.</summary>
    internal static string NormalizeHost(string host)
    {
        string lower = host.ToLowerInvariant();
        return lower.EndsWith('.') ? lower[..^1] : lower;
    }

    /// <summary>
    /// Determines if a host is an Approov API domain: a key of the SDK public-key-sha256 pin set
    /// other than "*", compared as for pin lookup. An empty pin set, or one that cannot be read,
    /// lists no host. This only decides what happens to a request whose token fetch failed.
    /// </summary>
    internal static bool IsApproovApiHost(string host)
    {
        string? pinsJson;
        try { pinsJson = PlatformGetPinsJSON("public-key-sha256"); }
        catch (Exception e)
        {
            Log(ApproovLogLevel.Error, $"Approov SDK getPinsJSON failed: {e.GetType().Name}");
            return false;
        }
        if (string.IsNullOrEmpty(pinsJson)) return false;
        string wanted = NormalizeHost(host);
        try
        {
            using var doc = JsonDocument.Parse(pinsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            foreach (var property in doc.RootElement.EnumerateObject())
                if (property.Name != "*" && NormalizeHost(property.Name) == wanted) return true;
        }
        catch (JsonException)
        {
            Log(ApproovLogLevel.Error, "Approov SDK pins could not be read");
        }
        return false;
    }

    // removes a header from the request headers, ignoring a name that belongs to the content
    private static void RemoveRequestHeader(HttpRequestMessage request, string name)
    {
        try { request.Headers.Remove(name); }
        catch (InvalidOperationException) { }
    }

    private static bool TryGetRequestHeader(HttpRequestMessage request, string name, out string[] values)
    {
        try
        {
            if (request.Headers.TryGetValues(name, out var found))
            {
                values = found.ToArray();
                return true;
            }
        }
        catch (InvalidOperationException) { }
        values = Array.Empty<string>();
        return false;
    }

    // sets a header the layer adds or substitutes, after its value passed IsSafeHeaderValue
    private static void SetRequestHeader(HttpRequestMessage request, string name, string value)
    {
        try
        {
            request.Headers.Remove(name);
            if (!request.Headers.TryAddWithoutValidation(name, value))
                throw new ApproovException($"Approov cannot set the header {name}");
        }
        catch (InvalidOperationException)
        {
            throw new ApproovException($"Approov cannot set the header {name}");
        }
    }

    /// <summary>
    /// Removes the protection the layer applied to a request, so that the request can be
    /// protected again from the app's placeholders: the token and trace headers, the headers
    /// the processed request hook added, and each substituted header that still holds the value
    /// the layer installed. The URL is restored if it is still the one the protection was
    /// applied to. If the app changed it, each query parameter that still holds the value the
    /// layer installed is restored, but not in the URL of a redirect target. A value the app
    /// changed in between is kept. Returns true if the whole URL was restored, so that its query
    /// is the app's again and is substituted afresh.
    /// </summary>
    internal static bool StripProtection(HttpRequestMessage request)
    {
        if (!request.Options.TryGetValue(ProtectionOption, out var record) || record == null) return false;
        ((IDictionary<string, object?>)request.Options).Remove(ProtectionOption.Key);

        if (record.TokenHeader != null) RemoveRequestHeader(request, record.TokenHeader);
        if (record.TraceHeader != null) RemoveRequestHeader(request, record.TraceHeader);
        foreach (string name in record.AddedHeaders) RemoveRequestHeader(request, name);
        foreach (var (name, original, installedDigests) in record.Headers)
        {
            if (!TryGetRequestHeader(request, name, out var current)) continue;
            // Compare field by field: a handler that runs after the layer can append a field,
            // and the value the layer installed must still go. The installed fields are
            // replaced by the app's original fields, and every other field is kept. A header
            // the app changed as a whole is kept and substituted afresh.
            int installedAt = current.Select(ApproovProtectionRecord.Digest).ToArray()
                .AsSpan().IndexOf(installedDigests);
            if (installedAt < 0) continue;
            RemoveRequestHeader(request, name);
            foreach (string value in current.Take(installedAt).Concat(original)
                    .Concat(current.Skip(installedAt + installedDigests.Length)))
                request.Headers.TryAddWithoutValidation(name, value);
        }
        if (record.AppliedUriDigest != null && record.OriginalUri != null && request.RequestUri != null
            && ApproovProtectionRecord.Digest(request.RequestUri.AbsoluteUri) == record.AppliedUriDigest)
        {
            request.RequestUri = record.OriginalUri;
            return true;
        }
        if (!(request.Options.TryGetValue(ServerQueryOption, out bool serverQuery) && serverQuery))
            RestoreQueryValues(request, record);
        return false;
    }

    // Puts the app's placeholder back in each query parameter that still holds the value the
    // layer installed, in a URL that the app changed after the layer protected the request.
    private static void RestoreQueryValues(HttpRequestMessage request, ApproovProtectionRecord record)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } uri) return;
        string url = uri.AbsoluteUri;
        bool changed = false;
        foreach (string key in record.QueryValues.Select(value => value.Key).Distinct())
        {
            // from the last occurrence to the first, so that the positions stay correct. Two
            // occurrences can hold the same value, so each one takes its own placeholder first.
            var values = record.QueryValues.Where(value => value.Key == key).ToList();
            var unused = new List<(string Key, string Original, string InstalledDigest)>(values);
            foreach (var at in Enumerable.Reverse(FindQueryParameter(url, key)))
            {
                string digest = ApproovProtectionRecord.Digest(
                    Uri.UnescapeDataString(url[at.ValueStart..at.ValueEnd]));
                var match = unused.FindLast(value => value.InstalledDigest == digest);
                if (match.Key != null) unused.Remove(match);
                else match = values.FindLast(value => value.InstalledDigest == digest);
                if (match.Key == null) continue;
                url = url[..at.ValueStart] + match.Original + url[at.ValueEnd..];
                changed = true;
            }
        }
        if (changed) request.RequestUri = new Uri(url, UriKind.Absolute);
    }

    // The digest of each field of a header value, with the fields as .NET parses them: for a
    // header such as User-Agent, one value can become several fields.
    private static string[] InstalledFieldDigests(string name, string value)
    {
        using var parsed = new HttpRequestMessage();
        parsed.Headers.TryAddWithoutValidation(name, value);
        return (TryGetRequestHeader(parsed, name, out var fields) ? fields : new[] { value })
            .Select(ApproovProtectionRecord.Digest).ToArray();
    }

    // ---- query parameters ----

    // A parameter occurrence in the query of a URL string: the value starts at ValueStart and
    // ends at ValueEnd. The key is matched as a literal string, never decoded.
    private readonly record struct QueryOccurrence(int ValueStart, int ValueEnd);

    private static List<QueryOccurrence> FindQueryParameter(string url, string key)
    {
        var found = new List<QueryOccurrence>();
        // the query ends at the fragment, and a '?' in the fragment does not start one
        int hash = url.IndexOf('#');
        int end = hash < 0 ? url.Length : hash;
        int question = url.IndexOf('?', 0, end);
        if (question < 0) return found;
        int pos = question + 1;
        while (pos <= end)
        {
            int amp = url.IndexOf('&', pos, end - pos);
            int segmentEnd = amp < 0 ? end : amp;
            int equals = url.IndexOf('=', pos, segmentEnd - pos);
            if (equals >= 0 && equals - pos == key.Length
                && string.CompareOrdinal(url, pos, key, 0, key.Length) == 0)
                found.Add(new QueryOccurrence(equals + 1, segmentEnd));
            pos = segmentEnd + 1;
        }
        return found;
    }

    /// <summary>
    /// Determines if a secure string substituted into an occurrence of a query parameter reaches
    /// the backend unchanged: the candidate URL is parsed as the network stack sends it and the
    /// occurrence is read back, which must be printable ASCII and equal the secure string as it
    /// is or after percent-decoding.
    /// </summary>
    private static bool IsCarriedInQuery(string candidateUrl, string key, int occurrence, string secureString)
    {
        if (!Uri.TryCreate(candidateUrl, UriKind.Absolute, out var parsed)) return false;
        string sent = parsed.AbsoluteUri;
        var occurrences = FindQueryParameter(sent, key);
        if (occurrence >= occurrences.Count) return false;
        var at = occurrences[occurrence];
        string value = sent[at.ValueStart..at.ValueEnd];
        foreach (char c in value)
            if (c < 0x20 || c > 0x7e) return false;
        if (value == secureString) return true;
        try { return Uri.UnescapeDataString(value) == secureString; }
        catch (Exception) { return false; }
    }

    private static string StatusName(IApproovTokenFetchResult result) => StatusToString(result.Status);

    // the value written in place of a placeholder whose fetch did not give a secure string,
    // or null for SUCCESS and UNKNOWN_KEY, which leave the value as written
    private static string? FailureStatusValue(IApproovTokenFetchResult result)
        => result.Status is ApproovTokenFetchStatus.Success or ApproovTokenFetchStatus.UnknownKey
            ? null : StatusName(result);

    // describes a fetch result for a log line: the status, and any ARC and rejection reasons
    internal static string DescribeStatus(IApproovTokenFetchResult result)
    {
        var sb = new StringBuilder(StatusName(result));
        if (!string.IsNullOrEmpty(result.ARC)) sb.Append(", ARC ").Append(result.ARC);
        if (!string.IsNullOrEmpty(result.RejectionReasons))
            sb.Append(", rejection reasons ").Append(result.RejectionReasons);
        return sb.ToString();
    }

    private static void LogPlaceholderLeft(bool warn, string message)
        => Log(warn ? ApproovLogLevel.Warning : ApproovLogLevel.Debug, message);

    /// <summary>
    /// Logs by name each substitution header and query parameter a request carries that is not
    /// given a secure string because the request may not receive one. A value is never logged.
    /// </summary>
    private static void LogUndeliveredPlaceholders(HttpRequestMessage request, string? reason,
        bool warn, bool appQuery)
    {
        if (reason == null) return;
        Dictionary<string, string> headers;
        HashSet<string> queryParams;
        lock (_stateLock)
        {
            headers = new Dictionary<string, string>(_substitutionHeaders);
            queryParams = new HashSet<string>(_substitutionQueryParams);
        }
        foreach (var (header, prefix) in headers)
        {
            if (!TryGetRequestHeader(request, header, out var values)) continue;
            string value = string.Join(",", values);
            if (value.StartsWith(prefix, StringComparison.Ordinal) && value.Length > prefix.Length)
                LogPlaceholderLeft(warn,
                    $"Secure string not substituted in header {header}: {reason}, placeholder left");
        }
        if (!appQuery || request.RequestUri == null) return;
        string url = request.RequestUri.AbsoluteUri;
        foreach (string key in queryParams)
            if (FindQueryParameter(url, key).Count > 0)
                LogPlaceholderLeft(warn,
                    $"Secure string not substituted in query parameter {key}: {reason}, placeholder left");
    }
}
