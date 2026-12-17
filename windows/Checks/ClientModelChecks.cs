using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Clicky;

internal static class ClientModelChecks
{
    private static void Check(bool result, string message)
    {
        if (!result) throw new Exception(message);
    }

    internal static async Task RunAsync()
    {
        const string claude = ClientProvider.Claude, codex = ClientProvider.Codex;
        var automatic = ClientProvider.AskArguments(claude, new());
        Check(automatic.TakeLast(4).SequenceEqual(["--model", "haiku", "--effort", "low"]) &&
            ClientProvider.FastSummary(claude, new()) == "Haiku · low", "Use Claude's rolling alias with low effort.");
        var explicitModel = ClientProvider.AskArguments(claude, new(Arguments: "-m sonnet"));
        Check(explicitModel[^1] == "sonnet" && !explicitModel.Contains("haiku") && !explicitModel.Contains("--effort"),
            "Do not change an explicit model's default effort.");
        Check(ClientProvider.FastSummary(claude, new(Arguments: "--effort medium")) == "Haiku · medium" &&
            ClientProvider.FastSummary(codex, new(Arguments: "--effort high -m custom")) == "custom · high" &&
            ClientProvider.FastSummary(codex, new(Arguments: "--model --unsafe")) == "Check arguments",
            "Display the same effective settings as the CLI without echoing unsafe options.");

        string path = Path.GetTempFileName();
        try
        {
            ClientModel Select(string options = "") => FastClientModels.Resolve(codex, ClientProvider.Options(codex, options), path);
            static object Model(string slug, string description, int priority = 1, string visibility = "list",
                string input = "text", string level = "low") => new
            {
                slug, description, priority, visibility, input_modalities = new[] { input },
                supported_reasoning_levels = new[] { new { effort = level } }
            };
            void Catalog(params object[] models) =>
                File.WriteAllText(path, JsonSerializer.Serialize(new { fetched_at = DateTimeOffset.UtcNow, models }));

            ClientModel Visual(string options = "") =>
                FastClientModels.Resolve(codex, ClientProvider.Options(codex, options), path, image: true);
            void MustReject(string options)
            {
                try { Visual(options); }
                catch (InvalidOperationException) { return; }
                throw new Exception("Sent an image question to a known incompatible model.");
            }
            var textOnly = Model("text-only", "Fastest");
            var visual = new { slug = "vision", description = "Detailed replies", visibility = "list",
                input_modalities = new[] { "text", "image" } };
            Catalog(textOnly);
            MustReject("");
            Catalog(textOnly, visual);
            MustReject("--model text-only");
            Check(Select().Model == "text-only" && Visual().Model == "vision" &&
                Visual("--model vision --effort high") == new ClientModel("vision", "high"),
                "Image questions require visual support, including when a slower model is needed.");
            Catalog(textOnly, visual, new { slug = "vision-luna", description = "Fast", visibility = "list",
                input_modalities = new[] { "text", "image", "audio" } });
            Check(Visual().Model == "vision-luna" && Visual("--model vision").Model == "vision",
                "Choose fast multimodal models without overriding a pinned choice.");

            Catalog(Model("test-heavy", "Most capable model"), Model("test-sol", "Fast and efficient", 2),
                Model("test-luna", "Fast and affordable for easy tasks", 8), Model("old-luna", "Legacy fast model"),
                Model("test-hidden", "Fastest", visibility: "hide"), Model("audio", "Fastest", input: "audio"),
                Model("--config", "Fastest"), Model("sk-test", "Fastest"), Model("bad --model test", "Fastest"));
            Check(Select() == new ClientModel("test-luna", "low") &&
                Select().Arguments(codex).SequenceEqual(["--model", "test-luna", "-c", "model_reasoning_effort=low"]),
                "Choose visible fast text models, leaving service tiers unchanged.");
            Catalog(Model("test-luna", "Fast"), Model("test-next", "Our fastest model", 2),
                Model("other-next", "Fastest", 5), Model("test-fast", "Fast", level: "high"));
            Check(Select() == new ClientModel("test-next", "low") && Select("--effort high") == new ClientModel("test-fast", "high"),
                "Use changed catalogs immediately and respect available efforts.");
            Catalog(Model("test-future", "Low latency model", level: "medium"));
            Check(Select() == new ClientModel("test-future"), "Never force unsupported automatic effort.");
            Catalog(Model("test-only", "Most capable model"), Model("test-luna", "Deprecated"));
            Check(Select() == default && Select("--effort medium") == new ClientModel(Effort: "medium"),
                "Without a suitable choice, use the client's own model.");
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                fetched_at = DateTimeOffset.UtcNow.AddDays(-2), models = new[] { Model("stale-luna", "Fast") }
            }));
            Check(Select() == default, "Ignore expired catalogs.");
            foreach (string broken in new[] { "{", "[]", """{"models":[],"models":[]}""", """{"fetched_at":42}""" })
            {
                File.WriteAllText(path, broken);
                Check(Select() == default, "Ignore unreadable model metadata.");
            }
            using (var oversized = File.OpenWrite(path)) oversized.SetLength(4 * 1024 * 1024 + 1);
            Check(Select() == default, "Reject oversized catalogs.");
            File.Delete(path);
            Check(Visual() == default && Visual("-m custom") == new ClientModel("custom"),
                "Fresh installs without a catalog still use the requested client and attach the image.");
            Check(Select() == default && Select("-m custom --effort low") == new ClientModel("custom", "low"),
                "A missing catalog cannot override user choices.");
        }
        finally { File.Delete(path); }

        await CheckReadinessAsync();
        Console.WriteLine("Client model refresh, overrides and short-lived sign-in checks passed.");
    }

    private static async Task CheckReadinessAsync()
    {
        long now = 100;
        var cache = new ClientReadiness(() => now);
        var binary = new ClientBinary("test.exe", 11, Guid.NewGuid(), 1234, DateTime.UtcNow);
        var state = ClientState.Ready;
        int versions = 0, accounts = 0;
        Task<ClientStatus> Version()
        {
            versions++;
            return Task.FromResult(new ClientStatus(ClientState.Ready, binary.Path, "1.0.0"));
        }
        Task<ClientState> Account()
        {
            accounts++;
            return Task.FromResult(state);
        }
        Task<ClientStatus> Inspect(bool refresh = false) => cache.CheckAsync(binary, refresh, Version, Account);

        await Inspect();
        now += 14_999;
        Check((await Inspect()).State == ClientState.Ready && versions == 1 && accounts == 1, "Fast follow-up repeated probes.");
        now++;
        await Inspect();
        Check(versions == 1 && accounts == 2, "Reusing a check must not extend its lifetime.");
        binary = binary with { FileId = Guid.NewGuid() };
        await Inspect();
        Check(versions == 2 && accounts == 3, "Replacing the executable must invalidate both checks.");
        state = ClientState.SignedOut;
        Check((await Inspect(refresh: true)).State == ClientState.SignedOut && (await Inspect()).State == ClientState.SignedOut &&
            accounts == 5, "Refresh bypasses prior status and never caches failed sign-in.");
        state = ClientState.Ready;
        await Inspect();
        cache.Invalidate();
        await Inspect();
        Check(accounts == 7, "Failures and setup clear the latest successful sign-in.");
        var pending = new TaskCompletionSource<ClientState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = cache.CheckAsync(binary, true, Version, () => pending.Task);
        cache.Invalidate();
        pending.SetResult(ClientState.Ready);
        Check((await delayed).State != ClientState.Ready, "An invalidated result must not authorize a send.");
        await Inspect();
        Check(accounts == 8, "An invalidated check cannot restore stale readiness.");
    }
}
