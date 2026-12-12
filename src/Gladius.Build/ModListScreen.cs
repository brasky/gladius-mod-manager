using System.Text;
using System.Text.RegularExpressions;

namespace Gladius.Build;

/// <summary>One row on the in-game mod list.</summary>
public sealed record ModListRow(string Name, string Version, bool Enabled);

/// <summary>
/// Shows the installed mods in the game: a "Which mods are installed?" question in the school's
/// Questions screen (General), answered with the mod list and any conflicts.
/// </summary>
/// <remarks>
/// <para>The main menu can't be used: its handler (XBE 0xFE2B0) only acts on the entry names NewGame,
/// LoadGame, Options and MP and ignores anything else.</para>
/// <para>The FAQ comes from <c>data/config/faq_eng.csv</c>: <c>id,"Category","Question","Answer"</c>
/// per line. The loader (XBE 0x30276) keeps ids 0 to 93 (an array of 0x5E), takes the category from a
/// fixed list (Battle, General, League, School, Shop), and reads each text field into a 1 KB buffer.
/// The shipped file uses 1 to 92 and 94 (which the game drops), so 93 is free.
/// <c>&lt;b&gt;...&lt;/b&gt;</c> makes bold text.</para>
/// </remarks>
public static class ModListScreen
{
    public const string FaqFile = "data/config/faq_eng.csv";
    public const string Question = "Which mods are installed?";
    public const int MaxAnswer = 480; // the longest shipped answer is ~430 characters

    private const int MaxId = 93;
    private static readonly Encoding Text = Encoding.Latin1;
    private static readonly Regex Id = new(@"^\s*(\d+)\s*,", RegexOptions.Multiline);

    /// <summary>Adds the question to <paramref name="changed"/> (archive path to new contents), on top of
    /// whatever the mods already did to the FAQ. Returns false when no id is free.</summary>
    public static bool Apply(IDictionary<string, byte[]> changed, Func<string, byte[]?> readOriginal,
                             IReadOnlyList<ModListRow> rows, IReadOnlyCollection<string> conflicts)
    {
        string faq = Text.GetString(
            changed.TryGetValue(FaqFile, out var b) ? b
                : readOriginal(FaqFile) ?? throw new InvalidDataException($"'{FaqFile}' is not in the game archive."));
        string? result = AddQuestion(faq, Answer(rows, conflicts));
        if (result == null) return false;
        changed[FaqFile] = Text.GetBytes(result);
        return true;
    }

    /// <summary>Appends the question with the highest free id, or returns null when none is free.</summary>
    public static string? AddQuestion(string faq, string answer)
    {
        var used = Id.Matches(faq).Select(m => int.Parse(m.Groups[1].Value)).ToHashSet();
        int id = Enumerable.Range(0, MaxId + 1).Reverse().Where(i => !used.Contains(i)).DefaultIfEmpty(-1).First();
        if (id < 0) return null;
        string newline = faq.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string line = $"{id},\"General\",\"{Question}\",\"{Clean(answer)}\"";
        if (faq.Length > 0 && !faq.EndsWith('\n')) faq += newline;
        return faq + line + newline;
    }

    /// <summary>The answer text: mods on, mods off, conflicts. Long conflict lists are cut short.</summary>
    public static string Answer(IReadOnlyList<ModListRow> rows, IReadOnlyCollection<string> conflicts)
    {
        static string List(IEnumerable<ModListRow> r) =>
            r.Any() ? string.Join(", ", r.Select(m => string.IsNullOrEmpty(m.Version) ? m.Name : $"{m.Name} {m.Version}")) : "none";

        var sb = new StringBuilder();
        sb.Append($"<b>On:</b> {List(rows.Where(r => r.Enabled))}. ");
        if (rows.Any(r => !r.Enabled)) sb.Append($"<b>Off:</b> {List(rows.Where(r => !r.Enabled))}. ");
        const string tail = "To change mods, use gmm on the PC, then run gmm install.";
        if (conflicts.Count == 0)
        {
            sb.Append("<b>Conflicts:</b> none. ").Append(tail);
            return Cap(sb.ToString());
        }

        sb.Append($"<b>Conflicts ({conflicts.Count}):</b> ");
        const string more = "... (gmm status on the PC lists them all) ";
        string head = sb.ToString();
        string body = string.Join(" ", conflicts);
        int room = MaxAnswer - head.Length - tail.Length - 1;
        if (body.Length > room) body = body[..Math.Max(0, room - more.Length)].TrimEnd() + more;
        return Cap(head + body.TrimEnd() + " " + tail);
    }

    private static string Cap(string text) => text.Length <= MaxAnswer ? text : text[..(MaxAnswer - 3)] + "...";

    // A quoted CSV field, read into a 1 KB buffer: no quotes, no line breaks.
    private static string Clean(string text)
    {
        string cleaned = new(text.Select(c => c is '"' ? '\'' : char.IsControl(c) || c > 0xFF ? ' ' : c).ToArray());
        return cleaned.Length < 1000 ? cleaned : cleaned[..999];
    }
}
