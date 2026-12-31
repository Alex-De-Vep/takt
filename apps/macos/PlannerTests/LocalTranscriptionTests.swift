import AppKit
import AVFoundation
import Foundation
import PlannerLocalization
import Testing
@testable import Planner

private struct FakeLocalRecognizer: SpeechRecognizing {
    var failure: SpeechError?
    var empty = false
    var delayed = false

    func recognize(_ file: URL, language: String, progress: @Sendable (Int) async -> Void) async throws -> SpeechTranscript {
        if let failure { throw failure }
        await progress(42)
        if delayed { try await Task.sleep(for: .seconds(5)) }
        await progress(100)
        return SpeechTranscript(channels: 2, segments: empty ? [] : [
            .init(channel: 0, start: 0, text: "Первый"), .init(channel: 1, start: 0.52, text: "Второй")
        ])
    }
}

@MainActor struct LocalTranscriptionTests {
    private let strings = Translations(language: .russian)

    private func makeRecording(in root: URL, audio: Data? = nil, seconds: Int = 1) throws
        -> (NoteStore, UUID, UUID, URL) {
        let library = root.appending(path: "notes.json")
        let store = NoteStore(url: library)
        let note = try #require(store.create(folder: "test"))
        let recording = UUID()
        let dir = root.appending(path: "NoteRecordings")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let kind = audio == nil ? "call" : "voice"
        let file = dir.appending(path: "\(note).\(kind).\(recording).m4a")
        if let audio {
            try audio.write(to: file)
        } else {
            let writer = try NoteCallAudio(url: file)
            let second = Data(repeating: 0, count: NoteCallAudio.sampleRate * 4)
            for _ in 0..<seconds { _ = try writer.append(second) }
            writer.close()
        }
        _ = store.flush()
        return (NoteStore(url: library), note, recording, file)
    }

    @Test func catalogIncludesLanguageVariantsAndOnlyPinnedDownloads() throws {
        let catalog = try #require(SpeechCatalog.bundled)
        #expect(catalog.packs.count == 38)
        #expect(Set(catalog.packs.map(\.id)).count == 38)
        #expect(catalog.revision.count == 40)
        #expect(catalog.packs.contains { $0.languages == ["en", "ru", "uk"] })
        #expect(catalog.packs.contains { $0.languages == ["zh-Hans", "zh-Hant"] })
        #expect(catalog.packs.allSatisfy { !$0.languages.isEmpty })
        for asset in [catalog.vad, catalog.paragraphs] + catalog.packs.map(\.asset) {
            #expect(asset.name.hasSuffix(".gz") && !asset.name.contains("/"))
            #expect(asset.bytes > 0 && asset.sha256.count == 64 && asset.sha256.allSatisfy(\.isHexDigit))
        }
    }

    @Test func localChoiceIsIndependentFromCloudPreferences() throws {
        let key = "test.local.speech.\(UUID())"
        let defaults = try #require(UserDefaults(suiteName: key))
        defer { defaults.removePersistentDomain(forName: key) }
        let preferences = AppPreferences(defaults: defaults)
        #expect(!preferences.localSpeech.selected)
        let old = AssistantTranscriptionSelection(gateway: .openAI, profileID: UUID(), modelID: "cloud", name: "Cloud")
        preferences.transcriptionModel = old
        preferences.localSpeech.selected = true
        preferences.localSpeech.language = "uk"
        let restored = AppPreferences(defaults: defaults)
        #expect(restored.localSpeech.selected)
        #expect(restored.localSpeech.language == "uk")
        #expect(restored.transcriptionModel == old)
        #expect(restored.localSpeech.recognizer() == nil)
    }

    @Test func deletingPackPreservesSharedAssetsUntilLastPackAndNeverSelectsCloud() throws {
        let key = "test.packs.\(UUID())"
        let defaults = try #require(UserDefaults(suiteName: key))
        let root = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { defaults.removePersistentDomain(forName: key); try? FileManager.default.removeItem(at: root) }
        func asset(_ name: String) -> SpeechAsset { SpeechAsset(name: name, bytes: 3, sha256: "invalid") }
        let first = SpeechPack(asset: asset("one"), languages: ["ru", "uk"])
        let second = SpeechPack(asset: asset("two"), languages: ["fr", "de"])
        let catalog = SpeechCatalog(revision: "test", vad: asset("vad"), paragraphs: asset("para"), packs: [first, second])
        let store = SpeechModelStore(catalog: catalog, directory: root)
        #expect(store.bytesToDownload(first) == 9)
        for file in store.assets(for: first) { try Data([1, 2, 3]).write(to: store.url(file)) }
        #expect(store.bytesToDownload(second) == 3)
        #expect(throws: SpeechError.corrupt) { try first.asset.unpack(store.url(first.asset)) }
        try Data([1, 2, 3]).write(to: store.url(second.asset))
        let settings = LocalSpeechSettings(defaults: defaults, preferredLanguage: "ru", store: store)
        settings.selected = true
        #expect(settings.activePack?.id == first.id)
        settings.language = "uk"
        #expect(settings.activePack?.id == first.id)
        settings.remove(first)
        #expect(settings.activePack?.id == second.id)
        #expect(settings.language == "fr")
        settings.remove(second)
        #expect(settings.installed.isEmpty && settings.selected)
        #expect(!store.exists(catalog.vad) && !store.exists(catalog.paragraphs))
    }

    @Test func aLongCallCanBeReopenedBeforeInserting() async throws {
        let root = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: root) }
        let (store, note, id, url) = try makeRecording(in: root, seconds: 301)
        await store.voice.transcribeLocally(id, store: store, language: "ru", strings: strings, recognizer: FakeLocalRecognizer())
        #expect(store.voice.localProgress.isEmpty)
        #expect(store.voice.transcribing.isEmpty)
        #expect(store.notes.first?.text == "")
        let reopened = NoteStore(url: root.appending(path: "notes.json"))
        reopened.voice.presentTranscript(id, strings: strings)
        let preview = try #require(reopened.voice.transcriptPreviews.first)
        #expect(preview.noteID == note)
        #expect(preview.text == "Микрофон · Первый\n\nВкладка · Второй")
        try reopened.voice.insertTranscript(id, store: reopened)
        #expect(reopened.notes.first?.text == preview.text)
        #expect(reopened.voice.drafts[id]?.saved == true)
        #expect(FileManager.default.fileExists(atPath: url.path))
    }

    @Test func damagedPackAndSilenceAreDifferentResults() async throws {
        let root = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: root) }
        let (store, _, id, url) = try makeRecording(in: root)
        await store.voice.transcribeLocally(id, store: store, language: "ru", strings: strings,
                                            recognizer: FakeLocalRecognizer(failure: .corrupt))
        #expect(store.voice.errors[id]?.contains("повреждён") == true)
        #expect(store.voice.transcriptPreviews.isEmpty)
        #expect(FileManager.default.fileExists(atPath: url.path))
        await store.voice.transcribeLocally(id, store: store, language: "ru", strings: strings,
                                            recognizer: FakeLocalRecognizer(empty: true))
        #expect(store.voice.transcriptPreviews.first?.text.contains("Пустая расшифровка") == true)
        #expect(store.voice.errors[id] == nil)
    }

    @Test func cancellingKeepsOriginalAndClearsProgress() async throws {
        let root = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: root) }
        let (store, _, id, url) = try makeRecording(in: root)
        let task = Task {
            await store.voice.transcribeLocally(id, store: store, language: "ru", strings: strings,
                                                recognizer: FakeLocalRecognizer(delayed: true))
        }
        for _ in 0..<50 where store.voice.localProgress[id] != 42 { try await Task.sleep(for: .milliseconds(10)) }
        #expect(store.voice.localProgress[id] == 42)
        task.cancel()
        await task.value
        #expect(FileManager.default.fileExists(atPath: url.path))
        #expect(store.voice.localProgress.isEmpty)
        #expect(store.voice.transcriptPreviews.isEmpty)
        #expect(store.voice.errors[id] == nil)
        #expect(store.notes.first?.text == "")
    }

    // Явная проверка с синтетической русской M4A и загрузкой модели во временную папку.
    @Test(.enabled(if: ProcessInfo.processInfo.environment["TINYASR_TEST_AUDIO"] != nil))
    func downloadsAndRecognizesOnDevice() async throws {
        let key = "test.verified.\(UUID())"
        let defaults = try #require(UserDefaults(suiteName: key))
        let root = FileManager.default.temporaryDirectory.appending(path: UUID().uuidString)
        defer { defaults.removePersistentDomain(forName: key); try? FileManager.default.removeItem(at: root) }
        let catalog = try #require(SpeechCatalog.bundled)
        let pack = try #require(catalog.packs.first { $0.languages.contains("ru") })
        let models = SpeechModelStore(catalog: catalog, directory: root.appending(path: "models"))
        let settings = LocalSpeechSettings(defaults: defaults, preferredLanguage: "ru", store: models)
        settings.install(pack)
        while settings.downloading != nil { try await Task.sleep(for: .milliseconds(100)) }
        try #require(settings.error == nil)
        #expect(settings.selected && settings.activePack?.id == pack.id)
        let reopened = LocalSpeechSettings(defaults: defaults, preferredLanguage: "en", store: models)
        #expect(reopened.language == "ru")
        let audio = try #require(Data(base64Encoded: ProcessInfo.processInfo.environment["TINYASR_TEST_AUDIO"] ?? ""))
        let (store, note, id, file) = try makeRecording(in: root, audio: audio)
        let engine = try #require(reopened.recognizer())
        await store.voice.transcribeLocally(id, store: store, language: reopened.language, strings: strings, recognizer: engine)
        #expect(store.voice.errors[id] == nil)
        let preview = try #require(store.voice.transcriptPreviews.first)
        #expect(preview.noteID == note)
        #expect(preview.text.lowercased().contains("встреч"))
        try store.voice.insertTranscript(id, store: store)
        reopened.remove(pack)
        #expect(store.notes.first?.text == preview.text)
        #expect(FileManager.default.fileExists(atPath: file.path))
    }
}
