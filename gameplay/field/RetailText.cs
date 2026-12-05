// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace Wol.Games.Vagrant.Field;

/// <summary>A retail text substitution token (ff n string slot or fe n number slot) at a character offset.</summary>
public readonly record struct RetailTextToken(int Offset, int Slot, string Kind);

/// <summary>
/// Retail string formatting: substitutes string (ff n) and number (fe n) tokens into converted string table entries.
/// </summary>
public static class RetailText
{
    public static string Fill(
        string text,
        IReadOnlyList<RetailTextToken> tokens,
        string[]? strings = null,
        int[]? numbers = null)
    {
        for (int i = tokens.Count - 1; i >= 0; i--)
        {
            var token = tokens[i];
            int at = Math.Clamp(token.Offset, 0, text.Length);
            string fill = token.Kind == "string"
                ? (strings != null && token.Slot >= 0 && token.Slot < strings.Length ? strings[token.Slot] : "")
                : token.Kind == "number"
                    ? (numbers != null && token.Slot >= 0 && token.Slot < numbers.Length ? numbers[token.Slot].ToString() : "")
                    : "";
            text = text.Insert(at, fill);
        }
        return text;
    }

    public static string Fill(JsonObject? entry, string[]? strings = null, int[]? numbers = null)
    {
        if (entry == null) return "";
        string text = entry["text"]?.GetValue<string>() ?? "";
        if (entry["tokens"] is not JsonArray rawTokens || rawTokens.Count == 0) return text;
        var tokens = new RetailTextToken[rawTokens.Count];
        for (int i = 0; i < rawTokens.Count; i++)
        {
            if (rawTokens[i] is not JsonObject t) continue;
            tokens[i] = new RetailTextToken(
                t["offset"]?.GetValue<int>() ?? 0,
                t["slot"]?.GetValue<int>() ?? 0,
                (t["kind"] ?? t["type"])?.GetValue<string>() ?? "");
        }
        return Fill(text, tokens, strings, numbers);
    }

    /// <summary>Whether a converted string centres its lines (the retail code fb 04).</summary>
    public static bool IsCentred(JsonObject? entry) =>
        entry?["tokens"] is JsonArray tokens
        && tokens.Any(t => t is JsonObject o && o["type"]?.GetValue<string>() == "centre");

    public static string Entry(JsonArray? list, int index, params string[] values) =>
        list != null && index >= 0 && index < list.Count ? Fill(list[index] as JsonObject, values) : "";
}
