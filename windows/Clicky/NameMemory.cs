using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace Clicky;

internal sealed record NameMapping(string Scope, string Alias, string Name)
{
    // Only a workspace observed and verified while preparing a DM can supply this value.
    public string? Workspace { get; init; }
}

internal sealed class NameMemory
{
    internal const int Limit = 128;
    private readonly string file;
    private readonly SemaphoreSlim gate = new(1);
    private volatile NameMapping[] entries = [];
    private static readonly byte[] Purpose = "Glide.NameMapping.v1"u8.ToArray();
    private static readonly Lazy<bool> WindowsSqlite = new(() =>
    {
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
        return true;
    });

    public NameMemory() : this(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "Clicky", "names.db")) { }

    internal NameMemory(string file) => this.file = Path.GetFullPath(file);

    internal NameMapping[] Entries => (NameMapping[])entries.Clone();
    internal NameMapping[] ForWorkspace(string? workspace) => Array.FindAll(entries, item =>
        item.Workspace == null || string.Equals(item.Workspace, workspace, StringComparison.OrdinalIgnoreCase));
    internal Task LoadAsync() => UpdateAsync(Change.Load);
    internal Task SaveAsync(NameMapping mapping) => UpdateAsync(Change.Save, [mapping]);
    internal Task AddNewAsync(NameMapping[] items) => UpdateAsync(Change.AddNew, (NameMapping[])items.Clone());
    internal Task RemoveAsync(NameMapping mapping) => UpdateAsync(Change.Remove, [mapping]);
    internal Task ClearAsync() => UpdateAsync(Change.Clear);

    private enum Change { Load, Save, AddNew, Remove, Clear }

    internal static bool SameAlias(NameMapping existing, NameMapping candidate) =>
        existing.Scope == candidate.Scope && string.Equals(existing.Workspace, candidate.Workspace, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.Alias, candidate.Alias, StringComparison.OrdinalIgnoreCase);

    internal static bool Valid(NameMapping? mapping) =>
        ValidStored(mapping) && (mapping!.Scope != "Mattermost" || MattermostRequest.ValidRecipient(mapping.Name));

    private static bool ValidStored(NameMapping? mapping) =>
        mapping?.Scope is "app" or "Mattermost" or "contact" && ValidText(mapping.Alias) && ValidText(mapping.Name) &&
        (mapping.Scope != "contact" || SpeechTerms.Allowed(mapping.Name)) &&
        (mapping.Workspace == null || (mapping.Scope == "Mattermost" && mapping.Workspace.Length <= 325 &&
            WindowContext.DirectMessage(mapping.Workspace + "/messages/@test")));

    private static bool ValidText(string text)
    {
        if (text is not { Length: > 0 and <= 80 } || text.Trim() != text ||
            text.StartsWith("www.", StringComparison.OrdinalIgnoreCase) || !text.Any(char.IsLetterOrDigit))
            return false;
        if (text[0] == '@') text = text[1..];
        return text.All(character => char.IsLetterOrDigit(character) ||
            " ._+-’'()".Contains(character) || char.GetUnicodeCategory(character) == System.Globalization.UnicodeCategory.NonSpacingMark);
    }

    private async Task UpdateAsync(Change change, NameMapping[]? items = null)
    {
        if (items is { Length: 0 }) return;
        if (items is { Length: > Limit }) throw new InvalidOperationException("The limit is 128 saved names.");
        if (items != null && change != Change.Remove && items.Any(mapping => !Valid(mapping)))
            throw new InvalidOperationException("Use a short name without links or file paths.");

        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // SQLite and DPAPI are synchronous. Never run either on the command bar thread.
            entries = await Task.Run(() => Apply(change, items ?? [])).ConfigureAwait(false);
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException
            or CryptographicException or JsonException or InvalidDataException or TypeInitializationException
            or DllNotFoundException or EntryPointNotFoundException)
        {
            entries = [];
            throw new InvalidOperationException("Glide couldn’t access your saved names on this PC.", error);
        }
        finally { gate.Release(); }
    }

    private NameMapping[] Apply(Change change, NameMapping[] items)
    {
        if (change is not (Change.Save or Change.AddNew) && !File.Exists(file)) return [];
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        _ = WindowsSqlite.Value;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, Pooling = false, DefaultTimeout = 2
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA trusted_schema = OFF;
            PRAGMA secure_delete = ON;
            CREATE TABLE IF NOT EXISTS names (
                id INTEGER PRIMARY KEY,
                payload BLOB NOT NULL CHECK(length(payload) BETWEEN 1 AND 4096)
            );
            """;
        command.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction();
        command.Transaction = transaction;
        // A clear must still work if a previous Windows profile protected a row.
        var rows = change == Change.Clear ? [] : Read(command);
        if (change == Change.Clear)
        {
            command.CommandText = "DELETE FROM names";
            command.ExecuteNonQuery();
        }
        foreach (var mapping in items)
        {
            command.Parameters.Clear();
            int index = rows.FindIndex(row => SameAlias(row.Mapping, mapping));
            if (change == Change.AddNew && index >= 0)
            {
                if (string.Equals(rows[index].Mapping.Name, mapping.Name, StringComparison.OrdinalIgnoreCase)) continue;
                throw new InvalidOperationException("A saved name changed. Check the preview again before importing.");
            }
            if (change is Change.Save or Change.AddNew)
            {
                if (index < 0 && rows.Count >= Limit)
                    throw new InvalidOperationException("Remove a saved name before adding another. The limit is 128.");
                byte[] payload = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(mapping),
                    Purpose, DataProtectionScope.CurrentUser);
                command.CommandText = index < 0 ? "INSERT INTO names(payload) VALUES ($payload)" :
                    "UPDATE names SET payload = $payload WHERE id = $id";
                if (index >= 0) command.Parameters.AddWithValue("$id", rows[index].Id);
                command.Parameters.AddWithValue("$payload", payload);
                command.ExecuteNonQuery();
                if (index >= 0) rows[index] = (rows[index].Id, mapping);
                else rows.Insert(0, (0, mapping));
            }
            else if (index >= 0 && rows[index].Mapping == mapping)
            {
                command.CommandText = "DELETE FROM names WHERE id = $id";
                command.Parameters.AddWithValue("$id", rows[index].Id);
                command.ExecuteNonQuery();
                rows.RemoveAt(index);
            }
        }
        transaction.Commit();
        return rows.Select(row => row.Mapping).ToArray();
    }

    private static List<(long Id, NameMapping Mapping)> Read(SqliteCommand command)
    {
        var rows = new List<(long Id, NameMapping Mapping)>();
        command.CommandText = "SELECT id, CASE WHEN length(payload) <= 4096 THEN payload END FROM names ORDER BY id DESC LIMIT 129";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (rows.Count >= Limit || reader[1] is not byte[] payload) throw new InvalidDataException();
            byte[] bytes = ProtectedData.Unprotect(payload, Purpose, DataProtectionScope.CurrentUser);
            var mapping = JsonSerializer.Deserialize<NameMapping>(bytes);
            if (!ValidStored(mapping)) throw new InvalidDataException();
            rows.Add((reader.GetInt64(0), mapping!));
        }
        return rows;
    }
}
