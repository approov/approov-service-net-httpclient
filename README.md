# Approov Package for .NET MAUI HttpClient

![.NET](https://img.shields.io/badge/.NET-9.0-512BD4?logo=dotnet&logoColor=white)
![.NET MAUI](https://img.shields.io/badge/.NET%20MAUI-net9.0--android%20%7C%20net9.0--ios-512BD4?logo=dotnet&logoColor=white)
![Platforms](https://img.shields.io/badge/Platforms-Android%20minSdk%2023%20%7C%20iOS%2015%2B-3DDC84?logo=android&logoColor=white)
![Approov SDK](https://img.shields.io/badge/Approov%20SDK-3.7.0-1f6feb)
![Message Signing](https://img.shields.io/badge/Message%20Signing-RFC%209421-1f6feb)
![NuGet](https://img.shields.io/badge/NuGet-not%20yet%20published-lightgrey?logo=nuget&logoColor=white)
![License](https://img.shields.io/badge/License-MIT-green)

This package adds [Approov](https://www.approov.io) to a [.NET MAUI](https://dotnet.microsoft.com/en-us/apps/maui) app that uses [`HttpClient`](https://learn.microsoft.com/en-us/dotnet/fundamentals/networking/http/httpclient). Add the package and initialize it. Each request that your app then sends to your API domains through `ApproovHttpClient` carries an Approov token. The token, a signed JWT, provides proof of attestation, and your backend checks it to accept or reject the request. When you install message signing, the request also carries signatures that your backend can check. The package also validates the connection to each API domain. It uses the Managed Trust Roots Approov maintains for the account, or the certificate public keys configured for the domain.

The [Approov documentation for packages](https://docs.approov.io/app-integration/packages/overview/) and the [MAUI HttpClient quickstart](https://github.com/approov/quickstart-maui-httpclient) give the step by step guide. Optional features are in [ADVANCED.md](ADVANCED.md). Every public member is in [REFERENCE.md](REFERENCE.md).

## ADDING THE DEPENDENCY

There is no NuGet package yet, so your app uses the package as a project reference. Clone this repository next to your app, and add the reference to the `.csproj` of your app:

```xml
<ItemGroup>
  <ProjectReference Include="..\approov-service-net-httpclient\ApproovService.MAUI\ApproovService.MAUI.csproj" />
</ItemGroup>
```

The package targets `net9.0-android` and `net9.0-ios`, so your app must target the same frameworks, or compatible ones. On iOS the reference also brings in `iOS.Binding`, the Objective-C binding project for the Approov iOS SDK.

The package is open source (MIT). It needs the closed source Approov SDK, which this repository does not contain.

### The Approov SDK

Get the SDK from your Approov account with the [`approov` CLI](https://approov.io/docs/latest/approov-installation/) before your first build. Run these commands from the repository root:

```bash
approov sdk -getLibrary libs/approov.aar                       # Android
approov sdk -getLibrary iOS.Binding/libs/Approov.xcframework   # iOS
```

The build looks for the SDK in exactly these locations:

| Platform | Artifact | Location | Referenced by |
|---|---|---|---|
| Android | `approov.aar` | `libs/approov.aar` | `ApproovService.MAUI.csproj`: `<AndroidLibrary Include="../libs/approov.aar" />` |
| iOS | `Approov.xcframework` (a directory) | `iOS.Binding/libs/Approov.xcframework` | `iOS.Binding.csproj`: `<NativeReference Include="libs/Approov.xcframework">` |

This version of the package (3.7.1) needs Approov SDK 3.7.0. To check the version you got:

```bash
unzip -p libs/approov.aar AndroidManifest.xml | grep versionName
plutil -p iOS.Binding/libs/Approov.xcframework/ios-arm64/Approov.framework/Info.plist | grep CFBundleShortVersionString
```

Each destination directory has a README with the details, the use of `approov sdk -list` and `-libraryID` for a specific version, and the limits: [libs/README.md](libs/README.md) (Android) and [iOS.Binding/libs/README.md](iOS.Binding/libs/README.md). If you use an SDK version other than 3.7.0, read the iOS one. Objective Sharpie generated the `ApiDefinition.cs` of the binding from the 3.5.3 headers, and the 3.7.0 additions were bound by hand. An added or changed API can bind incorrectly without a build error.

### Platform setup

Add these permissions to the Android manifest of your app:

```xml
<uses-permission android:name="android.permission.INTERNET" />
<uses-permission android:name="android.permission.ACCESS_NETWORK_STATE" />
```

`ACCESS_NETWORK_STATE` is required. Without it the SDK cannot query connectivity, and every token fetch fails with `INTERNAL_ERROR`. Initialization, `GetDeviceID()` and message signing still appear to work.

In the same manifest, add `tools:replace="android:label"` to the `application` element, and the `tools` namespace to the `manifest` element. Keep the other attributes:

```xml
<manifest xmlns:android="http://schemas.android.com/apk/res/android"
          xmlns:tools="http://schemas.android.com/tools">
    <application tools:replace="android:label" ...>
```

The Approov SDK manifest has its own `android:label`. Without this attribute, the build of an app that sets `ApplicationTitle` fails with `AMM0000` errors about `application@label`. The app keeps its own name.

The Android build also needs a minimum version of 23. The MAUI project template sets 21, so change it in your `.csproj`:

```xml
<SupportedOSPlatformVersion Condition="$([MSBuild]::GetTargetPlatformIdentifier('$(TargetFramework)')) == 'android'">23.0</SupportedOSPlatformVersion>
```

The package supports Android 6.0 (API level 23) and later, and iOS 15.0 and later. iOS needs no `Info.plist` changes. If your app targets Android 11 (API level 30) or later, read [this section](https://approov.io/docs/latest/approov-usage-documentation/#targeting-android-11-and-above) of the Approov documentation.

## INITIALIZING

Initialize `ApproovService` once, when your app starts, with your Approov account ID. Do this in `MauiProgram.cs`, before the app sends its first request. A request that your app sends through `ApproovHttpClient` before `Initialize` goes out without Approov protection.

```csharp
using Approov;

public static class ApproovStartup
{
    // your app's own ID for this session, to correlate the app, backend and Approov logs
    public static readonly string SessionId = Guid.NewGuid().ToString();

    public static void Initialize()
    {
        try
        {
            // your Approov account ID, from your onboarding email or "approov sdk -getConfigString"
            ApproovService.Initialize("<your-approov-account-id>");
            if (ApproovService.IsApproovServiceEnabled() && ApproovService.IsApproovProtectionEnabled())
                Console.WriteLine($"Approov initialized, deviceID={ApproovService.GetDeviceID()} session={SessionId}");
        }
        catch (Exception e)
        {
            // the value passed was not a valid account ID: run without Approov rather than not at all
            Console.WriteLine($"Approov account ID rejected, starting in bypass mode, session={SessionId}: {e}");
            ApproovService.Initialize("");
        }
        // then configure, after Initialize (which resets the configuration) and before the
        // app sends protected requests. Only the settings your app uses, for example:
        // ApproovService.SetTokenHeader("Authorization", "Bearer ");
        // ApproovService.SetServiceMutator(ApproovDefaultMessageSigning.Combined());
    }
}
```

About this example:

* `Initialize` throws only if the value it gets is not a complete, unchanged account ID, which the SDK rejects. The guard covers each way that the value can fail to reach the app intact. The `catch` block then starts the package in **bypass mode**, with `Initialize("")`. In bypass mode the package sends requests without Approov protection, and your backend stays the enforcement point.
* If protection is already on, the package ignores `Initialize("")`. So an exception from the logging call in the `try` block leaves the app protected.
* The example logs the Approov device ID. Log it next to your own user or session ID. You can then follow one installation across your app logs, your backend and the Approov metrics.
* Make your configuration calls after `Initialize`, before the app sends protected requests. Each `Initialize` that is not ignored resets the configuration to its defaults, so the package loses a setting made before it. A setting applies only to requests sent after you make it. See [initialize, then configure](ADVANCED.md#initialize-then-configure).
* If a library or a platform bootstrap initializes the package for you, it configures nothing. A request that the package processes before your configuration calls uses the defaults.

### Your account ID

Your account ID is in your Approov onboarding email. You can also get it at any time from the Approov CLI, which calls it the SDK config string:

```sh
approov sdk -getConfigString
```

The account ID is the same for every app in your account, and it is not a secret. You can keep it in your source code and in source control, or deliver it with the configuration of your app. The whole value must reach the app unchanged.

If the account ID is not available when the app starts, initialize with `""` first. Call `Initialize` again when you have the account ID. See [bypass initialization](ADVANCED.md#bypass-initialization).

## MAKING REQUESTS

Use `ApproovHttpClient` in place of `HttpClient` for the API calls you want to protect:

```csharp
using var client = new ApproovHttpClient();
using HttpResponseMessage response = await client.GetAsync("https://your-api.example.com/endpoint");
```

If your app uses its own handler, for example to set timeouts or a cookie container, give it to `ApproovMessageHandler`:

```csharp
using var client = new HttpClient(new ApproovMessageHandler(new HttpClientHandler { /* your configuration */ }));
```

A request to one of your token-protected API domains carries the Approov token as proof of attestation. It also carries the install signature when you install message signing. Its connection is validated against the Managed Trust Roots Approov maintains for the account, or the certificate public keys configured for the domain. A request to an API domain for which no token was obtained, and which still goes out, carries an empty token header. With `SetUseApproovStatusIfNoToken(true)`, it carries the fetch status name in the token header instead. With `IApproovServiceMutator.ALWAYS_PROCEED` installed, the package refuses only a connection that fails validation. An API that you added with `-noApproovToken` gets its secure strings and a validated connection, and nothing else. Requests to other domains go out with no Approov change. The table [What each request carries](ADVANCED.md#what-each-request-carries) gives each header, its value, and what your backend does with it.

By default, a failed token fetch to one of your API domains fails the request, as in 3.5.x. The app then gets one of these exceptions:

* `NetworkingErrorException` for a network problem. A retry can succeed.
* `RejectionException` when the app or device failed attestation. It carries the ARC and the rejection reasons.
* `PermanentException` for the other failures.

A connection that fails validation fails with the TLS error of the platform handler: the same exception that the handler raises for any certificate that it does not trust. With `SocketsHttpHandler`, and on Android, this is `HttpRequestException`. On iOS the type comes from `NSUrlSessionHandler`. [What happens by default](ADVANCED.md#what-happens-by-default) lists each status, and [service mutators](ADVANCED.md#service-mutators) change these decisions.

Use the asynchronous API. The synchronous `HttpClient.Send` throws `NotSupportedException`, so that no request goes out without its token, signature or secure strings. WebSockets are not supported.

## VERIFYING

The package logs the loggable form of each token, never the token itself, at debug level only. Set the level with `ApproovService.SetLoggingLevel(ApproovLogLevel.Debug)`, or on Android with `adb shell setprop log.tag.ApproovService DEBUG`. At the default level the package writes no line for each request. When no token was obtained, the fetch status reaches your backend in the token header only with `SetUseApproovStatusIfNoToken(true)`.

The `arc` claim of the loggable token tells why attestation gave that result. [Diagnostics](ADVANCED.md#diagnostics) explains how to decode it with `approov token -showArcInfoCurl`. Your [live metrics](https://docs.approov.io/operations/metrics-graphs/grafana-overview/) show the results within a minute or so. To let debug builds and emulators pass attestation, register a [development signing certificate](https://docs.approov.io/operations/app-signing-certificates/development-and-testing/).

## UPGRADING FROM 3.5.x

The [changelog](CHANGELOG.md) has the full list of changes, and [MIGRATION.md](MIGRATION.md) has more detail. Test your app and backend together.

Source changes your app must make:

* Install message signing after each `Initialize` if your backend checks signatures. Signing is off by default. `SetServiceMutator(ApproovDefaultMessageSigning.Combined())` gives the install and the account signature. [Message signing](ADVANCED.md#message-signing) shows how to keep the install signature only, as in 3.5.x.
* `SetServiceMutator(null)` now installs `IApproovServiceMutator.DEFAULT`, which does not sign.
* Remove calls to `SetFailureCacheTTL`. It is removed.
* `GetLastARC()` now returns `string`, not `string?`. It returns `""` when there is no ARC.
* Catch `HttpRequestException` for an exception from your mutator hooks. The original exception is the `InnerException`.
* Change the obsolete names `SetApproovTokenHeader`, `GetApproovTokenHeader`, `SetApproovTraceIDHeader`, `GetApproovTraceIDHeader`, `SetBodyDigestEnabled` and `Precheck`. REFERENCE has the replacements.
* On Android, filter logcat by the tag `ApproovService`. The 3.5.x tag was `Approov`.

What your app can notice:

* A request before `Initialize` goes out with no Approov change. In 3.5.5 it failed with `InitializationFailureException`.
* `UNPROTECTED_URL` is a secrets-only API. It gets the secure strings and no token header.
* A failed token fetch for a host that is not an API domain no longer fails the request.
* A failed secure string fetch writes the status name in place of the placeholder.
* On a redirect to another origin, the package keeps `Cookie` and the binding header. It still removes `Authorization` and `Proxy-Authorization`.
* `GetSubstitutionHeaders`, `GetSubstitutionQueryParams` and `GetExclusionURLRegexs` throw `InitializationFailureException` before `Initialize`.
* In bypass mode, `Initialize("")` resets the configuration.
* Pins that cannot be read leave the connection on OS trust, with an error log. In 3.5.x the connection failed.

## NEXT STEPS

1. [Add your API domains to Approov](https://docs.approov.io/getting-started/add-api-domains/). The package adds a token only to requests to these domains.
2. [Register the signing certificate of your app](https://docs.approov.io/getting-started/add-app-signing-certificates/), so that your release builds pass attestation.
3. [Check tokens on your backend](https://docs.approov.io/getting-started/integrate-backend/), and signatures if you installed message signing. This step protects your API.
4. [Go live](https://docs.approov.io/getting-started/go-live/). Monitor first, then let your backend reject requests without a valid token.

Optional features are in [ADVANCED.md](ADVANCED.md), and every public member is in [REFERENCE.md](REFERENCE.md). If you migrate from `approov-service-xamarin`, read [MIGRATION.md](MIGRATION.md). To report a security problem, read [SECURITY.md](SECURITY.md).
