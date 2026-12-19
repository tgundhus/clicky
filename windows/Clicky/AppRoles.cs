using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Clicky;

// A role names the kind of app the user means. The default comes from Windows associations and
// is only ever a catalog display name. Nothing here launches a path read from the registry.
internal static class AppRoles
{
    // Apps entries are display names or packaged AppUserModelIDs, so the prompt shows the local name.
    internal sealed record Role(string Id, string Label, string Description, string[] Aliases, string[] Apps,
        string? Protocol = null, string? Extension = null, string? Builtin = null);

    internal static readonly Role[] All =
    [
        new("browser", "browser", "web browser, internet, websites, surfing the web",
            ["browser", "web browser", "internet", "internett", "nettleser", "nettleseren"],
            ["Microsoft Edge", "Google Chrome", "Chrome", "Firefox", "Brave", "Opera", "Vivaldi", "Arc"], Protocol: "https"),
        new("mail", "mail", "email, inbox, mail app",
            ["mail", "email", "e-mail", "e-post", "epost", "mailen", "eposten"],
            ["Outlook", "Outlook (new)", "Outlook (classic)", "Microsoft.OutlookForWindows_8wekyb3d8bbwe!Microsoft.OutlookforWindows",
                "Mail", "Thunderbird"], Protocol: "mailto"),
        new("calendar", "calendar", "calendar, schedule, agenda, appointments",
            ["calendar", "kalender", "kalenderen"],
            ["Outlook", "Outlook (new)", "Outlook (classic)", "Microsoft.OutlookForWindows_8wekyb3d8bbwe!Microsoft.OutlookforWindows",
                "Calendar"]),
        new("music", "music player", "music player, songs, tunes, audio, playlists",
            ["music", "musikk", "musikken", "music player", "musikkspiller", "musikkspilleren"],
            ["SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify", "Spotify", "Apple Music",
                "Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic", "Media Player", "iTunes"]),
        new("video", "video player", "video player, movies, films, watching clips",
            ["video", "videos", "videoer", "video player", "videospiller", "film", "filmer"],
            ["Media Player", "VLC media player", "Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic"], Extension: ".mp4"),
        new("photos", "photo app", "photos, pictures, images, gallery",
            ["photos", "photo", "pictures", "bilder", "bildene"],
            ["Photos", "Microsoft.Windows.Photos_8wekyb3d8bbwe!App", "Microsoft.OneDrive.Photos_8wekyb3d8bbwe!OneDrive.App"], Extension: ".jpg"),
        new("files", "file manager", "file manager, folders, my documents folder",
            ["files", "file explorer", "explorer", "filer", "filene", "filutforsker", "filutforskeren"],
            ["File Explorer"], Builtin: "file explorer"),
        new("notes", "notes app", "notes, note taking, jotting things down",
            ["notes", "note", "notater", "notatene", "notatbok"],
            ["OneNote", "Sticky Notes", "Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe!App", "Obsidian", "Notion"]),
        new("text_editor", "text editor", "plain text editor, notepad",
            ["text editor", "notepad", "teksteditor", "tekstredigerer", "notisblokk", "notisblokken"],
            ["Notepad"], Builtin: "notepad"),
        new("calculator", "calculator", "calculator, arithmetic, math",
            ["calculator", "calc", "kalkulator", "kalkulatoren", "regnemaskin", "regnemaskinen"],
            ["Calculator"], Builtin: "calculator"),
        new("documents", "document editor", "word processor, writing documents and letters",
            ["documents", "document", "dokumenter", "dokumentet", "word processor", "tekstbehandler"],
            ["Word"]),
        new("spreadsheets", "spreadsheet app", "spreadsheet program, tables, budgets",
            ["spreadsheets", "spreadsheet", "regneark", "regnearket", "sheets"],
            ["Excel"]),
        new("presentations", "presentation app", "presentation slides, slideshow",
            ["presentations", "presentation", "presentasjon", "presentasjonen", "slides", "slideshow", "lysbilder"],
            ["PowerPoint"]),
        new("chat", "chat app", "chat app, instant messages, messaging",
            ["chat", "chats", "chatten", "messages", "meldinger"],
            ["Microsoft Teams", "MSTeams_8wekyb3d8bbwe!MSTeams", "Slack", "com.tinyspeck.slackdesktop_8yrtsj140pw4g!Slack",
                "Mattermost", "Discord", "WhatsApp"]),
        new("meetings", "meeting app", "video meetings, video calls, conferencing",
            ["meetings", "meeting", "møte", "møter", "møtet", "videomøte", "videomøter"],
            ["Microsoft Teams", "MSTeams_8wekyb3d8bbwe!MSTeams", "Zoom", "Zoom Workplace"]),
        new("code_editor", "code editor", "code editor, programming, writing code, IDE",
            ["code editor", "code", "ide", "kodeeditor", "koderedigerer"],
            ["Visual Studio Code", "Cursor", "Visual Studio 2022"]),
        new("pdf_reader", "pdf reader", "PDF reader, PDF viewer",
            ["pdf reader", "pdf", "pdf viewer", "pdf-leser", "pdf-leseren"],
            ["Adobe Acrobat", "Microsoft Edge"], Extension: ".pdf"),
        new("settings", "settings app", "system settings, preferences, control panel",
            ["settings", "setting", "innstillinger", "innstillingene"],
            ["Settings", "windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel"]),
    ];

    private static readonly string[] Determiners = ["my ", "the ", "a ", "an ", "our ", "min ", "mitt ", "mine ", "den ", "det "];
    private static readonly string[] Suffixes = [" app", " application", " program", " appen", " programmet"];

    internal static string Strip(string name)
    {
        string text = name.Trim().ToLowerInvariant();
        foreach (string determiner in Determiners)
            if (text.StartsWith(determiner, StringComparison.Ordinal)) { text = text[determiner.Length..]; break; }
        foreach (string suffix in Suffixes)
            if (text.EndsWith(suffix, StringComparison.Ordinal)) { text = text[..^suffix.Length]; break; }
        return text.Trim();
    }

    internal static Role? Named(string name)
    {
        string key = Strip(name);
        return All.FirstOrDefault(role => role.Aliases.Any(alias => string.Equals(alias, key, StringComparison.OrdinalIgnoreCase)));
    }

    internal static async Task<Role?> InferAsync(IntentModel model, string request, CancellationToken token)
    {
        var choices = All.Select(role => (role.Id, role.Description)).ToArray();
        var rank = await model.RankRolesAsync(request, choices, token).ConfigureAwait(false);
        return rank is { } answer ? All.FirstOrDefault(role => role.Id == answer.Id) : null;
    }

    internal static string? DefaultApp(Role role, AppCatalog catalog, Func<string, string?>? progId = null,
        Func<string, (string? Executable, string? AppId)>? handler = null)
    {
        string? key = role.Protocol ?? role.Extension;
        if (key == null) return null;
        string? id = (progId ?? ReadProgId)(key);
        if (id is not { Length: > 0 and <= 200 } || id.Contains('\\')) return null;
        var (executable, appId) = (handler ?? ReadHandler)(id);
        if (appId is { Length: > 0 } && catalog.Packaged(appId) is { } packaged) return packaged.Name;
        if (executable is { Length: > 0 } && catalog.Image(executable) is { } desktop) return desktop.Name;
        return null;
    }

    internal static string[] Installed(Role role, AppCatalog catalog, string? preferred = null)
    {
        string[] ordered = preferred == null ? role.Apps : [preferred, .. role.Apps];
        return [.. ordered.Select(app => catalog.Exact(app) ?? catalog.Packaged(app)).OfType<AppCatalog.Entry>()
            .Select(entry => entry.Name).Distinct(StringComparer.OrdinalIgnoreCase).Take(6)];
    }

    // A remembered choice beats the Windows default. Several candidates with neither is not a decision.
    internal static string? Direct(Role role, AppCatalog catalog, NameMapping[] names, Func<string, string?>? progId = null,
        Func<string, (string? Executable, string? AppId)>? handler = null)
    {
        if (names.FirstOrDefault(item => item.Scope == "app" && string.Equals(item.Alias, role.Aliases[0], StringComparison.OrdinalIgnoreCase)) is { } saved &&
            catalog.Exact(saved.Name) is { } remembered) return remembered.Name;
        string? preferred = DefaultApp(role, catalog, progId, handler);
        string[] found = Installed(role, catalog, preferred);
        return found.Length > 0 && (preferred != null || found.Length == 1) ? found[0] : null;
    }

    private static string? ReadProgId(string key)
    {
        string path = key.StartsWith('.')
            ? $@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{key}\UserChoice"
            : $@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\{key}\UserChoice";
        try
        {
            using var choice = Registry.CurrentUser.OpenSubKey(path);
            return choice?.GetValue("ProgId") as string;
        }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }

    private static (string? Executable, string? AppId) ReadHandler(string progId)
    {
        try
        {
            using var command = Registry.ClassesRoot.OpenSubKey($@"{progId}\shell\open\command");
            using var application = Registry.ClassesRoot.OpenSubKey($@"{progId}\Application");
            return (Executable(command?.GetValue("") as string), application?.GetValue("AppUserModelID") as string);
        }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException or IOException) { return (null, null); }
    }

    private static string? Executable(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        string text = command.Trim();
        if (text.StartsWith('"'))
        {
            int end = text.IndexOf('"', 1);
            return end > 1 ? text[1..end] : null;
        }
        int exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe < 0 ? null : text[..(exe + 4)];
    }
}
