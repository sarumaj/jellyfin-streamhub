// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using System.Text.Json;

namespace Jellyfin.Plugin.StreamHub.Catalog;

/// <summary>
/// The catalog's state on disk (catalog-state.json in the plugin's data folder): written by the
/// sync task, read by it and by the metadata provider, which keeps the file's last version.
/// </summary>
public static class CatalogStateStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly object Lock = new();
    private static (string Path, DateTime Written, CatalogState State)? _cached;

    /// <summary>The state file's path.</summary>
    /// <returns>It.</returns>
    public static string StatePath()
        => Path.Combine(Plugin.Instance?.DataFolderPath ?? Path.GetTempPath(), "catalog-state.json");

    /// <summary>The state as the file has it (an empty one before the first run).</summary>
    /// <param name="path">The file.</param>
    /// <returns>The state.</returns>
    public static CatalogState Load(string path)
    {
        lock (Lock)
        {
            if (!File.Exists(path))
            {
                return new CatalogState();
            }

            var written = File.GetLastWriteTimeUtc(path);
            if (_cached is { } c && c.Path == path && c.Written == written)
            {
                return c.State;
            }

            var state = JsonSerializer.Deserialize<CatalogState>(File.ReadAllText(path)) ?? new CatalogState();
            _cached = (path, written, state);
            return state;
        }
    }

    /// <summary>Writes the state (through a temporary file, so a reader never sees half of it).</summary>
    /// <param name="path">The file.</param>
    /// <param name="state">The state.</param>
    public static void Save(string path, CatalogState state)
    {
        lock (Lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(state, Json));
            File.Move(temporary, path, overwrite: true);
            _cached = null;
        }
    }
}
