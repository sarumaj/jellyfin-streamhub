// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Jellyfin.Plugin.StreamHub.Mediathek;

/// <summary>The broadcasters' subtitles (EBU-TT-D, TTML) as SubRip, which Jellyfin shows.</summary>
public static partial class Ttml
{
    /// <summary>Broadcast timecode's start of a programme (10:00:00), in ARD's subtitles.</summary>
    public const double BroadcastStart = 10 * 3600;

    /// <summary>The cues of a TTML document as SubRip. ARD's start at 10:00:00 (ZDF's at 0): when
    /// every cue is that late, the ten hours are taken off.</summary>
    /// <param name="xml">The document.</param>
    /// <returns>The SubRip text.</returns>
    public static string ToSrt(string xml)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var reader = XmlReader.Create(new System.IO.StringReader(xml), settings);
        var document = XDocument.Load(reader);
        var cues = new List<(double Begin, double End, string Text)>();
        foreach (var p in document.Descendants().Where(e => e.Name.LocalName == "p"))
        {
            var begin = (string?)p.Attribute("begin");
            var end = (string?)p.Attribute("end");
            if (begin is null || end is null)
            {
                continue;
            }

            var lines = new List<string>();
            var current = new StringBuilder();
            foreach (var node in p.Nodes())
            {
                if (node is XElement { Name.LocalName: "br" })
                {
                    lines.Add(current.ToString());
                    current.Clear();
                }
                else
                {
                    current.Append(node is XElement el ? el.Value : node.ToString());
                }
            }

            lines.Add(current.ToString());
            var text = string.Join('\n', lines.Select(l => Spaces().Replace(l, " ").Trim()).Where(l => l.Length > 0));
            if (text.Length > 0)
            {
                cues.Add((Clock(begin), Clock(end), text));
            }
        }

        var offset = cues.Count > 0 && cues.Min(c => c.Begin) >= BroadcastStart ? BroadcastStart : 0;
        return string.Join(
            '\n',
            cues.Select((c, i) => string.Create(
                CultureInfo.InvariantCulture,
                $"{i + 1}\n{Time(c.Begin - offset)} --> {Time(c.End - offset)}\n{c.Text}\n")));
    }

    private static double Clock(string value)
    {
        if (value.EndsWith('s') && !value.Contains(':', StringComparison.Ordinal))
        {
            return double.Parse(value[..^1], CultureInfo.InvariantCulture);
        }

        var parts = value.Split(':');
        return (int.Parse(parts[0], CultureInfo.InvariantCulture) * 3600)
            + (int.Parse(parts[1], CultureInfo.InvariantCulture) * 60)
            + double.Parse(parts[2], CultureInfo.InvariantCulture);
    }

    private static string Time(double seconds)
    {
        var ms = (long)Math.Round(seconds * 1000);
        return string.Create(CultureInfo.InvariantCulture, $"{ms / 3_600_000:00}:{ms / 60_000 % 60:00}:{ms / 1000 % 60:00},{ms % 1000:000}");
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
