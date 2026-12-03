// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.StreamHub.Catalog;

/// <summary>Wikidata's SPARQL endpoint: the providers' own ids of titles, by their TMDB ids.</summary>
public class WikidataClient
{
    /// <summary>Wikidata's SPARQL endpoint.</summary>
    public static readonly Uri DefaultEndpoint = new("https://query.wikidata.org/sparql");

    /// <summary>TMDB's ids on Wikidata, by kind.</summary>
    public static readonly IReadOnlyDictionary<string, string> TmdbProperty = new Dictionary<string, string>
    {
        ["movie"] = "P4947",
        ["tv"] = "P4983",
    };

    private readonly HttpClient _client;
    private readonly Uri _endpoint;

    /// <summary>Initializes a new instance of the <see cref="WikidataClient"/> class.</summary>
    /// <param name="client">The HTTP client.</param>
    /// <param name="endpoint">The endpoint (tests: a stand-in).</param>
    public WikidataClient(HttpClient client, Uri? endpoint = null)
    {
        _client = client;
        _endpoint = endpoint ?? DefaultEndpoint;
    }

    /// <summary>SPARQL: the items with these TMDB ids (of a kind), and their values of the properties.</summary>
    /// <param name="kind">movie or tv.</param>
    /// <param name="tmdbIds">TMDB's ids.</param>
    /// <param name="properties">The providers' properties.</param>
    /// <returns>The query.</returns>
    public static string Query(string kind, IEnumerable<int> tmdbIds, IEnumerable<string> properties)
    {
        var props = properties.ToList();
        var values = string.Join(' ', tmdbIds.Select(i => "\"" + i.ToString(CultureInfo.InvariantCulture) + "\""));
        var optionals = string.Join(' ', props.Select(p => $"OPTIONAL {{ ?item wdt:{p} ?{p} . }}"));
        var selected = string.Join(' ', props.Select(p => "?" + p));
        return $"SELECT ?tmdb {selected} WHERE {{ VALUES ?tmdb {{ {values} }} ?item wdt:{TmdbProperty[kind]} ?tmdb . {optionals} }}";
    }

    /// <summary>One query: each title's id in its property, by TMDB id.</summary>
    /// <param name="kind">movie or tv.</param>
    /// <param name="wanted">TMDB id to the property wanted of it.</param>
    /// <param name="cancellationToken">The run's cancellation.</param>
    /// <returns>The ids found.</returns>
    public async Task<Dictionary<int, string>> IdsAsync(string kind, IReadOnlyDictionary<int, string> wanted, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        var query = Query(kind, wanted.Keys, wanted.Values.Distinct().OrderBy(p => p, StringComparer.Ordinal));
        var url = new Uri(_endpoint + "?query=" + Uri.EscapeDataString(query));
        using var data = await Http.GetJsonAsync(
            _client, url, r => r.Headers.Accept.ParseAdd("application/sparql-results+json"), cancellationToken).ConfigureAwait(false);
        var found = new Dictionary<int, string>();
        foreach (var row in data.RootElement.GetProperty("results").GetProperty("bindings").EnumerateArray())
        {
            if (!int.TryParse(row.GetProperty("tmdb").GetProperty("value").GetString(), CultureInfo.InvariantCulture, out var tmdbId)
                || found.ContainsKey(tmdbId)
                || !wanted.TryGetValue(tmdbId, out var property)
                || !row.TryGetProperty(property, out var value))
            {
                continue;
            }

            found[tmdbId] = value.GetProperty("value").GetString() ?? string.Empty;
        }

        return found;
    }
}
