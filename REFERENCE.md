# ApproovService API Reference

This reference describes version 3.7.1. The layer follows the Approov 3.7 service-layer
specification, the same as `approov-service-okhttp` 3.7.1.

## Initialization

| Method | Description |
|--------|-------------|
| `ApproovService.Initialize(config, comment?)` | Initializes the SDK. An empty `config` selects bypass mode, but only before a valid initialization. **Every** successful non-empty initialization resets the runtime configuration to the defaults and removes a custom mutator, **also a same-config re-initialization**. Install a custom mutator again after you initialize. Initialize also clears the last ARC. |
| `ApproovService.IsApproovServiceEnabled()` | Returns `true` after a successful `Initialize`, bypass mode included. |
| `ApproovService.IsApproovProtectionEnabled()` | Returns `true` only when the native SDK is active and Approov protection is on. Returns `false` in bypass mode and before initialization. |
| `ApproovService.Version` | The version of this layer, `"3.7.1"`. The layer sets the SDK user property `approov-service-maui/3.7.1`. |
| `IsInitialized()`, `IsApproovEnabled()` | The 3.5.x names. They return the same values as `IsApproovServiceEnabled()` and `IsApproovProtectionEnabled()`. |

A request made before any `Initialize` goes out without Approov processing. The layer does not
throw for it.

## Configuration

| Method | Description |
|--------|-------------|
| `SetTokenHeader(header, prefix?)` | Sets the token header name and prefix. The defaults are `Approov-Token` and `""`. |
| `GetTokenHeader()`, `GetTokenPrefix()` | Return the token header name and the prefix. |
| `SetTraceIDHeader(header?)` | Sets the trace ID header. The default is `Approov-TraceID`. `null` turns it off. |
| `GetTraceIDHeader()` | Returns the trace ID header, or `null`. |
| `SetBindingHeader(header?)` | Hashes the value of this request header into the token when the header is present. A missing header does not change the binding value in the SDK. |
| `SetUseApproovStatusIfNoToken(bool)`, `GetUseApproovStatusIfNoToken()` | With `true`, a request that proceeds with no token carries the fetch status name (for example `NO_NETWORK`) in the token header. Under `CLOSE_FAILURE`, a network failure then proceeds instead of aborting. |
| `SetLoggingLevel(level)` | Sets the log level of this layer: `Off`, `Error`, `Warning`, `Info` or `Debug`. The default is `Info`. You can call it before `Initialize`, and `Initialize` does not reset it. On Android, `adb shell setprop log.tag.ApproovService DEBUG` raises any level except `Off` to `Debug` without a rebuild. The log tag is `ApproovService`. |
| `SetServiceMutator(mutator)` | Installs the service mutator. `null` installs `IApproovServiceMutator.DEFAULT` again. Message signing is a mutator, so this call also controls signing. |
| `GetServiceMutator()` | Returns the installed mutator. |
| `SetBodyDigestEnabled(enabled[, required])` | **Obsolete.** Configures the body digest on the default factory of an installed `ApproovDefaultMessageSigning`. With no signer installed, it only logs a warning. Use `SignatureParametersFactory.SetBodyDigestConfig`. |
| 3.5.x header names | `SetApproovTokenHeader`, `GetApproovTokenHeader`, `SetApproovTraceIDHeader` and `GetApproovTraceIDHeader` stay as obsolete aliases. |

## Service mutators

| Field / type | Description |
|--------------|-------------|
| `IApproovServiceMutator.CLOSE_FAILURE` | The standard decisions. A network failure aborts the request with a retryable `NetworkingErrorException`. `REJECTED` aborts it with `RejectionException`. Other failures abort it with `PermanentException`. |
| `IApproovServiceMutator.ALWAYS_PROCEED` | Lets every failure status proceed with the token and trace headers. The token header holds an empty token, or the status name if `SetUseApproovStatusIfNoToken(true)`. |
| `IApproovServiceMutator.DEFAULT` | The same object as `CLOSE_FAILURE`. This is the mutator after `Initialize`. |
| `ApproovServiceMutatorDefault` | The class of `CLOSE_FAILURE`. Its callbacks are virtual, so a subclass can change one decision and keep the others. |

The rules for an exception from a callback:

- A standard decision (an exception that `CLOSE_FAILURE` or `ALWAYS_PROCEED` throws) keeps its type.
- Any other exception from an app callback fails the request with `HttpRequestException`. The
  message names the callback and the original exception is the `InnerException`.
- `HandlePinningShouldProcessRequest` is present but not consulted. See the divergences table.

The mutator that is in force when the layer first processes a request also governs the
redirects and the resends of that request.

## Request outcomes

The token fetch status selects the channel for each request:

| Status | Request |
|--------|---------|
| `SUCCESS` | A token-protected API. It gets the token header, the trace header, the secure strings and, if a signer is installed, a signature. |
| `UNPROTECTED_URL` | A secrets-only API. It gets the secure strings. It gets no token header and no trace header. |
| `UNKNOWN_URL` | Not an Approov API. The request goes out untouched. |
| `BAD_URL`, or a URL that is not `https` | The request goes out untouched. A configured placeholder is logged at warning level. |
| A failure status | If the host is not a key of the pin set (other than `*`), the request goes out untouched. The mutator is consulted, and only an exception from the app's own mutator aborts the request. If the host is listed, the mutator decides. |

A request that proceeds on a failure status keeps its placeholders. The layer never substitutes
a secure string into a request that is not on a protected channel.

## Substitution

| Method | Description |
|--------|-------------|
| `AddSubstitutionHeader(header, requiredPrefix?)` | Replaces the header value after the prefix with the secure string for that key. |
| `RemoveSubstitutionHeader(header)` | Removes the substitution. |
| `AddSubstitutionQueryParam(key)` | Replaces the value of each occurrence of the query parameter with the secure string for that key. The key is matched literally. |
| `RemoveSubstitutionQueryParam(key)` | Removes the substitution. |
| `AddExclusionURLRegex(pattern)` | Excludes matching URLs from Approov processing. The pattern is also the removal key. |
| `AddExclusionURLRegex(name, pattern)` | Registers the pattern under a removal key. A pattern that does not compile logs an error and adds nothing. |
| `RemoveExclusionURLRegex(nameOrPattern)` | Removes an exclusion. |

The substitution rules:

1. A value is looked up only if it has 1 to 64 characters from `A-Z a-z 0-9 . _ ~ -`. Other values
   are not looked up, and a debug line names the header or the parameter.
2. A failed fetch writes the status name (for example `NO_NETWORK`) in place of the value.
   `UNKNOWN_KEY` leaves the value as the app wrote it.
3. A secure string that a header cannot carry (a control character or non-ASCII) is not
   substituted. A warning names the header and the placeholder stays.
4. Only the query that the app wrote is processed. The query of a redirect target is the
   server's query, and the layer does not look up its values.

## SDK operations

| Method | Description |
|--------|-------------|
| `FetchApproovToken(url)` | Fetches a token for a URL. Do not cache tokens. |
| `FetchSecureString(key, newDef?)` | Fetches or sets a secure string. |
| `FetchCustomJWT(payload)` | Fetches a custom JWT. In bypass mode, returns a `Disabled` result and does not call the SDK. |
| `GetLastARC()` | Returns the ARC of the last fetch that the layer made, on the request path or through a direct method. Returns `""` if there is none. It makes no fetch. |
| `GetDeviceID()` | Returns the Approov device ID, or `null` in bypass mode. |
| `SetDataHashInToken(data)` | Hashes data into the token. |
| `SetInstallAttributes(attrs)` | Sets installation attributes for the token. Throws `InitializationFailureException` if protection is not enabled. |
| `GetServerAdjustedCurrentTimeMS()` | Returns the device clock adjusted to the Approov server clock, in milliseconds since the epoch. Throws if protection is not enabled. |
| `SetDevKey(devKey)` | Sets a developer key for tests. |
| `FetchConfig()` | Returns the latest SDK configuration string. |
| `GetAccountMessageSignature(message)` | Returns a base64 HMAC-SHA256 signature with the account key, or `null` in bypass mode. |
| `GetInstallMessageSignature(message)` | Returns a base64 ASN.1 DER ES256 signature with the install key, or `null` in bypass mode. |
| `GetMessageSignature(message)` | **Deprecated** alias of `GetAccountMessageSignature`. It logs one warning per process. |
| `Precheck()` | **Deprecated.** It makes no fetch. It logs one warning per process and returns. |

An SDK exception from a direct method is thrown as `ApproovException`. The original exception is
the `InnerException`.

## HTTP integration

| Type | Description |
|------|-------------|
| `ApproovHttpClient` | An `HttpClient` subclass that uses `ApproovMessageHandler`. |
| `ApproovMessageHandler` | A `DelegatingHandler` that calls `UpdateRequestWithApproov` and follows redirects itself. See "Redirects and resends". |
| `ApproovService.VerifyServerTrust(request, cert, chain, errors)` | A TLS callback that keeps the platform validation and then checks the Approov pins. |
| `ApproovService.VerifyPinning(request, chainCertificates)` | Checks the Approov pins against a certificate chain. |
| `ApproovService.UpdateRequestWithApproov(request)` | The core request processing. Returns `ApproovUpdateResponse`. |

### Redirects and resends

- The layer never rewrites the `Location` URL.
- Before it protects a redirect target, the layer removes what it added to the previous hop: the
  token and trace headers, the signature headers and any header the mutator added. Each
  substituted value goes back to the app's placeholder.
- The target is then protected as a new request. A secure string is never looked up as a key.
- On a cross-origin redirect, `Authorization`, `Proxy-Authorization`, `Cookie` and the binding
  header are removed. The app's placeholders stay.
- The same rules apply when an app or a retry handler sends the same `HttpRequestMessage` again.
- A WebSocket upgrade request goes out untouched.

### Pinning

- The pin set is looked up by the exact host. Case is ignored and one trailing dot is ignored.
  A key is never a pattern, so `*.example.com` matches no host.
- A listed host with no pins uses the managed trust roots under `*`. If there are none, the
  connection uses OS trust and the layer logs one warning for that host.
- If the pins cannot be read, the connection uses OS trust and the layer logs an error that
  names the host.

## Message signing

Message signing is **off** until you install a signer. To sign with the install and account
signatures:

```csharp
ApproovService.SetServiceMutator(ApproovDefaultMessageSigning.Combined());
```

`Combined(decisions)` makes the decisions of another mutator. The `HandleInterceptorProcessedRequest`
callback of that mutator runs before signing, so the signature covers its changes.

| Type / method | Description |
|---------------|-------------|
| `ApproovDefaultMessageSigning` | A mutator that signs requests. `SetDefaultFactory(f)`, `PutHostFactory(host, f)`. |
| `ApproovDefaultMessageSigning.Combined()` | A signer with both signatures and the `DEFAULT` decisions. |
| `ApproovDefaultMessageSigning.Combined(decisions)` | A signer with both signatures and the decisions of `decisions`. |
| `GenerateDefaultSignatureParametersFactory()` | Install signing over `@method`, `@target-uri`, the token and trace headers, and the optional `Authorization`, `Content-Length` and `Content-Type`, with `created` and a 15 s `expires`. |
| `SignatureParametersFactory` | `SetUseInstallMessageSigning`, `SetUseAccountMessageSigning`, `SetUseInstallAndAccountMessageSigning`, `SetAddCreated`, `SetExpiresLifetime`, `SetAddApproovTokenHeader`, `SetAddApproovTraceIDHeader`, `AddOptionalHeaders`, `SetBodyDigestConfig`. |

The signatures:

- **install**: `alg="ecdsa-p256-sha256"`. The SDK's base64 ASN.1 DER signature is converted to
  the raw R‖S (64 byte) form, as RFC 9421 section 3.3.4 requires.
- **account**: `alg="hmac-sha256"`. The SDK's base64 HMAC is used directly.
- With both selected, the request has one `Signature` and one `Signature-Input` header, with one
  member for each signature over the same components.

The signer signs only a request that carries the token header. The `created` and `expires` times
use the server-adjusted time. `@target-uri` never includes a fragment.

The failure rules:

- **Fail open.** If one signature is not available, the request is signed with the other one.
  The layer logs a warning the first time, then debug lines. If no signature is available, the
  request proceeds unsigned. The layer logs an error the first time, then debug lines.
- **Fail closed.** An unsupported algorithm, or a required `Content-Digest` that cannot be
  made, aborts the request.

## Obsolete APIs

| API | Status in this layer | Replacement |
|-----|----------------------|-------------|
| `SetFailureCacheTTL(seconds)` | Removed in 3.7.1 | None. Each protected request fetches a token. The SDK caches tokens itself. |
| `Precheck()` | Deprecated, no fetch | Fetch a secure string or a token directly. |
| `GetMessageSignature(message)` | Deprecated alias | `GetAccountMessageSignature(message)` |
| `SetBodyDigestEnabled(...)` | Obsolete | `SignatureParametersFactory.SetBodyDigestConfig` |
| `Prefetch()` | Not provided | Token fetches occur on each protected request. |
| `SetProceedOnNetworkFail(proceed)` | Not provided | Install `IApproovServiceMutator.ALWAYS_PROCEED`, or call `SetUseApproovStatusIfNoToken(true)`. |
| `SetApproovInterceptorExtensions(callbacks)` | Not provided | Install an `IApproovServiceMutator` with `SetServiceMutator`. |

## Deliberate divergences from the other service layers

| Behavior | Other layers | This layer |
|----------|--------------|------------|
| `IApproovServiceMutator.HandlePinningShouldProcessRequest` | okhttp, retrofit, HttpsUrlConnection and the URLSession layers consult it. | **Present but not consulted.** The pin check is the TLS trust decision itself, so a "skip" answer accepts the certificate. The specification lists this layer among the stacks that do not consult the hook. |
| Caller-supplied handler with its own TLS callback | No equivalent injection point. | Approov pinning runs **in front of** the caller's callback and short-circuits. A permissive callback cannot turn off pinning. The layer logs the composition at warning level. |
| Synchronous `HttpClient.Send` | Not applicable. | Throws `NotSupportedException`, so a request does not go out unprotected. |
| Pin changes (`ForceApplyPins`, a configuration change, the first pins after the first token fetch) | okhttp checks the pins against the connection on every request. | .NET does not give the layer the certificate of a pooled connection. When the pin set changes, the handler from the parameterless constructor sends new requests through a new transport, so a connection checked against the old pins is not used again. A caller-supplied handler cannot be made again: its open connections stay in use, and the layer logs a warning once for each change. For a caller-supplied `SocketsHttpHandler`, set `PooledConnectionLifetime` to limit how long a connection stays in use. |
