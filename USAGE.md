# Usage

This document describes the features and functionality of the Approov Service for .NET MAUI. It covers how to interact with the service layer and customize its behavior, specifically through `IApproovServiceMutator`. For a basic integration example, refer to the [Quickstart guide](https://github.com/approov/quickstart-maui).

## Initialization

Initialize `ApproovService` once at app startup (for example in `MauiProgram.cs`). Wrap it in a
`try`/`catch`: on success, confirm the layer is actually enabled and record the Approov device ID
together with an app-generated session/correlation id; on failure, log it and continue
**unprotected** by re-initializing with an empty config (bypass mode) so the app still functions.

```csharp
using System;
using System.Diagnostics;
using Approov; // ApproovService

public static class ApproovStartup
{
    // App-generated id for correlating this app session with Approov metrics/logs.
    // Generate once per app run.
    public static readonly string SessionId = Guid.NewGuid().ToString();

    public static void Initialize()
    {
        try
        {
            ApproovService.Initialize("<your-config-string>");

            // Confirm protection is genuinely active before relying on it.
            if (ApproovService.IsApproovProtectionEnabled())
            {
                // The Approov device ID is stable per install and useful in support tickets.
                Debug.WriteLine($"Approov enabled. deviceID={ApproovService.GetDeviceID()} session={SessionId}");
            }
            else
            {
                Debug.WriteLine($"Approov initialized in bypass mode. session={SessionId}");
            }
        }
        catch (Exception ex)
        {
            // Never let an initialization failure crash the app. Fall back to bypass mode so
            // the app still functions (unprotected), and surface the failure.
            Debug.WriteLine($"Approov initialization failed: {ex.Message}; continuing unprotected. session={SessionId}");
            ApproovService.Initialize("");
        }
    }
}
```

An empty config string starts **bypass mode** (see below). Comments passed to `Initialize` that
start with `reinit...` or `options:...` are supported and forwarded to the SDK verbatim.

## Bypass Mode (Empty Config)

You can initialize `ApproovService` with an empty configuration string to use the service layer without active Approov protection. This is useful for apps that remotely activate Approov, or when you need a standard `HttpClient` wrapper during development or maintenance:

```csharp
// In MauiProgram.cs — bypass mode
ApproovService.Initialize("");
```

When initialized this way, `ApproovHttpClient` behaves like a standard `HttpClient`. It does not perform token injection, message signing, secure string substitution, or TLS pinning. You can upgrade to full Approov protection later by calling `Initialize` again with a valid configuration string. **Every** successful initialization is a boundary: it resets runtime configuration (token/trace headers, binding, substitutions, exclusions, status-if-no-token) to their defaults and installs `IApproovServiceMutator.DEFAULT` in place of any custom service mutator. Message signing is then off until you install a signer again. This applies to **every** successful initialization — including a re-initialization with the **same** configuration — matching the reference React Native layer. Re-apply `SetServiceMutator` and any runtime configuration after each initialization.

Use `ApproovService.IsApproovProtectionEnabled()` to check at runtime whether Approov is actively protecting requests:

```csharp
if (ApproovService.IsApproovProtectionEnabled())
{
    // Full Approov protection active
}
else
{
    // Bypass mode or not yet initialized
}
```

## ApproovServiceMutator

`IApproovServiceMutator` lets you customize the Approov MAUI layer at key points in the request lifecycle. Implement it to override specific callbacks while retaining default behavior for everything else.

### Why use a mutator

- Centralize app-specific policy without forking the service layer.
- Add telemetry on rejections or network failures.
- Skip Approov processing for health checks or local endpoints.
- Adjust behavior when token or secure string fetches fail.

A mutator **cannot** disable TLS pinning in this layer. `HandlePinningShouldProcessRequest`
remains on `IApproovServiceMutator` for source compatibility with the other Approov service
layers, but its return value is **not consulted**: pinning is enforced for every request. This
is a deliberate divergence from the okhttp, retrofit, HttpsUrlConnection and URLSession-family
layers, which do skip pinning for a request when that hook returns `false`.

### Default Behavior

After `Initialize`, the mutator is `IApproovServiceMutator.DEFAULT`, which is the same object as
`IApproovServiceMutator.CLOSE_FAILURE`. Message signing is off until you install a signer. The
token fetch status selects what happens to each request:

| Approov Fetch Status | Action | Result |
| :--- | :--- | :--- |
| **Success** | Proceed | The request gets the token header, the trace header and the secure strings. |
| **Unprotected URL** | Proceed | A secrets-only API. The request gets the secure strings, and no token or trace header. |
| **Unknown URL** | Proceed | Not an Approov API. The request goes out untouched. |
| **No Network / Poor Network / MITM Detected** | Throw `NetworkingErrorException` | Retry the request. With `SetUseApproovStatusIfNoToken(true)`, the request proceeds with the status in the token header. |
| **Rejected** | Throw `RejectionException` | The request is rejected. Check the ARC and the reasons. |
| **Other failures** | Throw `PermanentException` | The request is aborted. |

A failure status on a host that is not a key of the Approov pin set does not abort the request. The
request goes out untouched, because a failure status gives no information about that host.

`IApproovServiceMutator.ALWAYS_PROCEED` lets every failure status proceed with the token and trace
headers. The token header then holds an empty token, or the status name.

### Customizing Request Handling

Subclass `ApproovServiceMutatorDefault` and override only the methods you need:

```csharp
public class MyMutator : ApproovServiceMutatorDefault
{
    public override bool HandleInterceptorFetchTokenResult(
        IApproovTokenFetchResult result, string url)
    {
        // Let MITM_DETECTED proceed instead of throwing
        if (result.Status == ApproovTokenFetchStatus.MitmDetected)
            return false; // proceed with no Approov header

        return base.HandleInterceptorFetchTokenResult(result, url);
    }
}
```

Register your mutator at startup:

```csharp
ApproovService.Initialize("<your-config-string>");
ApproovService.SetServiceMutator(new MyMutator());
```

To sign the requests that your mutator lets through, wrap it in a signer. The `HandleInterceptorProcessedRequest`
callback of your mutator runs before signing, so the signature covers its changes:

```csharp
ApproovService.SetServiceMutator(ApproovDefaultMessageSigning.Combined(new MyMutator()));
```

An exception from your own callback fails the request with `HttpRequestException`. The message
names the callback, and your exception is the `InnerException`.

## Sending the Fetch Status as a Token

By default, a network failure on an Approov API throws a retryable `NetworkingErrorException`. To
let the request proceed and tell the backend why it has no token, enable
`SetUseApproovStatusIfNoToken`:

```csharp
ApproovService.SetUseApproovStatusIfNoToken(true);
```

With this flag, `CLOSE_FAILURE` lets a network failure proceed. A request that proceeds with no
token carries the status name, for example `NO_NETWORK` or `NO_APPROOV_SERVICE`, in the token
header after the prefix. Without the flag, a request that proceeds on a failure status carries the
token header with an empty token. A request that proceeds on a failure status keeps its secure
string placeholders: the layer substitutes secure strings only on a protected channel.

## Token Binding Header

Bind a specific request header's value into the Approov token to tie the token to that credential:

```csharp
ApproovService.SetBindingHeader("Authorization");
```

When the header is present, its complete serialized value is hashed into the token. The backend can verify that the token was issued for that credential. Approov binding is persistent native SDK state: once a `pay` claim has been enabled in a running app it can be changed, but not removed. A request missing the configured header therefore leaves the current binding unchanged. Applications should configure automatic binding only for a header that is consistently present throughout the protected session.

For manual binding outside automatic request processing:

```csharp
ApproovService.SetDataHashInToken("order-123");
var tokenResult = ApproovService.FetchApproovToken("https://api.example.com/orders");
```

Do not combine manual `SetDataHashInToken` calls with `SetBindingHeader`. Both use the same persistent native SDK state, and automatic request processing replaces that state whenever the configured header is present.

## Secure String Substitution

Replace sensitive header values with Approov-managed secrets at runtime:

```csharp
// Register the header for substitution
ApproovService.AddSubstitutionHeader("X-Api-Key", null);

// The placeholder in the request header is replaced automatically
var req = new HttpRequestMessage(HttpMethod.Get, "https://api.example.com/data");
req.Headers.Add("X-Api-Key", "your-placeholder");
await client.SendAsync(req); // X-Api-Key is replaced with the live secret
```

Register query parameters for substitution with `AddSubstitutionQueryParam`. Remove registrations with `RemoveSubstitutionHeader` / `RemoveSubstitutionQueryParam`.

The layer substitutes a secure string only in a request to a token-protected API (`SUCCESS`) or a
secrets-only API (`UNPROTECTED_URL`) over `https`. The other rules:

- A value is looked up only if it has 1 to 64 characters from `A-Z a-z 0-9 . _ ~ -`.
- A failed fetch writes the status name, for example `NO_NETWORK`, in place of the value.
  `UNKNOWN_KEY` leaves the value as you wrote it.
- A secret that a header cannot carry is not substituted. A warning names the header.
- A query parameter name is matched literally, and every occurrence is substituted.

Use `AddExclusionURLRegex(pattern)` to exclude URLs from Approov processing, for example health check
endpoints. The named `AddExclusionURLRegex(name, pattern)` overload is also available. A pattern
that does not compile logs an error and adds nothing.

## HTTP Message Signing

HTTP message signing is **off** until you install a signer. `ApproovDefaultMessageSigning` adds
RFC 9421 `Signature` / `Signature-Input` headers to a request that carries the Approov token header.
The signatures:

- **Install signing**: `alg="ecdsa-p256-sha256"`, signature id `install`. Signed with the
  per-install device key. The SDK returns an ASN.1 DER signature, which is sent as the raw R‖S
  (64 byte) form that RFC 9421 section 3.3.4 requires.
- **Account signing**: `alg="hmac-sha256"`, signature id `account`. Signed with the account key.

To sign with both, as one `Signature` dictionary with two members:

```csharp
ApproovService.Initialize("<your-config-string>");
ApproovService.SetServiceMutator(ApproovDefaultMessageSigning.Combined());
var client = new ApproovHttpClient();
```

The default factory signs `@method`, `@target-uri`, the Approov token header and the trace-ID
header, the optional `Authorization`, `Content-Length` and `Content-Type` when present, plus
`created` and a 15-second `expires`. The `created` and `expires` times use the Approov server
time. `@target-uri` never includes a fragment.

Customize what is covered with a `SignatureParametersFactory`, and vary it per host:

```csharp
var baseParams = new SignatureParameters();
baseParams.AddComponentIdentifier(new StringItem("@method"));
baseParams.AddComponentIdentifier(new StringItem("@target-uri"));

var factory = new ApproovDefaultMessageSigning.SignatureParametersFactory()
    .SetBaseParameters(baseParams)
    .SetUseInstallAndAccountMessageSigning()   // or SetUseInstallMessageSigning() / SetUseAccountMessageSigning()
    .SetAddCreated(true)
    .SetExpiresLifetime(15)
    .SetAddApproovTokenHeader(true)
    .SetAddApproovTraceIDHeader(true)
    .AddOptionalHeaders("Authorization", "Content-Type")
    .SetBodyDigestConfig(ApproovDefaultMessageSigning.DIGEST_SHA256, false);

ApproovService.SetServiceMutator(
    new ApproovDefaultMessageSigning()
        .SetDefaultFactory(factory)
        .PutHostFactory("api.example.com", otherFactory));
```

Signing is **fail-open** for operational failures. If one signature is not available, the request
is signed with the other. If no signature is available, the request proceeds unsigned. The first
missing signature is logged at warning level and the first unsigned request at error level. After
that, the layer logs these at debug level. Unsupported algorithms and a required body digest that
cannot be made are fail-closed.

> **Initialization resets the mutator.** Every successful `ApproovService.Initialize` call,
> also one with the same configuration, installs `IApproovServiceMutator.DEFAULT` and resets the
> token header, trace header, binding header, substitutions and exclusion regexes. Install your
> signer and apply your configuration *after* you initialize, and again if you initialize again.
> A discarded custom mutator or binding header is logged at warning level.

`SetServiceMutator(null)` installs `IApproovServiceMutator.DEFAULT`, which does not sign.

### Redirects

`ApproovMessageHandler` follows redirects itself. For each redirect:

- The layer never rewrites the `Location` URL. The server's query is not processed.
- The layer removes what it added to the previous hop: the token, trace and signature headers, and
  any header that the mutator added. Each substituted secret goes back to your placeholder.
- The target is protected as a new request, with the mutator of the original request.
- On a cross-origin redirect, `Authorization`, `Proxy-Authorization`, `Cookie` and the binding
  header are removed. Your placeholders stay, and are substituted only if the target is an Approov
  API.

The same rules apply when your code or a retry handler sends the same `HttpRequestMessage` again.

## Body Digest

A signer can compute a SHA-256 `Content-Digest` for a protected request with a non-empty,
replayable body, and sign it. The default factory makes an optional digest. Configure it on the
factory:

```csharp
var factory = ApproovDefaultMessageSigning.GenerateDefaultSignatureParametersFactory()
    .SetBodyDigestConfig(ApproovDefaultMessageSigning.DIGEST_SHA256, required: true);
ApproovService.SetServiceMutator(new ApproovDefaultMessageSigning().SetDefaultFactory(factory));
```

The digest is made inside the signer, so bypassed and unprotected requests are not modified. In
required mode, a missing, unknown-length (no `Content-Length`, for example a streamed or chunked
body) or non-replayable body fails the request. A **zero-length** body is not a failure. It has a
known length and gives the valid digest of an empty payload, as RFC 9421 specifies.

`SetBodyDigestEnabled` is obsolete. It configures the default factory of an installed
`ApproovDefaultMessageSigning`, and only logs a warning if no signer is installed.

## TLS Certificate Pinning

`ApproovMessageHandler` wires TLS pinning automatically. Android preserves the platform callback's certificate validation and checks the complete peer chain. iOS evaluates the original native `SecTrust` and then checks the complete native chain, avoiding a second managed revocation policy. Pins are managed by the Approov cloud and updated dynamically.

If you supply your own handler, `ApproovMessageHandler` installs pinning on it for you —
`HttpClientHandler`, `SocketsHttpHandler`, `AndroidMessageHandler` and `NSUrlSessionHandler`
are all covered. You do not need to wire anything by hand:

```csharp
handler.AllowAutoRedirect = false;   // done for you as well, for supported handler types
handler.ServerCertificateCustomValidationCallback =
    (message, cert, chain, errors) =>
        ApproovService.VerifyServerTrust(message, cert, chain, errors);
```

**A certificate callback of your own does not replace pinning.** If the handler already carries
one, Approov pinning is **composed in front of it**: pinning runs first and short-circuits, so a
pin mismatch rejects the connection without ever consulting your callback, and your callback can
only further restrict what pinning already accepted. The hand-wired snippet above therefore still
works (`VerifyServerTrust` is a pure function of the certificate, chain and policy errors, so
re-running it is harmless), but a permissive callback such as `(_, _, _, _) => true` can no
longer disable pin enforcement. A composed callback is logged at warning level.

The default constructor is recommended on iOS because it has access to the original native trust object. The custom-handler constructor disables redirects for supported platform handlers and rejects handlers whose redirect behavior cannot be controlled. For another terminal-handler type, first disable its redirects and use `new ApproovMessageHandler(handler, automaticRedirectsAlreadyDisabled: true)` to acknowledge that security requirement explicitly.

That flag acknowledges **redirects only, not pinning**. Pinning is installed by both constructors, and on the terminal handler of a `DelegatingHandler` chain, whenever the terminal type exposes a certificate callback. If it does not — a hand-written `HttpMessageHandler`, a test double, a transport of your own — the layer cannot pin it and says so at **error** level: requests through that handler are tokenized and signed but *not* pin-checked by the service layer, and you must enforce the Approov pins inside the handler yourself (`ApproovService.VerifyServerTrust` is public for exactly this).

## Token Fetches

Each protected request fetches a token from the SDK. The SDK caches tokens itself. The 3.5.x
failure cache and `SetFailureCacheTTL` are removed, so a network failure is reported for the request
that had it, and the next request tries again.

## Logging

```csharp
ApproovService.SetLoggingLevel(ApproovLogLevel.Debug);
```

Levels: `Off`, `Error`, `Warning`, `Info` (default), `Debug`. A message is emitted only when its
level is at or above the configured level; `Off` suppresses all output.

On Android, the log tag is `ApproovService`. To raise any level except `Off` to `Debug` without a
rebuild, run:

```bash
adb shell setprop log.tag.ApproovService DEBUG
```

`SetLoggingLevel` governs **this service layer's own logging** (initialization, request mutation,
and every fail-open path), which is emitted through a platform sink (`android.util.Log` on Android,
`NSLog`/`os_log` on iOS) that survives release builds. Its scope is the service layer only: the
underlying native Approov SDK manages its own internal logging and exposes no log-level control to
the layer, so `SetLoggingLevel` does not change SDK-internal verbosity. This matches the logging
contract of the other Approov service layers (for example React Native), where the same call gates
the wrapper's logging rather than the SDK's.

## Platform Requirements

| | Android | iOS |
|---|---|---|
| Minimum version | API 23 (Android 6.0) | iOS 15.0 |
| Target framework | `net9.0-android` | `net9.0-ios` |
| SDK artifact | `libs/approov.aar` | `iOS.Binding/libs/Approov.xcframework` |
| Manifest / plist changes | `INTERNET` **and** `ACCESS_NETWORK_STATE` permissions | none |

`ACCESS_NETWORK_STATE` is required. Without it the SDK cannot query connectivity and every token
fetch fails as `InternalError`, even though `Initialize`, `GetDeviceID()` and message signing all
appear to work. See the [README](README.md) for how to fetch and place the SDK binaries.

## Real-world Examples

### Policy-driven mutator: host scoping and offline fallback

A single mutator that skips Approov processing for endpoints that do not need it, and lets requests
proceed when the device is genuinely offline rather than failing the user's action:

```csharp
using Approov;              // ApproovService, IApproovTokenFetchResult, ApproovTokenFetchStatus
using Approov.Util.Sig;     // ApproovDefaultMessageSigning

public sealed class AppPolicyMutator : ApproovServiceMutatorDefault
{
    private static readonly HashSet<string> UnprotectedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "health.example.com", "cdn.example.com"
    };

    // Skip Approov entirely for hosts that do not need it.
    public override bool HandleInterceptorShouldProcessRequest(HttpRequestMessage request)
        => request.RequestUri is not { } uri || !UnprotectedHosts.Contains(uri.Host);

    // Send unprocessed on genuine network failures; keep every other status fail-closed.
    // Tokens only: this host set uses no secret substitution. See the warning below.
    public override bool HandleInterceptorFetchTokenResult(IApproovTokenFetchResult result, string url)
        => result.Status switch
        {
            ApproovTokenFetchStatus.NoNetwork or ApproovTokenFetchStatus.PoorNetwork => false,
            _ => base.HandleInterceptorFetchTokenResult(result, url)
        };
}

// After every successful Initialize, because initialization discards custom mutators.
// Combined signs the requests that the policy lets through.
ApproovService.SetServiceMutator(ApproovDefaultMessageSigning.Combined(new AppPolicyMutator()));
```

Returning `false` from `HandleInterceptorFetchTokenResult` sends the request unprocessed. Throwing
(the default for most failure statuses) aborts the request. A failure on a host that is not an
Approov API domain goes out untouched before this decision.

`false` does more than omit the Approov token. The layer stops at that point, so the request also
goes out without the trace ID header, without header or query parameter secret substitution, and
without an RFC 9421 message signature.

> **If you use Secrets Protection, do not return `false` here.** The request carries the
> **placeholder** value instead of the real secret. The third-party API rejects the call, and the
> placeholder is disclosed to it. Return `false` only when every host this mutator handles relies on
> Approov tokens alone.

A request that proceeds this way is unprotected, so the backend must remain the enforcement point.

### Log rejections with ARC and device ID to your telemetry

Monitoring rejections is a key part of your security strategy. Ideally your backend includes the
**ARC (Approov Rejection Code)** and **device ID** in its error responses when it rejects a request,
and you log those.

**Why server-side values are preferred:**

1. **Avoid a mismatch.** `GetLastARC()` makes no fetch. It returns the ARC of the last fetch that
   the layer made, on any thread. With concurrent requests, that fetch is not always the fetch of
   the request that failed.
2. **Corporate firewall and MITM cases.** If your mutator lets a request proceed on `MitmDetected`,
   the request goes out without a token and no rejection code exists yet for that attempt.
3. **Accuracy and correlation.** Logging the ARC the server actually rejected on gives perfect
   correlation in your dashboards.

```csharp
using HttpResponseMessage response = await client.SendAsync(request);
if (!response.IsSuccessStatusCode)
{
    // Preferred: the ARC your own backend observed and rejected on.
    string? serverArc = response.Headers.TryGetValues("X-Approov-Error-ARC", out var values)
        ? values.FirstOrDefault()
        : null;

    // Fallback only if the server cannot supply it: the ARC of the last fetch the layer made.
    string? arc = serverArc ?? ApproovService.GetLastARC();
    string? deviceId = ApproovService.GetDeviceID();
    Console.WriteLine($"Request rejected. ARC={arc} deviceID={deviceId}");
}
```

A `RejectionException` also carries `ARC` and `RejectionReasons` directly, for the paths where the
layer aborts the request rather than letting it reach your backend.

## Tips

- Keep mutator logic fast and side-effect safe. These hooks run on the request path.
- Subclass `ApproovServiceMutatorDefault` for your policy. To sign as well, install
  `ApproovDefaultMessageSigning.Combined(new YourMutator())`.
- If you override multiple hooks, keep them focused — one concern per hook — for easier testing.
- Re-apply `SetServiceMutator` and any runtime configuration after **every** successful
  `Initialize`, including a re-initialization with the same config.
- Use the asynchronous API. Synchronous `HttpClient.Send` throws `NotSupportedException` rather than
  sending an unprotected request.
- A mutator cannot disable TLS pinning in this layer; see the divergence table in
  [REFERENCE.md](REFERENCE.md).
