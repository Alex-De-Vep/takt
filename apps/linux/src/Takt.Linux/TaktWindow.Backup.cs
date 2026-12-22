using System.Text;
using System.Text.Json;
using Takt.Core.Models;
using Takt.Core.Notes;
using Takt.Core.Storage;

internal sealed partial class TaktWindow
{
    private const int MaxTaskBackupBytes = 32 * 1024 * 1024;
    private static readonly UTF8Encoding TaskBackupEncoding = new(false, true);
    private bool taskBackupInProgress;

    private async Task RunBackupAsync(bool importing, bool forNotes = false)
    {
        if (taskBackupInProgress) return;
        taskBackupInProgress = true;
        string kind = forNotes ? "заметки" : "задачи";
        string errorTitle = importing ? $"Не удалось импортировать {kind}" : $"Не удалось экспортировать {kind}";
        try
        {
            string genitive = forNotes ? "заметок" : "задач";
            using var dialog = Gtk.FileChooserNative.New(importing ? $"Импорт {genitive} из JSON" : $"Экспорт {genitive} в JSON",
                window, importing ? Gtk.FileChooserAction.Open : Gtk.FileChooserAction.Save,
                importing ? "Открыть" : "Сохранить", "Отмена");
            dialog.SetModal(true);
            using var filter = Gtk.FileFilter.New();
            filter.SetName($"Резервные копии {genitive} Takt (*.json)");
            filter.AddSuffix("json");
            dialog.AddFilter(filter);
            dialog.SetFilter(filter);
            if (!importing)
                dialog.SetCurrentName($"Takt-{(forNotes ? "Notes" : "Tasks")}-{LocalDate:yyyy-MM-dd}.json");

            var result = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.OnResponse += (_, response) => result.TrySetResult(response.ResponseId);
            dialog.Show();
            if (await result.Task != (int)Gtk.ResponseType.Accept) return;
            var file = dialog.GetFile() ?? throw new IOException("Диалог не вернул выбранный файл.");
            string path = file.GetPath() ?? throw new IOException("Выберите файл на этом устройстве.");

            if (importing)
            {
                if (file.QueryFileType(Gio.FileQueryInfoFlags.None, null) != Gio.FileType.Regular)
                    throw new IOException("Выберите обычный файл JSON.");
                var destination = library;
                string message;
                if (forNotes)
                {
                    if (!notesAvailable) throw new InvalidOperationException("Хранилище заметок недоступно.");
                    string json = await ReadBackupTextAsync(path, NoteBackup.MaxBytes);
                    var documents = await Task.Run(() => NoteBackup.Import(json, destination));
                    if (library.Workspace != destination.Workspace || !SaveDraft()) return;
                    await Task.Run(() => noteStore.ImportAsync(destination.Workspace, documents));
                    ReloadNotes();
                    message = documents.Count == 0 ? "В файле нет доступных заметок." : "Заметки из файла добавлены как отдельные копии.";
                }
                else
                {
                    var edits = await ReadTaskBackupEditsAsync(path, destination);
                    if (library.Workspace != destination.Workspace || !SaveDraft()) return;
                    Apply(edits);
                    message = edits.Count == 0 ? "В файле нет задач или папок." :
                        "Задачи, папки и подзадачи из файла добавлены как отдельные копии.";
                }
                Refresh();
                ShowTaskBackupMessage("Импорт завершён", message);
            }
            else
            {
                if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Укажите имя файла с расширением .json.");
                if (!SaveDraft()) return;
                var snapshot = library;
                var noteSnapshot = notesState;
                string json = await Task.Run(() => forNotes ? NoteBackup.Export(noteSnapshot) : TaskBackup.Export(snapshot));
                await WriteBackupAsync(path, json, forNotes ? NoteBackup.MaxBytes : MaxTaskBackupBytes);
                ShowTaskBackupMessage("Экспорт завершён", $"Файл сохранён под именем «{Path.GetFileName(path)}».");
            }
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException)
        {
            Console.Error.WriteLine(error.Message);
            ShowTaskBackupMessage(errorTitle, "Выберите корректную резервную копию Takt в формате JSON (UTF-8).");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            ShowTaskBackupMessage(errorTitle, error.Message);
        }
        finally
        {
            taskBackupInProgress = false;
        }
    }

    private static async Task<List<Edit>> ReadTaskBackupEditsAsync(string path, Library destination)
    {
        string json = await ReadBackupTextAsync(path, MaxTaskBackupBytes);
        return await Task.Run(() => TaskBackup.Import(json, destination));
    }

    private static async Task<string> ReadBackupTextAsync(string path, int maxBytes)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        long size = stream.Length;
        if (size > maxBytes)
            throw new InvalidDataException($"Резервная копия превышает {maxBytes / 1024 / 1024} МиБ.");

        var bytes = new byte[(int)size];
        await stream.ReadExactlyAsync(bytes);
        if (stream.ReadByte() != -1)
            throw new IOException("Файл изменился во время чтения. Повторите импорт.");

        int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        return TaskBackupEncoding.GetString(bytes, start, bytes.Length - start);
    }

    private static async Task WriteBackupAsync(string path, string json, int maxBytes)
    {
        if (TaskBackupEncoding.GetByteCount(json) > maxBytes)
            throw new InvalidDataException($"Резервная копия превышает {maxBytes / 1024 / 1024} МиБ.");

        string temporary = Path.Combine(Path.GetDirectoryName(path)!, $".takt-{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Options = FileOptions.Asynchronous
        };
        if (OperatingSystem.IsLinux())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        var stream = new FileStream(temporary, options);
        try
        {
            await using (stream)
            await using (var writer = new StreamWriter(stream, TaskBackupEncoding))
            {
                await writer.WriteAsync(json);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { Console.Error.WriteLine(error.Message); }
            throw;
        }
    }

    internal static async Task CheckTaskBackupAsync()
    {
        var directory = Directory.CreateTempSubdirectory("takt-task-backup-");
        try
        {
            using var store = new PlannerStore(Path.Combine(directory.FullName, "tasks.sqlite3"), pooling: false);
            await store.InitializeAsync();
            var folder = TaskRules.CreateFolder("Папка резервной копии", 0);
            var task = TaskRules.CreateTask("Задача из копии ✨", folder.Id);
            var deadline = Deadline.FromLocal(new DateOnly(2030, 4, 9), null, TimeZoneInfo.Utc);
            task.Fields!["deadline"] = Wire.Value(deadline);
            task.Fields["focusDay"] = Wire.Value("9999-12-31");
            var item = TaskRules.CreateItem(task.Id, "Подзадача", 0);
            await store.EditAsync("local", [folder, task, item], 0);

            var original = await store.ReadAsync();
            string path = Path.Combine(directory.FullName, "tasks.json");
            await WriteBackupAsync(path, TaskBackup.Export(original), MaxTaskBackupBytes);
            var edits = await ReadTaskBackupEditsAsync(path, original);
            await store.EditAsync(original.Workspace, edits, 0);

            var imported = await store.ReadAsync();
            var copy = imported.Tasks.Single(candidate => candidate.Id != task.Id);
            var copiedFolder = imported.Folders.Single(candidate => candidate.Id != folder.Id);
            var copiedItem = imported.Items(copy.Id).Single();
            if (imported.Tasks.Single(candidate => candidate.Id == task.Id).Text("title") != original.Tasks.Single().Text("title") ||
                copy.Text("title") != original.Tasks.Single().Text("title") ||
                imported.Location(copy) != copiedFolder.Id || copiedFolder.Text("name") != original.Folders.Single().Text("name") ||
                copiedItem.Id == item.Id || copiedItem.Text("title") != original.Items(task.Id).Single().Text("title"))
                throw new InvalidDataException("Task backup did not preserve the folder and checklist when importing copies.");
            if (copy.Deadline != deadline || copy.Text("focusDay") != "9999-12-31")
                throw new InvalidDataException("Task backup did not preserve the date-only deadline and Today star on the copied task.");

            await File.WriteAllTextAsync(path, "{ malformed JSON }");
            try
            {
                await ReadTaskBackupEditsAsync(path, imported);
                throw new InvalidDataException("Malformed task backup was accepted.");
            }
            catch (JsonException) { }
            if ((await store.ReadAsync()).Live.Count() != imported.Live.Count())
                throw new InvalidDataException("Malformed task backup changed the library.");

            Console.WriteLine("Task backup preserved the folder, checklist, date-only deadline and Today star and rejected malformed JSON.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private void ShowTaskBackupMessage(string title, string message)
    {
        var dialog = Adw.MessageDialog.New(window, title, message);
        dialog.AddResponse("close", "Закрыть");
        dialog.SetDefaultResponse("close");
        dialog.SetCloseResponse("close");
        dialog.Present();
    }
}
