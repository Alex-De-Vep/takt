import Foundation

@MainActor
struct FolderLabelSync {
    private struct State: Codable, Sendable {
        struct Label: Codable, Sendable {
            let id: String
            let folderId: String
            let name: String
            let rgb: UInt32
        }

        struct Assignment: Codable, Sendable {
            enum Kind: String, Codable, Sendable { case task, note }
            let kind: Kind
            let targetId: String
            let labelIds: [String]
        }

        let labels: [Label]
        let assignments: [Assignment]

        init(_ archive: FolderLabelArchive) {
            labels = archive.labels.values.map {
                Label(id: $0.id.syncID, folderId: $0.folderID.syncID, name: $0.name, rgb: $0.rgb)
            }.sorted { $0.id < $1.id }
            assignments = archive.assignments.map { target, ids in
                let labels = ids.map(\.syncID).sorted()
                switch target {
                case .task(let id): return Assignment(kind: .task, targetId: id.syncID, labelIds: labels)
                case .note(let id): return Assignment(kind: .note, targetId: id.syncID, labelIds: labels)
                }
            }.sorted { ($0.kind.rawValue, $0.targetId) < ($1.kind.rawValue, $1.targetId) }
        }

        func archive() throws -> FolderLabelArchive {
            var result = FolderLabelArchive()
            for label in labels {
                guard let id = UUID(uuidString: label.id), let folderID = UUID(uuidString: label.folderId),
                      label.rgb <= 0xFF_FF_FF, result.labels[id] == nil else { throw SyncProblem.invalidResponse }
                result.labels[id] = FolderLabel(id: id, folderID: folderID, name: label.name, rgb: label.rgb)
            }
            for assignment in assignments {
                guard let id = UUID(uuidString: assignment.targetId) else { throw SyncProblem.invalidResponse }
                let target: FolderLabelTarget = assignment.kind == .task ? .task(id) : .note(id)
                let ids = Set(assignment.labelIds.compactMap(UUID.init(uuidString:)))
                guard !ids.isEmpty, ids.count == assignment.labelIds.count, result.assignments[target] == nil,
                      ids.allSatisfy({ result.labels[$0] != nil }) else { throw SyncProblem.invalidResponse }
                result.assignments[target] = ids
            }
            return result
        }
    }

    private struct Snapshot: Decodable, Sendable {
        let revision: String?
        let state: State
    }

    private struct Write: Encodable {
        let baseRevision: String?
        let state: State

        private enum CodingKeys: String, CodingKey { case baseRevision, state }

        func encode(to encoder: any Encoder) throws {
            var values = encoder.container(keyedBy: CodingKeys.self)
            try values.encode(baseRevision, forKey: .baseRevision)
            try values.encode(state, forKey: .state)
        }
    }

    private static let path = "/v1/folder-labels"
    let store: FolderLabelStore
    let api: SyncHTTP

    func synchronize(maxBytes: Int, checkActive: () throws -> Void) async throws -> Bool {
        guard !store.unreadable else { throw FolderLabelError.unreadable }
        let snapshot: Snapshot = try await api.authorized(Self.path)
        try checkActive()
        let remote = try snapshot.state.archive()
        let local = store.archive
        let merged = FolderLabelArchive.merging(base: store.lastSynced ?? FolderLabelArchive(),
                                                local: local, remote: remote)
        if merged == remote { return try store.acknowledge(remote, replacing: local) }

        let body = try SyncHTTP.payload(Write(baseRevision: snapshot.revision, state: State(merged)))
        guard body.count <= maxBytes else { throw SyncProblem.oversizedMutation }
        do {
            let result: Snapshot = try await api.authorized(Self.path, method: "PUT", body: body)
            try checkActive()
            guard result.revision != nil, try result.state.archive() == merged else { throw SyncProblem.invalidResponse }
            return try store.acknowledge(merged, replacing: local)
        } catch let error as SyncHTTPFailure where error.problem.code == "folder_labels_conflict" {
            return true
        }
    }
}
