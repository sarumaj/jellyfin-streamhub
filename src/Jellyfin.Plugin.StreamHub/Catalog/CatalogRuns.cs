// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Jellyfin.Plugin.StreamHub.Catalog;

/// <summary>One run of the catalog's sync, as the settings page shows it.</summary>
public class CatalogRun
{
    /// <summary>Gets or sets when it started (UTC).</summary>
    public DateTime StartedUtc { get; set; }

    /// <summary>Gets or sets when it ended (UTC).</summary>
    public DateTime FinishedUtc { get; set; }

    /// <summary>Gets or sets how it ended: succeeded, failed, cancelled, or skipped (no TMDB key).</summary>
    public string Outcome { get; set; } = string.Empty;

    /// <summary>Gets or sets why it failed, without the TMDB key; "" otherwise.</summary>
    public string Error { get; set; } = string.Empty;

    /// <summary>Gets or sets the titles the providers offered.</summary>
    public int Titles { get; set; }

    /// <summary>Gets or sets the folders written or changed.</summary>
    public int Written { get; set; }

    /// <summary>Gets or sets the titles no provider offers, kept for the grace days.</summary>
    public int Ended { get; set; }

    /// <summary>Gets or sets the titles removed after the grace days.</summary>
    public int Removed { get; set; }

    /// <summary>Gets or sets Jellyfin's items whose marks were set.</summary>
    public int Updated { get; set; }

    /// <summary>Gets or sets the run's notes (titles left out).</summary>
    public List<string> Notes { get; set; } = new();
}

/// <summary>
/// The last runs of the sync (catalog-runs.json in the plugin's data folder), the newest first:
/// Jellyfin's Scheduled Tasks keep only the last one, without what it did.
/// </summary>
public static class CatalogRuns
{
    /// <summary>How many runs are kept.</summary>
    public const int Kept = 20;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly object Lock = new();

    /// <summary>The file's path.</summary>
    /// <returns>It.</returns>
    public static string HistoryPath()
        => Path.Combine(Plugin.Instance?.DataFolderPath ?? Path.GetTempPath(), "catalog-runs.json");

    /// <summary>The runs the file has, the newest first (none before the first, or when it is unreadable).</summary>
    /// <param name="path">The file.</param>
    /// <returns>The runs.</returns>
    public static List<CatalogRun> Load(string path)
    {
        lock (Lock)
        {
            if (!File.Exists(path))
            {
                return new List<CatalogRun>();
            }

            try
            {
                return JsonSerializer.Deserialize<List<CatalogRun>>(File.ReadAllText(path)) ?? new List<CatalogRun>();
            }
            catch (JsonException)
            {
                return new List<CatalogRun>();
            }
        }
    }

    /// <summary>Adds a run as the newest, keeping the last <see cref="Kept"/>.</summary>
    /// <param name="path">The file.</param>
    /// <param name="run">The run.</param>
    public static void Record(string path, CatalogRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        lock (Lock)
        {
            var runs = Load(path);
            runs.Insert(0, run);
            if (runs.Count > Kept)
            {
                runs.RemoveRange(Kept, runs.Count - Kept);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(runs, Json));
            File.Move(temporary, path, overwrite: true);
        }
    }

    /// <summary>An error's message without the secret, for the page (HTTP errors already leave out api_key's value).</summary>
    /// <param name="message">The message.</param>
    /// <param name="secret">The TMDB key.</param>
    /// <returns>The message.</returns>
    public static string Redact(string message, string secret)
    {
        ArgumentNullException.ThrowIfNull(message);
        return string.IsNullOrEmpty(secret) ? message : message.Replace(secret, "***", StringComparison.Ordinal);
    }
}
