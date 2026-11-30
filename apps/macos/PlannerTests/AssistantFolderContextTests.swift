import Foundation
import Testing
@testable import Planner

@MainActor struct AssistantFolderContextTests {
    @Test func folderSnapshotIncludesCompletedTasksAndNotesFromOnlyThatFolder() throws {
        let container = try PlannerPersistence.makeContainer(inMemory: true)
        let tasks = TaskService(context: container.mainContext)
        let notes = NoteStore()
        let source = try tasks.saveFolder(name: "Project")
        let other = try tasks.saveFolder(name: "Another project")
        let completed = PlannerTask(title: "Completed task", folder: source)
        completed.completedAt = .now
        completed.descriptionText = "Full task description"
        let unrelated = PlannerTask(title: "Private unrelated task", folder: other)
        container.mainContext.insert(completed)
        container.mainContext.insert(unrelated)
        try container.mainContext.save()
        let noteID = UUID()
        try notes.createFolderResult(id: noteID, folder: TaskFilter.folder(source.id).id, title: "Meeting", body: "Full note text")
        try notes.createFolderResult(id: UUID(), folder: TaskFilter.folder(other.id).id, title: "Private", body: "Unrelated note text")
        try tasks.folderLabels.save(name: "Follow up", rgb: 0x006D70, in: other.id, assigningTo: .task(completed.id))
        try tasks.folderLabels.save(name: "Decisions", rgb: 0x006D70, in: source.id, assigningTo: .note(noteID))
        try tasks.folderLabels.save(name: "Other task label", rgb: 0x006D70, in: other.id, assigningTo: .task(unrelated.id))
        try tasks.folderLabels.save(name: "Unassigned label", rgb: 0x006D70, in: source.id)

        let snapshot = try tasks.assistantFolderSnapshot(id: source.id, notes: notes, language: "en")
        let result = snapshot.result(for: .collect)
        let body = snapshot.text(for: .collect)
        #expect(result.taskCount == 1 && result.noteCount == 1)
        #expect(body.contains("Completed task") && body.contains("Full task description") && body.contains("Full note text"))
        #expect(!body.contains("Private") && !body.contains("Unrelated note text"))
        #expect(snapshot.text(for: .listTasks).contains("Labels: Follow up"))
        #expect(snapshot.text(for: .listNotes) == "Note · Meeting\nLabels: Decisions")
        let analysis = snapshot.analysisBatches().joined(separator: "\n")
        for material in [body, analysis] {
            #expect(material.contains("Labels: Follow up"))
            #expect(material.contains("Labels: Decisions"))
            #expect(!material.contains("Other task label"))
            #expect(!material.contains("Unassigned label"))
        }

        let url = FileManager.default.temporaryDirectory.appending(path: "FolderAssistant-\(UUID()).json")
        defer { try? FileManager.default.removeItem(at: url) }
        let store = AssistantStore(url: url)
        let assistant = AssistantService(store: store)
        #expect(assistant.selectChatFolder(.folder(source.id)))
        let index = try #require(assistant.currentIndex)
        let message = AssistantMessage(role: .assistant, text: body, folderResult: result)
        assistant.archive.threads[index].messages.append(message)
        assistant.saveFolderResult(message.id, notes: notes, folders: [source, other])
        // An already written note can outlive a failed save of the chat history.
        assistant.archive.threads[index].messages[0].folderResult?.savedNoteID = nil
        assistant.saveFolderResult(message.id, notes: notes, folders: [source, other])
        let saved = notes.notes.filter { $0.id == message.id }
        #expect(saved.count == 1 && saved.first?.text == body && saved.first?.folder == TaskFilter.folder(source.id).id)
        let reopened = AssistantService(store: store)
        #expect(reopened.current?.attachedFolderID == source.id)
        #expect(reopened.current?.messages.first?.folderResult?.savedNoteID == message.id)
    }

    @Test func automaticContextUsesTheWorkspaceAndHonorsManualChoices() throws {
        let suite = "local.planner.context-tests." + UUID().uuidString
        let defaults = try #require(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let preferences = AppPreferences(defaults: defaults)
        #expect(preferences.assistantAutomaticallyAttachContext)
        #expect(!preferences.assistantFollowsWorkspaceFolder)
        let first = UUID()
        let second = UUID()
        let empty = AssistantThread()
        #expect(empty.chatFolderSelection(automatically: true).folderID(in: .folder(first)) == first)
        #expect(empty.chatFolderSelection(automatically: true).folderID(in: .inbox) == nil)
        #expect(empty.chatFolderSelection(automatically: false).folderID(in: .folder(first)) == nil)
        let removed = AssistantAttachmentChoice(id: first, isAttached: false)
        #expect(!AssistantAttachmentChoice.includes(first, automatically: true, choice: removed))
        #expect(AssistantAttachmentChoice.includes(second, automatically: true, choice: removed))
        #expect(!AssistantAttachmentChoice.includes(nil, automatically: true, choice: nil))
        let added = AssistantAttachmentChoice(id: first, isAttached: true)
        #expect(AssistantAttachmentChoice.includes(first, automatically: false, choice: added))
        #expect(!AssistantAttachmentChoice.includes(second, automatically: false, choice: added))

        let url = FileManager.default.temporaryDirectory.appending(path: "ChatFolderSelection-\(UUID()).json")
        defer { try? FileManager.default.removeItem(at: url) }
        let store = AssistantStore(url: url)
        let assistant = AssistantService(store: store)
        #expect(assistant.selectChatFolder(.folder(first)))
        #expect(assistant.current?.chatFolderSelection(automatically: true).folderID(in: .folder(second)) == first)
        #expect(assistant.selectChatFolder(.none))
        let reopened = AssistantService(store: store)
        #expect(reopened.current?.chatFolderSelection(automatically: true) == AssistantChatFolderSelection.none)
        #expect(reopened.selectChatFolder(.workspace))
        #expect(reopened.current?.chatFolderSelection(automatically: false).folderID(in: .folder(second)) == second)

        preferences.assistantAutomaticallyAttachContext = false
        preferences.assistantFollowsWorkspaceFolder = true
        let restored = AppPreferences(defaults: defaults)
        #expect(!restored.assistantAutomaticallyAttachContext)
        #expect(restored.assistantFollowsWorkspaceFolder)
        let backup = try JSONEncoder().encode(BackupPreferences(restored))
        restored.assistantAutomaticallyAttachContext = true
        restored.assistantFollowsWorkspaceFolder = false
        try JSONDecoder().decode(BackupPreferences.self, from: backup).apply(to: restored)
        #expect(!restored.assistantAutomaticallyAttachContext)
        #expect(restored.assistantFollowsWorkspaceFolder)
    }

    @Test func followingTheWorkspaceOverridesThePinAndKeepsManualChangesUntilNavigation() {
        let pinned = UUID()
        let firstID = UUID()
        let secondID = UUID()
        let first = TaskFilter.folder(firstID)
        let second = TaskFilter.folder(secondID)
        let thread = AssistantThread(attachedFolderID: pinned)
        #expect(thread.chatFolderSelection(automatically: false, followsWorkspace: true, workspaceFolder: first)
            .folderID(in: first) == firstID)
        #expect(thread.chatFolderSelection(automatically: true, workspaceFolder: second).folderID(in: second) == pinned)

        let removed = AssistantChatFolderOverride(threadID: thread.id, workspaceFolder: first, selection: .none)
        #expect(thread.chatFolderSelection(automatically: true, followsWorkspace: true, workspaceFolder: first, override: removed) == .none)
        #expect(thread.chatFolderSelection(automatically: true, followsWorkspace: true, workspaceFolder: second, override: removed)
            .folderID(in: second) == secondID)
        #expect(AssistantThread().chatFolderSelection(automatically: true, followsWorkspace: true, workspaceFolder: first, override: removed) == .workspace)

        let chosen = AssistantChatFolderOverride(threadID: thread.id, workspaceFolder: first, selection: .folder(pinned))
        #expect(thread.chatFolderSelection(automatically: false, followsWorkspace: true, workspaceFolder: first, override: chosen) == .folder(pinned))
        #expect(thread.chatFolderSelection(automatically: false, followsWorkspace: true, workspaceFolder: .inbox, override: chosen).folderID(in: .inbox) == nil)
    }

    @Test func allPartsOfALargeFolderReachAnalysis() async throws {
        let entries = (1...12).map { i in
            AssistantFolderSnapshot.Entry(heading: "Source \(i)", details: "", body: String(repeating: "текст🧩", count: 2000))
        }
        let source = AssistantFolderSnapshot(id: UUID(), name: "Project", usesEnglish: true, tasks: [], notes: entries)
        let batches = source.analysisBatches()
        #expect(batches.count > 8)
        #expect(batches.allSatisfy { $0.utf8.count <= 12_000 })
        for entry in entries { #expect(batches.contains { $0.contains(entry.heading + "\n") }) }
        var read: [String] = []
        var calls = 0
        let result = try await source.analyze { material, stage, _ in
            calls += 1
            if material.hasPrefix("[N") { read.append(material) }
            return AssistantCloudCompletion(response: .init(message: stage == .synthesis ? "All sources reviewed" : "Finding"), usage: .init(tokens: 20))
        }
        #expect(read == batches)
        #expect(result.response.message == "All sources reviewed" && result.usage.count == calls)
    }

    @Test func firstRequestExposesTheActionAndAnalysisSendsOnlyScopedMaterial() throws {
        let context = AssistantContext(now: .now, timeZoneID: "Europe/Moscow", language: "en", folders: [], calendars: [],
            defaultFolderID: "inbox", taskID: nil, taskTitle: nil, durationMinutes: 60)
        var thread = AssistantThread()
        let localMaterials = AssistantFolderSnapshot(id: UUID(), name: "Project", usesEnglish: true, tasks: [], notes: [])
        thread.messages = [.init(role: .user, text: "Collect the folder"),
            .init(role: .assistant, text: "Private local note text", folderResult: localMaterials.result(for: .collect))]
        let first = try AssistantCloudRequest(thread: thread, text: "What did we decide?", context: context, edit: nil,
                                              modelID: "test", folderName: "Project")
        let request = String(decoding: first.body, as: UTF8.self)
        #expect(request.contains("folderRequest") && request.contains("attached_folder"))
        #expect(!request.contains("folder_material"))
        #expect(!request.contains("Private local note text"))
        let analysis = try AssistantCloudRequest(thread: thread, text: "What did we decide?", context: context, edit: nil,
            modelID: "test", supportsTools: false, folderMaterial: ("Selected source", .complete))
        let body = try #require(try JSONSerialization.jsonObject(with: analysis.body) as? [String: Any])
        #expect(body["tools"] == nil)
        #expect(String(decoding: analysis.body, as: UTF8.self).contains("Selected source"))
        let draftPass = try AssistantCloudRequest(thread: thread, text: "Propose tasks based on the folder", context: context,
            edit: nil, modelID: "test", folderMaterial: ("Selected source", .complete))
        let draftBody = try #require(try JSONSerialization.jsonObject(with: draftPass.body) as? [String: Any])
        #expect(draftBody["tools"] != nil && draftPass.drafts.isEmpty)
        #expect(String(decoding: draftPass.body, as: UTF8.self).contains("propose new tasks"))
    }

    @Test func chatFolderRoutesDraftsAndRespectsAnExplicitDestination() throws {
        let source = AssistantFolder(id: UUID().uuidString, name: "Проект")
        let other = AssistantFolder(id: UUID().uuidString, name: "Архив")
        var context = AssistantContext(now: .now, timeZoneID: "Europe/Moscow", language: "ru", folders: [source, other],
            calendars: [], defaultFolderID: "inbox", taskID: nil, taskTitle: nil, durationMinutes: 60)
        var thread = AssistantThread(attachedFolderID: UUID(uuidString: source.id))
        thread.chooseModel(id: "first")
        thread.chooseModel(id: "second", gateway: .openRouter, profileID: UUID())
        #expect(thread.attachedFolderID?.uuidString == source.id)
        #expect(AssistantService.applyChatFolder(thread.attachedFolderID, to: &context)?.name == "Проект")
        #expect(context.defaultFolderID == source.id)

        let snapshot = AssistantFolderSnapshot(id: try #require(thread.attachedFolderID), name: source.name,
            usesEnglish: false, tasks: [], notes: [])
        let tasks = AssistantResponse(message: "", actions: [.init(key: "new_1", kind: .task, title: "Согласовать сроки")])
        let requests = [
            ("Проанализируй задачи в папке и предложи новые задачи", source.id),
            ("Предложи задачи в папку чата", source.id),
            ("По итогам анализа предложи задачи в папку «Архив»", other.id)
        ]
        for (request, destination) in requests {
            let result = try AssistantService.folderReply(tasks, operation: .proposeTasks, snapshot: snapshot, to: thread,
                text: request, context: context, routingUsage: .init(tokens: 5), analysisUsage: [.init(tokens: 10)])
            let draft = try #require(result.actions.first)
            #expect(result.actions.count == 1 && draft.status == .pending)
            #expect(draft.proposal.folderID == destination && draft.createdTaskID == nil)
            #expect(result.messages.last?.folderUsage?.count == 1)
        }

        let detached = AssistantThread(usesWorkspaceFolder: false)
        let detachedFolderID = detached.chatFolderSelection(automatically: true).folderID(in: .folder(snapshot.id))
        #expect(detachedFolderID == nil)
        for unavailableFolderID in [detachedFolderID, UUID()] {
            var fallback = context
            fallback.defaultFolderID = other.id
            #expect(AssistantService.applyChatFolder(unavailableFolderID, to: &fallback) == nil)
            let result = try AssistantService.cloudReply(tasks, to: detached, drafts: [:],
                text: "Предложи новую задачу", context: fallback, edit: nil)
            #expect(result.actions.first?.proposal.folderID == other.id)
        }
    }
}
