using System.Text.RegularExpressions;
using Tomlyn.Model;

namespace Gladius.Build;

public sealed record ModSetting(string Key, string Label, string[] Choices, string Value)
{
    internal static List<ModSetting> Read(TomlTable manifest, IReadOnlyDictionary<string, string>? overrides, string path)
    {
        var result = new List<ModSetting>();
        if (manifest.TryGetValue("settings", out var raw))
        {
            if (raw is not TomlTable table) throw new InvalidDataException($"{path}: expected a settings table.");
            foreach (var (key, item) in table)
            {
                if (!Regex.IsMatch(key, @"^[a-zA-Z0-9_-]+$") || item is not TomlTable spec ||
                    !spec.TryGetValue("choices", out var list) || list is not TomlArray array ||
                    array.Count == 0 || array.Any(c => c is not string))
                    throw new InvalidDataException($"{path}: invalid setting '{key}'. Expected string choices.");
                var choices = array.Cast<string>().ToArray();
                string initial = Mod.Str(spec, "default", path);
                string value = overrides?.GetValueOrDefault(key) ?? initial;
                if (!choices.Contains(initial) || !choices.Contains(value))
                    throw new InvalidDataException($"{path}: {key} must be one of {string.Join(", ", choices)}.");
                result.Add(new(key, Mod.Str(spec, "label", path), choices, value));
            }
        }
        if (overrides != null)
            foreach (string key in overrides.Keys)
                if (!result.Any(s => s.Key == key))
                    throw new InvalidDataException($"{path}: unknown setting '{key}'.");
        return result;
    }

    internal static Patch Expand(Patch patch, List<ModSetting> settings)
    {
        if (settings.Count == 0) return patch;
        string Substitute(string text) => Regex.Replace(text, @"\$\{([a-zA-Z0-9_-]+)\}", match =>
            settings.Find(s => s.Key == match.Groups[1].Value)?.Value ??
            throw new InvalidDataException($"{patch.Source}: unknown setting {match.Value}."));
        return patch switch
        {
            SetPatch p => p with { Value = Substitute(p.Value) },
            ReplacePatch p => p with { With = Substitute(p.With) },
            ScriptStringPatch p => p with { With = Substitute(p.With) },
            _ => patch
        };
    }
}

public sealed record CatalogItem(string Directory, Mod? Mod, string? Error)
{
    public static IEnumerable<CatalogItem> Browse(string root)
    {
        root = Path.GetFullPath(root);
        if (File.Exists(Path.Combine(root, "mod.toml")))
            yield return Inspect(root);
        else
            foreach (string dir in System.IO.Directory.GetDirectories(root).Order(StringComparer.OrdinalIgnoreCase))
                if (File.Exists(Path.Combine(dir, "mod.toml"))) yield return Inspect(dir);
    }

    private static CatalogItem Inspect(string dir)
    {
        try { return new(dir, Mod.Load(dir), null); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or InvalidCastException or FormatException)
        {
            return new(dir, null, ex.Message);
        }
    }
}
