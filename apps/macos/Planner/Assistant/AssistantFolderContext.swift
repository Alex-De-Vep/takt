import Foundation
import SwiftData

enum AssistantChatFolderSelection: Equatable {
    case workspace, folder(UUID), none

    func folderID(in workspaceFolder: TaskFilter?) -> UUID? {
        switch self {
        case .workspace:
            if case .folder(let id)? = workspaceFolder { return id }
            return nil
        case .folder(let id): return id
        case .none: return nil
        }
    }
}

struct AssistantChatFolderOverride {
    let threadID: UUID
    let workspaceFolder: TaskFilter?
    let selection: AssistantChatFolderSelection
}

/// The model chooses an operation. The app always resolves the folder from the chat's attachment.
enum AssistantFolderOperation: String, Codable, Sendable {
    case listTasks, listNotes, collect, analyze, proposeTasks

    var requiresAnalysis: Bool { self == .analyze || self == .proposeTasks }
}

struct AssistantFolderResult: Codable {
    let folderID: UUID
    let operation: AssistantFolderOperation
    let title: String
    let taskCount: Int
    let noteCount: Int
    var savedNoteID: UUID?
}

struct AssistantFolderSnapshot {
    struct Entry {
        let heading: String
        let details: String
        let body: String

        var summary: String { details.isEmpty ? heading : heading + "\n" + details }
        var fullText: String { body.isEmpty ? summary : summary + "\n" + body }
    }

    let id: UUID
    let name: String
    let usesEnglish: Bool
    let tasks: [Entry]
    let notes: [Entry]

    func result(for operation: AssistantFolderOperation) -> AssistantFolderResult {
        let title = switch (operation, usesEnglish) {
        case (.listTasks, true): "Tasks"
        case (.listTasks, false): "Задачи"
        case (.listNotes, true): "Notes"
        case (.listNotes, false): "Заметки"
        case (.collect, true): "Folder materials"
        case (.collect, false): "Материалы папки"
        case (.analyze, true), (.proposeTasks, true): "Folder analysis"
        case (.analyze, false), (.proposeTasks, false): "Анализ папки"
        }
        return AssistantFolderResult(folderID: id, operation: operation, title: "\(title) · \(name)",
                                     taskCount: operation == .listNotes ? 0 : tasks.count,
                                     noteCount: operation == .listTasks ? 0 : notes.count)
    }

    func text(for operation: AssistantFolderOperation) -> String {
        let text = switch operation {
        case .listTasks: tasks.map(\.summary)
        case .listNotes: notes.map(\.summary)
        case .collect, .analyze, .proposeTasks: (tasks + notes).map(\.fullText)
        }
        return text.isEmpty ? (usesEnglish ? "No entries to show." : "Нет записей для обзора.") : text.joined(separator: "\n\n")
    }

    func analysisBatches(byteLimit: Int = 12_000) -> [String] {
        var batches: [String] = []
        var batch = ""
        var batchBytes = 0
        for (index, entry) in (tasks + notes).enumerated() {
            let source = index < tasks.count ? "T\(index + 1)" : "N\(index - tasks.count + 1)"
            for piece in Self.split(entry.fullText, byteLimit: byteLimit - 32) {
                let item = "[\(source)]\n" + piece
                let bytes = item.utf8.count + 2
                if batchBytes + bytes > byteLimit, !batch.isEmpty {
                    batches.append(batch)
                    batch = ""
                    batchBytes = 0
                }
                if !batch.isEmpty { batch += "\n\n" }
                batch += item
                batchBytes += bytes
            }
        }
        if !batch.isEmpty { batches.append(batch) }
        return batches
    }

    private static func split(_ text: String, byteLimit: Int) -> [String] {
        var pieces: [String] = []
        var piece = ""
        var bytes = 0
        for scalar in text.unicodeScalars {
            let count = scalar.utf8.count
            if bytes + count > byteLimit, !piece.isEmpty {
                pieces.append(piece)
                piece = ""
                bytes = 0
            }
            piece.unicodeScalars.append(scalar)
            bytes += count
        }
        if !piece.isEmpty { pieces.append(piece) }
        return pieces
    }
}

extension TaskService {
    func assistantFolderSnapshot(id: UUID, notes: NoteStore, language: String) throws -> AssistantFolderSnapshot {
        let folderQuery = FetchDescriptor<TaskFolder>(predicate: #Predicate { $0.id == id })
        guard let folder = try context.fetch(folderQuery).first, !folder.isDeleted else {
            throw AssistantFailure(message: "Прикреплённая папка недоступна.")
        }
        let taskQuery = FetchDescriptor<PlannerTask>(predicate: #Predicate { $0.folder?.id == id },
                                                       sortBy: [SortDescriptor(\.createdAt, order: .reverse)])
        let sourceTasks = try context.fetch(taskQuery).filter { !$0.isDeleted }
        let english = language == "en"
        func labelDetails(for target: FolderLabelTarget) -> String? {
            let names = folderLabels.labels(for: target).map(\.name)
            guard !names.isEmpty else { return nil }
            return (english ? "Labels: " : "Ярлыки: ") + names.joined(separator: ", ")
        }
        let taskEntries = try sourceTasks.map { task in
            let snapshot = try assistantTextSnapshot(task)
            let label = english ? "Task" : "Задача"
            let title = snapshot.title.isEmpty ? (english ? "Untitled" : "Без названия") : snapshot.title
            let status = task.isCompleted ? (english ? "Completed" : "Выполнено") : (english ? "Open" : "В работе")
            var details = status
            if let deadline = task.deadline {
                var calendar = Calendar(identifier: .gregorian)
                calendar.timeZone = TimeZone(identifier: deadline.timeZoneID) ?? .current
                let date = deadline.includesTime ? deadline.date.formatted(.iso8601) : LocalDay.key(for: deadline.date, calendar: calendar)
                details += " · \(english ? "Due" : "Срок") \(date)"
            }
            if let labels = labelDetails(for: .task(task.id)) { details += "\n" + labels }
            let checklist = snapshot.checklist.map { "- [\($0.isCompleted ? "x" : " ")] \($0.title)" }
            let body = ([snapshot.description] + checklist).filter { !$0.isEmpty }.joined(separator: "\n")
            return AssistantFolderSnapshot.Entry(heading: "\(label) · \(title)", details: details, body: body)
        }
        guard notes.flush() else { throw AssistantFailure(message: "Не удалось прочитать заметки папки.") }
        let folderKey = TaskFilter.folder(id).id
        let noteEntries = notes.notes.filter { $0.folder == folderKey && $0.deletedAt == nil && !$0.isPurged }.map { note in
            let label = english ? "Note" : "Заметка"
            let title = note.title.isEmpty ? (english ? "Untitled" : "Без названия") : note.title
            return AssistantFolderSnapshot.Entry(heading: "\(label) · \(title)",
                details: labelDetails(for: .note(note.id)) ?? "", body: AssistantAttachedNote(note).body)
        }
        return AssistantFolderSnapshot(id: id, name: folder.name, usesEnglish: english, tasks: taskEntries, notes: noteEntries)
    }
}

extension AssistantThread {
    func chatFolderSelection(automatically: Bool, followsWorkspace: Bool = false,
                             workspaceFolder: TaskFilter? = nil,
                             override: AssistantChatFolderOverride? = nil) -> AssistantChatFolderSelection {
        if followsWorkspace {
            if let override, override.threadID == id, override.workspaceFolder == workspaceFolder {
                return override.selection
            }
            return .workspace
        }
        if let attachedFolderID { return .folder(attachedFolderID) }
        return (usesWorkspaceFolder ?? automatically) ? .workspace : .none
    }
}

extension AssistantService {
    static func applyChatFolder(_ id: UUID?, to context: inout AssistantContext) -> AssistantFolder? {
        guard let id, let folder = context.folders.first(where: { $0.id == id.uuidString }) else { return nil }
        context.defaultFolderID = folder.id
        return folder
    }

    @discardableResult func selectChatFolder(_ selection: AssistantChatFolderSelection) -> Bool {
        guard !generating, !applying, !storageFailed, let index = currentIndex else { return false }
        let previous = archive.threads[index]
        archive.threads[index].attachedFolderID = selection.folderID(in: nil)
        archive.threads[index].usesWorkspaceFolder = selection == .workspace
        if persist() { return true }
        archive.threads[index] = previous
        return false
    }

    func saveFolderResult(_ messageID: UUID, notes: NoteStore, folders: [TaskFolder]) {
        guard !generating, !applying, !storageFailed, let threadIndex = currentIndex,
              let index = archive.threads[threadIndex].messages.firstIndex(where: { $0.id == messageID }),
              let result = archive.threads[threadIndex].messages[index].folderResult, result.savedNoteID == nil else { return }
        guard folders.contains(where: { $0.id == result.folderID && !$0.isDeleted }) else {
            error = "Прикреплённая папка недоступна."
            return
        }
        applying = true
        error = nil
        defer { applying = false }
        do {
            let body = archive.threads[threadIndex].messages[index].text
            try notes.createFolderResult(id: messageID, folder: TaskFilter.folder(result.folderID).id, title: result.title, body: body)
            archive.threads[threadIndex].messages[index].folderResult?.savedNoteID = messageID
            persist()
        } catch { self.error = error.localizedDescription }
    }
}

enum AssistantFolderAnalysisStage {
    case complete, partial, synthesis

    var instructions: String {
        switch self {
        case .complete: "Answer the user's question from all the folder entries provided."
        case .partial: "Extract the findings relevant to the question from this portion. Keep the findings and their sources within 1200 characters."
        case .synthesis: "Combine the supplied findings into a useful answer. Preserve relevant decisions, open questions, and source references."
        }
    }
}

extension AssistantFolderSnapshot {
    @MainActor func analyze(
        reply: (String, AssistantFolderAnalysisStage, Bool) async throws -> AssistantCloudCompletion
    ) async throws -> (response: AssistantResponse, usage: [AssistantCloudUsage]) {
        let batches = analysisBatches()
        if batches.isEmpty { return (.init(message: text(for: .analyze)), []) }
        if batches.count == 1 {
            let answer = try await reply(batches[0], .complete, true)
            try Task.checkCancellation()
            return (answer.response, [answer.usage])
        }
        var findings: [String] = []
        var usage: [AssistantCloudUsage] = []
        for batch in batches {
            try Task.checkCancellation()
            let answer = try await reply(batch, .partial, false)
            findings.append(String(answer.response.message.unicodeScalars.prefix(1200)))
            usage.append(answer.usage)
        }
        while findings.count > 8 {
            var combined: [String] = []
            for start in stride(from: 0, to: findings.count, by: 8) {
                try Task.checkCancellation()
                let group = findings[start..<min(start + 8, findings.count)].joined(separator: "\n\n")
                let answer = try await reply(group, .partial, false)
                combined.append(String(answer.response.message.unicodeScalars.prefix(1200)))
                usage.append(answer.usage)
            }
            findings = combined
        }
        try Task.checkCancellation()
        let answer = try await reply(findings.joined(separator: "\n\n"), .synthesis, true)
        try Task.checkCancellation()
        return (answer.response, usage + [answer.usage])
    }
}
