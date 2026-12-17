using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Clicky;

public partial class Companion
{
    private const string LocalGateway = "http://127.0.0.1:8787/v1/chat/completions";
    private CancellationTokenSource? discovery;
    private string localServersHint = "Ollama, LM Studio or another server";
    private string Provider => (Providers.SelectedItem as ComboBoxItem)?.Tag as string ?? "off";

    private void LoadProvider(bool editGateway = false)
    {
        ProviderView(editGateway ? "gateway" : null);
        // The list, General settings and refresh only need status, never a decrypted token.
        if (!editGateway) return;
        string selection = preferences.Endpoint == "" ? "" : preferences.Provider;
        var items = Providers.Items.OfType<ComboBoxItem>();
        Providers.SelectedItem = items.FirstOrDefault(item => item.Tag is string key && key == selection) ?? Providers.Items[0];
        if (Provider == "off") return;
        Endpoint.Text = preferences.Endpoint;
        ModelName.Text = preferences.Model;
        try { Credential.Password = preferences.ReadToken() ?? ""; }
        catch (InvalidOperationException error) { Problem.Text = error.Message; }
    }

    private void CancelScan()
    {
        if (ProviderPage.Visibility != Visibility.Visible) Credential.Clear();
        discovery?.Cancel();
        discovery = null;
        Scan.IsEnabled = CheckGateway.IsEnabled = true;
        Scan.Content = "Refresh";
    }

    internal Task ScanTask { get; private set; } = Task.CompletedTask;
    private void ScanProviders(object sender, RoutedEventArgs args) => ScanTask = ScanAsync();

    private async Task ScanAsync()
    {
        CancelScan();
        using var scan = new CancellationTokenSource();
        discovery = scan;
        Scan.IsEnabled = false;
        Scan.Content = "Checking…";
        UpdateSelection();
        var codex = CheckClientAsync(ClientProvider.Codex, scan.Token);
        var claude = CheckClientAsync(ClientProvider.Claude, scan.Token);
        try
        {
            var servers = await ProviderDiscovery.LocalAsync(scan.Token);
            if (scan.IsCancellationRequested) return;
            UpdateLocalServers(servers);
            UpdateSelection();
            await Task.WhenAll(codex, claude);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (discovery == scan) CancelScan();
        }
    }

    private void ProviderChanged(object sender, SelectionChangedEventArgs args)
    {
        bool offline = Provider == "off";
        bool named = !offline && Provider != "";
        Gateway.Visibility = offline ? Visibility.Collapsed : Visibility.Visible;
        CheckGateway.Visibility = named ? Visibility.Visible : Visibility.Collapsed;
        Problem.Text = "";
        TokenLabel.Text = named ? "Gateway token" : "Access token (optional)";
        RemoveGatewayNotice.Visibility = offline ? Visibility.Visible : Visibility.Collapsed;
        string guidance = Provider switch
        {
            "off" => RemoveGatewayNotice.Text,
            "" => "Choose a trusted OpenAI-compatible server. Screen questions need an image-capable model.",
            "openrouter" => "Enter a model ID. Type auto-fast with the updated gateway to choose by latency. OpenRouter hosts and prices can vary.",
            _ => "Use auto-fast with the updated Clicky gateway or enter a specific model ID."
        };
        AutomationProperties.SetHelpText(Providers, guidance);
        AutomationProperties.SetHelpText(ModelName, guidance);
        // Never carry a custom server's access token into Worker setup, or vice versa.
        if (offline || args.RemovedItems.OfType<ComboBoxItem>().Any(item =>
            item.Tag is string previous && (previous == "") != (Provider == "")))
        {
            Credential.Clear();
            Endpoint.Clear();
        }
        if (offline) return;
        if (named && Endpoint.Text.Length == 0) Endpoint.Text = LocalGateway;
        ModelName.Text = Provider == preferences.Provider && preferences.Model != "" ? preferences.Model :
            Provider is "openai" or "gemini" ? "auto-fast" : "";
    }

    private async void AuditGateway(object sender, RoutedEventArgs args)
    {
        CancelScan();
        using var scan = new CancellationTokenSource();
        discovery = scan;
        CheckGateway.IsEnabled = false;
        string endpoint = Endpoint.Text.Trim();
        string credential = Credential.Password.Trim();
        Problem.Text = "Checking your gateway…";
        try
        {
            string[] vendors = await ProviderDiscovery.AuditAsync(endpoint, credential, scan.Token);
            if (scan.IsCancellationRequested || Endpoint.Text.Trim() != endpoint || Credential.Password.Trim() != credential) return;
            var names = Providers.Items.OfType<ComboBoxItem>()
                .Where(item => item.Tag is string key && vendors.Contains(key)).Select(item => item.Content.ToString());
            Problem.Text = vendors.Length == 0 ? "No provider keys configured on the gateway." :
                $"Configured on this gateway · {string.Join(", ", names)}";
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException error) { if (!scan.IsCancellationRequested) Problem.Text = error.Message; }
        finally { if (discovery == scan) CancelScan(); }
    }

    private void SaveSettings(object sender, RoutedEventArgs args)
    {
        CancelScan();
        bool offline = Provider == "off";
        string endpoint = offline ? "" : Endpoint.Text.Trim();
        string modelName = offline ? "" : ModelName.Text.Trim();
        string credential = offline ? "" : Credential.Password.Trim();
        string provider = offline ? "" : Provider;
        if (!offline)
        {
            try { Planner.ValidateProvider(endpoint, modelName, provider, credential); }
            catch (InvalidOperationException error) { Problem.Text = error.Message; return; }
        }
        string encrypted;
        try { encrypted = Preferences.Protect(credential, endpoint); }
        catch (CryptographicException) { Problem.Text = "Windows could not protect the token."; return; }
        if (!Apply(preferences with { Client = "", Endpoint = endpoint, Model = modelName,
            Provider = provider, EncryptedToken = encrypted })) return;
        previous = null;
        if (offline) { Credential.Clear(); Endpoint.Clear(); ModelName.Clear(); }
        ProviderView(null);
        ScanProviders(sender, args);
        Problem.Text = offline ? "Only Glide will answer." : "Provider saved.";
    }
}
