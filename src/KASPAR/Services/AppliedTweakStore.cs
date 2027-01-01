using System.Text.Json;
using System.Text.Json.Serialization;
using KASPAR.Models;
using KASPAR.Services.Tweaks;

namespace KASPAR.Services;

/// <summary>A tweak or a setting of a tool the user turned on that is no longer (fully) in place.</summary>
/// <param name="AppliedOnBuild">Null for a setting that was made in the window of its tool, which does not note the build.</param>
internal sealed record RevertedTweak(ScriptDefinition Script, string? AppliedOnBuild);

/// <summary>Remembers which tweaks the user turned on, and on which Windows build, in a small JSON file.</summary>
/// <remarks>Everything but the constructor throws an <see cref="IOException"/> while the file cannot be read.</remarks>
internal sealed class AppliedTweakStore(string path)
{
    /// <summary>Not under LocalAppData\KASPAR: that is Velopack's install folder and is wiped on uninstall.</summary>
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KASPAR", FileName(SignedInUser.Other?.Sid));

    /// <summary>One list per user, or tweaks of one would be reported as reverted to the next.</summary>
    internal static string FileName(string? otherUser) =>
        otherUser is null ? "applied-tweaks.json" : $"applied-tweaks-{otherUser}.json";

    private Dictionary<string, string>? _buildById;

    private Dictionary<string, string> BuildById => _buildById ??= Load();

    /// <summary>
    /// Remembers what a run turned on, as far as it is confirmed as on. The rest could never be told apart from a revert by
    /// Windows, and of the tool settings only some are watched.
    /// </summary>
    public void AddConfirmed(IEnumerable<ScriptDefinition> scripts, IRegistryReader reader) =>
        Add(scripts.Where(s => (!s.IsToolSetting || s.IsUndoneElsewhere is not null) && s.GetState(reader) == TweakState.On)
            .Select(s => s.Id).ToList(), WindowsBuild.Current(reader));

    public void Add(IEnumerable<string> ids, string build)
    {
        foreach (var id in ids)
        {
            BuildById[id] = build;
        }
        Save();
    }

    public void Remove(IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            BuildById.Remove(id);
        }
        Save();
    }

    /// <summary>
    /// Remembered tweaks that are now Off or Partial. Unknown is not reported, since nothing proves a change. Also the tool
    /// settings that were undone elsewhere, which the values saved for undoing them show.
    /// </summary>
    public IReadOnlyList<RevertedTweak> FindReverted(
        IEnumerable<ScriptDefinition> scripts, IRegistryReader reader, OriginalValueStore originals) =>
        scripts.Where(s => s.IsToolSetting
                ? IsUndoneElsewhere(s, originals)
                : BuildById.ContainsKey(s.Id) && s.GetState(reader) is TweakState.Off or TweakState.Partial)
            .Select(s => new RevertedTweak(s, BuildById.GetValueOrDefault(s.Id)))
            .ToList();

    private static bool IsUndoneElsewhere(ScriptDefinition script, OriginalValueStore originals)
    {
        try
        {
            return script.IsUndoneElsewhere?.Invoke(originals) == true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false; // As with Unknown, nothing proves a change.
        }
    }

    /// <summary>Leaves these as they are now and no longer reports them.</summary>
    public void Accept(IEnumerable<RevertedTweak> reverted, OriginalValueStore originals)
    {
        var scripts = reverted.Select(r => r.Script).ToList();
        scripts.ForEach(s => s.AcceptUndone?.Invoke(originals));
        Remove(scripts.Select(s => s.Id));
    }

    /// <summary>
    /// The tweaks KASPAR turned on that still have something to undo. Also those with a value saved for Revert: when a revert
    /// fails, the tweak is no longer remembered here, but the value is kept.
    /// </summary>
    public IReadOnlyList<ScriptDefinition> FindToUndo(
        IEnumerable<ScriptDefinition> scripts, IRegistryReader reader, OriginalValueStore originals) =>
        scripts.Where(s => s.Revert is not null && (s.HasSavedChange is { } hasSaved
                ? hasSaved(originals)
                : (BuildById.ContainsKey(s.Id) || s.RegistryValues?.HasSaved(originals) == true) && s.GetState(reader) != TweakState.Off))
            .ToList();

    private Dictionary<string, string> Load()
    {
        try
        {
            return SavedFile.Read(path) is { } json
                ? JsonSerializer.Deserialize(json, AppliedTweakJson.Default.DictionaryStringString) ?? []
                : [];
        }
        catch (JsonException)
        {
            return []; // damaged: start over rather than block the app
        }
    }

    /// <summary>Writes a temp file first, so a crash cannot leave a half-written list behind.</summary>
    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(BuildById, AppliedTweakJson.Default.DictionaryStringString));
        File.Move(temp, path, overwrite: true);
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class AppliedTweakJson : JsonSerializerContext;
