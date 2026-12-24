# Advanced Options

The Approov Package for .NET MAUI HttpClient works through `ApproovHttpClient` and `ApproovMessageHandler`. After you call `ApproovService.Initialize` with your account ID, the package adds an Approov token to each request to your API domains. The token is a signed JWT that provides proof of attestation, which your backend can check.

A standard integration needs nothing from this document. You add the dependency, initialize, and use the client, as the [README](README.md) shows. The options below change the defaults for apps with specific needs. Every method in this document is in [REFERENCE.md](REFERENCE.md).

| What you need | Read |
| :--- | :--- |
| Understand what reaches your backend | [What each request carries](#what-each-request-carries), then [What happens by default](#what-happens-by-default) |
| Change how a failed token fetch is handled | [What happens by default](#what-happens-by-default), then [Service mutators](#service-mutators) |
| Protect request contents with signatures | [Message signing](#message-signing) |
| Replace an embedded API secret | [Secure strings](#secure-strings) |
| Configure startup or runtime activation | [Initialize, then configure](#initialize-then-configure), then [Bypass initialization](#bypass-initialization) |
| Use your own `HttpMessageHandler` | [Custom message handler](#custom-message-handler) |
| Investigate an unexpected result | [Diagnostics](#diagnostics), then [What happens by default](#what-happens-by-default) |

## What each request carries

What the package adds to a request depends on two things:

* the kind of host: a token-protected API domain, a secrets-only API domain, or a host that you did not add to Approov
* the outcome of the token fetch for the request

| Request goes to | Outcome | What the package adds |
| :--- | :--- | :--- |
| a token-protected domain: an API domain you added to Approov | `SUCCESS` | the token header, and the trace header when the SDK gives a trace ID. Your secure strings, or the [status of each one that the package did not get](#secure-strings). The signatures, once you install [message signing](#message-signing). A validated connection. |
| a secrets-only domain: an API domain you added with `approov api -add <domain> -noApproovToken` | `UNPROTECTED_URL` | your secure strings, or the status of each one that the package did not get. A validated connection. No token or trace header, and no signatures. |
| a host not added to Approov | `UNKNOWN_URL` | nothing. The connection relies on the device trust store. |
| a host added to Approov | a failure status | depends on the service mutator (see [What happens by default](#what-happens-by-default)) |
| a host not added to Approov | a failure status | nothing. A standard mutator never fails the request. |

A failure status means that the app did not complete the attestation. For example, there was no network, or the app did not reach the Approov service. A request that proceeds on a failure status carries the token header with an empty token after any prefix. With [`SetUseApproovStatusIfNoToken(true)`](#fetch-status-in-the-token-header), it carries the status name instead. It also carries the trace header when the SDK gives a trace ID, and the signatures if you installed message signing. It carries no secure strings.

The headers your backend can receive:

* `Approov-Token` carries the Approov token. It is empty, or holds the status name, when no token was fetched. Only your backend can tell from the token whether the app passed. See [Approov tokens](https://docs.approov.io/core-concepts/approov-tokens/architecture-and-security/).
* `Signature` and `Signature-Input` carry the signatures, once you install [message signing](#message-signing).
* `Approov-TraceID` is an optional debug header. Your backend passes it through unchanged.

A request that is not https never gets a token header, a trace header, a secure string or a signature. Whatever the token fetch outcome, the package validates the TLS connection to each domain you added (see [Connection validation](#connection-validation)).

## What happens by default

For each request it processes, `ApproovMessageHandler` fetches an Approov token for the request URL. It does not process a request before `Initialize` or in [bypass mode](#bypass-initialization), a WebSocket upgrade, or a request to an [excluded URL](#url-exclusions). It then applies the decisions of the installed [service mutator](#service-mutators). The package provides three standard mutators:

* `IApproovServiceMutator.CLOSE_FAILURE` keeps the 3.5.x token decisions for your API domains. A failed token fetch fails the request in the app, with the 3.5.x `ApproovException` types.
* `IApproovServiceMutator.ALWAYS_PROCEED` never fails a request because of its token fetch. The request is sent, and your backend decides. Your backend is then the enforcement point.
* `IApproovServiceMutator.DEFAULT` is the mutator after `Initialize` and after `SetServiceMutator(null)`. In 3.7.x it is `CLOSE_FAILURE`.

To always proceed:

```csharp
ApproovService.SetServiceMutator(IApproovServiceMutator.ALWAYS_PROCEED);
```

In the table below, "a listed host" is an API domain you added to Approov, of either kind. The package knows it as a key of the SDK pin set.

| Token fetch status | `CLOSE_FAILURE` (default) | `ALWAYS_PROCEED` |
| :--- | :--- | :--- |
| `SUCCESS` | proceeds with the token, the trace header, the secure strings and, with message signing installed, the signatures | same |
| `UNPROTECTED_URL` (secrets-only API) | proceeds with the secure strings only | same |
| `UNKNOWN_URL` (host not added to Approov) | proceeds with no Approov change | same |
| `NO_APPROOV_SERVICE`, listed host | proceeds with an empty token header (or the status) and no secure strings | same |
| `NO_NETWORK`, `POOR_NETWORK`, `MITM_DETECTED`, listed host | fails with `NetworkingErrorException`, which you can retry. With `SetUseApproovStatusIfNoToken(true)` it proceeds with the status in the token header instead | proceeds with an empty token header (or the status) and no secure strings |
| `REJECTED`, listed host | fails with `RejectionException`, which carries the ARC and the rejection reasons | proceeds with an empty token header (or the status) and no secure strings |
| `BAD_URL` (a URL that is not `https`, or that the SDK cannot parse), listed host | fails with `PermanentException` | proceeds with no Approov change |
| any other failure status (`INTERNAL_ERROR`, ...), listed host | fails with `PermanentException` | proceeds with an empty token header (or the status) and no secure strings |
| any failure status, host not listed, or any host before the app has its first Approov configuration | proceeds with no Approov change. No standard mutator fails it | same |

"The status" in this table means the status name in the token header, after any prefix, when you set [`SetUseApproovStatusIfNoToken(true)`](#fetch-status-in-the-token-header). A request that proceeds with the token header also gets the trace header when the SDK gives a trace ID. It gets the signatures if you installed message signing.

`NO_APPROOV_SERVICE` means that the app did not reach the Approov service. Requests to your API domains then go out with an empty token header (or the status) under both standard mutators.

These are the token fetch decisions only. Under both mutators, these still fail the request:

* a TLS connection that fails validation
* an abort that your own hooks ask for
* a required body digest that cannot be made, or an unsupported signature algorithm

## Service mutators

A service mutator is the one place where your app changes the decisions of the package. Implement `IApproovServiceMutator`, or subclass `ApproovServiceMutatorDefault` and override only the hooks you need. Every hook of `ApproovServiceMutatorDefault` is virtual. [REFERENCE.md](REFERENCE.md#service-mutators) lists the hooks.

Use a mutator to:

* apply app-specific policy without a fork of the package
* add telemetry on rejections or network failures
* skip Approov processing for health checks or local endpoints
* change what happens when a token fetch fails

This example lets `MITM_DETECTED` proceed with no Approov header, and keeps the other decisions:

```csharp
public class MyMutator : ApproovServiceMutatorDefault
{
    public override bool HandleInterceptorFetchTokenResult(
        IApproovTokenFetchResult result, string url)
    {
        if (result.Status == ApproovTokenFetchStatus.MitmDetected)
            return false; // proceed with no Approov header

        return base.HandleInterceptorFetchTokenResult(result, url);
    }
}
```

Install your mutator after `Initialize`:

```csharp
ApproovService.Initialize("<your-approov-account-id>");
ApproovService.SetServiceMutator(new MyMutator());
```

To sign the requests that your mutator lets through, give it to a signer. The `HandleInterceptorProcessedRequest` hook of your mutator runs before signing, so the signature covers its changes:

```csharp
ApproovService.SetServiceMutator(ApproovDefaultMessageSigning.Combined(new MyMutator()));
```

The rules for an exception from a hook on the request path:

* To abort a request, throw `HttpRequestException` from your hook. It reaches your code unchanged.
* Any other exception from your hook fails the request with `HttpRequestException`. The message names the hook, and your exception is the `InnerException`. The package logs the failure at error level.
* This rule includes an `ApproovException` that your hook rethrows from a direct method, for example `FetchSecureString`.
* An exception from the standard decisions of `ApproovServiceMutatorDefault` keeps its `ApproovException` type, also when your subclass calls `base`.
* For a failure status on a host that you did not add to Approov, the package still calls `HandleInterceptorFetchTokenResult`. An exception from your own code aborts the request. An exception from a standard decision is ignored, and the request goes out with no Approov change.

The mutator that is in force when the package first processes a request governs all the redirects and resends of that request.

Keep the hooks fast and free of side effects, because they run on the request path.

## Fetch status in the token header

By default, a network failure on an API domain fails the request with a retryable `NetworkingErrorException`. To let the request proceed and tell your backend why it has no token:

```csharp
ApproovService.SetUseApproovStatusIfNoToken(true);
```

With this flag, `CLOSE_FAILURE` lets `NO_NETWORK`, `POOR_NETWORK` and `MITM_DETECTED` proceed. A request that proceeds with no token carries the status name, for example `NO_NETWORK` or `NO_APPROOV_SERVICE`, in the token header after the prefix. Without the flag, it carries an empty token after the prefix. `REJECTED` still fails under `CLOSE_FAILURE`. A request that proceeds on a failure status keeps its secure string placeholders.

## Message signing

Message signing is off until you install a signer. `ApproovDefaultMessageSigning` adds RFC 9421 `Signature` and `Signature-Input` headers to each request that carries the token header. The signatures:

* **Install signature**: `alg="ecdsa-p256-sha256"`, signature id `install`. The per-install device key signs it. The SDK returns an ASN.1 DER signature, which the package sends in the raw R||S (64 byte) form that RFC 9421 section 3.3.4 requires. Your backend can check it only if the Approov token carries the install public key. Turn that on for your account with `approov policy -setInstallPubKey on` (see [installation message signing](https://docs.approov.io/operations/message-signing/installation/)).
* **Account signature**: `alg="hmac-sha256"`, signature id `account`. The account key signs it (see [account message signing](https://docs.approov.io/operations/message-signing/account/)).

To sign with both, as one `Signature` dictionary with two members:

```csharp
ApproovService.Initialize("<your-approov-account-id>");
ApproovService.SetServiceMutator(ApproovDefaultMessageSigning.Combined());
```

To sign with the install signature only, as the 3.5.x default did:

```csharp
ApproovService.SetServiceMutator(new ApproovDefaultMessageSigning()
    .SetDefaultFactory(ApproovDefaultMessageSigning.GenerateDefaultSignatureParametersFactory()));
```

The default factory covers `@method`, `@target-uri`, the token header and the trace header. It also covers `Authorization` and `Content-Type` when the request has them, and `Content-Length` when the content has a known length and the request is not chunked. It adds `created` and an `expires` 15 seconds later. The `created` and `expires` times use the Approov server time.

Do not write a default port, for example `:443` for https, in a request URL. The package signs `@target-uri` as the URL is sent, with no default port, no user information and no fragment. A backend that rebuilds the URL in another form cannot check the signature.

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

To cover one query parameter, add `@query-param` with the encoded name of the parameter:

```csharp
baseParams.AddComponentIdentifier(new StringItem("@query-param", new[] { ("name", "user_id") }));
```

The parameter must occur exactly once in the query. If it is absent or occurs more than once, the request goes out unsigned. Cover `@query` if a parameter can repeat.

Signing is fail-open for operational failures. If one signature is not available, the request is signed with the other. If no signature is available, the request proceeds unsigned. The first missing signature is logged at warning level, and the first unsigned request at error level. After that, the package logs them at debug level. An unsupported algorithm, or a required body digest that cannot be made, fails the request with `InvalidOperationException`.

`SetServiceMutator(null)` installs `IApproovServiceMutator.DEFAULT`, which does not sign.

### Body digest

A signer can compute a `Content-Digest` for a request with a body of known length, and sign it. The default factory makes an optional SHA-256 digest. To make it required:

```csharp
var factory = ApproovDefaultMessageSigning.GenerateDefaultSignatureParametersFactory()
    .SetBodyDigestConfig(ApproovDefaultMessageSigning.DIGEST_SHA256, required: true);
ApproovService.SetServiceMutator(new ApproovDefaultMessageSigning().SetDefaultFactory(factory));
```

The signer makes the digest, so a request that the package does not sign is not changed. In required mode, a request with no body, or a body of unknown length (for example a streamed or chunked body), fails. A zero-length body is not a failure. It has a known length and gives the digest of an empty payload, as RFC 9421 specifies.

`SetBodyDigestEnabled` is obsolete. It changes only the default factory of an `ApproovDefaultMessageSigning` that is already installed. With no signer installed, it does nothing and logs a warning.

## Header names

You can change the name of the token header and the trace header, and the prefix in front of the token. By default, the token goes in `Approov-Token` with no prefix, and the trace ID in `Approov-TraceID`.

```csharp
ApproovService.SetTokenHeader("Authorization", "Bearer ");   // default "Approov-Token", no prefix
ApproovService.SetTraceIDHeader(null);                       // default "Approov-TraceID", null turns it off
```

Each `Initialize` that is not ignored puts these back to their defaults, so set them after it.

## Bypass initialization

Initialize with an empty string instead of the account ID to start the package in bypass mode. In bypass mode the package is enabled but protects nothing: `IsApproovServiceEnabled()` is `true` and `IsApproovProtectionEnabled()` is `false`. In this mode:

* requests through `ApproovHttpClient` go out with no Approov processing. There is no token, signature, secure string or Approov connection validation, only OS trust.
* `FetchApproovToken`, `FetchSecureString` and `FetchCustomJWT` return a result without a call to the SDK. `GetDeviceID` and the message signature methods return `null`.
* `SetInstallAttributes` and `GetServerAdjustedCurrentTimeMS` throw `InitializationFailureException`.

Before any `Initialize`, a request is handled the same way as in bypass mode. It is neither failed nor held.

```csharp
ApproovService.Initialize("");
```

Use bypass mode, for example, while your app gets the account ID remotely. The README example also uses it as a guard, in case the account ID does not reach the app intact.

A later `Initialize` with the account ID turns Approov on, if the SDK accepts it. Like each `Initialize` that is not ignored, it resets the configuration to its defaults, so make your configuration calls again after it. An `ApproovHttpClient` that you made before protects its requests from then on.

In bypass mode, `Initialize("")` again resets the configuration. Once protection is on, the package ignores `Initialize("")` and resets nothing. You cannot use it to put the app back in bypass mode. The SDK rejects a later `Initialize` with a different account ID or a different comment. The package then throws `InitializationFailureException`, and its state does not change.

## Initialize, then configure

You normally initialize the package once, when the app starts. Call `Initialize` and handle any exception it throws. Then make every configuration call your app needs, for example:

* the token, trace and binding headers, and `SetUseApproovStatusIfNoToken`
* the substitution headers and query parameters
* the exclusions
* the service mutator, and so message signing
* the logging level

Until your configuration calls run, requests use the defaults: the `CLOSE_FAILURE` mutator, the token header `Approov-Token` with no prefix, no binding, no exclusions, no substitutions, message signing off, and logging at `Info`. A configuration change applies only to requests that the package processes after the call.

```csharp
ApproovService.Initialize("<your-approov-account-id>");
ApproovService.SetServiceMutator(IApproovServiceMutator.ALWAYS_PROCEED);
```

Each `Initialize` that is not ignored resets these settings to their defaults:

* the token, trace and binding headers, and the token prefix
* `SetUseApproovStatusIfNoToken`
* the substitutions and the exclusions
* the service mutator, and so message signing

It also clears `GetLastARC()`. It keeps the logging level. A discarded custom mutator or binding header is logged at warning level. Two kinds of `Initialize` change nothing: `Initialize("")` after protection is on, and an `Initialize` that the SDK rejects.

If a library or a platform bootstrap initializes the package for you, it configures nothing. Make your configuration calls after the last `Initialize`, before the app sends requests to your API domains.

## Token binding

[Token binding](https://docs.approov.io/backend-integration/token-binding/) ties the Approov token to the value of a header on the request, typically an OAuth `Authorization` header. A token then cannot be used again with different credentials.

```csharp
ApproovService.SetBindingHeader("Authorization");
```

When the request carries the header, the package hashes its complete value into the token. Your backend can then check that the token was issued for that credential. The binding value is SDK state for the whole app: a request without the configured header leaves the current binding unchanged. Use automatic binding only for a header that every protected request carries.

For manual binding outside automatic request processing:

```csharp
ApproovService.SetDataHashInToken("order-123");
var tokenResult = ApproovService.FetchApproovToken("https://api.example.com/orders");
```

Do not mix `SetDataHashInToken` with `SetBindingHeader`. Both use the same SDK state, and automatic request processing replaces that state when a request carries the configured header.

## Secure strings

[Secure strings](https://docs.approov.io/backend-integration/secure-strings/) let you remove API keys and other secrets from your app. An app that passes attestation gets them at runtime from the Approov service. You put a placeholder in a request header or query parameter, and the package replaces it with the secret before the request is sent.

```csharp
ApproovService.AddSubstitutionHeader("X-Api-Key", null);          // the whole value is the key
ApproovService.AddSubstitutionHeader("Authorization", "Bearer "); // the value after the prefix is the key
ApproovService.AddSubstitutionQueryParam("api_key");

var request = new HttpRequestMessage(HttpMethod.Get, "https://api.example.com/data");
request.Headers.Add("X-Api-Key", "your-placeholder");
await client.SendAsync(request); // X-Api-Key carries the secret
```

The package substitutes a secure string only in an https request to a token-protected API (`SUCCESS`) or a secrets-only API (`UNPROTECTED_URL`). The other rules:

* A value is looked up only if it has 1 to 64 characters from `A-Z a-z 0-9 . _ ~ -`.
* If the fetch fails, the package writes the status name, for example `NO_NETWORK`, in place of the value, and the request goes ahead. `UNKNOWN_KEY` leaves the value as you wrote it.
* A secret that a header or the URL cannot carry is not substituted. A warning names the header or the parameter.
* A query parameter name is matched literally, and every occurrence is substituted.
* The package does not encode a secret that it puts in the query. A `+` stays a `+`, and a backend that decodes the query as a form reads it as a space.

Remove a registration with `RemoveSubstitutionHeader` or `RemoveSubstitutionQueryParam`.

## URL exclusions

A request whose URL matches an exclusion pattern is sent with no Approov processing and no token fetch. The pattern is not anchored, and the package matches it against the full URL, query included. Use `^` and `$` to match the whole URL. The default `HandleInterceptorShouldProcessRequest` applies the exclusions, so a mutator that overrides it without a call to `base` drops them.

```csharp
ApproovService.AddExclusionURLRegex("^https://api\\.example\\.com/health.*");
```

The named overload `AddExclusionURLRegex(name, pattern)` adds the pattern under a removal key. A pattern that does not compile logs an error and adds nothing. Connection validation still applies to an excluded request.

## Connection validation

Pinning is the check that the server certificate chain of a TLS connection contains a public key that Approov configured for the domain. For each domain you added to Approov, the package checks the connection against the certificate public keys configured for that domain. For a domain with none, it uses the [Managed Trust Roots](https://docs.approov.io/security-configuration/dynamic-pinning/#managed-trust-roots) that Approov maintains for the account. The Approov service manages the pins and updates them at runtime.

The rules:

* The platform validation of the certificate runs first. The package cannot accept a certificate that the platform rejects.
* On Android, the package checks the certificate chain that the platform validated. On iOS, it evaluates the native `SecTrust` and then checks its chain.
* A connection that fails the check fails with the TLS error of the platform handler: the same exception that the handler raises for any certificate that it does not trust. With `SocketsHttpHandler`, and on Android, this is `HttpRequestException`. On iOS the type comes from `NSUrlSessionHandler`.
* If the pins cannot be read, the connection relies on OS trust, and the package logs an error that names the host.
* A domain with no pins and no Managed Trust Roots relies on OS trust, with one warning for that host.
* A mutator cannot turn off the check. The package does not consult `HandlePinningShouldProcessRequest`, because the check runs in the TLS certificate callback, which is the trust decision for the connection.
* When the pin set changes, the handler from the parameterless constructor sends new requests through a new platform handler. A caller-supplied handler keeps its open connections, and the package logs a warning.

## Custom message handler

By default `ApproovHttpClient` builds the platform handler for you. On iOS, use the parameterless constructor when you can, because it has access to the original native trust object. If your code uses a customized handler, for example with other timeouts or a cookie container, pass it in:

```csharp
var inner = new HttpClientHandler { /* your configuration */ };
using var client = new HttpClient(new ApproovMessageHandler(inner));
```

`HttpClientHandler`, `SocketsHttpHandler`, `AndroidMessageHandler` and `NSUrlSessionHandler` are the supported terminal handler types. On the terminal handler of the chain, the package:

* turns off automatic redirects, so that each redirect target gets its own Approov processing
* installs the connection validation in front of any certificate callback that the handler already has

The validation runs first and short-circuits, so a pin mismatch rejects the connection without a call to your callback. A permissive callback, for example `(_, _, _, _) => true`, cannot turn off the validation. The package logs the composition at warning level.

For any other terminal handler type, turn off its redirects yourself and pass `true`:

```csharp
using var client = new HttpClient(
    new ApproovMessageHandler(inner, automaticRedirectsAlreadyDisabled: true));
```

That flag acknowledges redirects only. The package still installs the validation when the terminal type has a certificate callback. If it has none, the package logs an error. You must then check the Approov pins in the handler yourself, for example with `ApproovService.VerifyServerTrust`.

Use the asynchronous API. The synchronous `HttpClient.Send` throws `NotSupportedException`.

## Redirects and resends

`ApproovMessageHandler` follows redirects itself. For each redirect:

* The package never rewrites the `Location` URL. It does not look up the values in the query of the server.
* The package removes what it added to the previous hop: the token, trace and signature headers, and any header that the mutator added. Each substituted secret goes back to your placeholder.
* On a redirect to another origin (scheme, host or port), the package also removes `Authorization` and `Proxy-Authorization`. It keeps `Cookie`, the binding header and your other headers. The .NET redirect handler also removes `Authorization` and keeps `Cookie`.
* The target is protected as a new request, with a token fetched for the target URL and the mutator of the original request. Your placeholders are substituted only if the target is an API domain.
* A redirect never goes from https to http.

The same rules apply when your code or a retry handler sends the same `HttpRequestMessage` again.

## Stale protection refresh

This package does not refresh stale protection. The package protects a request in `ApproovMessageHandler.SendAsync`, just before the platform handler gets it. It cannot run code after that point.

The platform handler can hold the request, for example while it waits for a connection or while the device sleeps. The request then goes out with the token and signatures it got. Your backend can then reject an expired token or signature. A redirect and a resend of the same `HttpRequestMessage` get new protection.

## WebSockets

WebSockets are not supported. A request that carries `Upgrade: websocket` goes out with no Approov change: no token fetch, no token or trace header, no secure string and no signature.

## Diagnostics

Set the logging level of the package with `SetLoggingLevel`:

```csharp
ApproovService.SetLoggingLevel(ApproovLogLevel.Debug);
```

The levels are `Off`, `Error`, `Warning`, `Info` (the default) and `Debug`. Each level writes its own messages and those of the levels above it. `Off` writes nothing. You can call it before `Initialize`, and `Initialize` does not reset it.

The log sinks:

* On Android, the package writes to logcat with the tag `ApproovService`. To raise any level except `Off` to `Debug` with no rebuild, run `adb shell setprop log.tag.ApproovService DEBUG`.
* On iOS, the package writes with `Console.WriteLine`. Each line starts with `[ApproovService]` and the level.

Both sinks work in release builds. `SetLoggingLevel` controls the logging of this package only. The native Approov SDK controls its own logging.

At `Debug`, the package writes one line for each token fetch on the request path. The line has the [loggable form](https://docs.approov.io/core-concepts/approov-tokens/architecture-and-security/#loggable-tokens) of the token, never the token itself. At the default level, the package writes no line for each request. For example, on Android:

```
D/ApproovService: Token for https://api.example.com/v1/items: {"did":"...","exp":1757400000,"arc":"IXPSB7TRK26LXE3M", ...}
```

The URL in the line has no user information, query or fragment, so no query value is logged. The `arc` claim, the Attestation Response Code, tells why attestation gave that result. To decode it, run `approov token -showArcInfoCurl`, or see [decoding an Attestation Response Code](https://docs.approov.io/app-integration/frontend/attestation/#decoding-an-attestation-response-code). `GetLastARC()` returns the ARC of the last fetch that the package made.

A secure string that the package does not deliver is logged at `Debug`, with the header or parameter name and the status. A placeholder left on a request that is not https, or whose token fetch returned `BAD_URL`, is logged at `Warning`.

## Platform requirements

| | Android | iOS |
|---|---|---|
| Minimum version | API 23 (Android 6.0) | iOS 15.0 |
| Target framework | `net9.0-android` | `net9.0-ios` |
| SDK artifact | `libs/approov.aar` | `iOS.Binding/libs/Approov.xcframework` |
| Manifest or plist changes | the `INTERNET` and `ACCESS_NETWORK_STATE` permissions, and `tools:replace="android:label"` | none |

`ACCESS_NETWORK_STATE` is required. Without it the SDK cannot query connectivity, and every token fetch fails with `INTERNAL_ERROR`. `Initialize`, `GetDeviceID()` and message signing still appear to work. See the [README](README.md) for how to get and place the SDK binaries.

The repository contains:

* `ApproovService.MAUI`: the package, for `net9.0-android` and `net9.0-ios`
* `iOS.Binding`: the Objective-C binding project for the Approov iOS SDK
* `libs/`: the place for `approov.aar` (see [libs/README.md](libs/README.md))
* `iOS.Binding/libs/`: the place for `Approov.xcframework` (see [iOS.Binding/libs/README.md](iOS.Binding/libs/README.md))
* `ApproovService.MAUI.Tests`: the xUnit tests for the shared code

## Examples

### Policy mutator: host scope and offline fallback

This mutator skips Approov processing for hosts that do not need it. It lets a request proceed when the device is offline, and keeps the other decisions:

```csharp
using Approov;              // ApproovService, IApproovTokenFetchResult, ApproovTokenFetchStatus
using Approov.Util.Sig;     // ApproovDefaultMessageSigning

public sealed class AppPolicyMutator : ApproovServiceMutatorDefault
{
    private static readonly HashSet<string> UnprotectedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "health.example.com", "cdn.example.com"
    };

    // Keep the exclusions of the base class, and also skip these hosts.
    public override bool HandleInterceptorShouldProcessRequest(HttpRequestMessage request)
        => base.HandleInterceptorShouldProcessRequest(request)
            && (request.RequestUri is not { } uri || !UnprotectedHosts.Contains(uri.Host));

    // Send with no Approov header on a network failure. Keep every other decision.
    public override bool HandleInterceptorFetchTokenResult(IApproovTokenFetchResult result, string url)
        => result.Status switch
        {
            ApproovTokenFetchStatus.NoNetwork or ApproovTokenFetchStatus.PoorNetwork => false,
            _ => base.HandleInterceptorFetchTokenResult(result, url)
        };
}

// After each Initialize, because Initialize removes a custom mutator.
// Combined signs the requests that the policy lets through.
ApproovService.SetServiceMutator(ApproovDefaultMessageSigning.Combined(new AppPolicyMutator()));
```

When `HandleInterceptorFetchTokenResult` returns `false` on a failure status, the request goes out with no token header, no trace header and no signature. A request that proceeds on a failure status keeps its secure string placeholders, whatever the hook returns. The request is unprotected, so your backend must stay the enforcement point. A failure on a host that you did not add to Approov goes out with no Approov change, whatever the hook returns.

### Log rejections with the ARC and the device ID

When your backend rejects a request, it is best to return the ARC (Attestation Response Code) in the error response, and log that value. The reasons:

1. `GetLastARC()` makes no fetch. It returns the ARC of the last fetch that the package made, on any thread. With concurrent requests, that fetch is not always the fetch of the request that failed.
2. If your mutator lets a request proceed on `MitmDetected`, the request goes out without a token. No ARC exists for that attempt.
3. The ARC that the server used for the decision gives the correct value in your dashboards.

```csharp
using HttpResponseMessage response = await client.SendAsync(request);
if (!response.IsSuccessStatusCode)
{
    // Preferred: the ARC that your own backend saw and rejected.
    string? serverArc = response.Headers.TryGetValues("X-Approov-Error-ARC", out var values)
        ? values.FirstOrDefault()
        : null;

    // Fallback only if the server cannot supply it: the ARC of the last fetch.
    string arc = serverArc ?? ApproovService.GetLastARC();
    string? deviceId = ApproovService.GetDeviceID();
    Console.WriteLine($"Request rejected. ARC={arc} deviceID={deviceId}");
}
```

A `RejectionException` also carries `ARC` and `RejectionReasons`, for a request that the package fails before it reaches your backend.
