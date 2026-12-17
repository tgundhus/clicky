using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Clicky;

internal readonly record struct ClientModel(string? Model = null, string? Effort = null)
{
    internal string Summary => (Model switch { null => "Client default", "haiku" => "Haiku", _ => Model }) +
        (Effort == null ? "" : " · " + Effort);

    internal string[] Arguments(string id)
    {
        List<string> result = [];
        if (Model != null) result.AddRange(["--model", Model]);
        if (Effort != null)
        {
            if (id == ClientProvider.Codex) result.AddRange(["-c", "model_reasoning_effort=" + Effort]);
            else result.AddRange(["--effort", Effort]);
        }
        return result.ToArray();
    }
}

internal static class FastClientModels
{
    internal static bool ValidModel(string model) => Regex.IsMatch(model, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,79}\z") &&
        !model.StartsWith("sk-", StringComparison.OrdinalIgnoreCase);

    internal static ClientModel Resolve(string id, ClientModel requested, string? catalogPath = null, bool image = false)
    {
        if (requested.Model != null && (id != ClientProvider.Codex || !image)) return requested;
        // Claude Code resolves its rolling alias for the current session. The restricted
        // Codex child inherits USERPROFILE, never a caller-supplied CODEX_HOME.
        var automatic = id == ClientProvider.Claude ? new ClientModel("haiku", "low") :
            ReadCodex(catalogPath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile,
                Environment.SpecialFolderOption.DoNotVerify), ".codex", "models_cache.json"), requested, image) ??
                throw new InvalidOperationException("Choose a ChatGPT model that accepts screenshots in Settings.");
        if (requested.Model != null) return requested;
        return automatic with { Effort = requested.Effort ?? automatic.Effort };
    }

    // Reread the vendor's model snapshot per request. Never run a second networked CLI,
    // copy its instructions into a prompt, or guess an ID when the snapshot is unusable.
    private static ClientModel? ReadCodex(string path, ClientModel requested, bool image)
    {
        // A missing catalog leaves selection to the CLI. A confirmed image mismatch
        // must stop this request before the question or picture leaves Glide.
        var fallback = new ClientModel();
        try
        {
            if (!Path.IsPathFullyQualified(path) || path[1] != ':' || new DriveInfo(path[..3]).DriveType != DriveType.Fixed)
                return fallback;
            var file = new FileInfo(path);
            if (file.Directory == null || file.Directory.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                !file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return fallback;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is < 1 or > 4 * 1024 * 1024) return fallback;
            using var json = JsonDocument.Parse(stream, new() { MaxDepth = 32, AllowDuplicateProperties = false });
            var root = json.RootElement;
            var now = DateTimeOffset.UtcNow;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("fetched_at", out var timestamp) ||
                !timestamp.TryGetDateTimeOffset(out var fetched) || fetched < now.AddDays(-1) || fetched > now.AddMinutes(5) ||
                !root.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array || models.GetArrayLength() > 512)
                return fallback;
            bool incompatible = false;
            string? effort = requested.Effort;
            ClientModel choice = default;
            (int Speed, int Priority) best = (int.MaxValue, int.MaxValue);
            foreach (var model in models.EnumerateArray())
            {
                if (model.ValueKind != JsonValueKind.Object || Text(model, "slug") is not string slug || !ValidModel(slug) ||
                    (requested.Model == null ? Text(model, "visibility") != "list" : requested.Model != slug)) continue;
                if (model.TryGetProperty("input_modalities", out var inputs))
                {
                    bool Accepts(string type) => inputs.ValueKind == JsonValueKind.Array &&
                        inputs.EnumerateArray().Any(input => input.ValueKind == JsonValueKind.String && input.ValueEquals(type));
                    if (!Accepts("text") || (image && !Accepts("image")))
                    {
                        incompatible = true;
                        continue;
                    }
                }
                else if (image) continue;
                if (requested.Model != null) return requested;
                int speed = SpeedRank(slug, Text(model, "description") ?? "", image);
                if (speed < 0) continue;
                int priority = model.TryGetProperty("priority", out var order) && order.ValueKind == JsonValueKind.Number &&
                    order.TryGetInt32(out int value) ? value : int.MaxValue;
                if ((speed, priority).CompareTo(best) >= 0) continue;
                bool hasLevels = model.TryGetProperty("supported_reasoning_levels", out var levels) &&
                    levels.ValueKind == JsonValueKind.Array;
                bool supportsEffort = hasLevels && levels.EnumerateArray().Any(level =>
                    level.ValueKind == JsonValueKind.Object && Text(level, "effort") == (effort ?? "low"));
                if (effort != null && hasLevels && !supportsEffort) continue;
                best = (speed, priority);
                choice = new(slug, supportsEffort ? effort ?? "low" : null);
            }
            return image && incompatible && choice.Model == null ? null : choice;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            return fallback;
        }
    }

    private static string? Text(JsonElement model, string name) =>
        model.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // Priority orders the vendor's picker, not response latency. Prefer current fast
    // families, then use picker order to break ties. Never opt into a paid service tier.
    private static int SpeedRank(string slug, string description, bool image)
    {
        string hints = (slug + " " + description).ToLowerInvariant();
        if (Regex.IsMatch(hints, @"\b(retired|deprecated|unavailable)\b")) return -1;
        int legacy = Regex.IsMatch(hints, @"\b(legacy|previous generation)\b") ? 10 : 0;
        if (Regex.IsMatch(hints, @"\b(fastest|ultra[- ]?fast|lowest[- ]latency)\b")) return legacy;
        if (Regex.IsMatch(slug.ToLowerInvariant(), @"\bluna\b")) return legacy + 1;
        if (Regex.IsMatch(hints, @"\b(nano|mini|instant|low[- ]latency)\b")) return legacy + 2;
        if (Regex.IsMatch(hints, @"\b(fast|quick|efficient)\b")) return legacy + 3;
        // A slower visual model can still answer a question a text-only one cannot.
        return image ? legacy + 4 : -1;
    }
}
