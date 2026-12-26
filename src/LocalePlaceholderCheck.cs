namespace Cthangover.LocaleAtlas
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text;
    using System.Text.RegularExpressions;

    /// <summary>
    /// Compares the last loadable value of a key in each language. Collections precede
    /// active mods. An inactive package contributes only its missing manifest titles to
    /// the game and is checked independently for its other keys.
    /// </summary>
    internal sealed class LocalePlaceholderCheck
    {
        private const string Directive = "# locale-atlas allow-repeat ";
        private static readonly Regex Token = new(
            @"\{\{|\}\}|\{(?<name>[A-Za-z0-9_]*)(?:,\s*-?\d+)?(?::[^{}]*)?\}", RegexOptions.Compiled);
        private readonly Dictionary<string, int> priority = new(StringComparer.Ordinal);

        internal LocalePlaceholderCheck(IReadOnlyList<string> mods, IReadOnlyCollection<string> activeMods)
        {
            var active = activeMods == null ? null : new HashSet<string>(activeMods, StringComparer.Ordinal);
            for (var i = 0; i < mods.Count; i++)
            {
                var id = mods[i];
                if (id.StartsWith(LocaleAtlasBuilder.CollectionSourcePrefix, StringComparison.Ordinal))
                    priority[id] = i;
                else if (active == null || active.Contains(id))
                    priority[id] = mods.Count + i;
            }
        }

        // A directive belongs to the immediately following declaration only.
        internal static string AllowedRepeats(string previous)
        {
            if (previous == null) return null;
            var text = previous.Trim();
            return text.StartsWith(Directive, StringComparison.Ordinal) ? text.Substring(Directive.Length).Trim() : null;
        }

        internal void Analyze(LocaleKeyRow row, LocaleAtlasResult result)
        {
            if (row.Declarations.Count < 2 || !ContainsToken(row)) return;
            var winners = new List<LocaleEntry>();
            Dictionary<string, Dictionary<string, LocaleEntry>> installed = null;
            foreach (var entries in row.Declarations.Values)
            {
                LocaleEntry winner = null;
                var highest = -1;
                foreach (var entry in entries)
                {
                    if (entry.File.LastIndexOf('/') != "locale".Length
                        || !entry.File.EndsWith(".properties", StringComparison.Ordinal)) continue;
                    if (!priority.TryGetValue(entry.ModId, out var rank))
                    {
                        if (row.Key != $"mod_{entry.ModId}_name" && row.Key != $"mod_{entry.ModId}_desc")
                        {
                            installed ??= new(StringComparer.Ordinal);
                            if (!installed.TryGetValue(entry.ModId, out var local))
                                installed[entry.ModId] = local = new(StringComparer.Ordinal);
                            local[entry.Language] = entry;
                            continue;
                        }
                        rank = -1;
                    }

                    // Within one provider, keep enumeration order and then line order.
                    if (rank < highest) continue;
                    highest = rank;
                    winner = entry;
                }

                if (winner != null) winners.Add(winner);
            }

            Compare(winners, result);
            if (installed != null)
                foreach (var local in installed.Values) Compare(local.Values, result);
        }

        private static bool ContainsToken(LocaleKeyRow row)
        {
            foreach (var entries in row.Declarations.Values)
                foreach (var entry in entries)
                    if (entry.Value.Contains('{')) return true;
            return false;
        }

        private void Compare(ICollection<LocaleEntry> entries, LocaleAtlasResult result)
        {
            if (entries.Count < 2) return;
            var values = new List<(LocaleEntry Entry, SortedDictionary<string, int> Counts, string Text)>();
            var frequencies = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                // A final empty value has its own key_empty diagnostic and must not reveal a shadowed value.
                if (entry.Value.Length == 0) continue;
                var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
                foreach (Match match in Token.Matches(entry.Value))
                {
                    var name = match.Groups["name"];
                    if (!name.Success) continue;
                    var key = "{" + name.Value + "}";
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
                var text = Describe(counts);
                frequencies[text] = frequencies.GetValueOrDefault(text) + 1;
                values.Add((entry, counts, text));
            }

            if (frequencies.Count < 2) return;
            // Prefer a common unannotated signature. For a tie, compare an override
            // against its base, then prefer Russian and stable ordinal language order.
            var baseline = values[0];
            foreach (var value in values)
            {
                var order = Score(value.Entry, frequencies[value.Text]).CompareTo(
                    Score(baseline.Entry, frequencies[baseline.Text]));
                if (order < 0 || order == 0 && string.CompareOrdinal(value.Entry.Language, baseline.Entry.Language) < 0)
                    baseline = value;
            }

            foreach (var value in values)
            {
                if (value.Text == baseline.Text) continue;
                var sameNames = value.Counts.Keys.SequenceEqual(baseline.Counts.Keys);
                if (sameNames && Permitted(value.Entry, value.Counts, baseline.Entry, baseline.Counts)) continue;
                var entry = value.Entry;
                result.Findings.Add(new LocaleFinding
                {
                    Severity = LocaleSeverity.Warning,
                    Code = sameNames ? "placeholder_count_mismatch" : "placeholder_mismatch",
                    ModId = entry.ModId, Key = entry.Key, Language = entry.Language, File = entry.File, Line = entry.Line,
                    Message = $"{Source(entry)} {value.Text} vs {Source(baseline.Entry)} {baseline.Text}"
                });
            }
        }

        private (bool Annotated, int Frequency, int Rank, bool Secondary) Score(LocaleEntry entry, int frequency)
            => (entry.AllowedRepeats != null, -frequency, priority.GetValueOrDefault(entry.ModId, -1), entry.Language != "ru");

        private static bool Permitted(LocaleEntry a, SortedDictionary<string, int> left,
            LocaleEntry b, SortedDictionary<string, int> right)
        {
            foreach (var pair in left)
            {
                var count = right[pair.Key];
                if (pair.Value == count) continue;
                var repeated = pair.Value > count ? a : b;
                if (repeated.AllowedRepeats == null
                    || !repeated.AllowedRepeats.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(pair.Key))
                    return false;
            }
            return true;
        }

        private static string Source(LocaleEntry entry)
            => $"{entry.Language} ({entry.ModId}/{entry.File}:{entry.Line})";

        private static string Describe(SortedDictionary<string, int> counts)
        {
            if (counts.Count == 0) return "none";
            var text = new StringBuilder();
            foreach (var pair in counts)
            {
                if (text.Length != 0) text.Append(' ');
                text.Append(pair.Key).Append('×').Append(pair.Value);
            }
            return text.ToString();
        }
    }
}
