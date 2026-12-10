using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Text;
using global::Windows.ApplicationModel.DataTransfer;

namespace Takt.Windows;

public sealed partial class MainWindow
{
    private FrameworkElement? editTarget;

    private async void FileTask_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (!ready) return;
        if (showingNotes) await ChangeSectionAsync("inbox", false);
        await CreateTaskAsync();
    });

    private async void FileNote_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (!ready || !notesReady) return;
        if (!showingNotes || section == "notes:trash") await ChangeSectionAsync("notes:all", true);
        await NotesView.CreateNoteAsync();
    });

    private void Folders_Click(object sender, RoutedEventArgs e) => Navigation.IsPaneOpen = !Navigation.IsPaneOpen;
    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    private void TrackEditFocus(object sender, RoutedEventArgs e)
    {
        for (var node = e.OriginalSource as DependencyObject; node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is MenuBar or MenuFlyoutItem) return;
            if (node is TextBox or RichEditBox)
            {
                editTarget = (FrameworkElement)node;
                return;
            }
        }
        editTarget = null;
    }

    private bool CanEdit(string command)
    {
        if (editTarget?.IsLoaded != true) return false;
        if (editTarget is TextBox t) return command switch
        {
            "Undo" => !t.IsReadOnly && t.CanUndo, "Redo" => !t.IsReadOnly && t.CanRedo,
            "Cut" => !t.IsReadOnly && t.SelectionLength > 0, "Copy" => t.SelectionLength > 0,
            "Paste" => !t.IsReadOnly && t.CanPasteClipboardContent, _ => t.Text.Length > 0
        };
        if (editTarget is RichEditBox r) return command switch
        {
            "Undo" => !r.IsReadOnly && r.Document.CanUndo(), "Redo" => !r.IsReadOnly && r.Document.CanRedo(),
            "Cut" => !r.IsReadOnly && r.Document.Selection.Length > 0, "Copy" => r.Document.Selection.Length > 0,
            "Paste" => !r.IsReadOnly && r.Document.CanPaste(), _ => true
        };
        return false;
    }

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        var command = (string)((MenuFlyoutItem)sender).Tag;
        if (!CanEdit(command)) return;
        editTarget!.Focus(FocusState.Programmatic);
        if (editTarget is TextBox t)
        {
            switch (command)
            {
                case "Undo": t.Undo(); break;
                case "Redo": t.Redo(); break;
                case "Cut": t.CutSelectionToClipboard(); break;
                case "Copy": t.CopySelectionToClipboard(); break;
                case "Paste": t.PasteFromClipboard(); break;
                case "SelectAll": t.SelectAll(); break;
            }
        }
        else if (editTarget is RichEditBox r)
        {
            var doc = r.Document;
            switch (command)
            {
                case "Undo": doc.Undo(); break;
                case "Redo": doc.Redo(); break;
                case "Cut": doc.Selection.Cut(); break;
                case "Copy": doc.Selection.Copy(); break;
                case "Paste": doc.Selection.Paste(0); break;
                case "SelectAll": doc.Selection.SetRange(0, int.MaxValue); break;
            }
        }
    }
}
