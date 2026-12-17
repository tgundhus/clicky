using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace Clicky;

public partial class Companion
{
    private LocalServer[] detectedServers = [];
    private LocalServer? listedServer;
    private CancellationTokenSource? localCheck;
    private bool addressEdited;

    internal void UpdateLocalServers(LocalServer[] servers)
    {
        detectedServers = servers;
        int count = servers.Sum(s => s.Models.Length);
        localServersHint = servers.Length == 0 ? "Ollama, LM Studio or another server" :
            $"{count} {(count == 1 ? "model" : "models")} · {string.Join(" and ", servers.Select(s => s.Name))}";
        ServerUse.Style = (Style)FindResource(count > 0 && !preferences.ServerSelected ? "Primary" : "Secondary");
        // Discovery finishes asynchronously. Never replace a typed address or a model being chosen.
        if (ServerEditor.Visibility != Visibility.Visible || addressEdited) return;
        string? selected = listedServer?.Endpoint;
        string? model = InstalledModels.SelectedItem as string;
        PopulateServers(selected);
        if (selected == null) return;
        if (listedServer == null)
        {
            ServerAddress.Text = new Uri(selected).GetLeftPart(UriPartial.Authority);
            ServerHelp.Text = "This server stopped responding. Start it and check again.";
        }
        else
        {
            InstalledModels.SelectedItem = model != null && listedServer.Models.Contains(model) ? model : null;
            if (InstalledModels.SelectedItem == null && listedServer.Models.Length > 0)
                ServerHelp.Text = "That model is unavailable. Choose a replacement.";
        }
    }

    private void ShowServers(object sender, RoutedEventArgs args)
    {
        ProviderView("server");
        DetailTitle.Text = "Local model";
        ServerAddress.Text = ProviderDiscovery.IsLocalEndpoint(preferences.LocalEndpoint)
            ? new Uri(preferences.LocalEndpoint).GetLeftPart(UriPartial.Authority) : "http://127.0.0.1:8080";
        addressEdited = false;
        PopulateServers();
        if (ServerChoices.Visibility == Visibility.Visible) ServerChoices.Focus();
        else { ServerAddress.Focus(); ServerAddress.SelectAll(); }
    }

    private void PopulateServers(string? selected = null)
    {
        ServerChoices.Items.Clear();
        foreach (var server in detectedServers)
            ServerChoices.Items.Add(new ComboBoxItem { Tag = server,
                Content = $"{server.Name}  ·  {new Uri(server.Endpoint).Authority}" });
        ServerChoices.Items.Add(new ComboBoxItem { Content = "Other local server…" });
        ServerChoices.Visibility = detectedServers.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        selected ??= preferences.LocalEndpoint;
        int saved = Array.FindIndex(detectedServers, s => s.Endpoint == selected);
        ServerChoices.SelectedIndex = saved >= 0 ? saved : selected != "" ? detectedServers.Length : 0;
    }

    private void ChooseServer(object sender, SelectionChangedEventArgs args)
    {
        StopLocalCheck();
        Problem.Text = "";
        var server = (ServerChoices.SelectedItem as ComboBoxItem)?.Tag as LocalServer;
        CustomServer.Visibility = server == null ? Visibility.Visible : Visibility.Collapsed;
        if (server != null) { addressEdited = false; ListModels(server); return; }
        ListModels(null);
        ServerHelp.Text = detectedServers.Length == 0 ? "No local server found. Start one or enter its address." : "";
    }

    private void StopLocalCheck()
    {
        localCheck?.Cancel();
        localCheck = null;
        FindModels.Content = "Find models";
        FindModels.IsEnabled = true;
    }

    private void AddressEdited(object sender, TextChangedEventArgs args)
    {
        addressEdited = true;
        StopLocalCheck();
        Problem.Text = "";
        ListModels(null);
        ServerHelp.Text = "";
    }

    private async void FindServerModels(object sender, RoutedEventArgs args)
    {
        addressEdited = true;
        StopLocalCheck();
        ListModels(null);
        using var scan = new CancellationTokenSource();
        localCheck = scan;
        FindModels.IsEnabled = false;
        FindModels.Content = "Checking…";
        Problem.Text = "";
        try
        {
            var server = await ProviderDiscovery.CheckLocalAsync(ServerAddress.Text.Trim(), scan.Token);
            if (!scan.IsCancellationRequested) ListModels(server);
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException error) { if (!scan.IsCancellationRequested) Problem.Text = error.Message; }
        finally { if (localCheck == scan) StopLocalCheck(); }
    }

    internal void ListModels(LocalServer? server)
    {
        listedServer = server;
        InstalledModels.ItemsSource = server?.Models;
        ModelPicker.Visibility = server is { Models.Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        if (server == null) return;
        string host = new Uri(server.Endpoint).Authority;
        if (server.Models.Length == 0)
        {
            ServerHelp.Text = $"No models at {host}. Load a chat model in your server and check again.";
            return;
        }
        ServerHelp.Text = "";
        bool saved = preferences.LocalEndpoint == server.Endpoint;
        InstalledModels.SelectedItem = saved ? preferences.LocalModel : server.Models[0];
        if (saved && InstalledModels.SelectedItem == null)
            ServerHelp.Text = "Your saved model is unavailable. Choose a replacement.";
        ServerNotice.Text = $"{host} may forward questions and screenshots online. Choose a server you trust.";
    }

    private void SaveServer(object sender, RoutedEventArgs args)
    {
        if (listedServer is not { } server || !ProviderDiscovery.IsLocalEndpoint(server.Endpoint) ||
            InstalledModels.SelectedItem is not string model || !server.Models.Contains(model) ||
            !Planner.IsConfigured(server.Endpoint, model))
        {
            Problem.Text = "Choose a model from the current server.";
            return;
        }
        if (!Apply(preferences with { Client = "server", LocalEndpoint = server.Endpoint, LocalModel = model })) return;
        previous = null;
        ProviderView(null);
        Problem.Text = "Local model selected.";
    }
}
