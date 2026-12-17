using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Clicky;

internal sealed record Baseline(MailShortcut[] Mail, NameMapping[] Names, int Skipped)
{
    internal const string Prompt = """
        Help me set up Glide using only facts I’ve already confirmed in this conversation. Don’t guess, scan devices, search accounts, use tools, or contact anyone.
        Return only raw JSON, without Markdown or commentary. Use empty arrays for anything unknown.
        {"mailboxes":[],"names":[]}
        For mailboxes include only my own Gmail or Outlook addresses. Each item has "provider" ("Gmail" or "Outlook") and "address".
        For names include only confirmed nicknames or spelling corrections. Each item has "scope" ("app" or "contact"), "alias" (what I say) and "name" (exact Windows Start app name or contact display name).
        Omit messages, transcripts, contact lists, passwords, credentials, API keys, tokens, IDs, paths, links and all other data.
        """;

    private sealed record Payload(MailShortcut[] Mailboxes, NameMapping[] Names);
    private static readonly JsonSerializerOptions Schema = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 3
    };

    // This builds a preview only. No lookups outside the supplied local snapshot.
    internal static Baseline Parse(string json, string[] installed, MailShortcut[] existingMail, NameMapping[] existingNames)
    {
        const int byteLimit = 32 * 1024;
        if (string.IsNullOrWhiteSpace(json) || json.Length > byteLimit || Encoding.UTF8.GetByteCount(json) > byteLimit)
            throw new InvalidOperationException("Paste a JSON reply of up to 32 KB.");

        Payload? input;
        try { input = JsonSerializer.Deserialize<Payload>(json, Schema); }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            // Keep rejected input and parser details out of UI errors.
            throw new InvalidOperationException("Paste only the JSON object from the prompt, with no extra fields or formatting.");
        }
        if (input == null || input.Mailboxes.Length > 32 || input.Names.Length > NameMemory.Limit)
            throw new InvalidOperationException("Use one JSON object with up to 32 mailboxes and 128 names.");

        var mail = new List<MailShortcut>();
        var names = new List<NameMapping>();
        static (string Provider, string Address) MailKey(MailShortcut item) => (item.Provider, item.Address.ToUpperInvariant());
        var knownMail = existingMail.Select(MailKey).ToHashSet();
        foreach (var mailbox in input.Mailboxes)
        {
            if (mailbox?.Provider is not ("Gmail" or "Outlook") || !Mailboxes.IsAddress(mailbox.Address))
                throw new InvalidOperationException("Use Gmail or Outlook with a single plain email address.");
            if (knownMail.Add(MailKey(mailbox))) mail.Add(mailbox);
        }

        var startNames = installed.GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var mapping in input.Names)
        {
            if (!NameMemory.Valid(mapping) || mapping.Workspace != null || Sensitive(mapping.Alias) || Sensitive(mapping.Name))
                throw new InvalidOperationException("Use short app or contact names without secrets, paths or links.");
            if (existingNames.Any(item => NameMemory.SameAlias(item, mapping))) continue;
            NameMapping candidate = mapping;
            if (mapping.Scope == "app")
            {
                if (!startNames.TryGetValue(mapping.Name, out string? name)) continue;
                candidate = mapping with { Name = name };
            }
            var previous = names.FirstOrDefault(item => NameMemory.SameAlias(item, candidate));
            if (previous == null) names.Add(candidate);
            else if (!string.Equals(previous.Name, candidate.Name, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("One nickname points to two names. Choose a single match and try again.");
        }
        if (names.Count + existingNames.Length > NameMemory.Limit)
            throw new InvalidOperationException("This would exceed 128 saved names. Remove some entries first.");
        return new(mail.ToArray(), names.ToArray(), input.Mailboxes.Length + input.Names.Length - mail.Count - names.Count);
    }

    private static bool Sensitive(string value) => value.StartsWith("sk-", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("ghp_", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("github_pat_", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("AIza", StringComparison.Ordinal) && value.Length >= 32;
}
