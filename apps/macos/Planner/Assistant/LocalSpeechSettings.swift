import Foundation
import Observation

@Observable @MainActor
final class LocalSpeechSettings {
    private let defaults: UserDefaults
    let store: SpeechModelStore?
    private(set) var installed: [SpeechPack]
    private(set) var downloading: String?
    private(set) var progress = 0
    private(set) var error: String?
    @ObservationIgnored private var download: Task<Void, Never>?

    // Сохраняем облачную модель отдельно. Сбой или удаление пакета не разрешает отправку аудио.
    var selected: Bool { didSet { defaults.set(selected, forKey: "speech.useLocal") } }
    var language: String { didSet { defaults.set(language, forKey: "speech.language") } }
    var languages: [String] { Array(Set(installed.flatMap(\.languages))) }
    var activePack: SpeechPack? { installed.first { $0.languages.contains(language) } }

    init(defaults: UserDefaults, preferredLanguage: String,
         store: SpeechModelStore? = SpeechCatalog.bundled.map({ SpeechModelStore(catalog: $0) })) {
        self.defaults = defaults
        self.store = store
        installed = store?.installed ?? []
        selected = defaults.bool(forKey: "speech.useLocal")
        language = defaults.string(forKey: "speech.language") ?? preferredLanguage
        if store == nil { error = "Не удалось открыть список языковых пакетов." }
        chooseAvailableLanguage()
    }

    private func chooseAvailableLanguage() {
        if activePack == nil, let first = installed.first?.languages.first { language = first }
    }

    func install(_ pack: SpeechPack) {
        guard let store, downloading == nil else { return }
        downloading = pack.id
        progress = 0
        error = nil
        download = Task {
            defer {
                downloading = nil
                download = nil
            }
            do {
                try await store.install(pack) { [weak self] value in
                    Task { @MainActor in
                        guard let self, self.downloading == pack.id else { return }
                        self.progress = max(self.progress, value)
                    }
                }
                try Task.checkCancellation()
                installed = store.installed
                guard installed.contains(where: { $0.id == pack.id }) else { throw SpeechError.missing }
                // Сохраняем язык и при совпадении с языком интерфейса при первой установке.
                language = pack.languages.contains(language) ? language : (pack.languages.first ?? language)
                selected = true
            } catch {
                installed = store.installed
                guard !Task.isCancelled else { return }
                self.error = (error as? SpeechError) == .corrupt
                    ? "Языковой пакет повреждён. Загрузите его заново."
                    : "Не удалось установить языковой пакет. Проверьте подключение и свободное место."
            }
        }
    }

    func cancelDownload() { download?.cancel() }

    func remove(_ pack: SpeechPack) {
        guard let store, downloading == nil else { return }
        do {
            try store.remove(pack)
            installed = store.installed
            chooseAvailableLanguage()
            error = nil
        } catch { self.error = "Не удалось удалить языковой пакет." }
    }

    func recognizer() -> TinyASR? {
        guard let store, let pack = activePack else { return nil }
        return TinyASR(store: store, pack: pack)
    }
}
