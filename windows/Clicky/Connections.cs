using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Clicky;

public partial class Companion
{
    private readonly Dictionary<string, ClientStatus> clients = [];
    private readonly HashSet<string> setup = [];
    private string? editingClient;
    private CancellationTokenSource? validation;

    private void ProviderView(string? detail)
    {
        StopLocalCheck();
        Credential.Clear();
        validation?.Cancel();
        validation = null;
        ClientEditor.IsEnabled = true;
        editingClient = detail is ClientProvider.Codex or ClientProvider.Claude ? detail : null;
        ProviderList.Visibility = detail == null ? Visibility.Visible : Visibility.Collapsed;
        DetailHeading.Visibility = detail == null ? Visibility.Collapsed : Visibility.Visible;
        ClientEditor.Visibility = editingClient == null ? Visibility.Collapsed : Visibility.Visible;
        OtherProviders.Visibility = detail == "gateway" ? Visibility.Visible : Visibility.Collapsed;
        ServerEditor.Visibility = detail == "server" ? Visibility.Visible : Visibility.Collapsed;
        Problem.Text = "";
        PageHost.ScrollToHome();
        if (detail == null) UpdateSelection();
    }

    private void BackToProviders(object sender, RoutedEventArgs args)
    {
        ProviderView(null);
        ScanProviders(sender, args);
    }

    private void ShowGateway(object sender, RoutedEventArgs args)
    {
        LoadProvider(editGateway: true);
        DetailTitle.Text = "Gateway";
        Providers.Focus();
    }

    private void UpdateSelection()
    {
        UpdateSharing();
        UpdateScreenGrant();
        bool local = !preferences.HasProvider;
        LocalUse.IsEnabled = !local;
        LocalUse.Content = local ? "Selected" : "Use";
        MoreUse.Content = preferences.Endpoint != "" ? "Edit" : "Set up";
        LocalState.Text = local ? "Active · No external requests" : "Built-in commands and answers";
        MoreState.Text = preferences.GatewaySelected ? "Selected · " + preferences.Model :
            preferences.Endpoint != "" ? "Saved · " + preferences.Model : "OpenAI, Gemini, OpenRouter or custom";
        ServerUse.Content = preferences.ServerSelected ? "Change" : "Choose";
        ServerState.Text = preferences.ServerSelected ? "Selected · " + preferences.LocalModel : localServersHint;
        ServerState.ToolTip = ServerState.Text;
        MoreState.ToolTip = MoreState.Text;
        foreach (string id in new[] { ClientProvider.Codex, ClientProvider.Claude }) UpdateClientRow(id);
    }

    private async Task CheckClientAsync(string id, CancellationToken token)
    {
        if (setup.Contains(id)) return;
        clients.Remove(id);
        UpdateClientRow(id);
        try
        {
            var status = await ClientProvider.ProbeAsync(id, preferences.OptionsFor(id), token);
            if (token.IsCancellationRequested || disposed) return;
            clients[id] = status;
            UpdateClientRow(id);
            if (editingClient == id) UpdateDetails(id);
        }
        catch (OperationCanceledException) { }
    }

    private void UpdateClientRow(string id)
    {
        bool codex = id == ClientProvider.Codex;
        var button = codex ? CodexUse : ClaudeUse;
        var detail = codex ? CodexState : ClaudeState;
        string app = codex ? "Codex" : "Claude Code";
        bool selected = preferences.Client == id;
        var status = clients.GetValueOrDefault(id);
        (string state, string label) = status?.State switch
        {
            ClientState.Missing => ($"Get {app} for Windows", "Install…"),
            ClientState.Invalid => ("Check the path and arguments", "Fix setup"),
            ClientState.Unknown => ("Can’t verify client", "Retry"),
            ClientState.Update => ($"Update {app} to connect", "Update"),
            ClientState.OtherAccount => ("Other sign-in method", "Sign in"),
            ClientState.SignedOut => ($"{app} · Signed out", "Sign in"),
            ClientState.Ready => ($"Signed in · {ClientProvider.FastSummary(id, preferences.OptionsFor(id))}", selected ? "Selected" : "Use"),
            _ => ($"Checking {app}…", "Use")
        };
        if (setup.Contains(id)) (state, label) = ($"Finish in {app}", "Waiting");
        detail.Text = selected && label != "Selected" ? "Selected · " + state : state;
        detail.ToolTip = status?.Version.Length > 0 ? $"{app} {status.Version} · {state}" : detail.Text;
        detail.Foreground = (System.Windows.Media.Brush)FindResource(selected ? "Accent" : "Muted");
        button.Content = label;
        System.Windows.Automation.AutomationProperties.SetName(button, $"{label} {ClientProvider.Name(id)}");
        button.IsEnabled = status != null && label is not ("Selected" or "Waiting");
        button.Style = (Style)FindResource(label == "Use" && status != null ? "Primary" : "Secondary");
    }

    private async void SelectClient(object sender, RoutedEventArgs args)
    {
        string id = (string)((Button)sender).Tag;
        if (id != "local")
        {
            if (!clients.TryGetValue(id, out var client)) return;
            switch (client.State)
            {
                case ClientState.Missing:
                    try
                    {
                        await Executor.Shared.WebsiteAsync(id == ClientProvider.Codex ?
                            "https://developers.openai.com/codex/cli/" : "https://code.claude.com/docs/en/setup", default);
                        Problem.Text = "After installing, choose Refresh.";
                    }
                    catch (Exception) { Problem.Text = "Couldn’t open the official installation guide."; }
                    return;
                case ClientState.Update:
                case ClientState.SignedOut:
                case ClientState.OtherAccount:
                    await SetupClientAsync(id, client.State == ClientState.Update);
                    return;
                case ClientState.Invalid: EditClient(sender, args); return;
                case ClientState.Unknown: ScanProviders(sender, args); return;
                case ClientState.Ready: break;
                default: return;
            }
        }
        // Keep the last gateway configuration, but never fall back to it on a client failure.
        if (!Apply(preferences with { Client = id == "local" ? "off" : id })) return;
        previous = null;
        Problem.Text = "";
        UpdateSelection();
    }

    private void EditClient(object sender, RoutedEventArgs args)
    {
        string id = (string)((Button)sender).Tag;
        ProviderView(id);
        var options = preferences.OptionsFor(id);
        DetailTitle.Text = ClientProvider.Name(id) + " · Advanced";
        ClientPath.Text = options.Path;
        ClientArgs.Text = options.Arguments;
        ClientSources.Text = options.Sources;
        ClientSourcesField.Visibility = id == ClientProvider.Claude ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetHelpText(ClientArgs,
            $"Default · {ClientProvider.FastSummary(id, new())}. Use --model or --effort to override it.");
        UpdateDetails(id);
    }

    private void UpdateDetails(string id)
    {
        string app = id == ClientProvider.Codex ? "Codex" : "Claude Code";
        var status = clients.GetValueOrDefault(id);
        ClientVersion.Text = status?.Version.Length > 0 ? $"{app} {status.Version}" : app;
        UpdateClient.IsEnabled = status?.Path.Length > 0 && !setup.Contains(id);
        UpdateClient.Content = setup.Contains(id) ? "Waiting" : "Update";
        AutomationProperties.SetHelpText(ClientPath, $"Leave blank to find a signed {id}.exe automatically." +
            (status?.Path.Length > 0 ? "\n" + status.Path : ""));
        ClientPathHint.Text = status?.Path.Length > 0 ? $"Automatic · {id}.exe" : "Automatic";
    }

    private void BrowseClient(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFileDialog { Filter = "Windows clients (*.exe)|*.exe", Title = "Choose the signed vendor client" };
        if (picker.ShowDialog(this) == true) ClientPath.Text = picker.FileName;
    }

    private void RestoreClient(object sender, RoutedEventArgs args)
    {
        ClientPath.Clear();
        ClientArgs.Clear();
        ClientSources.Clear();
        Problem.Text = "Choose Check and save to use automatic detection.";
    }

    private async void SaveClientOptions(object sender, RoutedEventArgs args)
    {
        if (editingClient is not string id) return;
        var options = new ClientOptions(ClientPath.Text.Trim(), ClientArgs.Text.Trim(),
            id == ClientProvider.Claude ? ClientSources.Text.Trim() : "");
        try
        {
            ClientProvider.Options(id, options.Arguments);
            ClientProvider.Sources(options.Sources);
        }
        catch (InvalidOperationException error) { Problem.Text = error.Message; return; }
        CancelScan();
        using var check = validation = new CancellationTokenSource();
        ClientEditor.IsEnabled = false;
        Problem.Text = "Checking the client…";
        try
        {
            var status = await ClientProvider.ProbeAsync(id, options, check.Token);
            if (check.IsCancellationRequested || disposed) return;
            if (status.State is ClientState.Invalid or ClientState.Unknown)
            {
                Problem.Text = $"Choose a working {id}.exe signed by its publisher.";
                return;
            }
            if (!Apply(id == ClientProvider.Codex ? preferences with { Codex = options } : preferences with { Claude = options })) return;
            previous = null;
            clients[id] = status;
            ProviderView(null);
            Problem.Text = "Client settings saved.";
            if (clients.Count < 2) ScanProviders(sender, args);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (validation == check) { ClientEditor.IsEnabled = true; validation = null; }
        }
    }

    private async void RunUpdate(object sender, RoutedEventArgs args)
    {
        if (editingClient is string id) await SetupClientAsync(id, true);
    }

    private async Task SetupClientAsync(string id, bool update)
    {
        if (!setup.Add(id)) return;
        UpdateClientRow(id);
        if (editingClient == id) UpdateDetails(id);
        bool success = false;
        try { success = await ClientProvider.SetupAsync(id, preferences.OptionsFor(id), update); }
        catch (Exception) { /* Never display the client's diagnostic output or account details. */ }
        finally { setup.Remove(id); }
        if (disposed || Settings.Visibility != Visibility.Visible || ProviderPage.Visibility != Visibility.Visible) return;
        ScanProviders(this, new RoutedEventArgs());
        Problem.Text = !success ? "Setup didn’t finish. Check the client and try again." :
            update ? "Update check finished." : "Sign-in finished. Choose Use to select this provider.";
    }
}
