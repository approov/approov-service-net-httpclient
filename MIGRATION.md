# Migration

## From 3.5.x to 3.7.1

Version 3.7.1 follows the Approov 3.7 service layer specification. Do these steps:

1. Use Approov SDK 3.7.0 or later. The package calls `getServerAdjustedCurrentTimeMS` and
   `setInstallAttrsInToken`.
2. If your backend checks message signatures, install a signer after each `Initialize`. Signing is
   off by default in 3.7.1:

   ```csharp
   ApproovService.SetServiceMutator(ApproovDefaultMessageSigning.Combined());
   ```

   `Combined()` gives the install and the account signature. To keep the install signature only,
   as the 3.5.x default did, install
   `new ApproovDefaultMessageSigning().SetDefaultFactory(ApproovDefaultMessageSigning.GenerateDefaultSignatureParametersFactory())`.
3. If you install your own mutator and also want signing, give it to the signer:
   `ApproovDefaultMessageSigning.Combined(new MyMutator())`.
4. `SetServiceMutator(null)` now installs `IApproovServiceMutator.DEFAULT`, which does not sign. In
   3.5.x it installed the signing mutator again.
5. Remove calls to `SetFailureCacheTTL`. The method is removed.
6. Replace the obsolete names. They still compile, with an obsolete warning:

   | Obsolete | 3.7.1 |
   |----------|-------|
   | `SetApproovTokenHeader(header, prefix)` | `SetTokenHeader(header, prefix)` |
   | `GetApproovTokenHeader()` | `GetTokenHeader()` and `GetTokenPrefix()` |
   | `SetApproovTraceIDHeader(header)` | `SetTraceIDHeader(header)` |
   | `GetApproovTraceIDHeader()` | `GetTraceIDHeader()` |
   | `SetBodyDigestEnabled(...)` | `SignatureParametersFactory.SetBodyDigestConfig(...)` |
   | `Precheck()` | Fetch a secure string or a token directly. |

   `SetBodyDigestEnabled` now changes only a signer that is already installed. With no signer
   installed, it does nothing and logs a warning.
7. `IsInitialized()` and `IsApproovEnabled()` are not obsolete. They return the same values as the
   new names `IsApproovServiceEnabled()` and `IsApproovProtectionEnabled()`.
8. `GetLastARC()` now returns `string`, not `string?`. It returns `""` when there is no ARC.
9. If your mutator throws its own exception, catch `HttpRequestException` and read its
   `InnerException`. An `ApproovException` that your hook rethrows from a direct method, for
   example `FetchSecureString`, also arrives as `HttpRequestException`.
10. On Android, filter logcat by the tag `ApproovService`. The 3.5.x tag was `Approov`.

The behavior changes that need no code change:

- A request before `Initialize` goes out with no Approov change. In 3.5.x it failed with
  `InitializationFailureException`.
- A failure status on a host that is not an Approov API domain no longer fails the request. The
  request goes out with no Approov change.
- `NO_APPROOV_SERVICE` proceeds with an empty token header, or the status name with
  `SetUseApproovStatusIfNoToken(true)`.
- `UNPROTECTED_URL` is a secrets-only API. It gets the secure strings and no token header.
- A failed secure string fetch writes the status name, for example `NO_NETWORK`, in place of the
  placeholder. A request that proceeds on a failure status keeps its placeholders.
- A redirect target is protected as a new request from your placeholders. The package no longer
  removes a substitution query parameter from the `Location` URL.
- On a redirect to another origin, the package removes `Authorization` and `Proxy-Authorization`
  only. It keeps `Cookie` and the binding header. In 3.5.x it removed them too.
- With `SetUseApproovStatusIfNoToken(true)`, a network failure proceeds with the status in the
  token header instead of a failure.
- `GetSubstitutionHeaders`, `GetSubstitutionQueryParams` and `GetExclusionURLRegexs` throw
  `InitializationFailureException` before `Initialize`.
- In bypass mode, `Initialize("")` resets the configuration. In 3.5.x it was ignored.
- Pins that cannot be read leave the connection on OS trust, with an error log. In 3.5.x the
  connection failed.
- The pin set is looked up by the exact host. Approov API domains never contain wildcards, so
  the 3.5.x wildcard match had no effect on a real pin set and is removed.
- `GetLastARC()` returns the ARC of the last fetch and makes no fetch of its own.

# From approov-service-xamarin

## Project reference

There is no NuGet package for this package yet. Remove the package reference:

```xml
<PackageReference Include="Approov.HttpClient.Xamarin" />
```

Add a project reference to a clone of this repository, as the [README](README.md#adding-the-dependency) shows:

```xml
<ItemGroup>
  <ProjectReference Include="..\approov-service-net-httpclient\ApproovService.MAUI\ApproovService.MAUI.csproj" />
</ItemGroup>
```

Then get the Approov SDK with the `approov` CLI, as the README shows.

## Namespace

The namespace stays `Approov`. You do not need to change it.

## Initialization resets the configuration

Each `ApproovService.Initialize` call that is not ignored resets the configuration:

- the token header, the token prefix, the trace header and the binding header
- the status-if-no-token flag
- the substitution headers, the substitution query parameters and the exclusions
- any custom service mutator

Message signing is a mutator, so it is off again. This also applies to a second initialization
with the **same** account ID.

Configure after you initialize:

```csharp
ApproovService.Initialize("<your-approov-account-id>");
ApproovService.AddSubstitutionHeader("X-Api-Key", null);
ApproovService.SetServiceMutator(new MyMutator());
```

If your app initializes more than once in a process, for example after a hot restart or a new
login, configure again after each call. A discarded custom mutator or binding header is logged at
warning level.

## Changes

| Old | New |
|-----|-----|
| `ApproovService.Initialize(config)` | `ApproovService.Initialize(config, comment?)`. The same call, and `comment` is optional. |
| `new ApproovHttpClient()` | `new ApproovHttpClient()`. No change. |
| The user property `"approov-service-xamarin"` | `"approov-service-maui/3.7.1"`, set by the package. |

## Features of the MAUI package

- `SetTraceIDHeader`: sends the Approov trace ID in a request header.
- `GetInstallMessageSignature`: per-install message signature on Android and iOS. It returns `null` in bypass mode.
- `SetDevKey`: sets a development key.
- HTTP message signing with `ApproovDefaultMessageSigning`. It is off until you install it.
- Service mutators, with `CLOSE_FAILURE`, `ALWAYS_PROCEED` and `DEFAULT`.
