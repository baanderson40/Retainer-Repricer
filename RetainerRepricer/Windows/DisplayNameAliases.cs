using System;
using System.Collections.Generic;
using System.Text;

namespace RetainerRepricer.Windows;

internal sealed class DisplayNameAliases
{
    private static readonly string[] Onsets =
    [
        "b", "br", "c", "ch", "d", "dr", "f", "fl", "g", "gr", "h", "j",
        "k", "kr", "l", "m", "n", "p", "pr", "r", "s", "sh", "sk", "st",
        "t", "th", "tr", "v", "vr", "w", "z", "zh",
    ];

    private static readonly string[] Vowels =
    [
        "a", "e", "i", "o", "u", "ae", "ai", "ea", "ei", "ia", "io", "ou",
    ];

    private static readonly string[] Codas =
    [
        "", "", "", "d", "k", "l", "m", "n", "r", "s", "th", "x",
    ];

    private readonly Dictionary<ulong, string> _characters = new();
    private readonly Dictionary<string, string> _retainers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _worlds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _realNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _usedAliases = new(StringComparer.OrdinalIgnoreCase);

    internal void RegisterRealName(string? name)
    {
        if (!string.IsNullOrWhiteSpace(name))
            _realNames.Add(name.Trim());
    }

    internal string GetCharacterAlias(ulong cid, string originalName)
        => GetOrCreate(_characters, cid, originalName);

    internal string GetRetainerAlias(ulong cid, string originalName)
    {
        var key = $"{cid:X16}:{Configuration.NormalizeRetainerName(originalName)}";
        return GetOrCreate(_retainers, key, originalName);
    }

    internal string GetWorldAlias(string originalName, uint worldId = 0)
    {
        var key = worldId != 0
            ? $"id:{worldId}"
            : $"name:{originalName.Trim()}";
        return GetOrCreate(_worlds, key, originalName);
    }

    private string GetOrCreate<TKey>(Dictionary<TKey, string> aliases, TKey key, string originalName)
        where TKey : notnull
    {
        RegisterRealName(originalName);
        var originalLength = originalName.Trim().Length;
        if (aliases.TryGetValue(key, out var alias))
        {
            if (alias.Length != originalLength)
                return alias;

            aliases.Remove(key);
            _usedAliases.Remove(alias);
        }

        do
        {
            alias = CreateAlias();
        }
        while (alias.Length == originalLength || _realNames.Contains(alias) || _usedAliases.Contains(alias));

        aliases.Add(key, alias);
        _usedAliases.Add(alias);
        return alias;
    }

    private static string CreateAlias()
    {
        var syllableCount = Random.Shared.Next(2, 5);
        var builder = new StringBuilder(12);
        for (var i = 0; i < syllableCount; i++)
        {
            builder.Append(Onsets[Random.Shared.Next(Onsets.Length)]);
            builder.Append(Vowels[Random.Shared.Next(Vowels.Length)]);
            builder.Append(Codas[Random.Shared.Next(Codas.Length)]);
        }

        builder[0] = char.ToUpperInvariant(builder[0]);
        return builder.ToString();
    }
}
