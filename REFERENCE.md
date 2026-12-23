# ApproovService API Reference

This reference describes version 3.7.1 of the Approov Package for .NET MAUI HttpClient. It lists every public type and member. The section [Platform limits](#platform-limits) lists the differences from `approov-service-okhttp` 3.7.1. The names below are the C# names. [ADVANCED.md](ADVANCED.md) explains the behavior in more detail.

The types are in three namespaces:

* `Approov`: `ApproovService`, the HTTP types, the service mutators, the result and status types, and the exceptions.
* `Approov.Util.Sig`: message signing.
* `Approov.Util.HttpSfv`: the structured field values that message signing uses.

## Initialization and state

| Member | Description |
|--------|-------------|
| `ApproovService.Initialize(string config, string? comment = null)` | Initializes the package with the Approov account ID. The layer gives the account ID and the comment to the SDK unchanged, and the layer does not store the account ID. An empty `config` selects bypass mode. Each `Initialize` that is not ignored resets the configuration to the defaults (see below). If the SDK rejects the call, the method throws `InitializationFailureException` with the SDK error as the `InnerException`, writes an error log line, and changes nothing. |
| `ApproovService.IsApproovServiceEnabled()` | Returns `true` after an `Initialize` succeeds, bypass mode included. The package then processes requests. |
| `ApproovService.IsApproovProtectionEnabled()` | Returns `true` only when the SDK is initialized and Approov protection is on. Returns `false` in bypass mode and before `Initialize`. |
| `ApproovService.IsInitialized()` | The 3.5.x name of `IsApproovServiceEnabled()`. It returns the same value. |
| `ApproovService.IsApproovEnabled()` | The 3.5.x name of `IsApproovProtectionEnabled()`. It returns the same value. |
| `ApproovService.Version` | The constant `"3.7.1"`. At initialization the layer sets the SDK user property `approov-service-maui/3.7.1`. |

The rules for `Initialize`:

* An `Initialize` that is not ignored resets the configuration to the defaults. This includes the token, trace and binding headers, the prefix and `SetUseApproovStatusIfNoToken`. It also includes the substitutions, the exclusions and the service mutator. Message signing is a mutator, so it is off again. The last ARC is cleared. The logging level is kept.
* `Initialize("")` before any initialization, or in bypass mode, selects bypass mode and resets the configuration.
* `Initialize("")` after protection is on is ignored. It resets nothing, and the layer writes an info log line.
* A non-empty account ID always goes to the SDK. The same account ID and comment again is a success, and the configuration is reset. The SDK rejects a different account ID or comment. The layer then throws, and its state does not change.
* A request made before any `Initialize` goes out without Approov processing. The layer does not throw for it and does not hold it.

## Configuration

| Member | Description |
|--------|-------------|
| `SetTokenHeader(string header, string? prefix = "")` | Sets the token header name and the prefix. The defaults are `Approov-Token` and `""`. A `null` prefix is the same as `""`. |
| `GetTokenHeader()`, `GetTokenPrefix()` | Return the token header name and the prefix. |
| `SetTraceIDHeader(string? header)` | Sets the trace ID header. The default is `Approov-TraceID`. `null` turns the trace header off. |
| `GetTraceIDHeader()` | Returns the trace ID header, or `null`. |
| `SetBindingHeader(string? header)` | Hashes the value of this request header into the token when the request carries the header. A request without the header does not change the binding value in the SDK. `null` turns automatic binding off. |
| `GetBindingHeader()` | Returns the binding header, or `null`. |
| `SetUseApproovStatusIfNoToken(bool use)` | With `true`, a request that proceeds with no token carries the fetch status name, for example `NO_NETWORK`, in the token header after the prefix. Under `CLOSE_FAILURE`, `NO_NETWORK`, `POOR_NETWORK` and `MITM_DETECTED` then proceed and do not abort. The default is `false`. |
| `GetUseApproovStatusIfNoToken()` | Returns the flag. |
| `SetLoggingLevel(ApproovLogLevel level)` | Sets the log level of the package. The default is `Info`. You can call it before `Initialize`, and `Initialize` does not reset it. |
| `SetServiceMutator(IApproovServiceMutator? mutator)` | Installs the service mutator. `null` installs `IApproovServiceMutator.DEFAULT` again. Message signing is a mutator, so this call also turns signing on or off. |
| `GetServiceMutator()` | Returns the installed mutator. |
| `SetApproovTokenHeader(string header, string prefix = "")` | Obsolete. The 3.5.x name of `SetTokenHeader`. |
| `GetApproovTokenHeader()` | Obsolete. Returns the tuple `(string header, string prefix)`. Use `GetTokenHeader` and `GetTokenPrefix`. |
| `SetApproovTraceIDHeader(string? header)`, `GetApproovTraceIDHeader()` | Obsolete. The 3.5.x names of `SetTraceIDHeader` and `GetTraceIDHeader`. |
| `SetBodyDigestEnabled(bool enabled)`, `SetBodyDigestEnabled(bool enabled, bool required)` | Obsolete. If the installed mutator is an `ApproovDefaultMessageSigning` with a default factory, the call sets the SHA-256 body digest on that factory. With no such signer, the call does nothing and logs a warning. A signer installed later does not get the setting. Use `SignatureParametersFactory.SetBodyDigestConfig`. |

## Substitution and exclusion

| Member | Description |
|--------|-------------|
| `AddSubstitutionHeader(string header, string? requiredPrefix)` | Replaces the header value after the prefix with the secure string for that key. A `null` prefix is the same as `""`. |
| `RemoveSubstitutionHeader(string header)` | Removes the substitution header. |
| `GetSubstitutionHeaders()` | Returns a copy of the substitution headers and their prefixes, as `Dictionary<string, string>`. |
| `AddSubstitutionQueryParam(string key)` | Replaces the value of each occurrence of the query parameter with the secure string for that key. The parameter name is matched literally. The secret is not encoded: a backend that decodes the query as a form reads a `+` as a space. |
| `RemoveSubstitutionQueryParam(string key)` | Removes the substitution query parameter. |
| `GetSubstitutionQueryParams()` | Returns a copy of the substitution query parameters, as `HashSet<string>`. |
| `AddExclusionURLRegex(string pattern)` | Excludes the URLs that match the pattern from Approov processing. The pattern is also the removal key. |
| `AddExclusionURLRegex(string name, string pattern)` | Adds the pattern under the removal key `name`. |
| `RemoveExclusionURLRegex(string name)` | Removes the exclusion with that removal key. |
| `GetExclusionURLRegexs()` | Returns a copy of the exclusions, as `Dictionary<string, Regex>` keyed by removal key. |

`GetSubstitutionHeaders`, `GetSubstitutionQueryParams` and `GetExclusionURLRegexs` throw `InitializationFailureException` before any `Initialize`.

A pattern that does not compile logs an error and adds nothing. The exclusions added before it stay. `AddExclusionURLRegex` does not throw. The pattern is not anchored, and the layer matches it against the full URL, query included. Pinning still applies to an excluded request.

The substitution rules:

1. The layer substitutes a secure string only in an https request to a token-protected API (`SUCCESS`) or a secrets-only API (`UNPROTECTED_URL`).
2. A value is looked up only if it has 1 to 64 characters from `A-Z a-z 0-9 . _ ~ -`. Other values are not looked up, and a debug line names the header or the parameter.
3. A failed fetch writes the status name, for example `NO_NETWORK`, in place of the value. `UNKNOWN_KEY` leaves the value as the app wrote it.
4. A secure string that a header cannot carry (a control character or non-ASCII) is not substituted. A warning names the header, and the placeholder stays. The same rule applies to a value that the URL cannot carry.
5. Only the query that the app wrote is processed. The query of a redirect target is the server's query, and the layer does not look up its values.

## Request outcomes

The token fetch status selects what the layer adds to each request:

| Status | Request |
|--------|---------|
| `SUCCESS` | A token-protected API. It gets the token header and the secure strings. It also gets the trace header when the SDK gives a trace ID, and the signatures if a signer is installed. |
| `UNPROTECTED_URL` | A secrets-only API. It gets the secure strings. It gets no token header, no trace header and no signature. |
| `UNKNOWN_URL` | Not an Approov API. The request goes out with no Approov change. |
| `BAD_URL`, listed host | Under `CLOSE_FAILURE`, the request fails with `PermanentException`. Under `ALWAYS_PROCEED`, it goes out with no Approov change. |
| A failure status, listed host | The mutator decides. See "Service mutators". |
| A failure status, host that is not listed | The request goes out with no Approov change. Only an exception from the app's own mutator code aborts it. |

A listed host is a key of the SDK pin set, other than `*`. An empty pin set lists no host.

A request that is not https never gets a token header, a trace header, a secure string or a signature. If the mutator lets it proceed, it goes out with no Approov change. A request that proceeds on a failure status keeps its placeholders. The layer logs a placeholder that a request cannot get. The log is a warning when the reason is the URL (not https, or `BAD_URL`). It is a debug line when the reason is a fetch status.

## Service mutators

| Member | Description |
|--------|-------------|
| `IApproovServiceMutator.CLOSE_FAILURE` | The 3.5.x token decisions. `NO_NETWORK`, `POOR_NETWORK` and `MITM_DETECTED` abort with `NetworkingErrorException`, which `ShouldRetry` marks as retryable. `REJECTED` aborts with `RejectionException`. `NO_APPROOV_SERVICE` proceeds with an empty token header, or the status name. Every other failure status aborts with `PermanentException`. |
| `IApproovServiceMutator.ALWAYS_PROCEED` | Never aborts for a token fetch status. Every failure status proceeds with the token header, which holds an empty token or the status name. The trace header goes too when the SDK gives a trace ID. |
| `IApproovServiceMutator.DEFAULT` | The same object as `CLOSE_FAILURE` in 3.7.x. This is the mutator after `Initialize` and after `SetServiceMutator(null)`. |
| `ApproovServiceMutatorDefault` | The class of `CLOSE_FAILURE`. It has a public constructor, and every hook is virtual, so a subclass can change one decision and keep the others. |
| `ApproovServiceMutatorDefault.Shared` | The instance that `CLOSE_FAILURE` refers to. |
| `ApproovServiceMutatorDefault.IsNetworkFailure(ApproovTokenFetchStatus status)` | Returns `true` for `NoNetwork`, `PoorNetwork` and `MitmDetected`. |
| `ApproovServiceMutatorAlwaysProceed` | The class of `ALWAYS_PROCEED`. It subclasses `ApproovServiceMutatorDefault` and overrides `HandleInterceptorFetchTokenResult` only. |

The hooks of `IApproovServiceMutator`:

| Hook | Called | Description |
|------|--------|-------------|
| `HandleInterceptorShouldProcessRequest(HttpRequestMessage request)` | For each request | `false` sends the request with no Approov processing. The default returns `false` for an excluded URL. An override that does not call the base method drops the exclusions. |
| `HandleInterceptorFetchTokenResult(IApproovTokenFetchResult result, string url)` | After the token fetch | `true` on `SUCCESS` adds the token and trace headers, and the signatures if a signer is installed. `true` on a failure status sends the token header with an empty token or the status name. It also sends the trace header if there is a trace ID. `false` sends the request with no token header, no trace header and no signature. An exception aborts the request. |
| `HandleInterceptorHeaderSubstitutionResult(IApproovTokenFetchResult result, string header)` | For each header placeholder | `true` on `SUCCESS` substitutes the secure string. `false` on `SUCCESS` keeps the placeholder. For another status the layer writes the status name, except for `UNKNOWN_KEY`. An exception aborts the request. |
| `HandleInterceptorQueryParamSubstitutionResult(IApproovTokenFetchResult result, string queryKey)` | For each query placeholder | The same rules as for headers. |
| `HandleInterceptorProcessedRequest(HttpRequestMessage request, ApproovRequestMutations changes)` | Last, on a `SUCCESS` or `UNPROTECTED_URL` request, and on a failure status that proceeds with the token header | Makes the final changes. Message signing happens here. It must return a request. A `null` return fails the request with `ApproovException`. |
| `HandlePinningShouldProcessRequest(HttpRequestMessage request)` | Never | Present for source compatibility. The layer does not consult it. See "Pinning". |
| `HandleFetchTokenResult(IApproovTokenFetchResult result)` | `FetchApproovToken` | Maps the result to an exception. The default throws `NetworkingErrorException` for a network failure and `PermanentException` for any other status except `SUCCESS`. |
| `HandleFetchSecureStringResult(IApproovTokenFetchResult result, string operation, string key)` | `FetchSecureString` | `operation` is `"fetch"` or `"set"`. The default returns for `SUCCESS` and `UNKNOWN_KEY`. It throws `NetworkingErrorException`, `RejectionException` or `PermanentException` for the other statuses. |
| `HandleFetchCustomJWTResult(IApproovTokenFetchResult result)` | `FetchCustomJWT` | The default returns for `SUCCESS`. It throws `NetworkingErrorException`, `RejectionException` or `PermanentException` for the other statuses. |
| `HandlePrecheckResult(IApproovTokenFetchResult result)` | Never | Deprecated. `Precheck` makes no fetch and does not call it. |

The rules for an exception from a hook on the request path:

* An exception that a standard decision throws (`CLOSE_FAILURE`, `ALWAYS_PROCEED`, or a subclass that calls their code) keeps its `ApproovException` type.
* An `HttpRequestException` that the app's own code throws reaches the caller unchanged. This is how an app aborts a request.
* Any other exception from the app's own code fails the request with `HttpRequestException`. The message names the hook, and the original exception is the `InnerException`. This includes an `ApproovException` that the hook rethrows from a direct method, for example `FetchSecureString`. The layer logs the failure at error level.
* For a failure status on a host that is not listed, the layer still calls `HandleInterceptorFetchTokenResult`. An exception from the app's own code aborts the request. An exception from a standard decision is ignored, and the request goes out with no Approov change.

The mutator that is in force when the layer first processes a request also governs the redirects and the resends of that request.

`ApproovMessageHandler` calls the hooks on a thread of the thread pool. Do not touch the user interface in a hook.

## Direct methods

These methods throw `InitializationFailureException` before any `Initialize`.

| Member | Description |
|--------|-------------|
| `FetchApproovToken(string url)` | Fetches a token for a URL. Do not cache tokens. In bypass mode, returns an `UnknownUrl` result and does not call the SDK. |
| `FetchSecureString(string key, string? newDef = null)` | Fetches a secure string. A non-null `newDef` sets it. In bypass mode, returns an `UnknownKey` result. |
| `FetchCustomJWT(string payload)` | Fetches a custom JWT. In bypass mode, returns a `Disabled` result. |
| `GetLastARC()` | Returns the ARC of the last fetch that the layer made, on the request path or through a direct method. Returns `""` if there is none. It makes no fetch. |
| `GetDeviceID()` | Returns the Approov device ID, or `null` in bypass mode. |
| `SetDataHashInToken(string data)` | Hashes data into the token. Does nothing in bypass mode. |
| `SetInstallAttributes(string attrs)` | Sets the installation attributes for the token (the SDK call `setInstallAttrsInToken`). Throws `InitializationFailureException` if protection is not on. An SDK error is thrown as `ApproovException` with the SDK error as the `InnerException`. |
| `GetServerAdjustedCurrentTimeMS()` | Returns the device clock adjusted to the Approov server clock, in milliseconds since the epoch. Before the first attestation it is the device clock. Throws `InitializationFailureException` if protection is not on. |
| `SetDevKey(string devKey)` | Sets a development key. Does nothing in bypass mode. |
| `FetchConfig()` | Returns the latest SDK configuration, or `null` in bypass mode. |
| `GetAccountMessageSignature(string message)` | Returns a base64 HMAC-SHA256 signature with the account key, or `null` in bypass mode. |
| `GetInstallMessageSignature(string message)` | Returns a base64 ASN.1 DER ES256 signature with the install key, or `null` in bypass mode. |
| `GetMessageSignature(string message)` | Obsolete alias of `GetAccountMessageSignature`. It logs one warning in each process. |
| `Precheck()` | Obsolete. It makes no fetch. It logs one warning in each process and returns. |

`FetchApproovToken`, `FetchSecureString` and `FetchCustomJWT` give the result to the mutator hook for that method, which can throw. An SDK exception from a direct method is thrown as `ApproovException`, with the SDK exception as the `InnerException`.

## HTTP integration

| Member | Description |
|--------|-------------|
| `ApproovHttpClient()` | An `HttpClient` that uses a new `ApproovMessageHandler()`. |
| `ApproovHttpClient(ApproovMessageHandler handler)` | An `HttpClient` that uses the handler you give. |
| `ApproovMessageHandler()` | A `DelegatingHandler` over a platform handler that the layer builds: `AndroidMessageHandler` on Android, `NSUrlSessionHandler` on iOS. If the build property `UseNativeHttpHandler` is `false`, it uses `HttpClientHandler` on Android. These native handlers do not write the .NET HTTP metrics and traces. To get them, supply an `HttpClientHandler` or a `SocketsHttpHandler`. On Android, an `HttpClientHandler` with pinning opens a new connection for each request, and a `SocketsHttpHandler` does not. When the pin set changes, it sends new requests through a new platform handler. |
| `ApproovMessageHandler(HttpMessageHandler inner)` | Uses your handler chain. The terminal handler must be `HttpClientHandler`, `SocketsHttpHandler`, `AndroidMessageHandler` or `NSUrlSessionHandler`, otherwise the constructor throws `ArgumentException`. The layer turns off automatic redirects on it and installs pinning in front of any certificate callback that it has. |
| `ApproovMessageHandler(HttpMessageHandler inner, bool automaticRedirectsAlreadyDisabled)` | For another terminal handler type. Pass `true` only after you turn off the automatic redirects of the whole chain. `false` throws `ArgumentException`. The layer installs pinning if the terminal type has a certificate callback. Otherwise it logs an error, and you must check the pins yourself with `VerifyServerTrust`. |
| `ApproovService.UpdateRequestWithApproov(HttpRequestMessage request)` | The request processing that `ApproovMessageHandler` calls on a thread of the thread pool. Returns `ApproovUpdateResponse`. It is synchronous: a direct call blocks your thread until the token fetch ends. |
| `ApproovService.VerifyServerTrust(HttpRequestMessage request, X509Certificate2? cert, X509Chain? chain, SslPolicyErrors errors)` | A TLS certificate callback. It returns `false` if the platform reports a policy error, then checks the Approov pins. |
| `ApproovService.VerifyPinning(HttpRequestMessage request, IReadOnlyList<X509Certificate2> chainCertificates)` | Checks the Approov pins for the request host against the certificates you give. Returns `true` before `Initialize` and in bypass mode. |

`ApproovMessageHandler` does not support the synchronous `HttpClient.Send`. It throws `NotSupportedException`, so a request does not go out without Approov processing.

### Redirects and resends

* `ApproovMessageHandler` follows `301`, `302`, `303`, `307` and `308` itself, up to 50 times. It never follows https to http.
* The layer never rewrites the `Location` URL.
* Before it protects a redirect target, the layer removes what it added to the previous hop: the token and trace headers, the signature headers and any header that the mutator added. Each substituted value goes back to the app's placeholder.
* On a redirect to another origin (scheme, host or port), the layer also removes `Authorization` and `Proxy-Authorization`. It keeps `Cookie`, the binding header and the other app headers.
* The target is then protected as a new request, with a token fetched for the target URL.
* A redirect that keeps the method sends the body again only if the content is a `ByteArrayContent`, for example `StringContent`. Otherwise the request fails with `HttpRequestException`.
* The same rules apply when an app or a retry handler sends the same `HttpRequestMessage` again. If the app changed the URL, each query parameter that still has the substituted value gets its placeholder back.

### Pinning

* The pin set is looked up by the exact host. Case is ignored and one trailing dot is ignored. A key is never a pattern, so a domain's pins do not apply to its subdomains.
* A listed host with no pins uses the Managed Trust Roots under `*`. If there are none, the connection uses OS trust and the layer logs one warning for that host.
* If the pins cannot be read, the connection uses OS trust and the layer logs an error that names the host. When the pins can be read again, the handler from the parameterless constructor sends new requests on new connections.
* A pin can match the server certificate or any issuer up to the trusted root, also when the server does not send its root.
* A connection that fails the pin check fails with the TLS error of the platform handler: the same exception that the handler raises for any certificate that it does not trust. With `SocketsHttpHandler`, and on Android, this is `HttpRequestException`. On iOS the type comes from `NSUrlSessionHandler`. The layer does not throw `PinningErrorException`.
* The platform certificate validation runs first. The pin check cannot accept a certificate that the platform rejects.
* The layer checks the pins inside the TLS certificate callback, and that callback is the trust decision for the connection. The layer does not consult `HandlePinningShouldProcessRequest`, so a mutator cannot turn off pinning. This is a decision of this package.

## Message signing

| Member | Description |
|--------|-------------|
| `ApproovDefaultMessageSigning()` | A signer with the `CLOSE_FAILURE` decisions and no factory. Set a factory before you install it. |
| `ApproovDefaultMessageSigning.Combined()` | A signer with the `DEFAULT` decisions and a default factory that selects the install and the account signature. |
| `ApproovDefaultMessageSigning.Combined(IApproovServiceMutator decisions)` | The same, with the decisions of `decisions`. Its `HandleInterceptorProcessedRequest` runs before signing, so the signature covers its changes. If that hook returns null, the request fails, as it does without `Combined`. |
| `SetDefaultFactory(SignatureParametersFactory factory)` | Sets the factory for hosts with no factory of their own. Returns the signer. |
| `PutHostFactory(string hostName, SignatureParametersFactory factory)` | Sets the factory for one host. Returns the signer. |
| `GenerateDefaultSignatureParametersFactory()` | A factory that signs with the install key over `@method`, `@target-uri`, the token header, the trace header and, when present, `Authorization`, `Content-Length` and `Content-Type`. It adds `created`, an `expires` 15 s later, and an optional SHA-256 body digest. |
| `DIGEST_SHA256`, `DIGEST_SHA512` | The body digest algorithm names `sha-256` and `sha-512`. |
| `ALG_ES256`, `ALG_HS256` | The signature algorithm names `ecdsa-p256-sha256` (install) and `hmac-sha256` (account). |
| Hooks | `ApproovDefaultMessageSigning` implements every `IApproovServiceMutator` hook as a virtual method. The hooks other than `HandleInterceptorProcessedRequest` make the decisions of the mutator it combines, or `CLOSE_FAILURE`. |

The members of `ApproovDefaultMessageSigning.SignatureParametersFactory`:

| Member | Description |
|--------|-------------|
| `SetBaseParameters(SignatureParameters baseParameters)` | Sets the components and parameters that every signature starts with. |
| `SetUseInstallMessageSigning()` | Selects the install signature only. This is the default of a new factory. |
| `SetUseAccountMessageSigning()` | Selects the account signature only. |
| `SetUseInstallAndAccountMessageSigning()` | Selects both signatures. |
| `GetAlgorithms()` | Returns the selected algorithms, install first. |
| `SetAddCreated(bool addCreated)` | Adds the `created` parameter. |
| `SetExpiresLifetime(long seconds)` | Adds `expires` at `created` plus `seconds`. A value of 0 or less adds no `expires`. |
| `SetAddApproovTokenHeader(bool v)`, `SetAddApproovTraceIDHeader(bool v)` | Covers the token header and the trace header when the request has them. |
| `AddOptionalHeaders(params string[] headers)` | Covers each header when the request has it. `Content-Length` is covered when the content has a known length and the request is not chunked. |
| `SetBodyDigestConfig(string? bodyDigestAlgorithm, bool required)` | Sets the `Content-Digest` algorithm, or `null` for none. Another algorithm throws `ArgumentException`. With `required`, a request whose digest cannot be made fails. |
| `BuildSignatureParameters(HttpRequestMessage request, ApproovRequestMutations changes)` | Builds the parameters for one request. The signer calls it. |

The helper types, in `Approov.Util.Sig` and `Approov.Util.HttpSfv`:

| Type | Members |
|------|---------|
| `SignatureParameters` | `AddComponentIdentifier(StringItem item)`, `AddParameter(string key, object value)`, `GetParameterValue(string key)`, `ToComponentValue()`, `GetParameters()` |
| `SignatureBaseBuilder` | `Build(SignatureParameters signatureParams, IComponentProvider provider)` returns the signature base. `BuildSignatureParamsValue(SignatureParameters signatureParams)` returns the `@signature-params` value. |
| `IComponentProvider` | `GetComponentValue(string identifier)`, `GetComponentValue(StringItem identifier)`. The second overload gets the parameters of the component. Its default implementation ignores them. |
| `ApproovHttpMessageComponentProvider` | The `IComponentProvider` for an `HttpRequestMessage`: `ApproovHttpMessageComponentProvider(HttpRequestMessage request)`. |
| `StringItem` | A structured field string item: `Value`, `Parameters`, `StringItem(string value)`, `StringItem(string value, IEnumerable<(string Key, string Value)> parameters)`. |
| `SFV` | `SerializeStringItem`, `SerializeBareItem`, `SerializeInnerList`, and two `SerializeDictionary` overloads. |

The signatures:

* **install**: `alg="ecdsa-p256-sha256"`. The SDK's base64 ASN.1 DER signature is converted to the raw R||S (64 byte) form, as RFC 9421 section 3.3.4 requires.
* **account**: `alg="hmac-sha256"`. The SDK's base64 HMAC is used directly.
* With both selected, the request has one `Signature` and one `Signature-Input` header, with one member for each signature over the same components.

The signer signs only a request that carries the token header. The `created` and `expires` times use the server-adjusted time while protection is on. `@target-uri` is the URL as it is sent. It has no user information, no fragment and no default port.

The transports write some values in different ways. The signer uses the form of the transport that sends the request:

| Signed value | `NSUrlSessionHandler` | Android native handler | `SocketsHttpHandler` |
|---|---|---|---|
| Several values of one header | `one,two` | `one,two` | `one, two` |
| Several values of `Cookie` | `a=1,b=2` | `a=1,b=2` | `a=1; b=2` |
| `[` and `]` in the path or the query | `%5B` and `%5D` | no change | no change |
| A `?` with no query after it | kept | removed | kept |
| Method | upper case | no change | upper case for a standard method |

`HttpClientHandler` uses the native handler of the platform, unless the build property `UseNativeHttpHandler` is `false`. Then it uses `SocketsHttpHandler`. For a custom terminal handler, and for a direct call of `UpdateRequestWithApproov`, the signer uses the form of the native handler.

The failure rules:

* **Fail open.** If one signature is not available, the request is signed with the other. The layer logs a warning the first time, then debug lines. If no signature is available, the request proceeds unsigned. The layer logs an error the first time, then debug lines.
* **Fail closed.** An unsupported algorithm, or a required `Content-Digest` that cannot be made, fails the request with `InvalidOperationException`.

## Results, statuses and other types

| Type | Members |
|------|---------|
| `ApproovTokenFetchStatus` | `Success`, `NoNetwork`, `MitmDetected`, `PoorNetwork`, `Disabled`, `UnknownKey`, `Rejected`, `UnknownUrl`, `UnprotectedUrl`, `NoApproovService`, `BadPayload`, `InternalError`, `BadUrl`, `BadKey`, `NotInitialized`, `NoNetworkPermission`, `MissingLibDependency`. The layer writes the SDK name, for example `NO_NETWORK`, into a header or a placeholder. |
| `IApproovTokenFetchResult` | `Status`, `Token`, `SecureString`, `ARC`, `RejectionReasons`, `IsConfigChanged`, `IsForceApplyPins`, `LoggableToken`, `TraceID`. |
| `SnapshotTokenFetchResult` | An immutable `IApproovTokenFetchResult` that reads each member of a result once: `SnapshotTokenFetchResult(IApproovTokenFetchResult source)` and `Of(IApproovTokenFetchResult source)`. Every result the layer gives is a snapshot. |
| `ApproovUpdateResponse` | The result of `UpdateRequestWithApproov`: `Request`, `Decision`, `SdkMessage`, `Error`. |
| `ApproovFetchDecision` | `ShouldProceed`, `ShouldRetry`, `ShouldFail`, `ShouldIgnore`. |
| `ApproovRequestMutations` | What the layer changed on a request, given to `HandleInterceptorProcessedRequest`: `TokenHeaderKey`, `TraceIDHeaderKey`, `OriginalURL`, `SubstitutionHeaderKeys`, `SubstitutionQueryParamKeys`, `AddSubstitutionHeaderKey(string key)`, `AddSubstitutionQueryParamKey(string key)`. |
| `ApproovLogLevel` | `Off`, `Error`, `Warning`, `Info`, `Debug`. |

## Exceptions

| Exception | Thrown |
|-----------|--------|
| `ApproovException` | The base class. `ShouldRetry` is `true` when a retry can succeed. Thrown directly for an SDK exception (with the SDK exception as the `InnerException`), and for a token or trace ID that a header cannot carry. |
| `InitializationFailureException` | By `Initialize` when the SDK rejects the call, with the SDK error as the `InnerException`. By the direct methods and the substitution and exclusion getters before `Initialize`. By `SetInstallAttributes` and `GetServerAdjustedCurrentTimeMS` when protection is not on. |
| `NetworkingErrorException` | By a standard decision for `NO_NETWORK`, `POOR_NETWORK` or `MITM_DETECTED`. `ShouldRetry` is `true`. |
| `RejectionException` | By a standard decision for `REJECTED`. `ARC` and `RejectionReasons` carry the details. |
| `PermanentException` | By a standard decision for the other failure statuses, `BAD_URL` included. |
| `PinningErrorException` | Not thrown. The class stays for source compatibility. A pin failure is the TLS error of the platform handler. |
| `ConfigurationFailureException` | Not thrown. The class stays for source compatibility. |

Every exception class derives from `ApproovException`, which derives from `System.Exception`. The public constructors:

* `ApproovException(string message, bool shouldRetry = false)` and `ApproovException(string message, Exception inner, bool shouldRetry = false)`
* `InitializationFailureException(string message)` and `InitializationFailureException(string message, Exception inner)`
* `NetworkingErrorException(string message, bool shouldRetry = true)`
* `RejectionException(string message, string arc = "", string rejectionReasons = "")`
* `PermanentException(string message)` and `PermanentException(string message, Exception inner)`
* `PinningErrorException(string message)` and `ConfigurationFailureException(string message)`

The layer also lets these .NET exceptions reach the app:

* `HttpRequestException`: a pin failure with `SocketsHttpHandler` or on Android, a hook failure, an app abort, or a redirect body that cannot be sent again.
* `InvalidOperationException`: a required body digest that cannot be made, or an unsupported signature algorithm.
* `NotSupportedException`: the synchronous `HttpClient.Send`.
* `ArgumentException`: an `ApproovMessageHandler` constructor with an unsupported handler, or an unsupported body digest algorithm.

## Obsolete members

| Member | Replacement |
|--------|-------------|
| `SetApproovTokenHeader`, `GetApproovTokenHeader` | `SetTokenHeader`, `GetTokenHeader`, `GetTokenPrefix` |
| `SetApproovTraceIDHeader`, `GetApproovTraceIDHeader` | `SetTraceIDHeader`, `GetTraceIDHeader` |
| `GetMessageSignature(message)` | `GetAccountMessageSignature(message)` |
| `SetBodyDigestEnabled(...)` | `SignatureParametersFactory.SetBodyDigestConfig(...)` |
| `Precheck()` | Fetch a secure string or a token directly. |

`SetFailureCacheTTL` is removed in 3.7.1. Each protected request fetches a token, and the SDK caches tokens itself.

## Platform limits

| Behavior | Other Approov packages | This package |
|----------|------------------------|--------------|
| `HandlePinningShouldProcessRequest` | OkHttp, Retrofit, HttpsURLConnection and Volley consult it for each request. `approov-service-urlsession` consults it once for each connection. gRPC and Cronet do not consult it. | Not consulted. The pin check runs in the TLS certificate callback, which is the trust decision for the connection, so a mutator cannot turn off pinning. |
| Stale protection refresh | OkHttp refreshes the token and signatures in a network interceptor if the request waits too long before transmission. | Not available. The layer protects a request in `ApproovMessageHandler.SendAsync`, just before the platform handler gets it, and cannot run code after that point. See [ADVANCED.md](ADVANCED.md#stale-protection-refresh). |
| WebSockets | Not supported, except the upgrade request on `approov-service-flutter-httpclient`. | Not supported. A request with `Upgrade: websocket` goes out with no Approov change. |
| Caller-supplied handler with its own certificate callback | No equivalent injection point. | Approov pinning runs in front of the caller's callback and short-circuits. A permissive callback cannot turn off pinning. The layer logs the composition at warning level. |
| Synchronous `HttpClient.Send` | Not applicable. | Throws `NotSupportedException`. |
| Pin changes (`ForceApplyPins`, a configuration change, the first pins after the first token fetch) | OkHttp checks the pins against the connection on every request. | .NET does not give the layer the certificate of a pooled connection. When the pin set changes, the handler from the parameterless constructor sends new requests through a new platform handler. A connection checked against the old pins is then not used again. A caller-supplied handler cannot be made again: its open connections stay in use, and the layer logs a warning once for each change. For a caller-supplied `SocketsHttpHandler`, set `PooledConnectionLifetime` to limit how long a connection stays in use. |
