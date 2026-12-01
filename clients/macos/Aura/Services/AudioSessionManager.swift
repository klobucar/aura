#if os(iOS)
import AVFoundation
import AVKit
import Combine
import os
import SwiftUI

/// Manages iOS `AVAudioSession` configuration, interruptions, and route changes
/// for Aura's 48 kHz voice capture and playback.
@MainActor
final class AudioSessionManager: ObservableObject {
    static let shared = AudioSessionManager()

    @Published private(set) var currentRouteName: String = ""
    @Published private(set) var isInterrupted: Bool = false

    private var interruptionObserver: NSObjectProtocol?
    private var routeChangeObserver: NSObjectProtocol?
    private var mediaResetObserver: NSObjectProtocol?

    private init() {
        refreshCurrentRoute()
        installObservers()
    }

    /// How many audio engines (capture, playback, mic test) currently need the
    /// session. The session goes inactive when the last one lets go, so
    /// other apps' audio stops being ducked once the user leaves voice.
    private nonisolated static let holders = OSAllocatedUnfairLock(initialState: 0)

    /// Take a hold on the session, activating it if this is the first one.
    /// Every call must be balanced by `release()`. Safe from any thread.
    nonisolated static func acquire() {
        holders.withLock { count in
            count += 1
            // Activate on every acquire, not just the first: after an
            // interruption the session can be inactive while holds remain.
            activateSession()
        }
    }

    /// Drop a hold; the last one out deactivates the session.
    nonisolated static func release() {
        holders.withLock { count in
            guard count > 0 else { return }
            count -= 1
            if count == 0 {
                deactivateSession()
            }
        }
    }

    /// Configures and activates the shared `AVAudioSession` for bidirectional voice chat.
    /// Safe to call from any thread (including `VoiceEngine`'s audio queue).
    private nonisolated static func activateSession() {
        let session = AVAudioSession.sharedInstance()
        do {
            try session.setCategory(
                .playAndRecord,
                mode: .voiceChat,
                options: [.allowBluetoothHFP, .defaultToSpeaker]
            )
            try session.setPreferredSampleRate(48000)
            try session.setPreferredIOBufferDuration(0.020)
            try session.setActive(true)
            Task { @MainActor in
                AudioSessionManager.shared.refreshCurrentRoute()
            }
        } catch {
            print("[AudioSessionManager] Failed to configure AVAudioSession: \(error)")
        }
    }

    /// Re-activate after an interruption or a media-services reset, but only
    /// if an engine still holds the session.
    private nonisolated static func reactivateIfHeld() {
        holders.withLock { count in
            if count > 0 { activateSession() }
        }
    }

    private nonisolated static func deactivateSession() {
        do {
            try AVAudioSession.sharedInstance().setActive(false, options: .notifyOthersOnDeactivation)
        } catch {
            print("[AudioSessionManager] Failed to deactivate AVAudioSession: \(error)")
        }
    }

    private func installObservers() {
        let center = NotificationCenter.default
        let session = AVAudioSession.sharedInstance()

        interruptionObserver = center.addObserver(
            forName: AVAudioSession.interruptionNotification,
            object: session,
            queue: .main
        ) { [weak self] notification in
            let typeRaw = notification.userInfo?[AVAudioSessionInterruptionTypeKey] as? UInt
            let optionsRaw = notification.userInfo?[AVAudioSessionInterruptionOptionKey] as? UInt
            Task { @MainActor [weak self] in
                self?.handleInterruption(typeRaw: typeRaw, optionsRaw: optionsRaw)
            }
        }

        routeChangeObserver = center.addObserver(
            forName: AVAudioSession.routeChangeNotification,
            object: session,
            queue: .main
        ) { [weak self] notification in
            let reasonRaw = notification.userInfo?[AVAudioSessionRouteChangeReasonKey] as? UInt
            Task { @MainActor [weak self] in
                self?.handleRouteChange(reasonRaw: reasonRaw)
            }
        }

        // The audio server crashed and restarted: every engine is dead and
        // the session has lost its configuration. Set it up again and have
        // capture and playback rebuild their engines.
        mediaResetObserver = center.addObserver(
            forName: AVAudioSession.mediaServicesWereResetNotification,
            object: session,
            queue: .main
        ) { _ in
            print("[AudioSessionManager] Media services were reset; rebuilding audio")
            Self.reactivateIfHeld()
            NotificationCenter.default.post(name: .audioInputDeviceChanged, object: nil)
            NotificationCenter.default.post(name: .audioOutputNeedsRestart, object: nil)
        }
    }

    private func handleInterruption(typeRaw: UInt?, optionsRaw: UInt?) {
        guard let typeRaw,
              let type = AVAudioSession.InterruptionType(rawValue: typeRaw) else { return }

        switch type {
        case .began:
            isInterrupted = true
            print("[AudioSessionManager] Audio session interrupted")
        case .ended:
            isInterrupted = false
            let options = optionsRaw.map { AVAudioSession.InterruptionOptions(rawValue: $0) } ?? []
            if options.contains(.shouldResume) {
                Self.reactivateIfHeld()
                NotificationCenter.default.post(name: .audioInputDeviceChanged, object: nil)
                NotificationCenter.default.post(name: .audioOutputNeedsRestart, object: nil)
            }
            print("[AudioSessionManager] Audio session interruption ended (shouldResume=\(options.contains(.shouldResume)))")
        @unknown default:
            break
        }
    }

    private func handleRouteChange(reasonRaw: UInt?) {
        refreshCurrentRoute()
        guard let reasonRaw,
              let reason = AVAudioSession.RouteChangeReason(rawValue: reasonRaw) else { return }

        switch reason {
        case .newDeviceAvailable, .oldDeviceUnavailable, .categoryChange, .override, .routeConfigurationChange:
            print("[AudioSessionManager] Route changed (\(reason.rawValue)) -> \(currentRouteName)")
            NotificationCenter.default.post(name: .audioInputDeviceChanged, object: nil)
            NotificationCenter.default.post(name: .audioOutputNeedsRestart, object: nil)
        default:
            break
        }
    }

    private func refreshCurrentRoute() {
        let outputs = AVAudioSession.sharedInstance().currentRoute.outputs
        currentRouteName = outputs.first?.portName ?? "Speaker"
    }
}

/// SwiftUI wrapper around `AVRoutePickerView` for selecting iOS audio output routes
/// (Bluetooth headsets, AirPlay, speaker, receiver).
struct AudioRoutePickerView: UIViewRepresentable {
    var activeTintColor: UIColor = .systemBlue
    var tintColor: UIColor = .label

    func makeUIView(context: Context) -> AVRoutePickerView {
        let picker = AVRoutePickerView()
        picker.prioritizesVideoDevices = false
        picker.activeTintColor = activeTintColor
        picker.tintColor = tintColor
        return picker
    }

    func updateUIView(_ uiView: AVRoutePickerView, context: Context) {
        uiView.activeTintColor = activeTintColor
        uiView.tintColor = tintColor
    }
}
#endif
