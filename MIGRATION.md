# Migration

## Migrating from 3.5.x to 3.7.1

Version 3.7.1 follows the Approov 3.7 service-layer specification. Do these steps:

1. Use Approov SDK 3.7.0 or later. The layer calls `getServerAdjustedCurrentTimeMS` and
   `setInstallAttrsInToken`.
2. If your backend checks message signatures, install a signer after each `Initialize`. Signing is
   off by default in 3.7.1:

   ```csharp
   ApproovService.SetServiceMutator(ApproovDefaultMessageSigning.Combined());
   ```

3. If you install your own mutator and also want signing, wrap it:
   `ApproovDefaultMessageSigning.Combined(new MyMutator())`.
4. Remove calls to `SetFailureCacheTTL`. The method is removed.
5. Replace the 3.5.x names. The old names still compile, with an obsolete warning:

   | 3.5.x | 3.7.1 |
   |-------|-------|
   | `SetApproovTokenHeader(header, prefix)` | `SetTokenHeader(header, prefix)` |
   | `GetApproovTokenHeader()` | `GetTokenHeader()` and `GetTokenPrefix()` |
   | `SetApproovTraceIDHeader(header)` | `SetTraceIDHeader(header)` |
   | `GetApproovTraceIDHeader()` | `GetTraceIDHeader()` |
   | `IsInitialized()` | `IsApproovServiceEnabled()` |
   | `IsApproovEnabled()` | `IsApproovProtectionEnabled()` |
   | `GetMessageSignature(message)` | `GetAccountMessageSignature(message)` |
   | `SetBodyDigestEnabled(...)` | `SignatureParametersFactory.SetBodyDigestConfig(...)` |

6. Remove calls to `Precheck()`. It makes no fetch in 3.7.1.
7. If your mutator throws its own exception, catch `HttpRequestException` and read its
   `InnerException`.
8. On Android, filter logcat by the tag `ApproovService`. The 3.5.x tag was `Approov`.

The behavior changes that need no code change:

- A failure status on a host that is not an Approov API domain no longer aborts the request. The
  request goes out untouched.
- `UNPROTECTED_URL` is a secrets-only API. It gets the secure strings and no token header.
- A failed secure string fetch writes the status name, for example `NO_NETWORK`, in place of the
  placeholder. A request that proceeds on a failure status keeps its placeholders.
- A redirect target is protected as a new request from your placeholders. The layer no longer
  removes a substitution query parameter from the `Location` URL.
- With `SetUseApproovStatusIfNoToken(true)`, a network failure proceeds with the status in the
  token header instead of throwing.
- A request before `Initialize` goes out untouched instead of throwing.
- Pins that cannot be read use OS trust, with an error log. In 3.5.x the connection failed.
- The pin set is looked up by the exact host. Approov API domains never contain wildcards, so
  the 3.5.x wildcard matching had no effect on a real pin set and is removed.
- `GetLastARC()` returns the ARC of the last fetch and makes no fetch of its own.

# Migrating from approov-service-xamarin

## Package reference

Replace:
```xml
<PackageReference Include="Approov.HttpClient.Xamarin" />
```
With:
```xml
<PackageReference Include="Approov.Service.Maui" Version="3.7.1" />
```

## Namespace

The namespace remains `Approov`. No namespace change required.

## Initialization resets runtime configuration

Every successful `ApproovService.Initialize` call resets the token header, token prefix,
trace header, binding header, status-if-no-token flag, body digest settings, substitution
headers, substitution query parameters, exclusion regexes, and any custom service mutator.
This applies to a re-initialization with the **same** configuration, and to one where the
platform SDK reports it was already initialized.

Apply configuration after initializing:

```csharp
ApproovService.Initialize(config);
ApproovService.AddSubstitutionHeader("X-Api-Key", null);
ApproovService.SetServiceMutator(new MyMutator());
```

If your app initializes more than once in a process (a hot restart, a tenant switch, a
re-login flow), reapply the configuration after each call. A discarded custom mutator or
binding header is logged at warning level.

This matches the React Native service layer. Earlier MAUI builds preserved this state across
a same-config re-initialization, so an app relying on that will now see default behaviour
until it reapplies its configuration.

## Breaking changes

| Old | New |
|-----|-----|
| `ApproovService.Initialize(config)` | `ApproovService.Initialize(config, comment?)` — same signature, `comment` is optional |
| `new ApproovHttpClient()` | `new ApproovHttpClient()` — identical |
| User-property string `"approov-service-xamarin"` | Now `"approov-service-maui/3.7.1"` — set automatically |

## Features added in 3.5.5

- `SetApproovTraceIDHeader` — propagate the Approov trace ID to a request header
- `GetInstallMessageSignature` — per-install message signing (Android and iOS; returns `null` in bypass mode)
- `SetDevKey` — developer key injection
- Automatic fail-open HTTP message signing via the initial `ApproovDefaultMessageSigning` mutator
- Configurable failure cache TTL (`SetFailureCacheTTL`)
