using System.Text;
using Gladius.Build;
using Xunit;

namespace Gladius.Formats.Tests;

public class ModListScreenTests
{
    private const string Faq = "1,\"Battle\",\"Q one?\",\"A one, with a comma.\"\r\n" +
                               "2,\"General\",\"Q two?\",\"A two.\"\r\n" +
                               "94,\"Battle\",\"Dropped by the game?\",\"Yes, ids stop at 93.\"\r\n";

    [Fact]
    public void Question_takes_the_highest_free_id()
    {
        string result = ModListScreen.AddQuestion(Faq, "Answer.")!;
        Assert.StartsWith(Faq, result);
        Assert.EndsWith("93,\"General\",\"Which mods are installed?\",\"Answer.\"\r\n", result);

        // 93 taken (by this or a mod): the next free id down.
        Assert.EndsWith("\r\n92,\"General\",\"Which mods are installed?\",\"Answer.\"\r\n",
                        ModListScreen.AddQuestion(result, "Answer.")!);
    }

    [Fact]
    public void No_free_id_returns_null()
    {
        var full = string.Concat(Enumerable.Range(0, 94).Select(i => $"{i},\"General\",\"q\",\"a\"\n"));
        Assert.Null(ModListScreen.AddQuestion(full, "Answer."));
    }

    [Fact]
    public void Answer_lists_mods_and_conflicts()
    {
        var rows = new[] { new ModListRow("Alpha", "1.0", true), new ModListRow("Beta", "2.0", false) };
        Assert.Equal("<b>On:</b> Alpha 1.0. <b>Off:</b> Beta 2.0. <b>Conflicts:</b> none. " +
                     "To change mods, use gmm on the PC, then run gmm install.",
                     ModListScreen.Answer(rows, []));

        string withConflict = ModListScreen.Answer(rows, ["data/x.tok: b sets K, overriding a."]);
        Assert.Contains("<b>Conflicts (1):</b> data/x.tok: b sets K, overriding a.", withConflict);
    }

    [Fact]
    public void Long_conflict_lists_are_cut_short()
    {
        var conflicts = Enumerable.Range(0, 40).Select(i => $"data/config/file{i}.tok: mod-b sets KEY{i}, overriding mod-a.").ToList();
        string answer = ModListScreen.Answer([new ModListRow("Alpha", "1.0", true)], conflicts);
        Assert.True(answer.Length <= ModListScreen.MaxAnswer, answer.Length.ToString());
        Assert.Contains("gmm status on the PC lists them all", answer);
        Assert.EndsWith("then run gmm install.", answer);
    }

    [Fact]
    public void Apply_builds_on_changes_from_mods_and_removes_quotes()
    {
        var changed = new Dictionary<string, byte[]> { [ModListScreen.FaqFile] = Encoding.Latin1.GetBytes(Faq.Replace("A two.", "Modded.")) };
        Assert.True(ModListScreen.Apply(changed, _ => Encoding.Latin1.GetBytes(Faq),
                                        [new ModListRow("The \"Best\" Mod", "1.0", true)], []));
        string faq = Encoding.Latin1.GetString(changed[ModListScreen.FaqFile]);
        Assert.Contains("Modded.", faq);
        Assert.Contains("The 'Best' Mod 1.0", faq);
    }
}
