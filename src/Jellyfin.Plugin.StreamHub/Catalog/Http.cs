// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.StreamHub.Catalog;

/// <summary>A failure that ends a catalog run (the task reports it).</summary>
public class CatalogException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="CatalogException"/> class.</summary>
    public CatalogException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="CatalogException"/> class.</summary>
    /// <param name="message">What failed.</param>
    public CatalogException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="CatalogException"/> class.</summary>
    /// <param name="message">What failed.</param>
    /// <param name="inner">Why.</param>
    public CatalogException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>JSON requests, tried again on 429 and server errors.</summary>
public static partial class Http
{
    /// <summary>The attempts of a request TMDB or Wikidata answer with 429 or a server error.</summary>
    public const int Tries = 5;

    /// <summary>Gets or sets how long to wait before the next attempt (tests make it zero).</summary>
    internal static Func<int, TimeSpan> Backoff { get; set; } = attempt => TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt), 30));

    /// <summary>A GET whose answer is JSON.</summary>
    /// <param name="client">The HTTP client.</param>
    /// <param name="url">The address.</param>
    /// <param name="configure">Further headers.</param>
    /// <param name="cancellationToken">The run's cancellation.</param>
    /// <returns>The answer.</returns>
    public static async Task<JsonDocument> GetJsonAsync(
        HttpClient client, Uri url, Action<HttpRequestMessage>? configure, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(url);
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("application/json");
            configure?.Invoke(request);
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if ((response.StatusCode == HttpStatusCode.TooManyRequests || status >= 500) && attempt + 1 < Tries)
            {
                await Task.Delay(Backoff(attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new CatalogException($"GET {Redact(url.ToString())}: HTTP {status}");
            }

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                return await JsonDocument.ParseAsync(stream, default, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The address without its API key, for messages.</summary>
    /// <param name="url">An address.</param>
    /// <returns>It, redacted.</returns>
    public static string Redact(string url) => ApiKey().Replace(url, "$1***");

    [GeneratedRegex("(api_key=)[^&]+")]
    private static partial Regex ApiKey();
}
