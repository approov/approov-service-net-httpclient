# Changelog

## [3.7.1] - 2026-12-15

This release aligns the package with `approov-service-okhttp` 3.7.1. It needs Approov SDK 3.7.0.
See MIGRATION.md.

### Added
- `IApproovServiceMutator.CLOSE_FAILURE`, `ALWAYS_PROCEED` and `DEFAULT`, and the class
  `ApproovServiceMutatorAlwaysProceed`.
- `ApproovServiceMutatorDefault.IsNetworkFailure(status)`.
- `ApproovDefaultMessageSigning.Combined()` and `Combined(decisions)`. They sign with the install
  and the account signature, and `Combined(decisions)` makes the decisions of another mutator.
  If the processed-request hook of the decisions returns null, the request fails.
- `SignatureParametersFactory.SetUseInstallAndAccountMessageSigning()`. The request gets one
  `Signature` and one `Signature-Input` dictionary with a member for each signature.
- `SignatureParametersFactory.GetAlgorithms()`.
- A signature can cover `@query-param`, for a query parameter that occurs once.
- The common interface names: `SetTokenHeader`, `GetTokenHeader`, `GetTokenPrefix`,
  `SetTraceIDHeader`, `GetTraceIDHeader`, `GetUseApproovStatusIfNoToken`,
  `IsApproovServiceEnabled` and `IsApproovProtectionEnabled`.
- `GetMessageSignature`, an obsolete alias of `GetAccountMessageSignature` from the common
  interface. It logs one warning in each process.
- `SetInstallAttributes` and `GetServerAdjustedCurrentTimeMS`.
- The constructor `InitializationFailureException(string message, Exception inner)`.
- `ApproovService.Version`.
- The statuses `BadUrl`, `BadKey`, `NotInitialized`, `NoNetworkPermission` and
  `MissingLibDependency`.
- On Android, `adb shell setprop log.tag.ApproovService DEBUG` raises the log level to debug.

### Changed
- **Message signing is off by default.** Install a signer after `Initialize`, for example
  `SetServiceMutator(ApproovDefaultMessageSigning.Combined())`. `SetServiceMutator(null)` installs
  `IApproovServiceMutator.DEFAULT`, which does not sign.
- The token fetch status selects the channel. `UNPROTECTED_URL` is a secrets-only API: it gets
  the secure strings and no token or trace header. `UNKNOWN_URL` goes out with no Approov change.
- `BAD_URL` for a listed host fails with `PermanentException` under `CLOSE_FAILURE`, and goes out
  with no Approov change under `ALWAYS_PROCEED`. A request that is not https never gets a token
  header, a secure string or a signature.
- `NO_APPROOV_SERVICE` proceeds with an empty token header, or the status name with
  `SetUseApproovStatusIfNoToken(true)`.
- A failure status on a host that is not a key of the pin set no longer aborts the request. The
  request goes out with no Approov change. Only an exception from the app's own mutator code
  aborts it.
- With `SetUseApproovStatusIfNoToken(true)`, `CLOSE_FAILURE` lets a network failure proceed with
  the status in the token header.
- Secure strings are substituted only on a protected channel over https. A value is looked up
  only if it is a possible key. A failed fetch writes the status name in place of the value.
  A secret that the header or the URL cannot carry is not substituted.
- Redirects and resends: the layer removes what it added and restores the placeholders, then
  protects the target as a new request. It never rewrites the `Location` URL and does not look
  up the values in the server's query. One request uses one mutator for all its hops.
- A redirect to another origin removes `Authorization` and `Proxy-Authorization` only. `Cookie`
  and the binding header are kept.
- An exception from an app mutator hook fails the request with `HttpRequestException` that names
  the hook, with the original exception as the `InnerException`. This includes an
  `ApproovException` that the hook rethrows from a direct method. An `HttpRequestException` from
  the app's hook passes unchanged.
- A request before `Initialize` goes out with no Approov change. WebSockets are not supported: a
  WebSocket upgrade request goes out with no Approov change.
- `GetSubstitutionHeaders`, `GetSubstitutionQueryParams` and `GetExclusionURLRegexs` throw
  `InitializationFailureException` before `Initialize`.
- `Initialize("")` in bypass mode resets the configuration. It is ignored only after protection
  is on.
- A failed `Initialize` writes an error log line. `InitializationFailureException` from
  `Initialize` has the SDK error as the `InnerException`.
- An SDK exception from a direct method, `SetInstallAttributes` included, is thrown as
  `ApproovException` with the original as the `InnerException`.
- `GetLastARC()` returns `string`, not `string?`. It returns the ARC of the last fetch, on the
  request path or a direct method, and makes no fetch. `Initialize` clears it.
- Pinning: exact host lookup that ignores case and one trailing dot, with no wildcards. Pins
  that cannot be read use OS trust with an error log, also when the SDK asks for a pin refresh. A listed host with no pins uses OS trust
  with one warning.
- Signatures use the server-adjusted time. `@target-uri` has no fragment. `Content-Length` is
  covered when the content has a known length and the request is not chunked. The first missing signature and the first
  unsigned request are logged at a visible level, then at debug level.
- `AddExclusionURLRegex` with an invalid pattern logs an error and adds nothing.
- `Precheck()` is obsolete and makes no fetch. It logs one warning in each process.
- `SetBodyDigestEnabled` is obsolete. It changes only the default factory of an installed
  `ApproovDefaultMessageSigning`. With no signer installed, it does nothing and logs a warning.
- The Android log tag is `ApproovService`. iOS log lines start with `[ApproovService]`.
- The 3.5.x names `SetApproovTokenHeader`, `GetApproovTokenHeader`, `SetApproovTraceIDHeader`
  and `GetApproovTraceIDHeader` are obsolete.
- On Android, the handler from the parameterless constructor uses `AndroidMessageHandler` directly
  and reuses its connections. Before, each request opened a new connection. This handler does not
  write the .NET HTTP metrics and traces. To get them, supply your own handler.

### Removed
- The failure cache and `SetFailureCacheTTL`.
- Pin wildcard matching. Approov API domains never contain wildcards.

### Security
- A pin matches only a certificate on the validated path from the server certificate.
- On a redirect to another origin, each substituted header gets the app's placeholder back, also
  when another handler added a field to that header. The added field is kept.

### Fixed
- `ApproovMessageHandler` fetches the token on the thread pool. A request does not block the thread
  that sends it, and a request that is already cancelled makes no fetch. The mutator hooks run on
  the thread pool too.
- On Android, a pin can match the trusted root when the server does not send its root.
- If a pin check cannot read the pins, its connection is not used after the pins can be read
  again. This applies to the handler from the parameterless constructor.
- When an app changes the URL of a request and sends it again, each substituted query parameter
  gets its placeholder back first. A substituted header that .NET parses to more than one field,
  for example `User-Agent`, gets its placeholder back too.
- `@target-uri` has no user information.
- A signature covers each component once, also when the token header is `Authorization`.
- The method, the URL and the header values are signed as the transport of the request sends them.
  See "Message signing" in REFERENCE.md.
- `@target-uri` and `@authority` have an internationalized host in punycode.
- **A pin change reaches pooled connections.** When the pin set changes, the handler from the
  parameterless constructor sends new requests through a new transport. The new transport uses the
  cookie container of the first one, so the cookies stay. A caller-supplied handler keeps its
  connections, and the layer logs a warning.
- **Initialization no longer fails if setting the version user property fails.** The SDK
  accepted the configuration first, so the error left the layer uninitialized, and every retry
  failed the same way. The error is now logged.
- **A redirect to the same URL sends the secure string again.** After a redirect whose target
  is the URL the layer substituted, the next request sent the query placeholder (the key
  name) in place of the secret. The layer now restores the app's URL and substitutes again.
  A secret the server echoed into a different URL is still left as the
  server sent it.
- **Token fetches no longer fail on an iOS device.** .NET 9 builds every iOS device app with the
  `managed-static` registrar. The linker copied `Approov.iOS.Binding` without changes, so the
  assembly did not get the `ObjCRuntime.__Registrar__` type. Every token fetch then failed with
  `Could not find the type 'ObjCRuntime.__Registrar__' in the assembly 'Approov.iOS.Binding'`,
  and no protected request went out. The binding project is now trimmable, so the linker processes it.
  Do a clean build after you update. An incremental build can keep stale registrar output.

## [3.5.5] - 2026-08-14

### Added
- Unified .NET MAUI Approov service layer with full feature parity with `approov-service-urlsession`.
- HTTP message signing mirroring `approov-service-retrofit`: `ApproovDefaultMessageSigning` is registered as the service mutator (`SetServiceMutator`) and configured by a fluent `SignatureParametersFactory` with a ready-made default from `GenerateDefaultSignatureParametersFactory()`. Supports installation signing (`ecdsa-p256-sha256`, signature id `install`, the default) and account signing (`hmac-sha256`, signature id `account`); only requests carrying an Approov token are signed. Installation ES256 signatures are emitted as the raw R‖S (64-byte) form required by RFC 9421 §3.3.4 (the SDK's base64 ASN.1 DER is decoded).
- `@target-uri` derived component (RFC 9421 §2.2.2) in the component provider.
- `SetApproovTraceIDHeader`: attach the Approov trace ID to requests.
- `GetInstallMessageSignature` / `GetAccountMessageSignature`: native message-signature access on Android and iOS.
- `SetDevKey`: developer key injection.
- Configurable failure cache TTL (`SetFailureCacheTTL`, default 5 s) with failure-cache concurrency coalescing.
- RFC 8941 §4.1.8 / RFC 9421 §2.5 serialization compliance tests.

### Changed
- **Every successful initialization now resets runtime configuration and any custom service
  mutator**, including a same-config re-initialization. Previously this state was preserved.
  A discarded custom mutator or binding header is logged at warning level. This matches the
  React Native service layer; see MIGRATION.md.
- Single multi-targeted package (`net9.0-android;net9.0-ios`), replacing the per-platform projects.
- `IApproovTokenFetchResult` now includes a `TraceID` property.
- Default request behavior, status handling, token binding, secure-string substitution, dynamic configuration updates, message signing, and trace headers now follow the React Native service layer.
- Redirects are processed explicitly so every target is retokenized/resigned and cross-origin credentials are stripped.
- iOS TLS validation now evaluates the original native `SecTrust`; Android pinning checks the callback's complete peer chain, including `ExtraStore` intermediates.
- `ApproovServiceMutatorDefault` and `ApproovDefaultMessageSigning` callbacks are virtual for selective custom policy overrides.
- Operational message-signing failures now consistently fail open and remove stale signature headers; unsupported algorithms and required body-digest failures remain fail closed.
- `SetServiceMutator(null)` now restores the automatic default signing mutator. Install `ApproovServiceMutatorDefault.Shared` explicitly to disable signing.
- Added the common single-argument `AddExclusionURLRegex(pattern)` API while retaining the named overload for compatibility.

### Removed
- Inheritance-based `ApproovService` (replaced with a static `partial class`).

### Fixed
- **A caller's own TLS callback can no longer replace Approov pinning.** The constructors taking a
  caller-supplied handler installed pinning only when the certificate-callback slot was free, so a
  permissive callback of the caller's own (including `(_, _, _, _) => true`) left tokenized and
  signed requests running over an unpinned connection, with no error and no log. Approov pinning is
  now **composed in front of** any existing callback on `HttpClientHandler`,
  `SocketsHttpHandler`, `AndroidMessageHandler` and `NSUrlSessionHandler`: it runs first and
  short-circuits, so a pin mismatch rejects the connection without consulting the caller's
  callback, and the caller's callback can only further restrict what pinning accepted. Composition
  is logged at warning level. The hand-wired `VerifyServerTrust` pattern in `USAGE.md` keeps
  working, because that function is pure. Two unit tests that asserted the old
  "keep the caller's callback" behavior were replaced.
- **The `automaticRedirectsAlreadyDisabled: true` constructor no longer skips pinning.** That flag
  acknowledges the redirect requirement only, but the constructor passed the handler straight
  through, so a documented public path, including
  `new ApproovMessageHandler(new HttpClientHandler { AllowAutoRedirect = false }, true)`, produced
  tokenized, signed requests over an unpinned connection with no error and no log. Pinning
  installation is now a separate pass run by both constructors, applied to the terminal handler of
  a `DelegatingHandler` chain. A terminal type that exposes no certificate callback still cannot be
  pinned by the layer (the escape hatch is required for test doubles and custom transports), but it
  is now reported at **error** level naming the type, instead of failing silently.
- **Caller-supplied `AndroidMessageHandler` and `NSUrlSessionHandler` now get pinning at all.**
  Both are terminal handlers, and both previously had only `AllowAutoRedirect = false` applied,
  so a custom transport of either type ran completely unpinned while still carrying a token and
  signature. Pinning is now installed on both (`ServerCertificateCustomValidationCallback` and
  `TrustOverrideForUrl` respectively, the latter to keep evaluating the original native
  `SecTrust`).
- **Android: intermittent "Unknown approov token fetch result SUCCESS".** On .NET Android the SDK
  `TokenFetchStatus` binds as a `Java.Lang.Enum`, so its managed peer is marshalled across JNI on
  every access; reading the live fetch result repeatedly could observe the status inconsistently
  (unmatched on one read, yet "SUCCESS" when stringified), the failure reported from production.
  The native fetch result is now snapshotted once at the fetch boundary (`SnapshotTokenFetchResult`),
  on the calling thread immediately after the synchronous fetch, so every consumer reads one stable
  value. This removes the repeated-read, reference-comparison and cross-thread-read paths behind the
  failure. Covered by `SnapshotTokenFetchResultTests`. On-device validation that it *eliminates*
  (rather than merely reduces) the intermittent case is still pending.

### Security
- **Test-only members no longer ship.** `ApproovService.ResetForTesting` and
  `SignatureParametersFactory.NowSeconds` were compiled into the release assembly and the
  NuGet package. `ResetForTesting` cleared the initialized flag, and both TLS entry points
  return true while uninitialized, so one reflective call disabled Approov certificate
  pinning and token injection process-wide. Both are now behind an `APPROOV_TESTING` constant
  defined only by the test project.
- **Synchronous `HttpClient.Send` no longer bypasses Approov.** Only `SendAsync` was
  overridden, so the inherited `DelegatingHandler.Send` forwarded straight to the transport
  with no token, no message signature and no secure string substitution. `Send` now throws
  `NotSupportedException` naming the asynchronous API.
- **Four TLS pinning bypasses closed.** A custom service mutator could switch pinning off on
  Android; an empty host was accepted; an internationalized host missed the punycode-keyed
  pin lookup and fell through to accept; and the constructors taking a caller-supplied
  handler installed no pinning callback at all.
- **Logging survives release builds.** The only sink was `Debug.WriteLine`, which is
  `[Conditional("DEBUG")]`, so every Approov log was erased from the shipped package and
  `SetLoggingLevel` had no effect. Logging now goes to logcat on Android and the device
  console on iOS, which restores visibility of every fail-open path.

### Documentation
- **`HandlePinningShouldProcessRequest` is documented as not consulted.** `USAGE.md` listed
  "Customize pinning decisions per request" as a reason to use a mutator, but honouring that hook
  was one of the pinning bypasses closed in this release, so the hook has no effect here. The bullet
  is removed, the interface member carries an XML doc saying so, and `REFERENCE.md` gained a
  "Deliberate divergences from the other service layers" table recording that the okhttp,
  retrofit, HttpsUrlConnection and URLSession-family layers do honour it while this layer does
  not. The member itself is retained for source compatibility with cross-platform mutator code.
- **Corrected the required-body-digest contract.** `USAGE.md` said an *empty* body fails in
  required mode; the code fails only when the body is missing or its length is unknown. A
  zero-length body has a known length and yields the valid digest of an empty payload per
  RFC 9421, so the documentation now says missing, unknown-length (streamed/chunked) or
  non-replayable, and states the zero-length case explicitly.
- **Refreshed the pinning section of `USAGE.md`** to state that pinning is installed on
  caller-supplied handlers automatically and composed in front of any existing callback.
- **Removed the internal verification report** (`SERVICE_LAYER_VERIFICATION.md`). It recorded an
  internal test run, including internal test-service hostnames and an observed SPKI pin value, which
  do not belong in a customer-facing repository. Verification records are kept internally.
- **Noted the .NET 10 SDK build warning.** Building `net9.0-android` with the .NET 10 SDK still
  succeeds but emits `warning NETSDK1202: The workload 'net9.0-android' is out of support`. .NET 10
  support is tracked separately.
- **Added a badge row, a guarded initialization example, and an obsolete-API section.** The README
  now carries .NET/MAUI/platform/message-signing badges and links to `CHANGELOG.md`. `USAGE.md`
  gained an `Initialization` section showing a `try`/`catch` startup that confirms
  `IsApproovEnabled()`, records `GetDeviceID()` with an app-generated session id, and falls back to
  bypass (`Initialize("")`) on failure. `REFERENCE.md` documents `Prefetch()`,
  `SetProceedOnNetworkFail(proceed)`, and `SetApproovInterceptorExtensions(callbacks)` as
  obsolete and intentionally not implemented, with their replacements.
- **Confirmed the persistent token-binding contract (no behavioral change).** Approov binding is
  persistent native SDK state: once a `pay` claim is set in a running app it can be changed but not
  removed, so a request missing the configured binding header leaves the current binding unchanged.
  The layer already implements this and `USAGE.md`/`REFERENCE.md` already document it (including the
  no-mixing rule for manual/automatic binding); the canonical root requirement was updated to model
  persistent binding, resolving the prior "remove `pay`" expectation.
- **Corrected the same-config re-initialization documentation (no behavioral change).** `USAGE.md`
  and the `REFERENCE.md` `Initialize` row previously said a same-config re-initialization *preserves*
  runtime settings and the custom mutator. The code and tests already **reset** on every successful
  initialization (including a same-config one), matching React Native and the root requirements; the
  prose lagged and now matches. Re-apply `SetServiceMutator` and runtime configuration after each
  initialization.
- **Documented the empty token/trace contract (no behavioral change).** Empty token and trace
  headers are omitted (never sent empty-valued or prefix-only), matching the reference React Native
  layer; `SetUseApproovStatusIfNoToken` is the mechanism for surfacing the fetch status to the
  backend when no token is available. The canonical root requirement was updated to require omission,
  resolving a prior repository inconsistency. Behavior is already covered by
  `UpdateRequest_TraceIDNullOrEmpty_DoesNotAddTraceHeader`.
- **Clarified `SetLoggingLevel` scope (no behavioral change).** Documented that it controls only
  this service layer's own logging, emitted through a release-safe platform sink, and that the
  native Approov SDK exposes no log-level control to the layer, matching the logging contract of
  the other Approov service layers (e.g. React Native).
