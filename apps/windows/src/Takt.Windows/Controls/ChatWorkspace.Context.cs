using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Takt.Core.Assistant;
using Takt.Windows.Localization;

namespace Takt.Windows.Controls;

public sealed partial class ChatWorkspace
{
    private string? selectionScope, selectedKind, selectedId, selectedTitle, currentFolderId;
    private string? attachedId, attachedKind;
    private ChatFolderContext[] folders = [];
    private string? EffectiveFolderId => thread?.FolderPin == "@current" ? currentFolderId : thread?.FolderPin;

    internal void SetSelection(string scope, string? kind, string? id, string? title, string section, ChatFolderContext[] available)
    {
        if (selectionScope != scope || selectedKind != kind || selectedId != id) ClearAttachment();
        (selectionScope, selectedKind, selectedId, selectedTitle) = (scope, kind, id, title);
        folders = available;
        currentFolderId = folders.FirstOrDefault(f => f.Id == section)?.Id;
        RefreshContextButtons();
    }
    private void ClearAttachment() { attachedKind = attachedId = null; }
    private void DocumentContext_Click(object sender, RoutedEventArgs args)
    {
        if (IsBusy || selectionScope != workspace || selectedId is null) return;
        if (attachedId == selectedId) ClearAttachment();
        else (attachedKind, attachedId) = (selectedKind, selectedId);
        RefreshContextButtons();
    }
    private void RefreshContextButtons()
    {
        DocumentContext.Visibility = selectedId is not null && workspace == selectionScope ? Visibility.Visible : Visibility.Collapsed;
        bool included = attachedId is not null;
        string label = LabelExtension.Get(selectedKind == "note" ? "Note" : "Task");
        string document = included && !string.IsNullOrWhiteSpace(selectedTitle) ? selectedTitle : label;
        SetContextCaption(DocumentContext, (included ? "× " : "+ ") + document,
            LabelExtension.Get(included ? "Remove attachment" : "Attach current item") + " · " + (selectedTitle ?? label));
        string? chosen = folders.FirstOrDefault(f => f.Id == EffectiveFolderId)?.Name;
        string folder = chosen ?? LabelExtension.Get(EffectiveFolderId is null ? "Folder" : "Folder unavailable");
        SetContextCaption(FolderContext, (chosen is null ? "+ " : "") + folder + " ▾", folder);
    }
    private static void SetContextCaption(Button button, string text, string hint)
    {
        if (button.Content is not TextBlock caption)
            button.Content = caption = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        caption.Text = text;
        ToolTipService.SetToolTip(button, hint);
        AutomationProperties.SetName(button, hint);
    }
    private void FolderMenu_Opening(object sender, object args)
    {
        FolderMenu.Items.Clear();
        void Add(string label, string? pin)
        {
            var entry = new ToggleMenuFlyoutItem { Text = label, IsChecked = thread?.FolderPin == pin };
            entry.Click += async (_, _) => await Guard(() => RunHistoryAsync(async (_, _) =>
            {
                if (thread is null || selectionScope != workspace) return;
                var before = thread;
                thread = thread with { FolderPin = pin, UpdatedAt = DateTimeOffset.UtcNow };
                try { await SaveThreadAsync(); }
                catch { thread = before; throw; }
            }));
            FolderMenu.Items.Add(entry);
        }
        Add(LabelExtension.Get("No folder"), null);
        if (currentFolderId is not null) Add(LabelExtension.Get("Current folder"), "@current");
        if (folders.Length > 0) FolderMenu.Items.Add(new MenuFlyoutSeparator());
        foreach (var folder in folders) Add(folder.Name, folder.Id);
    }
}
