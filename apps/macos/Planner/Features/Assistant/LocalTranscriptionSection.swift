import PlannerLocalization
import SwiftUI

private extension Translations {
    func speechLanguage(_ code: String) -> String {
        let locale = language.locale
        let identifier = [
            "no-Bokmål": "nb", "no-Nynorsk": "nn", "ku-Sorani": "ckb", "sr_latn": "sr-Latn"
        ][code] ?? code
        switch code {
        case "uz-Latin-Russian": return self["Узбекский (латиница и русский)"]
        case "ar-Levantine": return self["Арабский (левантийский)"]
        case "ar-Gulf": return self["Арабский (Персидский залив)"]
        case "ku-Kurmanji": return self["Курдский (курманджи)"]
        default: break
        }
        let name = locale.localizedString(forIdentifier: identifier) ?? code
        return name.prefix(1).uppercased(with: locale) + name.dropFirst()
    }

    func packTitle(_ pack: SpeechPack) -> String {
        var seen = Set<String>()
        let names = pack.languages.compactMap { code -> String? in
            let base = String(code.prefix { $0 != "-" && $0 != "_" })
            guard seen.insert(base).inserted else { return nil }
            return speechLanguage(base)
        }
        return names.joined(separator: ", ")
    }
}

struct LocalTranscriptionSection: View {
    @Environment(\.translations) private var strings
    @Bindable var settings: LocalSpeechSettings
    @State private var managingPacks = false

    var body: some View {
        Section(strings["Локальная расшифровка"]) {
            VStack(alignment: .leading, spacing: 10) {
                Text(strings["TinyASR от Telegram работает на этом Mac. Интернет нужен только для загрузки языковых пакетов. Аудио остаётся на устройстве."])
                    .font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                HStack {
                    if settings.downloading != nil {
                        ProgressView(value: Double(settings.progress), total: 100).frame(maxWidth: 140)
                        Text("\(settings.progress)%").monospacedDigit()
                    } else if !settings.installed.isEmpty {
                        Label(strings.format("Пакетов установлено: %d", settings.installed.count), systemImage: "checkmark.circle")
                            .foregroundStyle(.secondary)
                    }
                    Spacer()
                    Button(strings["Языковые пакеты…"]) { managingPacks = true }
                        .buttonStyle(.borderedProminent).tint(PlannerStyle.settingsControlTint)
                        .accessibilityIdentifier("local-speech-packages")
                        .disabled(settings.store == nil)
                }
                if let error = settings.error { Text(strings[error]).foregroundStyle(.red) }
            }
            if !settings.installed.isEmpty {
                Picker(strings["Язык расшифровки"], selection: $settings.language) {
                    ForEach(settings.languages.sorted {
                        strings.speechLanguage($0).localizedStandardCompare(strings.speechLanguage($1)) == .orderedAscending
                    }, id: \.self) { code in
                        Text(strings.speechLanguage(code)).tag(code)
                    }
                }
                .accessibilityIdentifier("local-speech-language")
            }
        }
        .sheet(isPresented: $managingPacks) { SpeechPackagesSheet(settings: settings) }
    }
}

private struct SpeechPackagesSheet: View {
    @Environment(\.translations) private var strings
    @Environment(\.dismiss) private var dismiss
    let settings: LocalSpeechSettings
    @State private var search = ""
    @State private var removing: SpeechPack?

    private var packages: [SpeechPack] {
        let packs = settings.store?.catalog.packs ?? []
        let installed = Set(settings.installed.map(\.id))
        let query = search.trimmingCharacters(in: .whitespacesAndNewlines)
        func rank(_ pack: SpeechPack) -> Int {
            if installed.contains(pack.id) { return 0 }
            if pack.languages.contains(settings.language) { return 1 }
            return 2
        }
        return packs.map { (pack: $0, name: strings.packTitle($0), rank: rank($0)) }
            .filter { item in
                query.isEmpty || item.name.localizedStandardContains(query)
                    || item.pack.languages.contains { $0 == query || strings.speechLanguage($0).localizedStandardContains(query) }
            }
            .sorted { lhs, rhs in
                if lhs.rank != rhs.rank { return lhs.rank < rhs.rank }
                return lhs.name.localizedStandardCompare(rhs.name) == .orderedAscending
            }.map(\.pack)
    }

    var body: some View {
        let visible = packages
        VStack(alignment: .leading, spacing: 14) {
            Text(strings["Языковые пакеты"]).font(.title2.bold())
            Text(strings["Языки в одной строке загружаются вместе. После загрузки выберите язык записи в настройках."])
                .font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            TextField(strings["Поиск языка"], text: $search)
                .textFieldStyle(.roundedBorder)
            List(visible) { pack in
                HStack(spacing: 12) {
                    Text(strings.packTitle(pack)).fixedSize(horizontal: false, vertical: true)
                    Spacer()
                    action(pack)
                }
                .frame(minHeight: 34)
            }
            .listStyle(.inset)
            .overlay {
                if visible.isEmpty { Text(strings["Язык не найден"]).foregroundStyle(.secondary) }
            }
            HStack {
                if let error = settings.error { Text(strings[error]).font(.callout).foregroundStyle(.red) }
                Spacer()
                Button(strings["Готово"]) { dismiss() }.keyboardShortcut(.defaultAction)
            }
        }
        .padding(22)
        .frame(width: 520, height: 500)
        .tint(PlannerStyle.settingsControlTint)
        .alert(strings["Удалить языковой пакет?"], isPresented: Binding(
            get: { removing != nil }, set: { if !$0 { removing = nil } }
        ), presenting: removing) { pack in
            Button(strings["Удалить"], role: .destructive) { settings.remove(pack) }
            Button(strings["Отмена"], role: .cancel) {}
        } message: { pack in
            Text(strings.packTitle(pack) + "\n" + strings["Записи и готовые расшифровки сохранятся."])
        }
    }

    @ViewBuilder private func action(_ pack: SpeechPack) -> some View {
        if settings.downloading == pack.id {
            ProgressView(value: Double(settings.progress), total: 100).frame(width: 82)
            Text("\(settings.progress)%").font(.caption.monospacedDigit())
            Button(strings["Отмена"]) { settings.cancelDownload() }.buttonStyle(.borderless)
        } else if settings.installed.contains(where: { $0.id == pack.id }) {
            Label(strings["Установлено"], systemImage: "checkmark.circle").foregroundStyle(.secondary)
            Button(role: .destructive) { removing = pack } label: { Image(systemName: "trash") }
                .buttonStyle(.borderless).disabled(settings.downloading != nil)
                .accessibilityLabel(strings["Удалить"] + " " + strings.packTitle(pack))
        } else if let store = settings.store {
            let size = (store.bytesToDownload(pack) + 500_000) / 1_000_000
            Button(strings.format("Загрузить пакет · %d МБ", size)) { settings.install(pack) }
                .buttonStyle(.bordered).disabled(settings.downloading != nil)
                .accessibilityIdentifier("local-speech-download-" + pack.id)
        }
    }
}
