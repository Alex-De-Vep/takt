import Foundation
import Observation

struct FolderLabel: Codable, Equatable, Identifiable, Sendable {
    let id: UUID
    let folderID: UUID
    var name: String
    var rgb: UInt32
}

enum FolderLabelTarget: Codable, Hashable, Sendable {
    case task(UUID)
    case note(UUID)
}

struct FolderLabelArchive: Codable, Equatable, Sendable {
    var labels: [UUID: FolderLabel] = [:]
    var assignments: [FolderLabelTarget: Set<UUID>] = [:]

    func keepingAssignments(for targets: Set<FolderLabelTarget>) -> Self {
        var copy = self
        copy.assignments = assignments.filter { targets.contains($0.key) }
        return copy
    }

    static func merging(base: Self, local: Self, remote: Self) -> Self {
        var labels = remote.labels
        for id in base.labels.keys where local.labels[id] == nil { labels[id] = nil }
        for (id, localLabel) in local.labels {
            guard let original = base.labels[id] else {
                labels[id] = localLabel
                continue
            }
            // A concurrent deletion wins. Name and color can be edited independently.
            guard var label = labels[id] else { continue }
            if localLabel.name != original.name { label.name = localLabel.name }
            if localLabel.rgb != original.rgb { label.rgb = localLabel.rgb }
            labels[id] = label
        }

        var assignments: [FolderLabelTarget: Set<UUID>] = [:]
        let targets = Set(local.assignments.keys).union(remote.assignments.keys)
        let existingLabels = Set(labels.keys)
        for target in targets {
            let original = base.assignments[target] ?? []
            let localIds = local.assignments[target] ?? []
            var ids = remote.assignments[target] ?? []
            ids.formUnion(localIds.subtracting(original))
            ids.subtract(original.subtracting(localIds))
            ids.formIntersection(existingLabels)
            if !ids.isEmpty { assignments[target] = ids }
        }
        return Self(labels: labels, assignments: assignments)
    }
}

enum FolderLabelError: LocalizedError {
    case emptyName, duplicateName, invalidColor, unavailable, unreadable

    var errorDescription: String? {
        switch self {
        case .emptyName: "Введите название ярлыка."
        case .duplicateName: "В этой папке уже есть ярлык с таким названием."
        case .invalidColor: "Выберите цвет ярлыка."
        case .unavailable: "Этот ярлык недоступен в текущей папке."
        case .unreadable: "Не удалось открыть локальные ярлыки."
        }
    }
}

@MainActor @Observable
final class FolderLabelStore {
    private struct DiskState: Codable {
        let labels: [UUID: FolderLabel]
        let assignments: [FolderLabelTarget: Set<UUID>]
        let lastSynced: FolderLabelArchive?
    }

    private(set) var archive = FolderLabelArchive()
    private(set) var unreadable = false
    @ObservationIgnored private(set) var lastSynced: FolderLabelArchive?
    @ObservationIgnored var syncQueued: (() -> Void)?
    private let url: URL?

    init(url: URL? = nil) {
        self.url = url
        guard let url else { return }
        do {
            let disk = try JSONDecoder().decode(DiskState.self, from: Data(contentsOf: url))
            archive = FolderLabelArchive(labels: disk.labels, assignments: disk.assignments)
            lastSynced = disk.lastSynced
        } catch let error as CocoaError where error.code == .fileReadNoSuchFile {
            // A library starts without a labels file.
        } catch {
            unreadable = true
        }
    }

    func label(_ id: UUID?) -> FolderLabel? {
        id.flatMap { archive.labels[$0] }
    }

    func labels(in folderID: UUID) -> [FolderLabel] {
        sorted(archive.labels.values.filter { $0.folderID == folderID })
    }

    func labels(for target: FolderLabelTarget) -> [FolderLabel] {
        resolved(archive.assignments[target] ?? [])
    }

    func labels(for targets: [FolderLabelTarget], includingFrom folderID: UUID? = nil) -> [FolderLabel] {
        var ids = Set<UUID>()
        if let folderID {
            ids.formUnion(archive.labels.values.lazy.filter { $0.folderID == folderID }.map(\.id))
        }
        for target in targets { ids.formUnion(archive.assignments[target] ?? []) }
        return resolved(ids)
    }

    func targets(with labelID: UUID) -> Set<FolderLabelTarget> {
        Set(archive.assignments.compactMap { target, labels in labels.contains(labelID) ? target : nil })
    }

    func contains(_ labelID: UUID, on target: FolderLabelTarget) -> Bool {
        archive.assignments[target]?.contains(labelID) == true
    }

    func save(name: String, rgb: UInt32, in folderID: UUID, editing id: UUID? = nil,
              assigningTo target: FolderLabelTarget? = nil) throws {
        let title = String(name.trimmingCharacters(in: .whitespacesAndNewlines).prefix(60))
        guard !title.isEmpty else { throw FolderLabelError.emptyName }
        guard rgb <= 0xFF_FF_FF else { throw FolderLabelError.invalidColor }
        if let id, archive.labels[id]?.folderID != folderID { throw FolderLabelError.unavailable }
        guard !archive.labels.values.contains(where: {
            $0.folderID == folderID && $0.id != id && $0.name.compare(title, options: [.caseInsensitive, .diacriticInsensitive]) == .orderedSame
        }) else { throw FolderLabelError.duplicateName }
        let label = FolderLabel(id: id ?? UUID(), folderID: folderID, name: title, rgb: rgb)
        var next = archive
        next.labels[label.id] = label
        if let target { next.assignments[target, default: []].insert(label.id) }
        try restore(next)
    }

    func toggle(_ labelID: UUID, on target: FolderLabelTarget, currentFolderID: UUID?) throws {
        guard let label = archive.labels[labelID] else { throw FolderLabelError.unavailable }
        var next = archive
        var assignments = next.assignments[target] ?? []
        if assignments.remove(labelID) == nil {
            guard label.folderID == currentFolderID else { throw FolderLabelError.unavailable }
            assignments.insert(labelID)
        }
        next.assignments[target] = assignments.isEmpty ? nil : assignments
        try restore(next)
    }

    func delete(_ labelID: UUID) throws {
        var next = archive
        next.labels.removeValue(forKey: labelID)
        for target in next.assignments.keys {
            next.assignments[target]?.remove(labelID)
            if next.assignments[target]?.isEmpty == true { next.assignments.removeValue(forKey: target) }
        }
        try restore(next)
    }

    func restore(_ next: FolderLabelArchive) throws {
        try persist(next, lastSynced: lastSynced)
        syncQueued?()
    }

    func mergeLocal(_ source: FolderLabelStore) throws {
        guard !source.unreadable else { throw FolderLabelError.unreadable }
        let merged = FolderLabelArchive.merging(base: FolderLabelArchive(), local: archive, remote: source.archive)
        if merged != archive { try restore(merged) }
    }

    func acknowledge(_ remote: FolderLabelArchive, replacing sent: FolderLabelArchive) throws -> Bool {
        let next = FolderLabelArchive.merging(base: sent, local: archive, remote: remote)
        try persist(next, lastSynced: remote)
        return next != remote
    }

    private func persist(_ next: FolderLabelArchive, lastSynced: FolderLabelArchive?) throws {
        guard !unreadable else { throw FolderLabelError.unreadable }
        guard next != archive || lastSynced != self.lastSynced else { return }
        if let url {
            try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            let disk = DiskState(labels: next.labels, assignments: next.assignments, lastSynced: lastSynced)
            try JSONEncoder().encode(disk).write(to: url, options: .atomic)
        }
        archive = next
        self.lastSynced = lastSynced
    }

    private func resolved(_ ids: Set<UUID>) -> [FolderLabel] {
        sorted(ids.compactMap { archive.labels[$0] })
    }

    private func sorted(_ labels: [FolderLabel]) -> [FolderLabel] {
        labels.sorted { lhs, rhs in
            let order = lhs.name.localizedStandardCompare(rhs.name)
            return order == .orderedSame ? lhs.id.uuidString < rhs.id.uuidString : order == .orderedAscending
        }
    }
}
