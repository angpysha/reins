---
name: xcode-build
description: >-
  Build, archive, and export Apple apps with xcodebuild using manual signing. Use for the
  build gate (compile, no signing) and for producing signed .ipa artifacts for TestFlight /
  App Store, Ad-hoc, or Enterprise distribution. Pairs with ios-azure-pipelines.
disable-model-invocation: true
---

# xcode-build

`xcodebuild` wrapper for the three release actions, with **manual signing** suitable for CI.

| Action | Signing | Use |
|--------|---------|-----|
| `build` | none (`CODE_SIGNING_ALLOWED=NO`) | PR / build gate — fast compile check |
| `archive` | manual | produce signed `.xcarchive` |
| `export` | manual (ExportOptions) | produce `.ipa` for a distribution method |

## Commands

From repo root (PowerShell Core):

```powershell
$Build = '.cursor/skills/xcode-build/scripts/xcode-build.ps1'

# Build gate — compile without signing (auto-detects workspace/scheme)
pwsh $Build -Action build

# Archive with manual signing (CI exports the signing vars; see below)
pwsh $Build -Action archive -Scheme MyApp -Method app-store-connect

# Export an IPA from the archive
pwsh $Build -Action export -Method app-store-connect   # or: ad-hoc | enterprise
```

## Signing inputs (CI)

On a self-hosted Mac the Azure DevOps signing tasks export these — the script reads them by
default:

| Variable | Set by |
|----------|--------|
| `APPLE_CERTIFICATE_SIGNING_IDENTITY` | `InstallAppleCertificate@2` |
| `APPLE_PROV_PROFILE_UUID` | `InstallAppleProvisioningProfile@1` |
| `APPLE_TEAM_ID` | pipeline variable (your 10-char Team ID) |

Override per-invocation with `-SigningIdentity`, `-ProvisioningProfileUuid` /
`-ProvisioningProfileName`, `-TeamId`. See `rules/ios-signing.mdc`.

## ExportOptions templates

`templates/` ships one plist per distribution method:

- `ExportOptions.appstore.plist` — App Store / TestFlight (`method: app-store-connect`)
- `ExportOptions.adhoc.plist` — Ad-hoc (registered devices)
- `ExportOptions.enterprise.plist` — Enterprise (in-house)

Copy the relevant one into the repo (or Azure DevOps Secure Files) and replace `TEAMID`,
the bundle id, and the provisioning profile name. Pass a custom plist with
`-ExportOptionsPlist`.

## Multiplatform

- iOS device archive: `-Destination 'generic/platform=iOS'` (default).
- macOS: `-Destination 'generic/platform=macOS'`; visionOS:
  `'generic/platform=visionOS'`; watchOS archives via the paired scheme.

## Checkpoint

```powershell
pwsh $Build -Action build 2>&1 | pwsh .cursor/skills/checkpoint/scripts/save-artifact.ps1 `
  -Session <session> -ArtifactRel gates/xcode-build.log -Mode --stdin
```

## Constraints

- Never embed certificates/profiles/keys in the repo or in these templates.
- Release archives use **manual** signing only. Automatic signing
  (`-allowProvisioningUpdates`) is for local dev, not CI.
- Match the ExportOptions `method` to the provisioning profile type or export fails.
