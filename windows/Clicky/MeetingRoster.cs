using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace Clicky;

// Identity is an optional account hint displayed by the call app. A UIA runtime
// ID, tile position or display name cannot identify a person in a later meeting.
internal sealed record MeetingParticipant(string Name, string? Identity, bool Speaking);

internal sealed partial record MeetingTarget
{
    internal async Task<MeetingParticipant[]> ParticipantsAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (LeaveButton == null) return [];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(450);
        try
        {
            // A sample is disposable. Never queue behind call liveness checks.
            return await Desktop.ReadRosterAsync(Participants, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return []; }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
        { return []; }
    }

    private MeetingParticipant[] Participants(CancellationToken token)
    {
        if (LeaveButton == null || !int.TryParse(LeaveButton.Split('/')[0], out var renderer) ||
            Inspect(token, allowMinimized: false) != this) return [];
        using var process = Process.GetProcessById(ProcessId);
        var root = AutomationElement.FromHandle(Window);
        if (root.Current.ProcessId != ProcessId || process.StartTime.ToUniversalTime().Ticks != Started) return [];
        var result = MeetingRoster.Read(root, renderer, token);
        token.ThrowIfCancellationRequested();
        return !process.HasExited && IsWindowVisible(Window) && IsWindowEnabled(Window) && !Desktop.Minimized(Window) &&
            GetWindowThreadProcessId(Window, out int owner) != 0 && owner == ProcessId ? result : [];
    }
}

internal static class MeetingRoster
{
    private const int MaxRows = 64;
    private const RegexOptions LabelOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    internal static MeetingParticipant[] Read(AutomationElement root, int renderer, CancellationToken token)
    {
        var area = root.Current.BoundingRectangle;
        Condition Visible(params ControlType[] types) => new AndCondition(
            new PropertyCondition(AutomationElement.ProcessIdProperty, renderer),
            new PropertyCondition(AutomationElement.IsPasswordProperty, false),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
            new OrCondition(Array.ConvertAll(types, t => new PropertyCondition(AutomationElement.ControlTypeProperty, t))));

        var cache = new CacheRequest();
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        AutomationElementCollection containers;
        token.ThrowIfCancellationRequested();
        using (cache.Activate())
            containers = root.FindAll(TreeScope.Descendants, Visible(ControlType.List, ControlType.Group,
                ControlType.DataGrid, ControlType.Table, ControlType.Tree));
        token.ThrowIfCancellationRequested();
        if (containers.Count > 128) return [];
        AutomationElement? roster = null;
        foreach (AutomationElement container in containers)
        {
            token.ThrowIfCancellationRequested();
            var bounds = container.Cached.BoundingRectangle;
            if (bounds.Width <= 0 || bounds.Height <= 0 || !area.IntersectsWith(bounds) ||
                !IsRoster(container.Cached.Name)) continue;
            if (roster != null || !InCall(root, container, renderer, token)) return [];
            roster = container;
        }
        if (roster == null) return [];
        area.Intersect(roster.Cached.BoundingRectangle);
        // Only direct, structured roster entries. Never scrape arbitrary text,
        // captions, chat contents, editable values, tooltips or child controls.
        cache.Add(AutomationElement.ItemStatusProperty);
        AutomationElementCollection entries;
        token.ThrowIfCancellationRequested();
        using (cache.Activate())
            entries = roster.FindAll(TreeScope.Children, Visible(ControlType.ListItem, ControlType.Group,
                ControlType.DataItem, ControlType.TreeItem));
        token.ThrowIfCancellationRequested();
        if (entries.Count > MaxRows) return [];
        var rows = new List<(string, string)>();
        foreach (AutomationElement entry in entries)
        {
            var bounds = entry.Cached.BoundingRectangle;
            if (bounds.Width > 0 && bounds.Height > 0 && area.IntersectsWith(bounds))
                rows.Add((entry.Cached.Name, entry.Cached.ItemStatus));
        }
        return Resolve(rows);
    }

    private static bool InCall(AutomationElement root, AutomationElement item, int renderer, CancellationToken token)
    {
        int owner = root.Current.ProcessId;
        var properties = new CacheRequest();
        properties.Add(AutomationElement.ProcessIdProperty);
        properties.Add(AutomationElement.IsPasswordProperty);
        properties.Add(AutomationElement.ControlTypeProperty);
        for (int depth = 0; depth < 20; depth++)
        {
            token.ThrowIfCancellationRequested();
            item = TreeWalker.ControlViewWalker.GetParent(item, properties);
            if (item == null) return false;
            if (Automation.Compare(item, root)) return true;
            int pid = item.Cached.ProcessId;
            if ((pid != renderer && pid != owner) || item.Cached.IsPassword ||
                item.Cached.ControlType == ControlType.Edit || Excluded(item.Current.Name)) return false;
        }
        return false;
    }

    internal static bool IsRoster(string label) => label is { Length: > 0 and <= 80 } && Regex.IsMatch(label.Trim(),
        @"^(?:(?:meeting |call |huddle )?participants|in this meeting|in this call|participant gallery|video gallery|deltakere(?: i møtet| i samtalen)?|møtedeltakere|i dette møtet|videogalleri)(?: *\([0-9]{1,4}\))?$", LabelOptions);

    internal static bool Excluded(string label) => label.Length > 256 ||
        Regex.IsMatch(label, @"\b(?:(?:møte)?chats?|messages?|captions?|transcripts?|meldinger|(?:direkte)?teksting|undertekster|transkripsjon)\b", LabelOptions);

    internal static bool ValidName(string name) => name is { Length: > 0 and <= 80 } && !name.EndsWith(' ') &&
        Regex.IsMatch(name, @"\A\p{L}[\p{L}\p{M} .’'-]*\z");

    internal static MeetingParticipant[] Resolve(IEnumerable<(string Label, string Status)> rows)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var accounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<MeetingParticipant>();
        int count = 0, speaking = 0;
        foreach (var (label, status) in rows)
        {
            if (++count > MaxRows || label is not { Length: > 0 and <= 256 } || status is not { Length: <= 96 } ||
                label.AsSpan().ContainsAny('\r', '\n') || status.AsSpan().ContainsAny('\r', '\n')) return [];
            var parts = (label + "," + status).Split(',', StringSplitOptions.TrimEntries);
            string name = parts[0];
            var cue = Regex.Match(name, @"\A(?:speaking: |snakker: )(.+)\z|\A(.+)(?: is speaking| snakker nå)\z", LabelOptions);
            bool active = cue.Success, silent = false;
            if (active) name = cue.Groups[1].Success ? cue.Groups[1].Value : cue.Groups[2].Value;
            var local = Regex.Match(name, @"\A(.+) \((?:you|me|du|deg|meg)\)\z", LabelOptions);
            bool self = local.Success || Regex.IsMatch(name, @"\A(?:you|me|du|deg|meg)\z", LabelOptions);
            if (local.Success) name = local.Groups[1].Value;
            string? identity = null;
            foreach (string field in parts.AsSpan(1))
            {
                switch (field.ToLowerInvariant())
                {
                    case "speaking" or "is speaking" or "active speaker" or "snakker" or "snakker nå" or "aktiv taler":
                        active = true;
                        break;
                    case "muted" or "not speaking" or "dempet" or "snakker ikke" or "lyd av":
                        silent = true;
                        break;
                    case "you" or "me" or "du" or "deg" or "meg":
                        self = true;
                        break;
                    case "" or "unmuted" or "lyd på" or "organizer" or "organisator" or "arrangør" or
                        "presenter" or "presentatør" or "guest" or "gjest" or "external" or "ekstern":
                        break;
                    default:
                        var email = Regex.Match(field, @"\A(?:e-?mail|e-post): *([^ ]+)\z", LabelOptions);
                        if (identity != null || !email.Success || !Mailboxes.IsAddress(email.Groups[1].Value)) return [];
                        identity = email.Groups[1].Value.ToLowerInvariant();
                        break;
                }
            }
            // The local speaker still ends the preceding remote speaking run.
            // Return only silent remote rows in that case. No self identity leaves the parser.
            if (active && (silent || ++speaking > 1)) return [];
            if (Regex.IsMatch(name, @"\A(?:anonymous|unknown(?: speaker| user)?|guest|participant|speaker|private|hidden|anonym|ukjent(?: taler)?|gjest|deltaker|taler|skjult)\z", LabelOptions))
                return [];
            if (!ValidName(name) || !names.Add(name.Normalize()) || (identity != null && !accounts.Add(identity))) return [];
            if (!self) result.Add(new(name, identity, active));
        }
        return result.ToArray();
    }
}
