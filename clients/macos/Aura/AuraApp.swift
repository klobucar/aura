//
//  AuraApp.swift
//  Aura
//

import AuraCore
import SwiftUI
#if os(iOS)
import UIKit
#endif

@main
struct AuraApp: App {
    init() {
        // Opt-in OpenTelemetry tracing: only when OTEL_EXPORTER_OTLP_ENDPOINT is
        // set (see docs/OBSERVABILITY.md). Exports operation names and
        // outcomes, never identities or content.
        #if os(macOS)
        let serviceName = "aura-macos"
        let terminateNotification = NSApplication.willTerminateNotification
        #else
        let serviceName = "aura-ios"
        let terminateNotification = UIApplication.willTerminateNotification
        #endif

        if (try? telemetryStartFromEnv(serviceName: serviceName)) == true {
            NotificationCenter.default.addObserver(
                forName: terminateNotification, object: nil, queue: .main
            ) { _ in telemetryShutdown() }
        }
        NotificationCenter.default.addObserver(
            forName: terminateNotification, object: nil, queue: .main
        ) { _ in QuicNetworkClient.cleanupDownloadsCache() }
        #if os(iOS)
        // Downloads can't be cleared on backgrounding: chat still points at
        // them when the user comes back. Clear the previous run's instead.
        QuicNetworkClient.cleanupStaleDownloads()
        try? FileManager.default.removeItem(at: ContentView.outgoingAttachmentsDirectory)
        #endif
    }

    var body: some Scene {
        WindowGroup {
            ContentView()
                #if os(macOS)
                .background {
                    if #available(macOS 26, *) {
                        Color.clear // System handles Liquid Glass chrome
                    } else {
                        VisualEffectBlur(material: .headerView, blendingMode: .behindWindow)
                    }
                }
                #endif
        }
        #if os(macOS)
        .windowStyle(.hiddenTitleBar)
        .defaultSize(width: 960, height: 640)
        .commands {
            CommandGroup(replacing: .newItem) { }
            CommandGroup(replacing: .appInfo) {
                Button("About Aura") { Self.showAboutPanel() }
            }
        }
        #endif
    }

    #if os(macOS)
    /// The standard About panel, showing the commit as the build: "Version
    /// 0.1.0 (a1b2c3d)". CFBundleVersion stays the numeric build number macOS
    /// needs; scripts/stamp_macos_build.sh writes both at build time.
    private static func showAboutPanel() {
        var options: [NSApplication.AboutPanelOptionKey: Any] = [:]
        if let commit = Bundle.main.object(forInfoDictionaryKey: "AuraBuildCommit") as? String {
            options[.version] = commit
        }
        NSApplication.shared.orderFrontStandardAboutPanel(options: options)
        NSApplication.shared.activate()
    }
    #endif
}
