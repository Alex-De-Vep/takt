using System.Text;
using Takt.Core.Notes;
using System.Text.RegularExpressions;

internal sealed class NoteRichEditor
{
    private const char ImageMarker = '\uFFFC';
    private enum Style { Bold, Italic, Underline, Size, Link, Image }

    private readonly Dictionary<(Style Style, string Value), Gtk.TextTag> tags = [];
    private readonly Gtk.Box toolbar = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
    public Gtk.TextView View { get; } = Gtk.TextView.New();
    public event Action? Changed;
    private Gtk.TextBuffer Buffer => View.GetBuffer();
    private int documentGeneration;

    public NoteRichEditor()
    {
        View.WrapMode = Gtk.WrapMode.WordChar;
        View.SetLeftMargin(6);
        View.SetRightMargin(6);
        View.SetTopMargin(8);
        View.SetBottomMargin(8);
        View.AddCssClass("takt-note-body");
        Buffer.OnChanged += (_, _) => Changed?.Invoke();
        var keys = Gtk.EventControllerKey.New();
        keys.OnKeyPressed += (_, e) => e.Keyval is Gdk.Constants.KEY_Return or Gdk.Constants.KEY_KP_Enter &&
            (e.State & (Gdk.ModifierType.ShiftMask | Gdk.ModifierType.ControlMask | Gdk.ModifierType.AltMask)) == 0 &&
            ContinueList();
        View.AddController(keys);
        var click = Gtk.GestureClick.New();
        click.Button = 1;
        click.PropagationPhase = Gtk.PropagationPhase.Capture;
        click.OnPressed += (_, e) =>
        {
            if (!View.Editable) return;
            View.WindowToBufferCoords(Gtk.TextWindowType.Widget, (int)e.X, (int)e.Y, out int x, out int y);
            if (View.GetIterAtLocation(out var iter, x, y) && ToggleCheckbox(iter))
                click.SetState(Gtk.EventSequenceState.Claimed);
        };
        View.AddController(click);
    }

    public Gtk.Widget CreateToolbar(Gtk.Window window)
    {
        var format = Gtk.Box.New(Gtk.Orientation.Horizontal, 2);
        Add(format, null, "H", "Заголовок", () => FormatSize(24));
        Add(format, null, "Aa", "Обычный текст", () => FormatSize(null));
        Add(format, "format-text-bold-symbolic", "", "Жирный", () => ToggleStyle(Style.Bold));
        Add(format, "format-text-italic-symbolic", "", "Курсив", () => ToggleStyle(Style.Italic));
        Add(format, "format-text-underline-symbolic", "", "Подчёркнутый", () => ToggleStyle(Style.Underline));
        toolbar.Append(format);
        var insert = Gtk.Box.New(Gtk.Orientation.Horizontal, 2);
        Add(insert, "view-list-symbolic", "", "Маркированный список", () => PrefixLines(_ => "• "));
        Add(insert, null, "1.", "Нумерованный список", () => PrefixLines(index => $"{index + 1}. "));
        Add(insert, "emblem-ok-symbolic", "", "Чек-лист", () => PrefixLines(_ => "☐ "));
        Add(insert, "insert-link-symbolic", "", "Добавить ссылку", () => EditLink(window));
        Add(insert, "insert-image-symbolic", "", "Добавить изображение", () => ChooseImage(window));
        toolbar.Append(insert);
        return toolbar;
    }

    private static void Add(Gtk.Box row, string? icon, string label, string hint, Action action)
    {
        var button = icon is null ? Gtk.Button.NewWithLabel(label) : Gtk.Button.NewFromIconName(icon);
        button.AddCssClass("flat");
        button.TooltipText = hint;
        button.OnClicked += (_, _) => action();
        row.Append(button);
    }

    public void SetEditable(bool editable)
    {
        if (!editable && View.Editable) documentGeneration++;
        View.Editable = editable;
        toolbar.Sensitive = editable;
    }

    public void Load(string text, SharedNoteText style)
    {
        documentGeneration++;
        var buffer = Buffer;
        buffer.BeginIrreversibleAction();
        try
        {
            foreach (var tag in tags.Values)
            {
                buffer.GetTagTable().Remove(tag);
                tag.Dispose();
            }
            tags.Clear();
            buffer.SetText(text, -1);
            int previousIndex = 0;
            int offset = 0;
            foreach (var span in style.Spans)
            {
                offset += CharacterCount(text.AsSpan(previousIndex, span.Start - previousIndex));
                int endOffset = offset + CharacterCount(text.AsSpan(span.Start, span.End - span.Start));
                if (span.Image is { } image)
                {
                    try
                    {
                        using var texture = PreviewTexture(Convert.FromBase64String(image));
                        buffer.Delete(At(offset), At(endOffset));
                        buffer.InsertPaintable(At(offset), texture);
                    }
                    catch (GLib.GException error) { Console.Error.WriteLine(error.Message); }
                    buffer.ApplyTag(Tag(Style.Image, image), At(offset), At(endOffset));
                }
                if (span.Bold == true) buffer.ApplyTag(Tag(Style.Bold), At(offset), At(endOffset));
                if (span.Italic == true) buffer.ApplyTag(Tag(Style.Italic), At(offset), At(endOffset));
                if (span.Underline == true) buffer.ApplyTag(Tag(Style.Underline), At(offset), At(endOffset));
                if (span.Size is { } size) buffer.ApplyTag(Tag(Style.Size, size.ToString(System.Globalization.CultureInfo.InvariantCulture)), At(offset), At(endOffset));
                if (span.Link is { } link) buffer.ApplyTag(Tag(Style.Link, link), At(offset), At(endOffset));
                offset = endOffset;
                previousIndex = span.End;
            }
            buffer.PlaceCursor(At(0));
        }
        finally { buffer.EndIrreversibleAction(); }
    }

    public (string Text, SharedNoteText Format) Read()
    {
        var buffer = Buffer;
        buffer.GetBounds(out var start, out var end);
        string text = buffer.GetSlice(start, end, true);
        List<NoteSpan> spans = [];
        int index = 0;
        while (index < text.Length)
        {
            var next = start.Copy();
            next.ForwardToTagToggle(null!);
            if (next.GetOffset() <= start.GetOffset()) next = end;
            string segment = buffer.GetSlice(start, next, true);
            var style = new NoteSpan(index, index + segment.Length);
            string? image = null;
            foreach (var (key, tag) in tags)
            {
                if (!start.HasTag(tag)) continue;
                style = key.Style switch
                {
                    Style.Bold => style with { Bold = true },
                    Style.Italic => style with { Italic = true },
                    Style.Underline => style with { Underline = true },
                    Style.Size => style with { Size = int.Parse(key.Value, System.Globalization.CultureInfo.InvariantCulture) },
                    Style.Link => style with { Link = key.Value },
                    _ => style
                };
                if (key.Style == Style.Image) image = key.Value;
            }
            int cursor = 0;
            while (segment.IndexOf(ImageMarker, cursor) is int marker && marker >= 0)
            {
                Append(style with { Start = index + cursor, End = index + marker });
                if (image is null) throw new InvalidDataException("В заметке есть изображение, которое не удалось сохранить.");
                Append(style with { Start = index + marker, End = index + marker + 1, Image = image });
                cursor = marker + 1;
            }
            Append(style with { Start = index + cursor });
            index += segment.Length;
            start = next;
        }
        return NoteText.NormalizeNewlines(text, new SharedNoteText(SharedNoteText.CurrentVersion, spans));

        void Append(NoteSpan span)
        {
            if (span.End <= span.Start || !span.Styled) return;
            if (span.Image is null && spans.Count != 0 && spans[^1] == (span with { Start = spans[^1].Start, End = span.Start }))
                spans[^1] = spans[^1] with { End = span.End };
            else spans.Add(span);
        }
    }

    private static int CharacterCount(ReadOnlySpan<char> text)
    {
        int count = 0;
        foreach (var _ in text.EnumerateRunes()) count++;
        return count;
    }

    private Gtk.TextIter At(int offset)
    {
        Buffer.GetIterAtOffset(out var iter, offset);
        return iter;
    }

    private Gtk.TextTag Tag(Style style, string value = "")
    {
        if (tags.TryGetValue((style, value), out var tag)) return tag;
        tag = Gtk.TextTag.New(null!);
        switch (style)
        {
            case Style.Bold: tag.Weight = (int)Pango.Weight.Bold; break;
            case Style.Italic: tag.Style = Pango.Style.Italic; break;
            case Style.Underline: case Style.Link: tag.Underline = Pango.Underline.Single; break;
            case Style.Size: tag.SizePoints = double.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
        }
        Buffer.GetTagTable().Add(tag);
        tags.Add((style, value), tag);
        return tag;
    }

    private void ToggleStyle(Style style)
    {
        if (!Buffer.GetSelectionBounds(out var start, out var end)) return;
        var tag = Tag(style);
        var toggle = start.Copy();
        bool entireSelection = start.HasTag(tag) &&
            (!toggle.ForwardToTagToggle(tag) || toggle.GetOffset() >= end.GetOffset());
        if (entireSelection) Buffer.RemoveTag(tag, start, end);
        else Buffer.ApplyTag(tag, start, end);
        Changed?.Invoke();
        View.GrabFocus();
    }

    private void FormatSize(int? size)
    {
        var (start, end) = SelectionOrLine();
        RemoveStyle(Style.Size, start, end);
        RemoveStyle(Style.Bold, start, end);
        if (size is { } points) Buffer.ApplyTag(Tag(Style.Size, points.ToString(System.Globalization.CultureInfo.InvariantCulture)), start, end);
        Changed?.Invoke();
        View.GrabFocus();
    }

    private (Gtk.TextIter Start, Gtk.TextIter End) SelectionOrLine()
    {
        if (Buffer.GetSelectionBounds(out var start, out var end)) return (start, end);
        Buffer.GetIterAtMark(out var cursor, Buffer.GetInsert());
        Buffer.GetIterAtLine(out start, cursor.GetLine());
        end = cursor.Copy();
        if (!end.EndsLine()) end.ForwardToLineEnd();
        return (start, end);
    }

    private void RemoveStyle(Style style, Gtk.TextIter start, Gtk.TextIter end)
    {
        foreach (var (key, tag) in tags)
            if (key.Style == style) Buffer.RemoveTag(tag, start, end);
    }

    private void PrefixLines(Func<int, string> prefix)
    {
        var (first, last) = SelectionOrLine();
        int start = first.GetLine();
        int end = last.GetLine();
        if (end > start && last.GetLineOffset() == 0) end--;
        Buffer.BeginUserAction();
        try
        {
            for (int line = end; line >= start; line--)
            {
                Buffer.GetIterAtLine(out var position, line);
                var lineEnd = position.Copy();
                if (!lineEnd.EndsLine()) lineEnd.ForwardToLineEnd();
                string text = Buffer.GetText(position, lineEnd, true);
                string marker = prefix(line - start);
                if (text.StartsWith(marker, StringComparison.Ordinal))
                {
                    var markerEnd = position.Copy();
                    markerEnd.ForwardChars(CharacterCount(marker));
                    Buffer.Delete(position, markerEnd);
                }
                else Buffer.Insert(position, marker, -1);
            }
        }
        finally { Buffer.EndUserAction(); }
        View.GrabFocus();
    }

    private bool ContinueList()
    {
        if (!View.Editable || Buffer.GetHasSelection()) return false;
        Buffer.GetIterAtMark(out var cursor, Buffer.GetInsert());
        if (!cursor.EndsLine()) return false;
        Buffer.GetIterAtLine(out var start, cursor.GetLine());
        string line = Buffer.GetText(start, cursor, true);
        string? prefix = null;
        string? next = null;
        if (line.StartsWith("• ", StringComparison.Ordinal)) prefix = next = "• ";
        else if (line.StartsWith("☐ ", StringComparison.Ordinal) || line.StartsWith("☑ ", StringComparison.Ordinal))
        {
            prefix = line[..2];
            next = "☐ ";
        }
        else
        {
            var number = Regex.Match(line, @"^([0-9]{1,8})\. ");
            if (number.Success)
            {
                prefix = number.Value;
                next = $"{int.Parse(number.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) + 1}. ";
            }
        }
        if (prefix is null) return false;
        if (string.IsNullOrWhiteSpace(line[prefix.Length..])) Buffer.Delete(start, cursor);
        else Buffer.InsertAtCursor("\n" + next, -1);
        return true;
    }

    private bool ToggleCheckbox(Gtk.TextIter start)
    {
        uint character = start.GetChar();
        if (!start.StartsLine() || character is not ('☐' or '☑')) return false;
        int offset = start.GetOffset();
        var end = start.Copy();
        if (!end.ForwardChar() || end.GetChar() != ' ') return false;
        Buffer.BeginUserAction();
        try
        {
            Buffer.Delete(start, end);
            Buffer.Insert(At(offset), character == '☐' ? "☑" : "☐", -1);
        }
        finally { Buffer.EndUserAction(); }
        View.GrabFocus();
        return true;
    }

    private void EditLink(Gtk.Window window)
    {
        var buffer = Buffer;
        if (!buffer.GetSelectionBounds(out var start, out var end))
        {
            buffer.GetIterAtMark(out start, buffer.GetInsert());
            end = start.Copy();
        }
        int first = start.GetOffset();
        int last = end.GetOffset();
        int generation = documentGeneration;
        string? existing = tags.FirstOrDefault(x => x.Key.Style == Style.Link && start.HasTag(x.Value)).Key.Value;
        var dialog = Adw.MessageDialog.New(window, "Ссылка", "Введите адрес HTTPS, HTTP или mailto.");
        dialog.Modal = true;
        var entry = Gtk.Entry.New();
        entry.PlaceholderText = "https://";
        if (existing is not null) entry.SetText(existing);
        dialog.ExtraChild = entry;
        dialog.AddResponse("cancel", "Отмена");
        if (existing is not null) dialog.AddResponse("open", "Открыть ссылку");
        dialog.AddResponse("save", "Сохранить");
        dialog.SetDefaultResponse("save");
        dialog.SetCloseResponse("cancel");
        dialog.SetResponseEnabled("save", existing is not null);
        entry.OnChanged += (_, _) => dialog.SetResponseEnabled("save", SharedNoteText.ValidLink(entry.GetText().Trim()));
        dialog.OnResponse += (_, e) =>
        {
            if (generation != documentGeneration) return;
            if (e.Response == "open" && existing is not null)
            {
                try { Gio.Functions.AppInfoLaunchDefaultForUri(existing, null); }
                catch (Exception error) { ShowImageError(window, "Не удалось открыть ссылку", error); }
                return;
            }
            if (e.Response != "save") return;
            string link = entry.GetText().Trim();
            if (!SharedNoteText.ValidLink(link)) return;
            int stop = last;
            if (first == stop)
            {
                buffer.Insert(At(first), link, -1);
                stop += CharacterCount(link);
            }
            RemoveStyle(Style.Link, At(first), At(stop));
            buffer.ApplyTag(Tag(Style.Link, link), At(first), At(stop));
            Changed?.Invoke();
        };
        dialog.Present();
        entry.GrabFocus();
    }

    private void ChooseImage(Gtk.Window window)
    {
        int generation = documentGeneration;
        var dialog = Gtk.FileChooserNative.New("Добавить изображение", window, Gtk.FileChooserAction.Open, "Открыть", "Отмена");
        var filter = Gtk.FileFilter.New();
        filter.SetName("Изображения");
        filter.AddPixbufFormats();
        dialog.AddFilter(filter);
        dialog.SetModal(true);
        dialog.OnResponse += async (_, e) =>
        {
            try
            {
                if (e.ResponseId != (int)Gtk.ResponseType.Accept || dialog.GetFile() is not { } file) return;
                if (file.GetPath() is not { } path || file.QueryFileType(Gio.FileQueryInfoFlags.None, null) != Gio.FileType.Regular)
                    throw new InvalidDataException("Выберите локальный файл изображения.");
                await using var input = File.OpenRead(path);
                if (input.Length > NoteCodec.MaxBytes) throw new InvalidDataException("Размер файла превышает 8 МиБ.");
                var bytes = new byte[(int)input.Length];
                await input.ReadExactlyAsync(bytes);
                if (generation == documentGeneration && View.Editable) InsertImage(PrepareImage(bytes));
            }
            catch (Exception error) { ShowImageError(window, "Не удалось добавить изображение", error); }
            finally { dialog.Dispose(); }
        };
        dialog.Show();
    }

    internal void InsertImage(byte[] bytes)
    {
        using var texture = PreviewTexture(bytes);
        var buffer = Buffer;
        buffer.GetIterAtMark(out var cursor, buffer.GetInsert());
        int offset = cursor.GetOffset();
        buffer.InsertPaintable(cursor, texture);
        buffer.ApplyTag(Tag(Style.Image, Convert.ToBase64String(bytes)), At(offset), At(offset + 1));
        buffer.PlaceCursor(At(offset + 1));
        Changed?.Invoke();
    }

    private static Gdk.Texture PreviewTexture(byte[] bytes)
    {
        var (width, height) = SharedNoteText.ValidatePng(bytes);
        int limit = Math.Min(240, Math.Max(width, height));
        return ReadImage(bytes, limit);
    }

    internal static byte[] PrepareImage(byte[] bytes)
    {
        try
        {
            SharedNoteText.ValidatePng(bytes);
            return bytes;
        }
        catch (InvalidDataException)
        {
            using var texture = ReadImage(bytes, 560);
            using var png = texture.SaveToPngBytes();
            byte[] normalized = png.GetRegionSpan<byte>(0, png.GetSize()).ToArray();
            SharedNoteText.ValidatePng(normalized);
            return normalized;
        }
    }

    private static Gdk.Texture ReadImage(byte[] bytes, int limit)
    {
        using var data = GLib.Bytes.New(bytes);
        using var input = Gio.MemoryInputStream.NewFromBytes(data);
        using var pixbuf = GdkPixbuf.Pixbuf.NewFromStreamAtScale(input, limit, limit, true, null)
            ?? throw new InvalidDataException("Не удалось прочитать изображение PNG.");
        return Gdk.Texture.NewForPixbuf(pixbuf);
    }

    private static void ShowImageError(Gtk.Window window, string title, Exception error)
    {
        var dialog = Adw.MessageDialog.New(window, title, error.Message);
        dialog.Modal = true;
        dialog.AddResponse("close", "Закрыть");
        dialog.SetCloseResponse("close");
        dialog.Present();
    }
}
