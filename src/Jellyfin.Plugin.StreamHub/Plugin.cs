// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using Jellyfin.Plugin.StreamHub.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.StreamHub;

/// <summary>
/// StreamHub: a catalog of what the household's streaming services offer, inside Jellyfin. A title
/// of the catalog has no video: playing it opens the title in the provider's own app or site (or on
/// a TV), and back in Jellyfin it asks whether it was watched.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>The plugin's id, fixed for every version.</summary>
    public static readonly Guid PluginId = new("6a3c1f6e-2f0b-4f55-9a9e-5c2b8f1d7e41");

    /// <summary>Initializes a new instance of the <see cref="Plugin"/> class.</summary>
    /// <param name="applicationPaths">Jellyfin's paths.</param>
    /// <param name="xmlSerializer">Jellyfin's serializer of the configuration.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        if (!Configuration.Initialized)
        {
            Configuration.Providers.AddRange(ProviderPresets.Defaults());
            Configuration.Initialized = true;
            SaveConfiguration();
        }
    }

    /// <summary>Gets the lock of the settings' changes by the plugin itself (the page's save, the
    /// share links' seeding), so neither works on what the other is replacing.</summary>
    internal static object ConfigurationLock { get; } = new();

    /// <summary>Gets the running instance (the configuration's holder).</summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => "StreamHub";

    /// <inheritdoc />
    public override string Description =>
        "A catalog of your streaming services in Jellyfin: play hands a title to the provider's app or your TV.";

    /// <inheritdoc />
    public override Guid Id => PluginId;

    /// <summary>
    /// The settings page's save: its share links carry no codes (the page never gets them), so an
    /// unchanged link keeps its stored code and a new one brings its own (<see cref="Sharing.ShareLinks.Merge"/>).
    /// </summary>
    /// <param name="configuration">The settings the page sent.</param>
    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        lock (ConfigurationLock)
        {
            if (configuration is PluginConfiguration incoming)
            {
                var key = Sharing.ShareLinks.Key(System.IO.Path.Combine(DataFolderPath, "share-links.key"));
                Sharing.ShareLinks.MergeSettings(incoming, Configuration, key);
            }

            base.UpdateConfiguration(configuration);
        }
    }

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = Name,
            EmbeddedResourcePath = string.Format(
                CultureInfo.InvariantCulture, "{0}.Configuration.configPage.html", GetType().Namespace),
        };
    }
}
