import SwiftUI

#if os(macOS)
import AppKit

typealias PlatformImage = NSImage

extension Image {
    init(platformImage: PlatformImage) {
        self.init(nsImage: platformImage)
    }
}

enum PlatformClipboard {
    static func copy(_ string: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(string, forType: .string)
    }
}

enum PlatformURLOpener {
    @MainActor
    static func open(_ url: URL) {
        NSWorkspace.shared.open(url)
    }
}

#elseif os(iOS)
import UIKit

typealias PlatformImage = UIImage

extension Image {
    init(platformImage: PlatformImage) {
        self.init(uiImage: platformImage)
    }
}

enum PlatformClipboard {
    static func copy(_ string: String) {
        UIPasteboard.general.string = string
    }
}

enum PlatformURLOpener {
    @MainActor
    static func open(_ url: URL) {
        UIApplication.shared.open(url)
    }
}
#endif
