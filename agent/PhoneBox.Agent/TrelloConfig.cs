using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>
/// The Task board widget's Trello account (off by default): an API key and a token the user makes on trello.com. Both are
/// write-only, like the Slack token: the settings page never gets them back, they never reach the phone or the log, and
/// they go only to api.trello.com, in a header.
/// </summary>
public sealed partial class TrelloConfig
{
    public bool Enabled { get; set; }
    /// <summary>The API key of the user's Power-Up (32 hex digits). Settings may write it but never read it.</summary>
    public string? Key { get; set; }
    /// <summary>The token the user granted with "read" scope. Settings may write it but never read it.</summary>
    public string? Token { get; set; }

    [GeneratedRegex("^[0-9a-fA-F]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyShape();

    // letters and digits only: the token goes into a header, so a quote or a comma could never end it early
    [GeneratedRegex("^[A-Za-z0-9]{32,256}$", RegexOptions.CultureInvariant)]
    private static partial Regex TokenShape();

    internal static bool ValidKey(string? key) => key is not null && KeyShape().IsMatch(key);
    internal static bool ValidToken(string? token) => token is not null && TokenShape().IsMatch(token);

    /// <summary>Trimmed, with an empty key or token as none.</summary>
    internal static TrelloConfig Normalized(TrelloConfig? c)
    {
        c ??= new();
        c.Key = string.IsNullOrWhiteSpace(c.Key) ? null : c.Key.Trim();
        c.Token = string.IsNullOrWhiteSpace(c.Token) ? null : c.Token.Trim();
        return c;
    }

    /// <summary>The settings page's copy: "keySet" and "tokenSet" instead of the key and the token.</summary>
    internal static void Redact(JsonObject config)
    {
        if (config["trello"] is not JsonObject trello) return;
        foreach (var (field, flag) in new[] { ("key", "keySet"), ("token", "tokenSet") })
        {
            var set = trello[field] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0;
            trello.Remove(field);
            trello[flag] = set;
        }
    }

    /// <summary>A save without the key or the token (the page never had them) keeps the stored one; "" clears it.</summary>
    internal static bool KeepSecrets(AgentConfig? proposed, TrelloConfig stored)
    {
        if (proposed?.Trello is not { } trello) return false;
        var kept = false;
        if (trello.Key is null && stored.Key is not null) { trello.Key = stored.Key; kept = true; }
        if (trello.Token is null && stored.Token is not null) { trello.Token = stored.Token; kept = true; }
        return kept;
    }
}
