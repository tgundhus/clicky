using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Clicky;

internal static class AppSearch
{
    private static readonly Regex Request = new(
        @"^(?:find|show me|locate|point to|finn|vis meg|pek på)\b *(?:the )?(.*?)\b(?:across|på tvers av)\b *(.*)$");
    private static readonly Regex Separator = new(@", *(?:(?:and|og) )?| (?:and|og) ");
    private static readonly Regex Name = new(@"^[\p{L}\p{N}][\p{L}\p{N} _+-]{0,63}$");
    private static readonly Regex Instruction = new(
        @"\b(?:then|after that|otherwise|and|og|så|deretter|ellers|across|på tvers av|click|press|send|write|type|launch|switch|run|klikk|trykk|skriv|bytt|kjør)\b");

    private static Match MatchRequest(string raw)
    {
        if (!raw.Contains("across", StringComparison.OrdinalIgnoreCase) &&
            !raw.Contains("på tvers av", StringComparison.OrdinalIgnoreCase)) return Match.Empty;
        var match = Request.Match(Commands.StripCourtesy(Commands.Normalize(raw)));
        // A preceding “find … then” belongs to the workflow parser, outside this app list.
        return match.Success && Regex.IsMatch(match.Groups[1].Value, @"\b(?:then|and|deretter|og|så)\b")
            ? Match.Empty : match;
    }

    internal static bool Candidate(string raw) => MatchRequest(raw).Success;

    // Resolve even the last app before visiting the first. A missing control is the
    // only reason to try the next app. An ambiguous or failed read must stop the run.
    internal static WorkflowApp[]? Parse(string raw, Func<string, WorkflowApp> resolve, out string label)
    {
        label = "";
        var match = MatchRequest(raw);
        if (!match.Success) return null;
        if (raw.Length > WorkflowPlan.MaxLength || raw.Any(char.IsControl)) throw Invalid();
        label = match.Groups[1].Value.Trim();
        if (label.EndsWith(" button", StringComparison.Ordinal)) label = label[..^7];
        if (!ValidName(label)) throw Invalid();
        string[] names = Separator.Split(match.Groups[2].Value);
        if (names.Length < 2) throw Invalid();
        var apps = new List<WorkflowApp>();
        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string part in names)
        {
            string name = part.Trim();
            if (!ValidName(name) || Regex.IsMatch(name, @"^(?:open|start|åpne|go to|gå til)\b")) throw Invalid();
            var app = resolve(name);
            if (!distinct.Add(app.Name)) throw Invalid();
            apps.Add(app);
        }
        return apps.ToArray();

        static bool ValidName(string value) => Name.IsMatch(value) && WindowContext.SafeLabel(value)
            && !WorkflowPlan.Guard.IsMatch(value) && !Instruction.IsMatch(value);
        static InvalidOperationException Invalid() =>
            new("Name a control and at least two different apps, like “Find History across Calculator and Edge”. Nothing ran.");
    }

    internal static async Task<(Destination Target, Rect Bounds)> ReachAsync(WorkflowApp[] apps, string label,
        IWorkflowSurface surface, Destination initial, Action<Destination> switched, Action<string> progress,
        CancellationToken token)
    {
        var current = initial;
        foreach (var app in apps)
        {
            RequireCurrent();
            progress("Checking " + app.Name);
            RequireCurrent();
            current = await surface.OpenAsync(app, current, token);
            RequireCurrent();
            switched(current);
            long deadline = Environment.TickCount64 + 450;
            while (true)
            {
                RequireCurrent();
                var bounds = await surface.LocateAsync(current, label, token);
                RequireCurrent();
                if (bounds is { IsEmpty: false, Width: > 0, Height: > 0 } match) return (current, match);
                if (Environment.TickCount64 >= deadline) break;
                await Task.Delay(45, token);
            }
        }
        throw new InvalidOperationException("I couldn’t find that visible control in the apps you named.");

        void RequireCurrent()
        {
            token.ThrowIfCancellationRequested();
            if (current.Window == IntPtr.Zero || current.ProcessId <= 0 || current != surface.Foreground())
                throw new InvalidOperationException("The active window changed. I stopped there.");
        }
    }
}
