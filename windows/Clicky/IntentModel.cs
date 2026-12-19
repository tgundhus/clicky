using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Veya;

namespace Clicky;

internal sealed class IntentModel : IDisposable
{
    // A score can suggest a button for the user to review. It never authorizes input.
    private static readonly QuestionSet BrowserAction = new()
    {
        ["action"] = Question.Choice("Which single action does the user want the browser to perform now?",
            ("scroll_down", "scroll down"),
            ("scroll_up", "scroll up"),
            ("next_tab", "next tab on the right"),
            ("previous_tab", "previous tab on the left"),
            ("zoom_in", "magnify"),
            ("zoom_out", "shrink"),
            ("back", "previous page"),
            ("forward", "next page"),
            ("other", "anything else"))
    };

    private readonly SemaphoreSlim inferenceGate = new(1, 1);
    private readonly Lock cacheGate = new();
    private readonly Dictionary<string, string?> suggestions = new(StringComparer.Ordinal);
    private readonly Queue<string> insertionOrder = new();
    private readonly Dictionary<string, (int Index, double Confidence)?> screenRanks = new(StringComparer.Ordinal);
    private readonly Queue<string> screenOrder = new();
    private readonly Dictionary<string, (string Id, double Confidence)?> roleRanks = new(StringComparer.Ordinal);
    private readonly Queue<string> roleOrder = new();
    private long screenSession;
    private volatile VeyaEngine? engine;
    private volatile bool disposed;

    public bool Ready => !disposed && engine != null;

    public async Task WarmAsync()
    {
        await inferenceGate.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (engine != null) return;
            engine = await Task.Run(LoadModel).ConfigureAwait(false);
        }
        finally
        {
            inferenceGate.Release();
        }
    }

    private static VeyaEngine LoadModel()
    {
        string directory = ModelInstaller.VeyaDirectory;
        if (directory == ModelInstaller.BundledVeya) VeyaPackage.VerifyFolder(directory);
        if (!File.Exists(Path.Combine(directory, "model.onnx")))
            throw new FileNotFoundException("Run windows/setup-veya.ps1 to install the English model.");

        var loaded = VeyaEngine.Create(new VeyaOptions
        {
            ModelDirectory = directory,
            Checkpoint = VeyaCheckpoint.English,
            IntraOpThreads = Math.Min(Environment.ProcessorCount, 8),
            AllowDownload = false
        });
        try
        {
            loaded.Predict("Go back one page", BrowserAction);
            return loaded;
        }
        catch
        {
            loaded.Dispose();
            throw;
        }
    }

    // Warm-up and a missing optional model must not block the local router or the sharing preview.
    internal Task<string?> SuggestIfReadyAsync(string text, CancellationToken token) =>
        Ready ? SuggestAsync(text, token) : Task.FromResult<string?>(null);

    public async Task<string?> SuggestAsync(string text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed, this);
        if (string.IsNullOrWhiteSpace(text) || text.Length > 600)
            throw new InvalidOperationException("Please give one short request.");

        string fingerprint = Fingerprint(text);
        lock (cacheGate)
            if (suggestions.TryGetValue(fingerprint, out string? existing)) return existing;

        // Release the caller on cancellation. PredictAsync retains the gate until the
        // native call finishes, so neither another prediction nor Dispose can race it.
        return await PredictAsync(text, fingerprint, cancellationToken)
            .WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string Fingerprint(string text)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(MemoryMarshal.AsBytes(text.AsSpan()), digest);
        return Convert.ToHexString(digest);
    }

    private async Task<string?> PredictAsync(string text, string fingerprint, CancellationToken cancellationToken)
    {
        await inferenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var loaded = engine ?? throw new InvalidOperationException("The local model is not ready.");
            // A queued request may have completed the very same phrase.
            lock (cacheGate)
                if (suggestions.TryGetValue(fingerprint, out string? existing)) return existing;

            // ONNX Runtime's synchronous call may finish after the user interrupts. Discard it.
            var result = await Task.Run(() => loaded.Predict(text, BrowserAction), cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var answer = result["action"].AsChoice();
            if (result.Usage.InputTokens >= loaded.Config.MaxLen)
                throw new InvalidOperationException("The local model needs a shorter request.");
            if (answer.AnswerConfidence is not (> 0 and <= 1.0))
                throw new InvalidOperationException("The local model could not score this request.");

            string? suggestion = answer.AnswerConfidence >= 0.80 && answer.Choice != "other"
                ? answer.Choice : null;

            lock (cacheGate)
            {
                if (suggestions.Count >= 64) suggestions.Remove(insertionOrder.Dequeue());
                insertionOrder.Enqueue(fingerprint);
                suggestions[fingerprint] = suggestion;
            }
            return suggestion;
        }
        finally
        {
            inferenceGate.Release();
        }
    }

    // Rank descriptions only. The caller must independently validate the live target and effect.
    internal async Task<(int Index, double Confidence)?> RankScreenAsync(
        string text, string app, string[] options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Keep the explicit abstention within Veya's 2–10 choice calibration range.
        if (!Ready || options.Length is < 1 or > 9 || !Valid(app, 64)) return null;
        string? request = IntentLanguage.ForScreen(text, app);
        if (request == null) return null;
        if (app.Equals("Mattermost", StringComparison.OrdinalIgnoreCase)) app = "Mattermost";
        string[] snapshot = (string[])options.Clone();
        if (snapshot.Any(option => !Valid(option, 72)) ||
            snapshot.Distinct(StringComparer.OrdinalIgnoreCase).Count() != snapshot.Length) return null;

        // NUL cannot occur in a validated fragment. A reorder must invalidate an index.
        string key = Fingerprint(request + "\0" + app + "\0" + string.Join('\0', snapshot));
        long session;
        lock (cacheGate)
        {
            if (screenRanks.TryGetValue(key, out var hit)) return hit;
            session = screenSession;
        }

        return await PredictScreenAsync(request, app, snapshot, key, session, token).WaitAsync(token).ConfigureAwait(false);

        static bool Valid(string value, int limit) => !string.IsNullOrWhiteSpace(value) &&
            value.Length <= limit && !value.Any(char.IsControl) && value == value.Trim();
    }

    private async Task<(int Index, double Confidence)?> PredictScreenAsync(
        string text, string app, string[] options, string key, long session, CancellationToken token)
    {
        await inferenceGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (disposed || engine is not { } loaded) return null;
            lock (cacheGate)
            {
                if (session != screenSession) return null;
                if (screenRanks.TryGetValue(key, out var hit)) return hit;
            }

            (string Label, object? Description)[] choices =
                [.. options.Select((description, index) => ($"option{index}", (object?)description)), ("other", "anything else")];
            var questions = new QuestionSet
            {
                ["screen"] = Question.Choice($"Which single action does the user want {app} to perform now?", choices)
            };
            var result = await Task.Run(() => loaded.Predict(text, questions), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var answer = result["screen"].AsChoice();
            int index = Array.FindIndex(choices, choice => choice.Label == answer.Choice);
            // Abstain on crowded screens where the model may have shortened labels.
            (int, double)? rank = index >= 0 && index < options.Length &&
                result.Usage.InputTokens < loaded.Config.HeadMaxLen &&
                answer.AnswerConfidence is >= 0.85 and <= 1 ? (index, answer.AnswerConfidence) : null;
            lock (cacheGate)
            {
                if (session != screenSession) return null;
                if (screenRanks.Count >= 64) screenRanks.Remove(screenOrder.Dequeue());
                screenOrder.Enqueue(key);
                screenRanks[key] = rank;
            }
            return rank;
        }
        finally
        {
            inferenceGate.Release();
        }
    }

    // Rank app kinds only. The caller still resolves the role against installed apps before any launch.
    internal async Task<(string Id, double Confidence)?> RankRolesAsync(
        string request, (string Id, string Description)[] roles, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Ready || roles.Length is < 1 or > 18 || !Valid(request, 120)) return null;
        string key = Fingerprint(request + "\0" + string.Join('\0', roles.Select(role => role.Id)));
        lock (cacheGate)
        {
            if (roleRanks.TryGetValue(key, out var hit)) return hit;
        }

        return await PredictRolesAsync(request, roles, key, token).WaitAsync(token).ConfigureAwait(false);

        static bool Valid(string value, int limit) => !string.IsNullOrWhiteSpace(value) &&
            value.Length <= limit && !value.Any(char.IsControl);
    }

    private async Task<(string Id, double Confidence)?> PredictRolesAsync(
        string text, (string Id, string Description)[] roles, string key, CancellationToken token)
    {
        await inferenceGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (disposed || engine is not { } loaded) return null;
            lock (cacheGate)
            {
                if (roleRanks.TryGetValue(key, out var hit)) return hit;
            }

            // Veya is calibrated for at most nine options per question, so split the roles across questions.
            var groups = roles.Chunk(9).ToArray();
            var questions = new QuestionSet();
            for (int group = 0; group < groups.Length; group++)
            {
                (string Label, object? Description)[] choices =
                    [.. groups[group].Select(role => (role.Id, (object?)role.Description)), ("other", "none of these")];
                questions[$"roles{group}"] = Question.Choice("Which kind of app is this request about?", choices);
            }
            var result = await Task.Run(() => loaded.Predict(text, questions), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            // An inferred kind is only ever offered for confirmation, never launched directly, so 0.75 is enough.
            // Two confident groups mean the model is guessing between kinds. Only a single clear answer counts.
            var confident = new List<(string Id, double Confidence)>();
            for (int group = 0; group < groups.Length; group++)
            {
                var answer = result[$"roles{group}"].AsChoice();
                if (answer.Choice != "other" && answer.AnswerConfidence is >= 0.75 and <= 1)
                    confident.Add((answer.Choice, answer.AnswerConfidence));
            }
            (string Id, double Confidence)? rank = confident is [var only] ? only : null;
            lock (cacheGate)
            {
                if (roleRanks.Count >= 64) roleRanks.Remove(roleOrder.Dequeue());
                roleOrder.Enqueue(key);
                roleRanks[key] = rank;
            }
            return rank;
        }
        finally
        {
            inferenceGate.Release();
        }
    }

    internal int CachedScreenRanks
    {
        get { lock (cacheGate) return screenRanks.Count; }
    }

    internal void ClearScreenRanks()
    {
        lock (cacheGate)
        {
            screenSession++;
            screenRanks.Clear();
            screenOrder.Clear();
        }
    }

    public void Dispose()
    {
        disposed = true;
        inferenceGate.Wait();
        try
        {
            lock (cacheGate)
            {
                suggestions.Clear();
                insertionOrder.Clear();
                roleRanks.Clear();
                roleOrder.Clear();
            }
            ClearScreenRanks();
            engine?.Dispose();
            engine = null;
        }
        finally
        {
            inferenceGate.Release();
        }
    }
}
