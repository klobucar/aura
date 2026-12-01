import Foundation
import Combine
import AVFoundation
#if os(macOS)
import CoreAudio
#endif
import AudioToolbox
import os
import Synchronization

/// Audio capture service using AVAudioEngine.
/// Captures 48kHz, 16-bit, mono PCM audio.
@MainActor
public class AudioCapture: ObservableObject {
    
    // MARK: - Constants
    
    nonisolated public static let sampleRate: Double = 48000
    nonisolated public static let channelCount: AVAudioChannelCount = 1
    nonisolated public static let bufferMilliseconds: UInt32 = 20
    nonisolated public static let samplesPerFrame = UInt32(sampleRate * Double(bufferMilliseconds) / 1000) // 960
    
    // MARK: - Published State
    
    @Published public var isRunning = false
    @Published public var errorMessage: String?

    /// 20 ms frames handed to the handler. Counted on the tap's thread.
    public nonisolated var packetsSent: UInt64 { sentFrames.withLock { $0 } }
    
    // MARK: - Private Properties
    
    private var audioEngine: AVAudioEngine?
    private var inputNode: AVAudioInputNode?
    private var activeHandler: (@Sendable ([Float]) -> Void)?
    private var boundDeviceID: AudioDeviceID?
    #if os(iOS)
    /// Whether this capture holds the shared `AVAudioSession` (see
    /// `AudioSessionManager.acquire`).
    private var holdsAudioSession = false
    #endif
    private var boundSampleRate: Double = 0
    private var boundChannelCount: AVAudioChannelCount = 0
    private var pendingRestartTask: Task<Void, Never>?

    /// Notification listeners, kept as tasks so they can be cancelled from
    /// `deinit` without an unchecked wrapper around an observer token.
    nonisolated private struct Observers: Sendable {
        var deviceChange: Task<Void, Never>?
        var configChange: Task<Void, Never>?
    }
    private nonisolated let observers = OSAllocatedUnfairLock(initialState: Observers())

    /// The running capture's handler, read by the tap for every buffer.
    /// `stop()` clears it first, so frames the tap produces after a stop are
    /// dropped rather than sent.
    private nonisolated let frameHandler = OSAllocatedUnfairLock<(@Sendable ([Float]) -> Void)?>(initialState: nil)
    private nonisolated let sentFrames = OSAllocatedUnfairLock(initialState: UInt64(0))
    
    public init() {
        let task = Task { [weak self] in
            let changes = NotificationCenter.default
                .notifications(named: .audioInputDeviceChanged)
                .map { _ in () }
            for await _ in changes {
                self?.scheduleRestartForHardwareChange()
            }
        }
        observers.withLock { $0.deviceChange = task }
    }

    deinit {
        frameHandler.withLock { $0 = nil }
        let tasks = observers.withLock { state -> Observers in
            let current = state
            state = Observers()
            return current
        }
        tasks.deviceChange?.cancel()
        tasks.configChange?.cancel()
    }
    
    // MARK: - Public API
    
    /// Start capturing audio from the selected (or default) microphone.
    /// - Parameter handler: Called with each 20 ms Float PCM frame, on the
    ///   capture tap's thread — never the main actor.
    public func start(handler: @escaping @Sendable ([Float]) -> Void) {
        guard !isRunning else { return }
        
        activeHandler = handler
        frameHandler.withLock { $0 = handler }
        
        do {
            #if os(iOS)
            if !holdsAudioSession {
                AudioSessionManager.acquire()
                holdsAudioSession = true
            }
            #endif
            audioEngine = AVAudioEngine()
            guard let engine = audioEngine else { return }
            
            inputNode = engine.inputNode
            guard let input = inputNode else { return }

            #if os(macOS)
            // Route per-app input device without mutating system-wide defaults.
            let selectedID = AudioDeviceManager.shared.selectedInputDeviceID
            if let selectedID,
               selectedID != 0,
               let audioUnit = input.audioUnit {
                var deviceID = selectedID
                let status = AudioUnitSetProperty(
                    audioUnit,
                    kAudioOutputUnitProperty_CurrentDevice,
                    kAudioUnitScope_Global,
                    0,
                    &deviceID,
                    UInt32(MemoryLayout<AudioDeviceID>.size)
                )
                if status != noErr {
                    print("[AudioCapture] Warning: failed to bind input device \(selectedID) (status \(status))")
                }
            }
            boundDeviceID = selectedID
            #endif

            // Get the input node's native format
            let inputFormat = input.inputFormat(forBus: 0)
            boundSampleRate = inputFormat.sampleRate
            boundChannelCount = inputFormat.channelCount
            print("[AudioCapture] Input format: \(inputFormat)")
            
            // Target format: 48kHz Float32 mono
            let targetFormat = AVAudioFormat(
                commonFormat: .pcmFormatFloat32,
                sampleRate: Self.sampleRate,
                channels: Self.channelCount,
                interleaved: true
            )!
            
            let bufferSize = AVAudioFrameCount(Self.samplesPerFrame)
            let frameHandler = self.frameHandler
            let sentFrames = self.sentFrames
            let needsConversion = inputFormat.sampleRate != Self.sampleRate || inputFormat.channelCount != Self.channelCount
            let tapConverter: TapConverter?
            if needsConversion {
                let initialCapacity = max(
                    bufferSize * 2,
                    AVAudioFrameCount(ceil(Double(bufferSize) * Self.sampleRate / max(1, inputFormat.sampleRate))) + 64
                )
                tapConverter = TapConverter(from: inputFormat, to: targetFormat, initialCapacity: initialCapacity)
                if tapConverter == nil {
                    print("[AudioCapture] Failed to create AVAudioConverter for \(inputFormat)")
                }
            } else {
                tapConverter = nil
            }
            
            // Install tap with input format, we'll convert if needed. The tap
            // runs on an audio thread: @Sendable keeps it off the main actor
            // (AVAudioNodeTapBlock isn't Sendable, so it would inherit it).
            input.installTap(onBus: 0, bufferSize: bufferSize, format: inputFormat) { @Sendable buffer, time in
                guard frameHandler.withLock({ $0 }) != nil else { return }

                let samples: [Float]
                if needsConversion {
                    guard let converted = tapConverter?.convert(buffer) else { return }
                    samples = converted
                } else {
                    guard let floatData = buffer.floatChannelData else { return }
                    samples = Array(UnsafeBufferPointer(start: floatData[0], count: Int(buffer.frameLength)))
                }
                
                // Chunk into 20ms frames (960 samples)
                let samplesPerFrame = Int(Self.samplesPerFrame)
                let chunks = stride(from: 0, to: samples.count, by: samplesPerFrame).map { startIndex -> [Float] in
                    let endIndex = min(startIndex + samplesPerFrame, samples.count)
                    return Array(samples[startIndex..<endIndex])
                }
                
                // Straight to the handler, on this thread: a frame must not
                // wait for the main actor. Re-read per frame so none goes out
                // once `stop()` has run.
                for chunk in chunks where chunk.count == samplesPerFrame {
                    guard let handler = frameHandler.withLock({ $0 }) else { return }
                    sentFrames.withLock { $0 += 1 }
                    handler(chunk)
                }
            }
            
            try engine.start()

            // Install after start() so binding kAudioOutputUnitProperty_CurrentDevice
            // during setup cannot self-trigger a configuration-change restart loop.
            let configTask = Task { [weak self] in
                let changes = NotificationCenter.default
                    .notifications(named: .AVAudioEngineConfigurationChange, object: engine)
                    .map { _ in () }
                for await _ in changes {
                    self?.scheduleRestartForHardwareChange()
                }
            }
            let previous = observers.withLock { state -> Task<Void, Never>? in
                let old = state.configChange
                state.configChange = configTask
                return old
            }
            previous?.cancel()

            isRunning = true
            errorMessage = nil
            print("[AudioCapture] Started - 48kHz Float32 mono (Voice Processing disabled - using Opus NS)")
            
        } catch {
            errorMessage = "Failed to start audio capture: \(error.localizedDescription)"
            print("[AudioCapture] Error: \(error)")
            releaseAudioSession()
        }
    }
    
    /// Stop capturing audio.
    public func stop() {
        activeHandler = nil
        pendingRestartTask?.cancel()
        pendingRestartTask = nil
        stopEngine()
    }

    private func stopEngine() {
        guard isRunning else { return }

        frameHandler.withLock { $0 = nil }
        let configTask = observers.withLock { state -> Task<Void, Never>? in
            let old = state.configChange
            state.configChange = nil
            return old
        }
        configTask?.cancel()
        inputNode?.removeTap(onBus: 0)
        audioEngine?.stop()
        audioEngine = nil
        inputNode = nil
        isRunning = false
        releaseAudioSession()
        print("[AudioCapture] Stopped - \(packetsSent) packets sent")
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

    private func scheduleRestartForHardwareChange() {
        guard isRunning, activeHandler != nil else { return }
        pendingRestartTask?.cancel()
        pendingRestartTask = Task { @MainActor [weak self] in
            try? await Task.sleep(for: .milliseconds(150))
            guard !Task.isCancelled, let self else { return }
            self.restartForHardwareChange()
        }
    }

    private func restartForHardwareChange() {
        guard isRunning, let handler = activeHandler else { return }
        // Loop breaker: if the engine is still running with the exact same device
        // and native format, nothing actually needs a restart.
        if let engine = audioEngine,
           engine.isRunning,
           let input = inputNode,
           AudioDeviceManager.shared.selectedInputDeviceID == boundDeviceID {
            let fmt = input.inputFormat(forBus: 0)
            if fmt.sampleRate == boundSampleRate && fmt.channelCount == boundChannelCount {
                return
            }
        }
        print("[AudioCapture] Hardware configuration changed; restarting capture...")
        #if os(iOS)
        // Bridge the stop/start so the session isn't deactivated in between.
        AudioSessionManager.acquire()
        defer { AudioSessionManager.release() }
        #endif
        stopEngine()
        start(handler: handler)
    }
}

/// Caches an `AVAudioConverter` and its buffers for the lifetime of a single
/// capture tap, so the resampler keeps its state between 20ms callbacks.
///
/// None of these types is Sendable and the tap is a `@Sendable` closure, so
/// they live inside a `Mutex`, which may hold non-Sendable state. The tap's
/// own buffer cannot be handed to that state, so its samples are copied in
/// as plain arrays and the converted samples are copied out.
nonisolated private final class TapConverter: Sendable {
    private struct State {
        let converter: AVAudioConverter
        let inputFormat: AVAudioFormat
        let targetFormat: AVAudioFormat
        var inputBuffer: AVAudioPCMBuffer
        var outputBuffer: AVAudioPCMBuffer
    }

    private let state: Mutex<State>

    init?(from inputFormat: AVAudioFormat, to targetFormat: AVAudioFormat, initialCapacity: AVAudioFrameCount) {
        guard let converter = AVAudioConverter(from: inputFormat, to: targetFormat),
              let input = AVAudioPCMBuffer(pcmFormat: inputFormat, frameCapacity: initialCapacity),
              let output = AVAudioPCMBuffer(pcmFormat: targetFormat, frameCapacity: initialCapacity) else {
            return nil
        }
        state = Mutex(State(
            converter: converter,
            inputFormat: inputFormat,
            targetFormat: targetFormat,
            inputBuffer: input,
            outputBuffer: output
        ))
    }

    /// The first channel of `inputBuffer` converted to the target format, or
    /// nil if the input isn't float PCM or conversion failed.
    func convert(_ inputBuffer: AVAudioPCMBuffer) -> [Float]? {
        guard let channels = Self.channelSamples(of: inputBuffer) else { return nil }
        return state.withLock { state -> [Float]? in
            let frames = AVAudioFrameCount(channels.first?.count ?? 0)
            if state.inputBuffer.frameCapacity < frames {
                guard let grown = AVAudioPCMBuffer(pcmFormat: state.inputFormat, frameCapacity: frames) else {
                    return nil
                }
                state.inputBuffer = grown
            }
            guard let inputData = state.inputBuffer.floatChannelData,
                  channels.count == Int(state.inputFormat.channelCount) else { return nil }
            for (index, samples) in channels.enumerated() {
                samples.withUnsafeBufferPointer { source in
                    guard let base = source.baseAddress else { return }
                    inputData[index].update(from: base, count: source.count)
                }
            }
            state.inputBuffer.frameLength = frames

            let ratio = state.targetFormat.sampleRate / max(1, state.inputFormat.sampleRate)
            let neededCapacity = AVAudioFrameCount(ceil(Double(frames) * ratio)) + 16
            if state.outputBuffer.frameCapacity < neededCapacity {
                guard let grown = AVAudioPCMBuffer(pcmFormat: state.targetFormat, frameCapacity: neededCapacity) else {
                    return nil
                }
                state.outputBuffer = grown
            }
            state.outputBuffer.frameLength = 0

            let source = state.inputBuffer
            var error: NSError?
            var consumed = false
            state.converter.convert(to: state.outputBuffer, error: &error) { _, outStatus in
                if consumed {
                    outStatus.pointee = .noDataNow
                    return nil
                }
                consumed = true
                outStatus.pointee = .haveData
                return source
            }
            guard error == nil, let outputData = state.outputBuffer.floatChannelData else { return nil }
            return Array(UnsafeBufferPointer(start: outputData[0], count: Int(state.outputBuffer.frameLength)))
        }
    }

    /// Each channel's samples as an array; nil unless the buffer is float PCM
    /// with one plane per channel, which is what the input node delivers.
    private static func channelSamples(of buffer: AVAudioPCMBuffer) -> [[Float]]? {
        guard !buffer.format.isInterleaved, let data = buffer.floatChannelData else { return nil }
        let frames = Int(buffer.frameLength)
        return (0..<Int(buffer.format.channelCount)).map { channel in
            Array(UnsafeBufferPointer(start: data[channel], count: frames))
        }
    }
}
