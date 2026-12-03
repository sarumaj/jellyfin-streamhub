// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.StreamHub.Catalog;

/// <summary>The placeholders on disk: a folder per title, a .strm file per film or aired episode.</summary>
public static partial class CatalogFiles
{
    /// <summary>The address in every placeholder: nothing answers it, as nothing is to be played; the
    /// web script hands the title to its provider instead.</summary>
    public const string Handoff = "https://streamhub.invalid/";

    /// <summary>The folder of each kind below the catalog's root.</summary>
    public static readonly IReadOnlyDictionary<string, string> KindFolder = new Dictionary<string, string>
    {
        ["movie"] = "movies",
        ["tv"] = "shows",
    };

    /// <summary>The folder's name, as Jellyfin matches it with TMDB: Title (Year) [tmdbid-N].</summary>
    /// <param name="title">The title.</param>
    /// <returns>The name.</returns>
    public static string FolderName(Title title)
    {
        ArgumentNullException.ThrowIfNull(title);
        var clean = Unsafe().Replace(title.Name, string.Empty).Trim().TrimEnd('.');
        if (clean.Length == 0)
        {
            clean = "Untitled";
        }

        return title.Year.Length > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{clean} ({title.Year}) [tmdbid-{title.TmdbId}]")
            : string.Create(CultureInfo.InvariantCulture, $"{clean} [tmdbid-{title.TmdbId}]");
    }

    /// <summary>The title's files relative to its folder: .strm name to its content.</summary>
    /// <param name="title">The title.</param>
    /// <param name="episodes">A series' aired episodes, [season, episode].</param>
    /// <returns>The files.</returns>
    public static Dictionary<string, string> Wanted(Title title, IEnumerable<int[]> episodes)
    {
        ArgumentNullException.ThrowIfNull(title);
        var name = FolderName(title);
        var target = string.Create(CultureInfo.InvariantCulture, $"{Handoff}{title.Kind}/{title.TmdbId}\n");
        if (title.Kind == "movie")
        {
            return new Dictionary<string, string> { [name + ".strm"] = target };
        }

        var clean = name[..name.LastIndexOf(" [tmdbid-", StringComparison.Ordinal)];
        return episodes.ToDictionary(
            e => string.Create(CultureInfo.InvariantCulture, $"Season {e[0]:00}/{clean} S{e[0]:00}E{e[1]:00}.strm"),
            _ => target);
    }

    /// <summary>Makes the folder hold exactly these .strm files.</summary>
    /// <param name="folder">The title's folder.</param>
    /// <param name="files">The files.</param>
    /// <returns>Whether anything changed.</returns>
    public static bool Write(string folder, IReadOnlyDictionary<string, string> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var changed = false;
        foreach (var (relative, content) in files)
        {
            var path = Path.Combine(folder, relative);
            if (File.Exists(path) && File.ReadAllText(path) == content)
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            changed = true;
        }

        if (!Directory.Exists(folder))
        {
            return changed;
        }

        foreach (var path in Directory.EnumerateFiles(folder, "*.strm", SearchOption.AllDirectories).ToList())
        {
            var relative = Path.GetRelativePath(folder, path).Replace('\\', '/');
            if (!files.ContainsKey(relative))
            {
                File.Delete(path);
                changed = true;
            }
        }

        foreach (var dir in Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).ToList())
        {
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>The state's key (movie:&lt;id&gt;, tv:&lt;id&gt;) of a placeholder's path below the root.</summary>
    /// <param name="path">The item's path.</param>
    /// <param name="root">The catalog's root.</param>
    /// <returns>The key, or null for a path not of the catalog.</returns>
    public static string? KeyOfPath(string? path, string root)
    {
        if (path is null || !path.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = path[(root.TrimEnd('/').Length + 1)..].Split('/');
        if (parts.Length < 2)
        {
            return null;
        }

        var kind = KindFolder.FirstOrDefault(k => k.Value == parts[0]).Key;
        var match = TmdbId().Match(parts[1]);
        return kind is null || !match.Success ? null : kind + ":" + match.Groups[1].Value;
    }

    [GeneratedRegex("[<>:\"/\\\\|?*\\x00-\\x1f]")]
    private static partial Regex Unsafe();

    [GeneratedRegex(@"\[tmdbid-(\d+)\]")]
    private static partial Regex TmdbId();
}
