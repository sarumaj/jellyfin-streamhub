// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Jellyfin.Plugin.StreamHub.Configuration;

namespace Jellyfin.Plugin.StreamHub.Sharing;

/// <summary>A share link as the plugin uses it: its code, id, label and folder.</summary>
/// <param name="Id">The id (<see cref="ShareLinks.IdOf"/>).</param>
/// <param name="Code">The access code (a credential).</param>
/// <param name="Label">The label, never empty.</param>
/// <param name="Folder">Its folder's name in the library, unique among the links.</param>
/// <param name="MaxHeight">The best quality to play and save.</param>
public sealed record ActiveLink(string Id, string Code, string Label, string Folder, int MaxHeight)
{
    /// <inheritdoc />
    public override string ToString() => $"{Label} [{Id}]";
}

/// <summary>
/// The share links: their format, ids, masking, the settings page's save, and the seed file a
/// deployment may write (named by the environment variable <see cref="FileVariable"/>), whose
/// links are added to the settings once each. No Jellyfin types.
/// </summary>
public static partial class ShareLinks
{
    /// <summary>The environment variable naming a seed file of share links (JSON), each added to the settings once.</summary>
    public const string FileVariable = "STREAMHUB_SHARE_LINKS_FILE";

    /// <summary>The site of the one kind of share link known.</summary>
    public const string Host = "stream.jw.org";

    /// <summary>What a masked code shows.</summary>
    public const string MaskedCode = "••••-••••-••••-••••";

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>The code of a link: the share link as given (the site's address and its code) or the bare code.</summary>
    /// <param name="link">What was entered.</param>
    /// <returns>The code, or null for anything else.</returns>
    public static string? CodeOf(string? link)
    {
        var text = (link ?? string.Empty).Trim();
        if (Code().IsMatch(text))
        {
            return text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !string.Equals(uri.Host, Host, StringComparison.OrdinalIgnoreCase) || !uri.IsDefaultPort
            || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0)
        {
            return null;
        }

        var path = uri.AbsolutePath.Trim('/');
        return Code().IsMatch(path) ? path : null;
    }

    /// <summary>A link's id: an HMAC of its code with the plugin's key, cut to 16 hex digits. It
    /// stays the same for the same code and key, and does not reveal the code.</summary>
    /// <param name="key">The plugin's key (<see cref="Key"/>).</param>
    /// <param name="code">The code.</param>
    /// <returns>The id.</returns>
    public static string IdOf(byte[] key, string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        var hash = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("share-link:" + code));
        return Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }

    /// <summary>The text with every code in it masked (the known ones and anything shaped like one).</summary>
    /// <param name="text">A message, address or error.</param>
    /// <param name="codes">The codes known.</param>
    /// <returns>It, masked.</returns>
    public static string Mask(string? text, params string[] codes)
    {
        var masked = text ?? string.Empty;
        foreach (var code in (codes ?? Array.Empty<string>()).Where(c => !string.IsNullOrEmpty(c)))
        {
            masked = masked.Replace(code, MaskedCode, StringComparison.OrdinalIgnoreCase);
        }

        return CodeLike().Replace(masked, MaskedCode);
    }

    /// <summary>The plugin's key for the links' ids and the play addresses: 32 random bytes in a
    /// file, made on first use.</summary>
    /// <param name="path">The key's file.</param>
    /// <returns>The key.</returns>
    public static byte[] Key(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        for (var attempt = 0; ; attempt++)
        {
            if (File.Exists(path))
            {
                var existing = Convert.FromBase64String(File.ReadAllText(path).Trim());
                if (existing.Length >= 32)
                {
                    return existing;
                }

                if (attempt > 0)
                {
                    throw new IOException("The share links' key file is damaged: " + path);
                }
            }

            // Made once: CreateNew fails if another caller made it first, which is then read.
            var key = RandomNumberGenerator.GetBytes(32);
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                using (var file = new FileStream(path, options))
                {
                    file.Write(Encoding.ASCII.GetBytes(Convert.ToBase64String(key)));
                }

                return key;
            }
            catch (IOException) when (File.Exists(path) && attempt == 0)
            {
                // Another caller made it a moment ago: read theirs.
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>The links of a seed file: a JSON list of {Url, Label, MaxHeight} (or
    /// {"links": [...]}).</summary>
    /// <param name="path">The file.</param>
    /// <returns>Its links.</returns>
    public static List<ShareLink> ReadFile(string path)
    {
        var text = File.ReadAllText(path);
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var list = document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("links", out var links)
            ? links
            : document.RootElement;
        // Its own shape: the settings' ShareLink keeps its code out of JSON.
        return (list.Deserialize<List<FileLink?>>(Json) ?? new List<FileLink?>())
            .OfType<FileLink>()
            .Select(l => new ShareLink { Url = l.Url ?? string.Empty, Label = l.Label ?? string.Empty, MaxHeight = l.MaxHeight })
            .ToList();
    }

    /// <summary>Adds a seed file's links to the settings, each once: a link whose id the settings
    /// have seeded before is left as the settings have it (edited, or removed), a link the settings
    /// hold already only gets its id remembered.</summary>
    /// <param name="config">The settings (changed in place).</param>
    /// <param name="seeds">The seed file's links.</param>
    /// <param name="key">The plugin's key.</param>
    /// <param name="notes">Notes about seeds left out.</param>
    /// <returns>Whether the settings changed (to be saved).</returns>
    public static bool Seed(PluginConfiguration config, IEnumerable<ShareLink> seeds, byte[] key, List<string>? notes = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(seeds);
        var known = config.ShareLinks.Select(l => CodeOf(l.Url)).OfType<string>().Select(c => IdOf(key, c)).ToHashSet(StringComparer.Ordinal);
        var seeded = config.ShareLinkSeeds.ToHashSet(StringComparer.Ordinal);
        var changed = false;
        var position = 0;
        foreach (var seed in seeds)
        {
            position++;
            if (CodeOf(seed.Url) is not { } code)
            {
                notes?.Add(string.Create(CultureInfo.InvariantCulture, $"Seed {position}: not a share link, left out"));
                continue;
            }

            var id = IdOf(key, code);
            if (!seeded.Add(id))
            {
                continue;
            }

            config.ShareLinkSeeds.Add(id);
            changed = true;
            if (known.Add(id))
            {
                config.ShareLinks.Add(new ShareLink
                {
                    Id = id,
                    Url = seed.Url.Trim(),
                    Label = Mask(seed.Label, code).Trim(),
                    MaxHeight = seed.MaxHeight > 0 ? seed.MaxHeight : 720,
                });
            }
        }

        return changed;
    }

    /// <summary>The links in use: the settings'. Those without a valid code are left out (a note
    /// says which, by position).</summary>
    /// <param name="config">The settings.</param>
    /// <param name="key">The plugin's key.</param>
    /// <param name="notes">Notes about the links left out.</param>
    /// <returns>The links, each with a unique folder.</returns>
    public static List<ActiveLink> Active(PluginConfiguration config, byte[] key, List<string>? notes = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var source = config.ShareLinks;
        var result = new List<ActiveLink>();
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < source.Count; i++)
        {
            var link = source[i];
            var code = CodeOf(link.Url);
            if (code is null)
            {
                notes?.Add(string.Create(CultureInfo.InvariantCulture, $"Link {i + 1}: not a share link, left out"));
                continue;
            }

            var id = IdOf(key, code);
            if (!ids.Add(id))
            {
                notes?.Add(string.Create(CultureInfo.InvariantCulture, $"Link {i + 1}: listed twice, the first kept"));
                continue;
            }

            // A code pasted into the label by mistake stays secret too.
            var label = Feeds.FeedSync.Clean(Mask(link.Label, code));
            label = label.Length > 0 ? label : string.Create(CultureInfo.InvariantCulture, $"Link {i + 1}");
            var folder = label;
            for (var n = 2; !folders.Add(folder); n++)
            {
                folder = string.Create(CultureInfo.InvariantCulture, $"{label} ({n})");
            }

            result.Add(new ActiveLink(id, code, label, folder, link.MaxHeight > 0 ? link.MaxHeight : 720));
        }

        return result;
    }

    /// <summary>The settings the page saves: its links merged (<see cref="Merge"/>), and the seeded
    /// ids kept (the page may have read them before a seed was added).</summary>
    /// <param name="incoming">The settings the page sent (changed in place).</param>
    /// <param name="current">The settings stored now.</param>
    /// <param name="key">The plugin's key.</param>
    public static void MergeSettings(PluginConfiguration incoming, PluginConfiguration current, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(current);
        var seen = incoming.ShareLinkSeeds.ToHashSet(StringComparer.Ordinal);
        incoming.ShareLinks = Merge(incoming.ShareLinks, current.ShareLinks, key);

        // Links seeded after the page read the settings: it could not show them, so its save does
        // not remove them (a removal is a save that knew the seed).
        var kept = incoming.ShareLinks.Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var link in current.ShareLinks)
        {
            if (CodeOf(link.Url) is { } code && IdOf(key, code) is var id && !seen.Contains(id)
                && current.ShareLinkSeeds.Contains(id, StringComparer.Ordinal) && kept.Add(id))
            {
                incoming.ShareLinks.Add(new ShareLink { Id = id, Url = link.Url, Label = link.Label, MaxHeight = link.MaxHeight });
            }
        }

        incoming.ShareLinkSeeds = current.ShareLinkSeeds.Union(incoming.ShareLinkSeeds, StringComparer.Ordinal).ToList();
    }

    /// <summary>The settings page's list on save: a new link's code replaces the old, an unchanged
    /// row (by id) keeps its code, a row without either goes; ids are derived again.</summary>
    /// <param name="incoming">The rows the page sent (no codes, but new links in NewUrl).</param>
    /// <param name="current">The links stored now.</param>
    /// <param name="key">The plugin's key.</param>
    /// <returns>The links to store.</returns>
    public static List<ShareLink> Merge(IEnumerable<ShareLink> incoming, IEnumerable<ShareLink> current, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(current);
        var byId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var link in current)
        {
            if (CodeOf(link.Url) is { } code)
            {
                byId.TryAdd(IdOf(key, code), link.Url);

                // The id stored too: a key made anew (its file lost) does not lose the links.
                if (link.Id.Length > 0)
                {
                    byId.TryAdd(link.Id, link.Url);
                }
            }
        }

        var merged = new List<ShareLink>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in incoming)
        {
            var url = row.NewUrl.Trim().Length > 0 ? row.NewUrl.Trim()
                : row.Url.Length > 0 ? row.Url
                : byId.GetValueOrDefault(row.Id, string.Empty);

            // A link entered twice is kept once (the first row).
            if (CodeOf(url) is not { } code || !ids.Add(IdOf(key, code)))
            {
                continue;
            }

            merged.Add(new ShareLink
            {
                Id = IdOf(key, code),
                Url = url,
                Label = Mask(row.Label, code).Trim(),
                MaxHeight = row.MaxHeight > 0 ? row.MaxHeight : 720,
            });
        }

        return merged;
    }

    private sealed record FileLink(string? Url, string? Label, int MaxHeight);

    [GeneratedRegex("^[0-9A-Za-z]{4}-[0-9A-Za-z]{4}-[0-9A-Za-z]{4}-[0-9A-Za-z]{4}$")]
    private static partial Regex Code();

    [GeneratedRegex(@"(?<![0-9A-Za-z])[0-9A-Za-z]{4}-[0-9A-Za-z]{4}-[0-9A-Za-z]{4}-[0-9A-Za-z]{4}(?![0-9A-Za-z])")]
    private static partial Regex CodeLike();
}
