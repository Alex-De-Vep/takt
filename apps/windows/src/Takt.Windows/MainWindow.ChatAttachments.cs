using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Takt.Core.Assistant;
using Takt.Windows.Localization;
using Takt.Windows.ViewModels;

namespace Takt.Windows;

public sealed partial class MainWindow
{
    private void RefreshChatSelection()
    {
        var folders = library.Folders.Select(f => new ChatFolderContext(f.Id, f.Text("name") ?? "")).ToArray();
        string? kind = showingNotes ? "note" : "task";
        string? id = showingNotes ? NotesView.AttachableNoteId : draft?.Id == newDraftId ? null : draft?.Id;
        string? title = showingNotes ? NotesView.SelectedNoteTitle : draft?.Text("title");
        ChatView.SetSelection(library.Workspace, kind, id, title, section, folders);
    }

    private async Task<ChatContext> CaptureSelectedChatContextAsync(string? folder, string? task, string? note)
    {
        var captured = await CaptureChatContextAsync(null, (folder, task, note));
        if (folder != captured.Folder?.Id || task != captured.Task?.Id || note != captured.Note?.Id)
            throw new InvalidOperationException(LabelExtension.Get("The attached item is unavailable. Check your selection."));
        return captured;
    }

    private async Task<string[]> ReadFolderMaterialAsync(ChatContext context)
    {
        if (context.Folder is not { } folder) return [];
        var current = await store.ReadAsync();
        if (current.Workspace != context.Workspace || !current.Folders.Any(f => f.Id == folder.Id))
            throw new InvalidOperationException(LabelExtension.Get("The attached item is unavailable. Check your selection."));
        if (!notesReady) throw new InvalidOperationException(LabelExtension.Get("The notes cache is unavailable."));
        var documents = await notes.ReadAsync(current.Workspace);
        if (library.Workspace != current.Workspace) throw new InvalidOperationException("The active library changed.");
        return ChatFolderMaterial.Entries(current, documents.Notes.Select(n => n.Document), folder.Id).ToArray();
    }

    private async Task OpenChatItemAsync(string scope, string kind, string id)
    {
        if (scope != library.Workspace) throw new InvalidOperationException("Library changed.");
        if (kind == "task") await OpenCalendarTaskAsync(scope, id);
        else
        {
            var saved = await notes.FindAsync(scope, id);
            if (saved is null || saved.Document.IsPurged) throw new InvalidOperationException("Note unavailable.");
            await ChangeSectionAsync(saved.Document.DeletedAt is null ? "notes:all" : "notes:trash", true);
            if (scope != library.Workspace) throw new InvalidOperationException("Library changed.");
            await NotesView.OpenNoteAsync(id);
        }
        if (DocumentViews.Visibility == Visibility.Collapsed) { chatVisible = false; UpdateSidePanelVisibility(); }
    }
}
