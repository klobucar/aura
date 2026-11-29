import AuraCore
import Foundation
import AVFoundation
import Combine
import SwiftUI

class TtsManager: ObservableObject {
    static let shared = TtsManager()
    
    private let synthesizer = AVSpeechSynthesizer()
    private var formatter: TtsFormatter?
    
    /// Saved under the same keys the desktop client uses, so a switch made on
    /// one platform reads the same on the other.
    @Published var settings: TtsSettings {
        didSet { save() }
    }

    private enum Key {
        static let enabled = "AuraTtsEnabled"
        static let volume = "AuraTtsVolume"
        static let rate = "AuraTtsRate"
        static let speakChat = "AuraTtsSpeakChat"
        static let speakJoinLeave = "AuraTtsSpeakJoinLeave"
    }

    private init() {
        self.settings = Self.load(from: .standard)
        self.formatter = TtsFormatter()
    }

    /// Reads saved settings. A key that was never written keeps its default,
    /// which `bool(forKey:)` and `float(forKey:)` alone would turn into false or 0.
    static func load(from defaults: UserDefaults) -> TtsSettings {
        func bool(_ key: String, _ fallback: Bool) -> Bool {
            defaults.object(forKey: key) == nil ? fallback : defaults.bool(forKey: key)
        }
        func unit(_ key: String, _ fallback: Float) -> Float {
            defaults.object(forKey: key) == nil ? fallback : min(max(defaults.float(forKey: key), 0), 1)
        }
        return TtsSettings(
            enabled: bool(Key.enabled, false),
            volume: unit(Key.volume, 0.8),
            rate: unit(Key.rate, 0.5),
            speakChat: bool(Key.speakChat, true),
            speakJoinLeave: bool(Key.speakJoinLeave, true)
        )
    }

    private func save() {
        let defaults = UserDefaults.standard
        defaults.set(settings.enabled, forKey: Key.enabled)
        defaults.set(settings.volume, forKey: Key.volume)
        defaults.set(settings.rate, forKey: Key.rate)
        defaults.set(settings.speakChat, forKey: Key.speakChat)
        defaults.set(settings.speakJoinLeave, forKey: Key.speakJoinLeave)
    }
    
    func setFormatter(_ formatter: TtsFormatter) {
        self.formatter = formatter
    }
    
    func speak(_ text: String) {
        guard settings.enabled else { return }
        
        // Use Rust-side sanitization first
        let sanitized = formatter?.sanitize(text: text) ?? text
        
        let utterance = AVSpeechUtterance(string: sanitized)
        utterance.voice = AVSpeechSynthesisVoice(language: "en-US")
        utterance.rate = settings.rate
        utterance.volume = settings.volume
        
        synthesizer.speak(utterance)
    }
    
    func speakMessage(sender: String, content: String) {
        guard settings.enabled && settings.speakChat else { return }
        let textToSpeak = "\(sender) says: \(content)"
        speak(textToSpeak)
    }
    
    func speakJoin(name: String) {
        guard settings.enabled && settings.speakJoinLeave else { return }
        if let formatted = formatter?.formatJoin(name: name) {
            speak(formatted)
        } else {
            speak("\(name) joined the channel")
        }
    }
    
    func speakLeave(name: String) {
        guard settings.enabled && settings.speakJoinLeave else { return }
        if let formatted = formatter?.formatLeave(name: name) {
            speak(formatted)
        } else {
            speak("\(name) left the channel")
        }
    }
    
    func stop() {
        synthesizer.stopSpeaking(at: .immediate)
    }
}
