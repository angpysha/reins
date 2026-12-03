---
name: ios-native-devops
description: Load when the task touches Azure DevOps pipelines, signing or distribution for a native Apple app (xcodebuild, .ipa, TestFlight, App Store Connect).
applies_to: [infra]
---

# DevOps module — Native Apple CI/CD on Azure DevOps

Also honour `.agents/instructions/` (see core **Project instructions** /
`rules/project-instructions.mdc`) for repo-specific conventions beyond this pack.

## Platform

- **CI/CD provider: Azure DevOps Pipelines.** Build agent: **self-hosted Mac**
  (persistent keychain, Xcode pre-installed, faster than Microsoft-hosted).
- Build/test with `xcodebuild`; **archive** with `skills/xc-archive`, **export** with
  `skills/xc-export`; upload with the **Apple App Store** Azure DevOps extension
  (`AppStoreRelease@1`) + App Store Connect API key.
- Use `skills/ios-azure-pipelines` templates as the source of truth for YAML.

## Signing (Azure DevOps native — no fastlane)

- Certificates (`.p12`) and provisioning profiles (`.mobileprovision`) live in
  **Azure DevOps Secure Files**, never in the repo.
- Install per build with `InstallAppleCertificate@2` + `InstallAppleProvisioningProfile@1`
  into a **temporary keychain**; reference the exported `$(APPLE_CERTIFICATE_SIGNING_IDENTITY)`
  and `$(APPLE_PROV_PROFILE_UUID)` variables in **`xc-archive`** (Manual signing).
- **Automatic** signing from `.xcodeproj` is for local dev only — CI uses Manual.
- Authenticate to App Store Connect with an **API key** (Issuer ID + Key ID + base64 `.p8`),
  stored as secret pipeline variables / variable group — not Apple ID + password.
- On a self-hosted Mac, isolate per-role keychains and unlock them in the pipeline before
  `xcodebuild`. See `rules/ios-signing.mdc`.

## Distribution tracks

| Track | Export method | Pipeline step |
|-------|---------------|---------------|
| Development | `development` | publish `.ipa` artifact |
| TestFlight / App Store | `app-store-connect` | `AppStoreRelease@1` (TestFlight track) |
| Ad-hoc (registered devices) | `ad-hoc` | publish `.ipa` artifact |
| Enterprise (in-house) | `enterprise` | publish `.ipa` artifact + manifest |
| Developer ID (macOS) | `developer-id` | publish `.pkg` artifact |
| Mac App Store | `mac-application` | `AppStoreRelease@1` |

## Gate outputs

- Test gate consumes `TestResults/azure-devops-results.json` (from `skills/swift-test`):
  publish `TestResults/junit.xml` (JUnit) and `TestResults/coverage/cobertura.xml`
  (Cobertura) via `PublishTestResults@2` / `PublishCodeCoverageResults@2`.
- Cite the summary JSON (paths + coverage %) in chat — never paste full `.xcresult` dumps.
