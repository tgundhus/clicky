using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Clicky;

internal partial class MeetingBar
{
    internal sealed class NameRow(SpeakerMatch match, bool no)
    {
        internal SpeakerMatch Match => match;
        public string Source => (no ? "Taler " : "Speaker ") + match.Number +
            (match.Name.Length == 0 ? "" : "  ·  " + (match.Identity ?? match.Name));
        public string Origin => match.Alias != null ? (no ? "Husket" : "Remembered") :
            match.Identity != null ? (no ? "Nytt treff" : "New match") :
            no ? "Kun dette møtet" : "This meeting only";
        public string Detail => match.Alias != null
            ? (no ? $"Lagret navn for {match.Name}" : $"Saved name for {match.Name}")
            : match.Identity != null ? RememberLabel
            : (no ? "Ingen bekreftet konto. Navnet gjelder bare denne kopien."
                : "No matching account address. This name applies only to this copy.");
        public string Name { get; set; } = match.Alias ?? match.Name;
        public bool Remember { get; set; }
        public Visibility CanRemember => match.Identity == null ? Visibility.Collapsed : Visibility.Visible;
        public string Caption => match.Alias == null ? (no ? "Husk" : "Remember") : (no ? "Oppdater" : "Update");
        public string RememberLabel => no ? $"Husk navnet for {match.Identity} på denne PC-en i 90 dager"
            : $"Remember the name for {match.Identity} on this PC for 90 days";
    }

    private string meetingApp = "";
    private SpeakerMemory? speakerMemory;
    private bool savingNames;

    internal void OfferNames(string app, SpeakerMatch[] matches, SpeakerMemory memory)
    {
        meetingApp = app;
        speakerMemory = memory;
        NameRows.ItemsSource = matches.Select(m => new NameRow(m, no)).ToArray();
        NamesButton.Content = no ? "Navn" : "Names";
        NamesButton.Visibility = Visibility.Visible;
        ReviewNames.Text = matches.Any(m => m.Name.Length > 0)
            ? (no ? $"Sjekk navn fra {app}" : $"Review names from {app}")
            : (no ? "Ingen sikre treff. Legg til navn selv." : "No clear matches. Add names manually.");
        NamesHint.Text = no ? "La feltet stå tomt for å beholde nummeret." : "Leave a name blank to keep the number.";
        SaveNames.Content = no ? "Lagre kopi med navn" : "Save named copy";
    }

    private void ToggleNames(object sender, RoutedEventArgs args)
    {
        NamesPanel.Visibility = NamesPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    internal static async Task<bool> SaveCopyAsync(string folder, string app, SpeakerMemory memory,
        IEnumerable<NameRow> rows, CancellationToken token)
    {
        var labels = new Dictionary<int, string>();
        var confirmed = new List<(SpeakerMatch Person, string Name)>();
        foreach (var row in rows)
        {
            var name = row.Name.Trim();
            if (name.Length == 0) continue;
            if (!SpeakerMemory.ValidName(name) || labels.Values.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException("Use distinct names.");
            labels.Add(row.Match.Number, name);
            if (row.Remember && row.Match.Identity != null) confirmed.Add((row.Match, name));
        }
        if (labels.Count == 0) throw new ArgumentException("Missing names.");
        await MeetingTranscript.WriteNamedAsync(folder, labels, token).ConfigureAwait(false);
        bool saved = true;
        foreach (var (person, name) in confirmed)
            saved &= memory.Remember(app, person.Identity!, person.Name, name);
        return saved;
    }

    private async void SaveNameCopy(object sender, RoutedEventArgs args)
    {
        if (savingNames || speakerMemory == null || NameRows.ItemsSource is not NameRow[] rows) return;
        savingNames = true;
        NamesPanel.IsEnabled = NamesButton.IsEnabled = false;
        NameError.Visibility = Visibility.Collapsed;
        try
        {
            bool saved = await Task.Run(() => SaveCopyAsync(folder, meetingApp, speakerMemory, rows, cancelText.Token));
            if (closed) return;
            NamesPanel.Visibility = NamesButton.Visibility = Visibility.Collapsed;
            NameRows.ItemsSource = null;
            Label.Text = no ? "Kopi med navn lagret" : "Named copy saved";
            if (!saved) Warn("Couldn’t remember every name.", "Kunne ikke huske alle navnene.");
        }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            NameError.Text = error is ArgumentException
                ? (no ? "Bruk ulike navn med bokstaver." : "Use distinct names with letters.")
                : (no ? "Sjekk transkripsjonen. Glide overskriver ikke filer." : "Check the transcript. Glide won’t overwrite files.");
            NameError.Visibility = Visibility.Visible;
        }
        finally
        {
            savingNames = false;
            NamesPanel.IsEnabled = NamesButton.IsEnabled = true;
        }
    }
}
