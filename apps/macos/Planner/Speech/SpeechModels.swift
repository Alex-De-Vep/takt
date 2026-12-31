import CryptoKit
import Foundation
import zlib

enum SpeechError: Error, Equatable {
    case missing, corrupt, download, audio, unsupportedLanguage, model
}

struct SpeechAsset: Decodable, Sendable {
    let name: String
    let bytes: Int
    let sha256: String

    func verified(_ url: URL) throws -> Data {
        guard let data = try? Data(contentsOf: url, options: .mappedIfSafe) else { throw SpeechError.missing }
        guard data.count == bytes,
              SHA256.hash(data: data).map({ String(format: "%02x", $0) }).joined() == sha256 else {
            throw SpeechError.corrupt
        }
        return data
    }

    // На диске остаётся один проверяемый архив. Распакованные веса нужны только при загрузке ядра.
    func unpack(_ url: URL) throws -> Data {
        let data = try verified(url)
        guard data.count > 18 else { throw SpeechError.corrupt }
        let count = data.withUnsafeBytes {
            Int(UInt32(littleEndian: $0.loadUnaligned(fromByteOffset: data.count - 4, as: UInt32.self)))
        }
        guard (1...64 * 1024 * 1024).contains(count) else { throw SpeechError.corrupt }
        var result = Data(count: count)
        var stream = z_stream()
        guard inflateInit2_(&stream, 15 + 16, ZLIB_VERSION, Int32(MemoryLayout<z_stream>.size)) == Z_OK
        else { throw SpeechError.corrupt }
        defer { inflateEnd(&stream) }
        let status = data.withUnsafeBytes { input in
            result.withUnsafeMutableBytes { output in
                stream.next_in = UnsafeMutablePointer(mutating: input.bindMemory(to: Bytef.self).baseAddress)
                stream.avail_in = uInt(input.count)
                stream.next_out = output.bindMemory(to: Bytef.self).baseAddress
                stream.avail_out = uInt(output.count)
                return inflate(&stream, Z_FINISH)
            }
        }
        guard status == Z_STREAM_END, stream.total_out == count, stream.avail_in == 0 else { throw SpeechError.corrupt }
        return result
    }
}

struct SpeechPack: Decodable, Identifiable, Sendable {
    let asset: SpeechAsset
    let languages: [String]
    var id: String { asset.name }
}

struct SpeechCatalog: Decodable, Sendable {
    let revision: String
    let vad: SpeechAsset
    let paragraphs: SpeechAsset
    let packs: [SpeechPack]

    static let bundled: Self? = {
        guard let url = Bundle.main.url(forResource: "TinyASRModels", withExtension: "json"),
              let data = try? Data(contentsOf: url) else { return nil }
        return try? JSONDecoder().decode(Self.self, from: data)
    }()
}

struct SpeechModelStore: Sendable {
    let catalog: SpeechCatalog
    let directory: URL

    init(catalog: SpeechCatalog, directory: URL = URL.applicationSupportDirectory.appending(path: "Takt/TinyASR")) {
        self.catalog = catalog
        self.directory = directory
    }

    func url(_ asset: SpeechAsset) -> URL { directory.appending(path: asset.name) }

    func assets(for pack: SpeechPack) -> [SpeechAsset] { [catalog.vad, catalog.paragraphs, pack.asset] }

    func exists(_ asset: SpeechAsset) -> Bool {
        let values = try? url(asset).resourceValues(forKeys: [.fileSizeKey, .isRegularFileKey, .isSymbolicLinkKey])
        return values?.isRegularFile == true && values?.isSymbolicLink == false && values?.fileSize == asset.bytes
    }

    var installed: [SpeechPack] {
        guard exists(catalog.vad), exists(catalog.paragraphs) else { return [] }
        return catalog.packs.filter { exists($0.asset) }
    }

    func bytesToDownload(_ pack: SpeechPack) -> Int {
        assets(for: pack).filter { !exists($0) }.reduce(0) { $0 + $1.bytes }
    }

    func remove(_ pack: SpeechPack) throws {
        if FileManager.default.fileExists(atPath: url(pack.asset).path) {
            try FileManager.default.removeItem(at: url(pack.asset))
        }
        if !catalog.packs.contains(where: { exists($0.asset) }) {
            for asset in [catalog.vad, catalog.paragraphs] {
                try? FileManager.default.removeItem(at: url(asset))
            }
        }
    }

    @concurrent func install(_ pack: SpeechPack,
                             progress: @escaping @Sendable (Int) -> Void) async throws {
        let fm = FileManager.default
        try fm.createDirectory(at: directory, withIntermediateDirectories: true)
        var folder = directory
        var attributes = URLResourceValues()
        attributes.isExcludedFromBackup = true
        try? folder.setResourceValues(attributes)

        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForResource = 600
        config.httpShouldSetCookies = false
        let session = URLSession(configuration: config)
        defer { session.invalidateAndCancel() }
        // Сначала общие файлы, затем пакет. Прерванная загрузка не заменяет рабочий файл.
        let needed = assets(for: pack).filter { (try? $0.verified(url($0))) == nil }
        let total = needed.reduce(0) { $0 + $1.bytes }
        var completed = 0
        for asset in needed {
            try Task.checkCancellation()
            let source = URL(string: "https://huggingface.co/TelegramMessenger/TinyASR/resolve/\(catalog.revision)/models/\(asset.name)")!
            let monitor = Task { [completed] in
                while !Task.isCancelled {
                    if let task = await session.allTasks.first {
                        if task.countOfBytesReceived > asset.bytes { task.cancel() }
                        progress(min(99, (completed + Int(task.countOfBytesReceived)) * 100 / total))
                    }
                    try await Task.sleep(for: .milliseconds(150))
                }
            }
            defer { monitor.cancel() }
            let (temporary, response) = try await session.download(from: source)
            defer { try? fm.removeItem(at: temporary) }
            guard let http = response as? HTTPURLResponse, http.statusCode == 200,
                  http.url?.scheme == "https" else { throw SpeechError.download }
            let data = try asset.verified(temporary)
            try Task.checkCancellation()
            try data.write(to: url(asset), options: .atomic)
            completed += asset.bytes
        }
        progress(100)
    }
}
