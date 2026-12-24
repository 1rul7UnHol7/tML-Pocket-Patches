using System;
using System.Collections.Generic;
using System.Text.Json;
using Terraria.Localization;

namespace MobileLauncher.Patches;

internal static class PatchText
{
    private static readonly Lazy<Dictionary<string, Dictionary<string, string>>> Messages = new(() =>
    {
        using var stream = typeof(PatchText).Assembly.GetManifestResourceStream("MobileLauncher.Patches.Messages");
        return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(stream!)!;
    });

    internal static string Get(string key, params object[] arguments) =>
        Format(Language.ActiveCulture?.CultureInfo?.TwoLetterISOLanguageName, key, arguments);

    internal static string Format(string? language, string key, params object[] arguments)
    {
        var messages = Messages.Value;
        string text = messages.TryGetValue(language ?? "en", out var catalog) && catalog.TryGetValue(key, out var value)
            ? value : messages["en"][key];
        return arguments.Length == 0 ? text : string.Format(text, arguments);
    }
}
