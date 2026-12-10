using Takt.Windows.Localization;
using Microsoft.UI.Xaml;
using Takt.Core.Notes;

namespace Takt.Windows.ViewModels;

public sealed record NoteRow
{
    public NoteRow(string id, string title, string preview, string updated, bool pinned, string digest, bool conflict)
    {
        Id = id;
        Title = title;
        Preview = preview;
        Updated = updated;
        Pinned = pinned;
        Digest = digest;
        Conflict = conflict;
    }

    public string Id { get; }
    public string Title { get; }
    public string Preview { get; }
    public string Updated { get; }
    public bool Pinned { get; }
    public string Digest { get; }
    public bool Conflict { get; }
    public Visibility PinVisibility => Pinned ? Visibility.Visible : Visibility.Collapsed;
    public static NoteRow From(StoredNote note) => new(note.Document.Id,
        string.IsNullOrWhiteSpace(note.Document.Title) ? LabelExtension.Get("New note") : note.Document.Title.Trim(),
        new string(note.Document.Text.Replace('\uFFFC', ' ').Replace('\n', ' ').Take(180).ToArray()),
        NoteDocument.Date(note.Document.UpdatedAt).ToLocalTime().ToString("d MMM"), note.Document.Pinned, note.Digest, note.ConflictOf is not null);
}
