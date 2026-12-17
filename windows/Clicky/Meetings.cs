using System;
using System.Buffers;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal enum MeetingAction { Record, Stop, Status, Help }

internal readonly record struct MeetingRequest(MeetingAction Action, bool Norwegian, string? App = null)
{
    private static readonly SearchValues<string> Terms = SearchValues.Create(
        ["record", "transcri", "ta opp", "tar du opp", "tar glide opp", "opptak", "transkri"], StringComparison.OrdinalIgnoreCase);

    internal static MeetingRequest? Parse(string text)
    {
        if (!text.AsSpan().ContainsAny(Terms)) return null;
        string phrase = Commands.Normalize(text).TrimEnd('?', '.');
        bool no = Regex.IsMatch(phrase, @"\b(ta opp|tar (?:du|glide) opp|(?:møte)?opptak\w*|transkri\w*)\b");
        phrase = Regex.Replace(phrase, @"^(?:(?:(?:hey |hei )?glide|(?:can|could|would) you|(?:kan|vil|kunne) du|please|vennligst),? ){1,4}", "");
        phrase = Regex.Replace(phrase, @"(?:,? please| for me| now| nå| for meg|,? takk)$", "");
        if (Regex.IsMatch(phrase, @"^(?:stop (?:the |my |this )?(?:(?:meeting|call|huddle) )?recording(?: (?:this |the |my )?(?:meeting|call|huddle))?|" +
            @"(?:stopp|avslutt)e? (?:opptak(?:et)?|møteopptaket)(?: av møtet)?)$"))
            return new(MeetingAction.Stop, no);
        if (Regex.IsMatch(phrase, @"^(?:(?:are you|is glide) recording(?: (?:my |the |this )?(?:meeting|call))?|tar du opp(?: møtet)?|tar glide opp|opptaksstatus)$"))
            return new(MeetingAction.Status, no || phrase.StartsWith("tar "));
        const string app = @"(?<app>teams|zoom|slack|discord|webex)";
        const string huddle = @"(?<huddle>(?:slack )?huddle)";
        var start = Regex.Match(phrase, @"^(?:" +
            @"(?:start )?(?:record(?:ing)?(?: and transcrib(?:e|ing))?|transcribe) (?:the |my |this |our )?" +
            @"(?:(?:current|ongoing) )?(?:(?:" + app + @" )?(?:meeting|call)|" + huddle + @")|start (?:a |the )?meeting recording|" +
            @"(?:ta opp(?: og transkribere?)?|transkribere?|starte? opptak av) (?:dette )?(?:" + app +
            @"[- ])?(?:møtet|samtalen)(?: mitt| min| vårt)?|starte? møteopptak(?:et)?)(?: (?:on|in|på|i) " + app + @")?$");
        if (start.Success && start.Groups["huddle"].Success)
            return start.Groups["app"].Value is "" or "slack" ? new(MeetingAction.Record, no, "slack") : new(MeetingAction.Help, no);
        if (start.Success && start.Groups["app"].Captures.Count <= 1)
            return new(MeetingAction.Record, no, start.Groups["app"].Success ? start.Groups["app"].Value : null);

        // Stop unsupported recording requests before app lookup, screen planning or cloud fallback.
        if (Regex.IsMatch(phrase, @"^(?:do |don't |do not |ikke )?(?:starte? |stop |stoppe? |avslutte? )?(?:record(?:ing)?|transcrib\w*|ta opp|(?:møte)?opptak\w*|transkri\w*)\b") ||
            Regex.IsMatch(phrase, @"^(?:show|open|summari[sz]e|vis|åpne|oppsummer)\b.*\b(?:meeting|call|møte\w*|samtale\w*)\b.*\b(?:recording|transcript\w*|opptak\w*|transkri\w*)\b"))
            return new(MeetingAction.Help, no);
        return null;
    }
}

public partial class Companion
{
    private MeetingBar? meetingBar;
    internal Func<Destination, CancellationToken, Task<MeetingTarget?>> FindMeeting { get; set; } = MeetingTarget.FindAsync;

    private async Task HandleMeetingAsync(MeetingRequest request, Destination target, CancellationToken token)
    {
        bool no = request.Norwegian;
        ClearConversation();
        if (request.Action == MeetingAction.Stop)
        {
            if (meetingBar?.StopRecording() == true)
            {
                Request.Clear();
                Hide();
            }
            else Note(no ? "Ingen møteopptak pågår." : "No meeting is being recorded.");
            return;
        }
        if (meetingBar is { Running: true } current)
        {
            Note(current.Status);
            if (current.Recording)
                Choice(no ? "Stopp opptak" : "Stop recording", () => { current.StopRecording(); Cancel(); }, true);
            return;
        }
        if (request.Action == MeetingAction.Status)
        {
            Note(no ? "Ingen møteopptak pågår." : "No meeting is being recorded.");
            return;
        }
        if (request.Action != MeetingAction.Record)
        {
            Note(no ? "Si «Ta opp møtet» eller «Stopp opptaket»." : "Say “Record my meeting” or “Stop recording”.");
            return;
        }
        if (!preferences.Context)
        {
            Note(no ? "Slå på vindusgjenkjenning i Innstillinger først." : "Enable window recognition in Settings first.");
            return;
        }

        var source = await FindMeeting(target, token);
        token.ThrowIfCancellationRequested();
        if (source == null || request.App != null && !source.App.Equals(request.App, StringComparison.OrdinalIgnoreCase))
        {
            Note(no ? "Jeg fant ikke én aktiv samtale. Vis samtaleknappene i møteappen og prøv igjen. Nettlesermøter støttes ikke ennå."
                : "I couldn’t verify one active call. Show the call controls in the desktop app and try again. Browser calls aren’t supported yet.");
            return;
        }
        bool transcript = WhisperVoice.TurboInstalled;
        bool speakers = transcript && SpeakerPack.Installed;
        string result = !transcript ? (no ? "Kun lyd. Installer Whisper Turbo for tekst." : "Audio only. Get Whisper Turbo for transcripts.")
            : speakers ? (no ? "Vis deltakerlisten for å foreslå navn lokalt." : "Show the participant list for local name suggestions.")
            : no ? "Lokal tekst. Installer Meeting Assistant for navn." : "Local transcript. Install Meeting Assistant for names.";
        Review((no ? $"Ta opp {source.App} og mikrofonen? Mikrofonen tas opp selv når du er dempet i appen. Spør alle først."
            : $"Record {source.App} and your mic? The mic stays live when muted in the app. Ask everyone first.") + "\n" + result);
        long offered = Environment.TickCount64;
        void Begin(bool names) => Work(no ? "Sjekker samtalen…" : "Checking call…", async start =>
        {
            if (Environment.TickCount64 - offered > 60000 || meetingBar is { Running: true } ||
                !await source.VerifyAsync(start))
            {
                start.ThrowIfCancellationRequested();
                Note(no ? "Samtalen kan ikke bekreftes. Be på nytt." : "I can’t verify the same call. Ask again.");
                return;
            }
            start.ThrowIfCancellationRequested();
            meetingBar?.Close();
            var bar = new MeetingBar();
            meetingBar = bar;
            bar.Closed += (_, _) => { if (meetingBar == bar) meetingBar = null; };
            bar.Begin(source, transcript, speakers, no, names);
            Request.Clear();
            Hide();
        });
        Choice(speakers ? (no ? "Ta opp med navn" : "Record with names") : (no ? "Ta opp" : "Record"), () => Begin(speakers), true);
        if (speakers)
            Choice(no ? "Kun nummer" : "Numbers only", () => Begin(false));
        if (!speakers)
            Choice(no ? "Nedlastinger" : "Downloads", () =>
            {
                OpenSettings();
                ModelsTab.IsChecked = true;
                PageHost.ScrollToHome();
                SpeakerInstall.Focus();
            });
        Choice(no ? "Avbryt" : "Cancel", Cancel);
    }
}
