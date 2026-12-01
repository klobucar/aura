import Foundation
import AVFoundation
#if os(macOS)
import CoreAudio
#endif
import AudioToolbox
import os

/// Audio playback engine using AVAudioEngine.
/// Receives mixed PCM from the network and plays it through the speaker.
///
/// Owned by `VoiceEngine` and used only on its queue. It isn't Sendable, so
/// the compiler keeps it there.
nonisolated final class AudioPlayback: VoiceOutput {

    // MARK: - Constants

    static let sampleRate: Double = 48000
    static let channelCount: AVAudioChannelCount = 1
    static let frameSize = 960 // 20ms at 48kHz

    // MARK: - State

    private(set) var isPlaying = false

    /// Master output volume, 0.0–1.0. Applied to the engine's main mixer.
    private(set) var volume: Float = 1.0

    /// Buffers AVAudioEngine has finished playing. Counted from the buffer
    /// completion handler, which runs on an audio thread.
    private let playedFrames = OSAllocatedUnfairLock(initialState: UInt64(0))
    var framesPlayed: UInt64 { playedFrames.withLock { $0 } }

    // MARK: - Private Properties

    private var audioEngine: AVAudioEngine?
    private var playerNode: AVAudioPlayerNode?
    private var outputDeviceID: AudioDeviceID?
    private var configChangeObserver: NSObjectProtocol?
    #if os(iOS)
    /// Whether this playback holds the shared `AVAudioSession` (see
    /// `AudioSessionManager.acquire`).
    private var holdsAudioSession = false
    #endif
    private let postsRestartNotification: Bool
    private let format: AVAudioFormat

    init(postsRestartNotification: Bool = true) {
        self.postsRestartNotification = postsRestartNotification
        // Create audio format (48kHz, mono, float)
        format = AVAudioFormat(
            commonFormat: .pcmFormatFloat32,
            sampleRate: Self.sampleRate,
            channels: Self.channelCount,
            interleaved: true
        )!
    }

    // MARK: - Public API

    /// Start the audio playback engine
    func start() {
        guard !isPlaying else { return }

        do {
            #if os(iOS)
            if !holdsAudioSession {
                AudioSessionManager.acquire()
                holdsAudioSession = true
            }
            #endif
            audioEngine = AVAudioEngine()
            guard let engine = audioEngine else { return }

            playerNode = AVAudioPlayerNode()
            guard let player = playerNode else { return }

            engine.attach(player)
            engine.connect(player, to: engine.mainMixerNode, format: format)

            #if os(macOS)
            // Route per-app output device without mutating system-wide defaults.
            if let deviceID = outputDeviceID,
               deviceID != 0,
               let audioUnit = engine.outputNode.audioUnit {
                var id = deviceID
                let status = AudioUnitSetProperty(
                    audioUnit,
                    kAudioOutputUnitProperty_CurrentDevice,
                    kAudioUnitScope_Global,
                    0,
                    &id,
                    UInt32(MemoryLayout<AudioDeviceID>.size)
                )
                if status != noErr {
                    print("[AudioPlayback] Warning: failed to bind output device \(deviceID) (status \(status))")
                }
            }
            #endif

            // Apply the persisted master volume to the mixer output.
            engine.mainMixerNode.outputVolume = volume

            try engine.start()
            player.play()

            // Install after start() so binding kAudioOutputUnitProperty_CurrentDevice
            // during setup cannot self-trigger a configuration-change restart loop.
            if postsRestartNotification {
                if let configChangeObserver {
                    NotificationCenter.default.removeObserver(configChangeObserver)
                }
                configChangeObserver = NotificationCenter.default.addObserver(
                    forName: .AVAudioEngineConfigurationChange,
                    object: engine,
                    queue: nil
                ) { _ in
                    NotificationCenter.default.post(name: .audioOutputNeedsRestart, object: nil)
                }
            }

            isPlaying = true
            print("[AudioPlayback] Started - 48kHz mono")

        } catch {
            print("[AudioPlayback] Error starting: \(error)")
            releaseAudioSession()
        }
    }

    /// Stop the audio playback engine
    func stop() {
        guard isPlaying else { return }

        if let configChangeObserver {
            NotificationCenter.default.removeObserver(configChangeObserver)
            self.configChangeObserver = nil
        }
        playerNode?.stop()
        audioEngine?.stop()
        audioEngine = nil
        playerNode = nil
        isPlaying = false
        releaseAudioSession()

        print("[AudioPlayback] Stopped - \(framesPlayed) frames played")
    }

    /// Give back the iOS audio session hold taken in `start`, if any.
    private func releaseAudioSession() {
        #if os(iOS)
        if holdsAudioSession {
            holdsAudioSession = false
            AudioSessionManager.release()
        }
        #endif
    }

    /// Route playback to a specific CoreAudio device without mutating system-wide defaults (`nil` = System Default).
    func setOutputDevice(_ deviceID: UInt32?) {
        let changed = outputDeviceID != deviceID
        outputDeviceID = deviceID
        if isPlaying && (changed || deviceID == nil) {
            restart()
        }
    }

    func restart() {
        guard isPlaying else { return }
        print("[AudioPlayback] Restarting playback for audio device/configuration change...")
        #if os(iOS)
        // Bridge the stop/start so the session isn't deactivated in between.
        AudioSessionManager.acquire()
        defer { AudioSessionManager.release() }
        #endif
        stop()
        start()
    }

    /// Set master output volume (0.0–1.0). Takes effect immediately if playing,
    /// and is reapplied on the next `start()`.
    func setVolume(_ newVolume: Float) {
        let clamped = max(0, min(1, newVolume))
        volume = clamped
        audioEngine?.mainMixerNode.outputVolume = clamped
    }

    /// Enqueue PCM samples for playback
    /// - Parameter pcm: Array of Int16 PCM samples (960 samples = 20ms)
    func enqueue(pcm: [Int16]) {
        guard pcm.count == Self.frameSize, let player = playerNode else {
            return
        }

        // Convert Int16 to Float32
        let floatSamples = pcm.map { sample -> Float in
            Float(sample) / Float(Int16.max)
        }

        // Create PCM buffer
        guard let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: UInt32(Self.frameSize)) else {
            return
        }

        buffer.frameLength = UInt32(Self.frameSize)

        if let floatData = buffer.floatChannelData {
            for i in 0..<Self.frameSize {
                floatData[0][i] = floatSamples[i]
            }
        }

        // Schedule buffer for playback. The completion runs on an audio
        // thread; it only bumps the counter.
        player.scheduleBuffer(buffer) { @Sendable [playedFrames] in
            playedFrames.withLock { $0 += 1 }
        }
    }
}
