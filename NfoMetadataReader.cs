using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace PlexMatchGenerator;

public sealed record NfoLink(string Url, string Source);

internal sealed record NfoMetadata(string ImdbId, string TmdbId, string TvdbId, string PosterAssetUrl, string StoreUrl, string FilePath, IReadOnlyList<NfoLink> Links)
{
    public static NfoMetadata Empty { get; } = new("", "", "", "", "", "", []);
}

internal static partial class NfoMetadataReader
{
    private const string PosterDbAssetPrefix = "https://theposterdb.com/api/assets/";

    public static IReadOnlyList<string> FindCandidates(string directory, string? mediaFile, bool isShow, string? customRules = null)
    {
        if (!Directory.Exists(directory)) return [];
        string[] files;
        try { files = Directory.GetFiles(directory, "*.nfo", SearchOption.TopDirectoryOnly); }
        catch (UnauthorizedAccessException) { return []; }
        catch (IOException) { return []; }
        var patterns = GetPreferredNames(directory, mediaFile, isShow, customRules);
        var ordered = new List<string>();
        foreach (var pattern in patterns)
        {
            var candidate = files.FirstOrDefault(path => string.Equals(Path.GetFileName(path), pattern, StringComparison.OrdinalIgnoreCase));
            if (candidate is not null && !ordered.Contains(candidate, StringComparer.OrdinalIgnoreCase)) ordered.Add(candidate);
        }
        foreach (var candidate in files.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            if (!ordered.Contains(candidate, StringComparer.OrdinalIgnoreCase)) ordered.Add(candidate);
        return ordered;
    }

    public static NfoMetadata Read(string directory, string? mediaFile, bool isShow, string? selectedPath = null, string? customRules = null)
    {
        var candidates = FindCandidates(directory, mediaFile, isShow, customRules);
        if (candidates.Count == 0) return NfoMetadata.Empty;
        var preferredPath = candidates.FirstOrDefault(path => GetPreferredNames(directory, mediaFile, isShow, customRules)
            .Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase));
        var nfoPath = selectedPath is not null && candidates.Contains(selectedPath, StringComparer.OrdinalIgnoreCase)
            ? selectedPath : preferredPath ?? candidates[0];
        if (new FileInfo(nfoPath).Length > 4 * 1024 * 1024) return new NfoMetadata("", "", "", "", "", nfoPath, []);
        string contents;
        try { contents = File.ReadAllText(nfoPath); }
        catch (UnauthorizedAccessException) { return NfoMetadata.Empty; }
        catch (IOException) { return NfoMetadata.Empty; }

        var result = new NfoMetadata("", "", "", "", "", nfoPath, []);
        try
        {
            var document = XDocument.Parse(contents, LoadOptions.None);
            foreach (var element in document.Descendants())
            {
                var name = element.Name.LocalName.ToLowerInvariant();
                if (name is "url" or "storeurl" or "sourceurl") result = AddLink(result, element.Value.Trim());
                var provider = name switch
                {
                    "imdbid" => "imdb",
                    "tmdbid" => "tmdb",
                    "tvdbid" => "tvdb",
                    "uniqueid" or "id" => NormalizeProvider(element.Attribute("type")?.Value ?? ""),
                    _ => ""
                };
                if (provider.Length > 0) result = SetId(result, provider, element.Value.Trim());
            }
        }
        catch (System.Xml.XmlException) { }

        foreach (Match match in UrlRegex().Matches(contents))
        {
            var url = match.Value.TrimEnd('.', ',', ';', ')', ']', '}', '"', '\'');
            result = ReadUrl(result, url);
            result = AddLink(result, url);
        }
        return result;
    }

    private static string[] GetPreferredNames(string directory, string? mediaFile, bool isShow, string? customRules)
    {
        var folderName = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var mediaName = string.IsNullOrWhiteSpace(mediaFile) ? folderName : Path.GetFileNameWithoutExtension(mediaFile);
        var defaults = isShow ? "tvshow.nfo;show.nfo;{folder}.nfo" : "{media}.nfo;movie.nfo;video.nfo;album.nfo;{folder}.nfo";
        return (string.IsNullOrWhiteSpace(customRules) ? defaults : customRules)
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(pattern => pattern.Replace("{folder}", folderName, StringComparison.OrdinalIgnoreCase)
                .Replace("{media}", mediaName, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private static NfoMetadata AddLink(NfoMetadata metadata, string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return metadata;
        var url = uri.AbsoluteUri;
        if (metadata.Links.Any(link => string.Equals(link.Url, url, StringComparison.OrdinalIgnoreCase))) return metadata;
        var host = uri.Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase);
        var source = host.ToLowerInvariant() switch
        {
            "qobuz.com" => "Qobuz", "tidal.com" => "Tidal", "music.apple.com" or "itunes.apple.com" => "Apple Music",
            "deezer.com" => "Deezer", "hdtracks.com" => "HDtracks", "amazon.com" or "amazon.co.uk" => "Amazon",
            "discogs.com" => "Discogs", "musicbrainz.org" => "MusicBrainz", "theposterdb.com" => "ThePosterDB",
            _ => host
        };
        var links = metadata.Links.Append(new NfoLink(url, source)).ToArray();
        return metadata with { StoreUrl = metadata.StoreUrl.Length == 0 ? url : metadata.StoreUrl, Links = links };
    }

    private static string NormalizeProvider(string provider)
    {
        var value = provider.ToLowerInvariant();
        if (value.Contains("imdb", StringComparison.Ordinal)) return "imdb";
        if (value.Contains("tmdb", StringComparison.Ordinal) || value.Contains("themoviedb", StringComparison.Ordinal)) return "tmdb";
        if (value.Contains("tvdb", StringComparison.Ordinal) || value.Contains("thetvdb", StringComparison.Ordinal)) return "tvdb";
        return "";
    }

    private static NfoMetadata SetId(NfoMetadata metadata, string provider, string value)
    {
        var id = value.Trim();
        if (Uri.TryCreate(id, UriKind.Absolute, out var uri))
            return ReadUrl(metadata, uri.AbsoluteUri);
        id = id.TrimEnd('/').Split('/').LastOrDefault() ?? "";
        id = id.Split('?', '#')[0].Trim();
        if (provider == "imdb")
        {
            var match = ImdbIdRegex().Match(id);
            if (match.Success) return metadata with { ImdbId = match.Value };
        }
        else if (long.TryParse(id, out _))
        {
            return provider == "tmdb" ? metadata with { TmdbId = id } : metadata with { TvdbId = id };
        }
        return metadata;
    }

    private static NfoMetadata ReadUrl(NfoMetadata metadata, string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return metadata;
        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath;
        if (host.EndsWith("theposterdb.com", StringComparison.OrdinalIgnoreCase) && path.StartsWith("/api/assets/", StringComparison.OrdinalIgnoreCase))
            return metadata with { PosterAssetUrl = PosterDbAssetPrefix + path["/api/assets/".Length..].Trim('/') };

        if (host.Contains("imdb.com", StringComparison.Ordinal))
        {
            var match = ImdbUrlIdRegex().Match(path);
            if (match.Success) return metadata with { ImdbId = match.Groups[1].Value };
        }
        if (host.Contains("themoviedb.org", StringComparison.Ordinal))
        {
            var match = TmdbUrlIdRegex().Match(path);
            if (match.Success) return metadata with { TmdbId = match.Groups[1].Value };
        }
        if (host.Contains("thetvdb.com", StringComparison.Ordinal))
        {
            var match = TvdbUrlIdRegex().Match(path);
            if (match.Success) return metadata with { TvdbId = match.Groups[1].Value };
            var legacyId = uri.Query.TrimStart('?').Split('&')
                .Select(parameter => parameter.Split('=', 2))
                .Where(parts => parts.Length == 2 && parts[0] is "id" or "seriesid")
                .Select(parts => Uri.UnescapeDataString(parts[1]))
                .FirstOrDefault(value => long.TryParse(value, out _));
            if (legacyId is not null) return metadata with { TvdbId = legacyId };
        }
        return metadata;
    }

    [GeneratedRegex("https?://[^\\s<>\\\"']+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();

    [GeneratedRegex("^tt[0-9]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImdbIdRegex();

    [GeneratedRegex("/title/(tt[0-9]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImdbUrlIdRegex();

    [GeneratedRegex("/(?:movie|tv)/(\\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TmdbUrlIdRegex();

    [GeneratedRegex("/(?:series|movies|movie|episodes)/(\\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TvdbUrlIdRegex();
}
