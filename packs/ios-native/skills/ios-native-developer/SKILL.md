---
name: ios-native-developer
description: Load when the task touches *.swift, Package.swift or *.xcodeproj, for Swift 6 / SwiftUI stack rules, Swift Testing, lint and signing guidance.
applies_to: [implement, review]
---

# Developer module — Native Apple (Swift 6 / SwiftUI)

Also honour `.agents/instructions/` (see core **Project instructions** /
`rules/project-instructions.mdc`) for repo-specific conventions beyond this pack.

## Stack rules

- **Language: Swift 6** with strict concurrency enabled. No Objective-C for new code
  (interop only where a framework requires it).
- **UI: SwiftUI-first.** Drop to UIKit/AppKit only via representable wrappers
  (`UIViewRepresentable` / `NSViewRepresentable`) when SwiftUI lacks a capability.
- **State: MV with `@Observable`** (Observation framework). No `ObservableObject` /
  `@Published` in new code. See `rules/swiftui-architecture.mdc`.
- **Multiplatform**: target iOS/iPadOS/macOS/watchOS/visionOS from one target where it
  makes sense; gate platform-specific code with `#if os(...)`. Min iOS 18.
- **Dependencies: Swift Package Manager only.** No CocoaPods (it enters maintenance and
  shuts down Sep 2026). No Carthage. See `skills/swift-package`.
- Follow `rules/swift-style.mdc` for naming, concurrency, and error handling.

## Card of a repo

With a `Repo:` line in the brief the build, test and format commands of the brief replace the ones named here
(`build.command` too). For a script of this pack that the brief does not name, give the repo:
`-Folder <folder of the repo>`; without it the script stops, because it does not guess which repo is meant.

## Steps 7.4 / 7.5 / 7.6

- **7.4 code**: small composable SwiftUI views; inject services via `@Environment`, never
  singletons; `@MainActor` on `@Observable` models that drive UI.
- **7.5 unit/integration**: write with **Swift Testing** (`@Test`, `#expect`, `#require`).
  Mock at the protocol boundary; share preview/test stubs via a `static func preview(...)`.
  Run via `skills/swift-test`.
- **7.6 UI**: **XCUITest** for end-to-end flows (Swift Testing does not support UI
  automation). Add when navigation/UI behavior changes.

## 7.7 polish

- `skills/swift-lint` clean: SwiftLint **0 violations**, `swift-format` applied (no diff).
- No compiler warnings under Swift 6 strict concurrency.
- Accessibility: every interactive element labeled; Dynamic Type does not break layout.

## Signing (never hardcode)

- Never commit certificates, `.p12`, `.mobileprovision`, or App Store Connect keys.
- **Local:** archive/export via **`xc-archive`** + **`xc-export`** — provisioning defaults
  from `.xcodeproj` (Automatic). Always confirm platform and distribution method first.
- **CI:** Manual signing via **`ios-azure-pipelines`** + `xc-archive` / `xc-export`. See
  `rules/ios-signing.mdc`.
