using System;
using System.Windows;
using System.Windows.Controls;

namespace Clicky;

internal static class LocalModelChecks
{
    internal static void Run()
    {
        const string url = "http://127.0.0.1:11434/v1/chat/completions";
        var server = new LocalServer("Ollama", url, ["small", "large"]);
        var saved = new Preferences(Endpoint: "https://gateway.example/v1/chat/completions", Model: "other",
            Provider: "openai", EncryptedToken: "for the gateway only", Client: "server", LocalEndpoint: url, LocalModel: "large");
        var question = saved.ForQuestion();
        if (!saved.ServerSelected || !question.GatewaySelected || question.Endpoint != url || question.Model != "large" ||
            question.Provider != "" || question.ReadToken() != null || (saved with { Client = "" }).ForQuestion().Model != "other")
            throw new Exception("Switching to a local model mixed up credentials or the saved gateway.");
        foreach (string endpoint in new[] { saved.Endpoint, "", "https://localhost/api/messages" })
            if ((saved with { LocalEndpoint = endpoint }).ForQuestion().HasProvider)
                throw new Exception("Invalid local model settings enabled a fallback.");
        using var panel = new Companion(saved, new Shortcuts((_, _, _) => true, _ => { }, "", ""));
        panel.UpdateLocalServers([server]);
        panel.ServerUse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (panel.InstalledModels.SelectedItem as string != "large" || panel.Credential.Password != "" ||
            panel.ServerEditor.Visibility != Visibility.Visible) throw new Exception("Lost the selected model.");
        panel.ListModels(server with { Models = ["small"] });
        if (panel.InstalledModels.SelectedItem != null) throw new Exception("A missing model was silently replaced.");
        panel.ServerChoices.SelectedIndex = 1;
        panel.ServerAddress.Text = "http://127.0.0.1:8181";
        panel.ListModels(new LocalServer("Local server", "http://127.0.0.1:8181/v1/chat/completions", ["model"]));
        panel.ServerAddress.Text = "http://127.0.0.1:8182";
        panel.UpdateLocalServers([server]);
        if (panel.InstalledModels.SelectedItem != null || panel.ModelPicker.Visibility != Visibility.Collapsed ||
            panel.CustomServer.Visibility != Visibility.Visible || !panel.ServerAddress.Text.EndsWith(":8182"))
            throw new Exception("A stale model list survived an address change or replaced a manual edit.");
        Console.WriteLine("Local model selection, credential isolation and stale discovery checks passed.");
    }
}
