# boombox

Windows 11 native YouTube Music client built with WinUI 3, C#, and .NET NativeAOT.

See [docs/00-design-spec.md](docs/00-design-spec.md) and [docs/README.md](docs/README.md) for the full architecture and specification.

## Prerequisites

- Windows 11 (22H2 / Build 22621 or newer)
- .NET 11 SDK
- [WinApp CLI](https://github.com/microsoft/WinAppCli): `winget install Microsoft.winappcli --source winget`
- Visual Studio C++ build tools for NativeAOT (`Microsoft.VisualStudio.Component.VC.Tools.x86.x64`; add `Microsoft.VisualStudio.Component.VC.Tools.ARM64` to cross-compile NativeAOT for `win-arm64`)

## Build & test

```powershell
# Debug (framework-dependent JIT with trim/AOT/CsWinRT analyzers enabled)
dotnet build boombox.csproj -c Debug -p:Platform=x64

# Release (NativeAOT by default; pass -p:BoomboxAot=false for ReadyToRun CoreCLR)
dotnet build boombox.csproj -c Release -p:Platform=x64

# Unit tests
dotnet test tests\Boombox.Tests

# Run locally with MSIX package identity
dotnet run
```

## Packaging & release

Use [scripts/package.ps1](scripts/package.ps1) (PowerShell 7) to produce repeatable MSIX packages under `artifacts\` (gitignored). Packages are **unsigned** by default and bundle the Windows App SDK runtime (`--self-contained`, ~37 MB for x64 NativeAOT) so they install on clean Windows 11 machines without a separate `Microsoft.WindowsAppRuntime.2` framework package.

```powershell
# Unsigned Release NativeAOT packages (x64 + arm64; skips arm64 if MSVC ARM64 tools are missing)
pwsh -File scripts/package.ps1

# Microsoft Store upload package (.msixupload: unsigned, framework-dependent + .appxsym symbols;
# bundles x64 + arm64 when MSVC ARM64 tools exist, otherwise x64-only with a warning)
pwsh -File scripts/package.ps1 -Store

# Smaller framework-dependent MSIX (~13.8 MB, declares Microsoft.WindowsAppRuntime.2)
pwsh -File scripts/package.ps1 -FrameworkDependent

# Multi-architecture .msixbundle (when both x64 and arm64 toolchains are installed)
pwsh -File scripts/package.ps1 -Bundle

# ARM64 fallback without MSVC ARM64 tools (ReadyToRun CoreCLR, -p:BoomboxAot=false)
pwsh -File scripts/package.ps1 -Arm64R2RFallback
```

### Microsoft Store submission

Before uploading to Partner Center, apply the assigned Partner Center identity (`Package/Identity/Name`, `Package/Identity/Publisher`, `PublisherDisplayName`, and reserved `DisplayName`) with [scripts/set-store-identity.ps1](scripts/set-store-identity.ps1), then build the unsigned `.msixupload`:

```powershell
pwsh -File scripts/set-store-identity.ps1 `
  -IdentityName "<PartnerCenter Package/Identity/Name>" `
  -IdentityPublisher "CN=<GUID>" `
  -PublisherDisplayName "<Publisher Display Name>" `
  -DisplayName "<Reserved App Name>" `
  -Version "1.0.0.0"

pwsh -File scripts/package.ps1 -Store
```

See [docs/store/submission-checklist.md](docs/store/submission-checklist.md), [docs/store/policy-review.md](docs/store/policy-review.md), [docs/store/privacy-policy.md](docs/store/privacy-policy.md), and [docs/store/listing.md](docs/store/listing.md) for the full Store submission guide, policy review, privacy policy, and listing drafts.

### Local dev signing

Generate a self-signed certificate **outside the repository** (never commit `.pfx` files) matching `Identity.Publisher` in [Package.appxmanifest](Package.appxmanifest):

```powershell
winapp cert generate --manifest .\Package.appxmanifest --output ..\devcert.pfx --export-cer
pwsh -File scripts/package.ps1 -CertPath ..\devcert.pfx
```

For production releases, sign with a CA-issued or Azure Trusted Signing certificate and include an RFC 3161 timestamp server (or set `BOOMBOX_SIGN_CERT`, `BOOMBOX_SIGN_CERT_PASSWORD`, and `BOOMBOX_SIGN_TIMESTAMP`):

```powershell
pwsh -File scripts/package.ps1 -Bundle -CertPath <release.pfx> -CertPassword <password> -Timestamp http://timestamp.digicert.com
```

Before public release, update the placeholder `Identity.Name`, `Identity.Publisher`, `PublisherDisplayName`, and `Identity.Version` in [Package.appxmanifest](Package.appxmanifest) to match your release certificate and version.

## License

[MIT](LICENSE)
