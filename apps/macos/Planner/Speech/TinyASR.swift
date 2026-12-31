import AVFoundation
import CTinyASR
import Foundation

struct SpeechTranscript: Sendable {
    struct Segment: Sendable {
        let channel: Int
        let start: Double
        let text: String
    }

    let channels: Int
    let segments: [Segment]

    func formatted(channelName: ((Int) -> String)? = nil) -> String {
        var result = ""
        var last: Int?
        for segment in segments {
            if let channelName, channels == 2, last != segment.channel {
                if last != nil { result += "\n\n" }
                result += channelName(segment.channel) + " · "
            } else if !result.isEmpty && !result.hasSuffix("\n") && !segment.text.hasPrefix("\n") {
                result += " "
            }
            result += segment.text
            last = segment.channel
        }
        return result.trimmingCharacters(in: .whitespacesAndNewlines)
    }
}

protocol SpeechRecognizing: Sendable {
    func recognize(_ url: URL, language: String, progress: @Sendable (Int) async -> Void) async throws -> SpeechTranscript
}

struct TinyASR: SpeechRecognizing {
    let store: SpeechModelStore
    let pack: SpeechPack

    private struct Word: Decodable {
        let text: String
        let start: Double
        let join: Bool?
    }

    private func load() throws -> OpaquePointer {
        let model = try pack.asset.unpack(store.url(pack.asset))
        try Task.checkCancellation()
        let vad = try store.catalog.vad.unpack(store.url(store.catalog.vad))
        let pointer = model.withUnsafeBytes { bytes in
            vad.withUnsafeBytes { voice in
                tinyasr_load(bytes.bindMemory(to: UInt8.self).baseAddress, bytes.count,
                             voice.bindMemory(to: UInt8.self).baseAddress, voice.count, nil, 0)
            }
        }
        guard let pointer else { throw SpeechError.model }
        return pointer
    }

    // Забираем все готовые фразы до следующей порции аудио. JSON принадлежит ядру
    // и доступен только до следующего вызова для этого канала.
    private func drain(_ file: OpaquePointer, channel: Int, into segments: inout [SpeechTranscript.Segment]) throws {
        while let json = tinyasr_file_next(file) {
            try Task.checkCancellation()
            let data = Data(bytes: json, count: strlen(json))
            let words = try JSONDecoder().decode([Word].self, from: data)
            guard let first = words.first else { continue }
            var text = ""
            for word in words {
                if !text.isEmpty && word.join != true && !text.hasSuffix("\n") { text += " " }
                text += word.text
            }
            if !text.isEmpty { segments.append(.init(channel: channel, start: first.start, text: text)) }
        }
    }

    @concurrent func recognize(_ url: URL, language: String,
                               progress: @Sendable (Int) async -> Void) async throws -> SpeechTranscript {
        try Task.checkCancellation()
        guard pack.languages.contains(language) else { throw SpeechError.unsupportedLanguage }
        let audio = try AudioReader(url)
        let model = try load()
        defer { tinyasr_free(model) }
        let paragraphs = try store.catalog.paragraphs.unpack(store.url(store.catalog.paragraphs))
        guard paragraphs.withUnsafeBytes({ bytes in
            tinyasr_set_para(model, bytes.bindMemory(to: UInt8.self).baseAddress, bytes.count, nil, 0)
        }) == 1 else { throw SpeechError.model }
        tinyasr_set_threads(model, UInt32(min(4, ProcessInfo.processInfo.activeProcessorCount)))
        var files: [OpaquePointer] = []
        defer { for file in files { tinyasr_file_free(file) } }
        for _ in 0..<audio.channels {
            guard let file = tinyasr_file_new(model, language, 0, nil, 0) else { throw SpeechError.unsupportedLanguage }
            files.append(file)
        }

        var segments: [SpeechTranscript.Segment] = []
        var previous = 0
        while let buffer = try audio.read() {
            guard let channels = buffer.floatChannelData else { throw SpeechError.audio }
            for (index, file) in files.enumerated() {
                try Task.checkCancellation()
                tinyasr_file_push(file, channels[index], Int(buffer.frameLength))
                try drain(file, channel: index, into: &segments)
            }
            let percent = min(99, Int(Double(audio.framesRead) * 100 / audio.expectedFrames))
            if percent > previous {
                previous = percent
                await progress(percent)
            }
        }
        guard audio.framesRead > 0 else { throw SpeechError.audio }
        for (index, file) in files.enumerated() {
            try Task.checkCancellation()
            tinyasr_file_finish(file)
            try drain(file, channel: index, into: &segments)
        }
        try Task.checkCancellation()
        await progress(100)
        return SpeechTranscript(channels: audio.channels, segments: segments.sorted { $0.start < $1.start })
    }
}

// Core Audio читает исходную M4A и преобразует её в PCM 16 кГц без промежуточного
// файла. Каждый канал звонка поступает в отдельный декодер одной модели.
private final class AudioReader {
    private let file: ExtAudioFileRef
    private let buffer: AVAudioPCMBuffer
    let expectedFrames: Double
    let channels: Int
    private(set) var framesRead = 0

    init(_ url: URL) throws {
        let source = try AVAudioFile(forReading: url)
        let format = source.processingFormat
        guard source.length > 0, format.sampleRate > 0, (1...2).contains(format.channelCount),
              let pcm = AVAudioFormat(standardFormatWithSampleRate: 16_000, channels: format.channelCount),
              let buffer = AVAudioPCMBuffer(pcmFormat: pcm, frameCapacity: 8_000) else { throw SpeechError.audio }
        var reader: ExtAudioFileRef?
        guard ExtAudioFileOpenURL(url as CFURL, &reader) == noErr, let reader else { throw SpeechError.audio }
        guard ExtAudioFileSetProperty(reader, kExtAudioFileProperty_ClientDataFormat,
                                     UInt32(MemoryLayout<AudioStreamBasicDescription>.size),
                                     pcm.streamDescription) == noErr else {
            ExtAudioFileDispose(reader)
            throw SpeechError.audio
        }
        file = reader
        self.buffer = buffer
        channels = Int(format.channelCount)
        expectedFrames = Double(source.length) * pcm.sampleRate / format.sampleRate
    }

    deinit { ExtAudioFileDispose(file) }

    func read() throws -> AVAudioPCMBuffer? {
        var count = buffer.frameCapacity
        buffer.frameLength = count
        guard ExtAudioFileRead(file, &count, buffer.mutableAudioBufferList) == noErr else { throw SpeechError.audio }
        buffer.frameLength = count
        framesRead += Int(count)
        return count == 0 ? nil : buffer
    }
}
