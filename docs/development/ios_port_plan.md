# Implementation Plan: Making the Aura Swift App iOS-Friendly

## Goal Description
Add first-class **iOS (iPhone & iPad)** support to the existing Swift client in `clients/macos` ("Aura") while keeping the macOS target fully functional with zero regressions.

Because the Swift client already uses `Network.framework` (`NWConnectionGroup` / `NWProtocolQUIC`) for QUIC networking, `AVAudioEngine` for 48 kHz audio, `Security` / `CryptoKit` for Keychain & Secure Enclave identity, and `aura-core` (via UniFFI 0.32.2) for MLS/crypto/Opus/TTS/telemetry, no Rust networking or audio-engine rewrite is required. The work consists of:
1. Packaging `aura-core` (`--no-default-features`) as a multi-platform `AuraCoreFFI.xcframework` for `iphoneos` and `iphonesimulator`.
2. Replacing or guarding macOS-only frameworks (`AppKit`, `Carbon`, `CoreAudio` HAL) with iOS equivalents (`UIKit` shims, `AVAudioSession`, `UIPasteboard`, `.fileImporter`/`.fileExporter`).
3. Adapting `AuraApp` and `ContentView` for compact iOS screens, iOS lifecycle (`scenePhase`), and an in-app Push-to-Talk control.
4. Adding an iOS app target, `Info.plist` permissions, and Simulator CI.

```mermaid
flowchart LR
    subgraph Rust ["crates/aura-core (--no-default-features)"]
        UniFFI["UniFFI 0.32.2\n(MLS, Crypto, Opus 1.6, TTS, OTel)"]
    end
    UniFFI -->|"libaura_core.a\n(ios, ios-sim, macos)"| XC["AuraCoreFFI.xcframework"]
    XC --> Shared["Shared Swift Code\n(QuicNetworkClient, VoiceEngine,\nAudioPipeline, Models, Views)"]
    Shared --> macOS["Aura (macOS)\nAppKit, CoreAudio, Carbon PTT"]
    Shared --> iOS["Aura-iOS (iOS / iPadOS)\nUIKit, AVAudioSession, Touch PTT"]
```

---

## User Review Required

> [!IMPORTANT]
> **1. Shared Target Architecture (`Aura.xcodeproj` multi-target vs. `AuraShared` SwiftPM package)**
> This plan proposes adding an `Aura-iOS` app target directly in `clients/macos/Aura.xcodeproj` (sharing the cross-platform Swift files via target membership and `#if os(macOS)` / `#if os(iOS)` shims) and linking `AuraCoreFFI.xcframework`. This is the lowest-friction path and avoids reorganizing every file on disk. (We can later extract `AuraShared` into a local Swift Package if desired.)

> [!IMPORTANT]
> **2. Background Execution & Push Notifications Scope**
> - **Active voice calls**: Adding `UIBackgroundModes = [audio]` keeps `AVAudioSession` and the QUIC connection alive when the app is backgrounded during a voice channel.
> - **Idle / text-only backgrounding**: iOS suspends the process and tears down UDP/QUIC sockets. This plan adds automatic foreground reconnect on `scenePhase == .active`.
> - **Deferred to a follow-up**: Server-side **APNs** (for background chat/mention notifications) and **PushKit + CallKit** (for incoming call ringing while suspended) require backend changes in `aura-server` and are out of scope for this client-side iOS port.

> [!WARNING]
> **3. Rust `aura-core` Build Flag for iOS**
> `crates/aura-core/Cargo.toml` enables `native-audio` (`cpal`) by default, which the Swift client does **not** use. The iOS XCFramework build will pass `--no-default-features` to drop `cpal` and avoid unnecessary Android/desktop audio backend dependencies.

---

## Decisions

- **Minimum iOS version**: iOS 18.0 (`IPHONEOS_DEPLOYMENT_TARGET`, and `DEPLOYMENT_TARGET` in `scripts/build_ios.sh`). It matches macOS 15's SDK generation, which `Synchronization` / `OSAllocatedUnfairLock` need.
- **Device family**: iPhone + iPad (`TARGETED_DEVICE_FAMILY = "1,2"`).
- **Build script**: a separate `scripts/build_ios.sh`, run by the `AuraCore-iOS` target's "Build Rust Core (iOS)" phase on every build, the same way the macOS target runs `build_macos.sh`.

---

## Proposed Changes

### 1. Rust Core & XCFramework Build

#### [NEW] [build_ios.sh](file:///Users/crabclaw/src/aura/scripts/build_ios.sh)
- Ensure Rust targets `aarch64-apple-ios` and `aarch64-apple-ios-sim` are installed (`rustup target add`).
- Clear `SDKROOT`, `DEVELOPER_DIR`, and `TOOLCHAINS` (mirroring `scripts/build_macos.sh`) before each `cargo build` so `opus16-sys` (`cc` crate) compiles cleanly against the right SDK:
  - Device slice: `SDKROOT=$(xcrun --sdk iphoneos --show-sdk-path)` + `IPHONEOS_DEPLOYMENT_TARGET=18.0` + `cargo build -p aura-core --no-default-features --release --target aarch64-apple-ios`
  - Simulator slice: `SDKROOT=$(xcrun --sdk iphonesimulator --show-sdk-path)` + `IPHONEOS_DEPLOYMENT_TARGET=18.0` + `cargo build -p aura-core --no-default-features --release --target aarch64-apple-ios-sim`
- Generate `aura_core.swift`, `aura_coreFFI.h`, and `module.modulemap` via `uniffi-bindgen` (reusing `crates/aura-core/src/bin/uniffi-bindgen.rs`) into `clients/macos/Aura-iOS/Generated/` (git-ignored). The `AuraCore-iOS` static library target compiles `aura_core.swift` into the `AuraCore` module.
- Package `libaura_core.a` for both slices + headers into `clients/macos/Aura/Generated/AuraCoreFFI.xcframework` (git-ignored) using `xcodebuild -create-xcframework`. arm64 only; no x86_64 simulator slice.

---

### 2. Audio Session & CoreAudio Abstraction

#### [NEW] [AudioSessionManager.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/Services/AudioSessionManager.swift)
- `#if os(iOS)` helper managing `AVAudioSession.sharedInstance()`:
  - Configure `.setCategory(.playAndRecord, mode: .voiceChat, options: [.allowBluetoothHFP, .defaultToSpeaker])`.
  - Reference-count the session (`acquire()` / `release()`): capture, playback and the mic test each hold it while running, and the last one out deactivates it with `.notifyOthersOnDeactivation` so other apps' audio un-ducks after leaving voice.
  - Rebuild capture and playback after `mediaServicesWereResetNotification`.
  - Observe `AVAudioSession.interruptionNotification` and `AVAudioSession.routeChangeNotification` to pause/resume or restart `AudioCapture` / `AudioPlayback` cleanly (e.g., on phone calls or AirPods connect/disconnect).
  - Expose an `AVRoutePickerView` `UIViewRepresentable` for iOS audio route selection in Settings / Voice Rail.

#### [MODIFY] [AudioDeviceManager.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/Services/AudioDeviceManager.swift)
- Wrap `CoreAudio` HAL enumeration (`AudioObjectGetPropertyData`, `AudioDeviceID`, `kAudioHardwarePropertyDevices`) in `#if os(macOS)`.

#### [MODIFY] [AudioCapture.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/Services/AudioCapture.swift) & [AudioPlayback.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/Services/AudioPlayback.swift)
- Gate `import CoreAudio`, `AudioDeviceID`, and `AudioUnitSetProperty(..., kAudioOutputUnitProperty_CurrentDevice, ...)` under `#if os(macOS)`.
- On `#if os(iOS)`, activate `AudioSessionManager` before starting `AVAudioEngine` and observe route/interruption notifications.

#### [MODIFY] [AudioSettings.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/Models/AudioSettings.swift)
- Gate `AudioDeviceID` persistence, `CGEventFlags` / macOS keycode PTT bindings, and `NSSound` cues under `#if os(macOS)`.

---

### 3. Hotkeys, App Lifecycle & Notifications

#### [MODIFY] [HotkeyManager.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/Services/HotkeyManager.swift) & [HotkeyRecorderButton.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/Views/Components/HotkeyRecorderButton.swift)
- Gate `import Carbon`, `AXIsProcessTrusted`, `CGEvent.tapCreate`, and `NSEvent.addLocalMonitorForEvents` under `#if os(macOS)` (provide a no-op stub or exclude from the `Aura-iOS` target).

#### [MODIFY] [AuraApp.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/AuraApp.swift)
- Gate `NSApplication.willTerminateNotification`, `.windowStyle(.hiddenTitleBar)`, `.defaultSize(...)`, and `VisualEffectBlur(blendingMode: .behindWindow)` under `#if os(macOS)`.
- On iOS, clear decrypted downloads and outgoing attachment copies left by the previous run at launch. Downloads are **not** cleared on backgrounding: the chat still points at them when the user returns.
- `ContentView` watches `scenePhase`; on `.active` it calls `QuicNetworkClient.resumeAfterSuspension()`, which probes a live-looking connection with a keepalive (a failed ping hands off to the reconnect path) or restarts reconnecting at once if already down.
- Telemetry: `willTerminate` is rarely delivered on iOS, and `OTEL_EXPORTER_OTLP_ENDPOINT` is only set when launched from Xcode, so iOS tracing is a debugging aid only.

#### [MODIFY] [MessageNotifier.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/Services/MessageNotifier.swift)
- Replace `NSApp.isActive` / `NSApplication.didBecomeActiveNotification` with `UIApplication.shared.applicationState != .active` / `UIApplication.didBecomeActiveNotification` on `#if os(iOS)`.
- Replace `NSApp.dockTile.badgeLabel` with `UNUserNotificationCenter.current().setBadgeCount(...)` on `#if os(iOS)`.

---

### 4. Cross-Platform Theme, System APIs & Adaptive iOS UI

#### [NEW] [PlatformShims.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/UI/PlatformShims.swift)
- Provide lightweight cross-platform helpers so shared views stay clean:
  - `PlatformImage` (`NSImage` on macOS, `UIImage` on iOS) + `Image(platformImage:)` helper for [AuraAvatar.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/Views/Components/AuraAvatar.swift), [ChatViews.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/Views/Chat/ChatViews.swift), [ProfileView.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/Views/ProfileView.swift), and [VoiceParticipant.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/Views/Voice/VoiceParticipant.swift).
  - `PlatformClipboard.copy(_:)` (`NSPasteboard.general` on macOS, `UIPasteboard.general` on iOS) for [ChatViews.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/Views/Chat/ChatViews.swift) and [InvitePopover.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/Views/Chat/InvitePopover.swift).

#### [MODIFY] [AuraTheme.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/UI/AuraTheme.swift)
- Replace `NSColor` / `NSAppearance` dynamic color providers with `UIColor { traitCollection in ... }` on `#if os(iOS)` (and `NSFont` -> `UIFont`).

#### [MODIFY] [View+Modifiers.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/UI/View+Modifiers.swift)
- Replace `NSVisualEffectView` / `VisualEffectBlur` with SwiftUI `.ultraThinMaterial` / `.regularMaterial` on `#if os(iOS)` inside `AuraGlassModifier`.

#### [MODIFY] [WebView.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/Views/Components/WebView.swift)
- Add `#if os(iOS)` `UIViewRepresentable` implementation wrapping `WKWebView` alongside the existing `#if os(macOS)` `NSViewRepresentable`.

#### [MODIFY] [ContentView.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/ContentView.swift), [ProfileView.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/Views/ProfileView.swift), [IdentityBackupViews.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/Views/Identity/IdentityBackupViews.swift), [SettingsView.swift](file:///Users/crabclaw/src/aura/clients/macos/Aura/Views/SettingsView.swift)
- Replace `NSOpenPanel` / `NSSavePanel` with SwiftUI `.fileImporter` / `.fileExporter` (and `PhotosPicker` for avatar/image picking on iOS).
- Guard `NSApp.orderFrontCharacterPalette` and `NSWorkspace.shared.open`. On iOS, attachments open in a Quick Look preview (`.quickLookPreview`): `UIApplication.shared.open` can't open files in the app's sandbox.
- Adapt `ContentView` for compact `horizontalSizeClass == .compact` (iPhone):
  - Use `NavigationStack` / tab or sheet switcher between **Servers/Channels**, **Chat**, and **Voice Rail** instead of fixed side-by-side `channelColumns` (`minWidth: 600, minHeight: 750`).
  - Add an on-screen **Hold-to-Talk** button in the voice bar/rail when PTT mode is enabled on iOS.
- Replace `devicePicker` (`AudioDeviceID?`) in `SettingsView.swift` with `AVRoutePickerView` on iOS.

---

### 5. Xcode Project, `Info.plist`, Entitlements & CI

#### [NEW] [Aura-iOS/Info.plist](file:///Users/crabclaw/src/aura/clients/macos/Aura-iOS/Info.plist)
- Register `aura://` (`CFBundleURLSchemes`).
- Add `NSMicrophoneUsageDescription`, `NSFaceIDUsageDescription`, and `UIBackgroundModes` (`audio`).

#### [MODIFY] [project.pbxproj](file:///Users/crabclaw/src/aura/clients/macos/Aura.xcodeproj/project.pbxproj)
- Add `Aura-iOS` app target (`SDKROOT = iphoneos`, `SUPPORTED_PLATFORMS = "iphoneos iphonesimulator"`, linking `AuraCoreFFI.xcframework` and sharing the cross-platform Swift sources).
- Add `Aura-iOS` scheme for Simulator builds and tests.

#### [TODO] [.github/workflows/macos.yml](file:///Users/crabclaw/src/aura/.github/workflows/macos.yml) (or new `ios.yml`)
- Not done yet. Add an iOS Simulator build job: install `aarch64-apple-ios` & `aarch64-apple-ios-sim`, then `xcodebuild build -scheme Aura-iOS -destination 'generic/platform=iOS Simulator' CODE_SIGNING_ALLOWED=NO` (the build phase runs `scripts/build_ios.sh`). The `Aura-iOS` scheme has no test target yet, so `xcodebuild test` is not possible until one is added.

---

## Verification Plan

### Automated Tests
1. **Rust iOS cross-compilation**:
   ```bash
   ./scripts/build_ios.sh
   ```
   Verify `AuraCoreFFI.xcframework` builds cleanly for both `aarch64-apple-ios` and `aarch64-apple-ios-sim`.
2. **iOS Simulator build** (no iOS test target yet):
   ```bash
   xcodebuild build -project clients/macos/Aura.xcodeproj -scheme Aura-iOS -destination 'generic/platform=iOS Simulator' CODE_SIGNING_ALLOWED=NO
   ```
3. **macOS regression check** (scope tests to `AuraTests`; the UI test runner trips Gatekeeper when unsigned):
   ```bash
   xcodebuild test -project clients/macos/Aura.xcodeproj -scheme Aura -destination 'platform=macOS' -only-testing:AuraTests
   ```

### Manual Verification
- Launch `Aura-iOS` in iOS Simulator (and on a physical iPhone if available):
  - Verify `aura://` invite link handling, server connection over QUIC, and foreground reconnect after backgrounding.
  - Verify microphone permission prompt, voice channel audio capture/playback, Bluetooth/speaker route switching, and on-screen Hold-to-Talk.
  - Verify Keychain identity creation (and Secure Enclave + Face ID on physical device; non-SE fallback on Simulator).
  - **Echo on speaker**: capture and playback run on separate `AVAudioEngine`s with voice processing off, so iOS echo cancellation has no playback reference. Check with `.defaultToSpeaker` on a real device; the likely fix is one engine with `setVoiceProcessingEnabled(true)` on iOS.
  - **Locked-phone calls**: the Secure Enclave key is `kSecAttrAccessibleWhenUnlockedThisDeviceOnly` + `.biometryCurrentSet`. Lock the phone mid-call and force a reconnect; anything that signs with the key while locked will fail.
  - Verify compact iPhone navigation between server/channel list, chat, and voice rail in both Light and Dark mode.
